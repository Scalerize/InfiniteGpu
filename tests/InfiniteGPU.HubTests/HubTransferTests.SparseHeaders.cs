using System.Net;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    private const int SparseRows = 40, SparseStride = (1 << 20) + 64, SparseWidth = 32;
    private const long SparseStart = 7L << 30, SparseSize = SparseStart + SparseStride * SparseRows;

    [Fact]
    public async Task SparseReadsOverlapHeadersAndResumeOnlyMissingBytesInDigestOrder()
    {
        var fifth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (request, index, ct) =>
        {
            if (index == 1) await fifth.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            if (index == 5) fifth.SetResult();
            var range = request.Headers.Range!.Ranges.Single();
            long first = range.From!.Value, last = range.To!.Value;
            long row = (first - SparseStart) / SparseStride;
            var bytes = new byte[index == 3 ? 9 : last - first + 1];
            bytes.AsSpan().Fill((byte)row);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes)
            };
            response.Content.Headers.ContentRange = new(first, last, SparseSize);
            response.Content.Headers.ContentLength = last - first + 1;
            return response;
        });
        using var hub = new HubClient(handler);
        var result = await SparseTransferAsync(hub, default);
        var ranges = handler.Requests.OrderBy(r => r.From).ToArray();
        int next = 0;
        for (int i = 0; i < SparseRows; i++)
        {
            long start = SparseStart + 8 + i * SparseStride, end = start + SparseWidth - 1;
            Assert.Equal((start, end), ranges[next++]);
            if (i == 2) Assert.Equal((start + 9, end), ranges[next++]);
            Assert.False(result.AsSpan(i * SparseWidth, SparseWidth).ContainsAnyExcept((byte)i));
        }
        Assert.Equal(next, ranges.Length);
    }

    [Fact]
    public async Task ConcurrentReadersShareTheSpeculativeBoundAndReleaseItAfterCancellation()
    {
        const int readers = 6;
        int active = 0;
        var handler = new Handler(async (_, _, ct) =>
        {
            Interlocked.Increment(ref active);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            }
            finally { Interlocked.Decrement(ref active); }
        });
        using var hub = new HubClient(handler);
        for (int run = 0; run < 2; run++)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var transfers = Enumerable.Range(0, readers).Select(_ => SparseTransferAsync(hub, cancel.Token)).ToArray();
            int pending = Volatile.Read(ref active);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(transfers));
            Assert.Equal(readers + 4, pending);
            Assert.Equal(0, active);
        }
    }

    [Fact]
    public async Task SparseReadsApplyPinnedRangeChecksToLaterRows()
    {
        var handler = new Handler((request, index, _) =>
        {
            var row = request.Headers.Range!.Ranges.Single();
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[SparseWidth])
            };
            response.Content.Headers.ContentRange = new(row.From!.Value, row.To!.Value, SparseSize + (index == 2 ? 1 : 0));
            return Task.FromResult(response);
        });
        using var hub = new HubClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => SparseTransferAsync(hub, default));
    }

    private async Task<byte[]> SparseTransferAsync(HubClient hub, CancellationToken ct)
    {
        var source = new WeightSlice("test", "model", SparseStart, SparseSize - SparseStart, "U8",
            [SparseRows, SparseStride]);
        var weight = TensorWindow.Inputs(source.Dimensions, SparseStride, 8, SparseWidth).Select(source);
        using var reader = new HubClient.RangeReader(hub, new("https://huggingface.co/local/test"), weight.Offset,
            TensorSource.End(weight) - 1, SparseSize, ct);
        Directory.CreateDirectory(_directory);
        await using var target = File.Create(Path.Combine(_directory, Guid.NewGuid().ToString("N")));
        var result = new byte[weight.Length];
        await new TensorTransfer(reader, weight).CopyAsync((offset, data, _) =>
        {
            data.CopyTo(result.AsMemory((int)offset));
            return ValueTask.CompletedTask;
        }, target, 0, ct);
        Assert.Equal(weight.Length, reader.BytesRead);
        return result;
    }
}
