using System.Diagnostics;
using System.Net;
using System.Text.Json;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class ProviderProcess
{
    internal sealed record Measurement(long Received, long Sent, long PeakBytes, long WorkerPeakBytes,
        int Samples, long Gets, long Puts, double DesktopCpuMs, long DesktopAllocationBytes,
        long RepositoryBytes, long RepositoryRanges, long DuplicateRangeBytes, long CachePeakBytes,
        LocalHttp.NumpyReads Numpy);

    // One provider runs in each process. The in-memory repository serves
    // immutable fixture files via HttpMessageHandler without a network socket.
    private static long _repositoryBytes, _repositoryRanges;
    private static readonly HashSet<(string Path, long Start, long End)> Ranges = [];
    private static long _duplicateBytes;

    private static long ResetRangeWindow()
    {
        lock (Ranges)
        {
            long total = _duplicateBytes;
            Ranges.Clear();
            _duplicateBytes = 0;
            return total;
        }
    }

    private sealed class RangeMeter(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is { IsAbsoluteUri: true } source && source.AbsolutePath.Contains("/resolve/"))
                ComputeLeaseProbe.VerifyDataExtension(Path.GetExtension(source.AbsolutePath).TrimStart('.'));
            var result = await base.SendAsync(request, token);
            if (result.StatusCode == HttpStatusCode.PartialContent && result.Content.Headers.ContentLength is long bytes)
            {
                Interlocked.Add(ref _repositoryBytes, bytes);
                Interlocked.Increment(ref _repositoryRanges);
                // Include metadata reads. Only count exactly repeated intervals of
                // the same immutable fixture revision on this one desktop.
                if (request.RequestUri is { IsAbsoluteUri: true } uri &&
                    result.Content.Headers.ContentRange is { From: long start, To: long end })
                    lock (Ranges)
                        if (!Ranges.Add((uri.AbsolutePath, start, end))) _duplicateBytes += bytes;
            }
            return result;
        }
    }

    internal async Task<Measurement> MeasureAsync(CancellationToken ct)
    {
        await _child.StandardInput.WriteLineAsync("measure");
        var line = await _child.StandardOutput.ReadLineAsync(ct);
        return JsonSerializer.Deserialize<Measurement>(line ?? "")
            ?? throw new InvalidDataException("A provider missed its measurement.");
    }

    // Only the offline test profiles enable this channel. Counts are successful
    // storage GET/PUT payloads, excluding HTTP headers, SignalR traffic and the requester's I/O.
    private static async Task MonitorAsync(OnnxRuntimeService runtime, LocalHttp transport,
        DirectoryInfo cacheFolder, CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();
        long received = 0, sent = 0, reads = 0, writes = 0;
        while (true)
        {
            long allocated = GC.GetTotalAllocatedBytes();
            var cpu = process.TotalProcessorTime;
            // Console.In on Windows can block synchronously even with ReadLineAsync. Keep it
            // off the thread pool that drives the real desktop and its isolated process.
            var command = Task.Factory.StartNew(Console.In.ReadLine, ct,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            long peak = 0, workerPeak = 0, cachePeak = 0;
            int samples = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                process.Refresh();
                var worker = runtime.InferenceStatistics.ResidentBytes;
                peak = Math.Max(peak, process.WorkingSet64 + worker);
                workerPeak = Math.Max(workerPeak, worker);
                // Logical lengths in this PC's private model cache, including in-flight files.
                // Directory enumeration supplies the size without opening a file or following links.
                long cache = 0;
                foreach (var file in cacheFolder.EnumerateFiles())
                    if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint)) cache = checked(cache + file.Length);
                cachePeak = Math.Max(cachePeak, cache);
                samples++;
                if (command.IsCompleted) break;
                await Task.WhenAny(command, Task.Delay(100, ct));
            }
            if (await command is not { } line) return;
            if (line != "measure") throw new InvalidDataException("Unexpected measurement command.");
            long nextReceived = transport.Received, nextSent = transport.Sent;
            long nextReads = transport.Reads, nextWrites = transport.Writes;
            var reading = new Measurement(nextReceived - received, nextSent - sent, peak, workerPeak, samples,
                nextReads - reads, nextWrites - writes, (process.TotalProcessorTime - cpu).TotalMilliseconds,
                GC.GetTotalAllocatedBytes() - allocated, Interlocked.Exchange(ref _repositoryBytes, 0),
                Interlocked.Exchange(ref _repositoryRanges, 0), ResetRangeWindow(), cachePeak, transport.TakeNumpyReads());
            received = nextReceived;
            sent = nextSent;
            reads = nextReads;
            writes = nextWrites;
            Console.WriteLine(JsonSerializer.Serialize(reading));
        }
    }
}
