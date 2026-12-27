using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Desktop.Services;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.ArtifactLoopback;

namespace InfiniteGPU.PartitionTests;

public sealed class ActivationUploadTests(ITestOutputHelper log)
{
    [Fact]
    public async Task OutOfOrderUploadsPreserveEveryValueAndUseAtMostThreeSlots()
    {
        using var api = new ArtifactLoopback();
        var values = Tensors(17);
        var full = Gate();
        var fourth = Gate();
        int entered = 0, active = 0;
        api.BeforePut = async (_, ct) =>
        {
            int number = Interlocked.Increment(ref entered);
            Assert.InRange(Interlocked.Increment(ref active), 1, 3);
            try
            {
                if (number == 3) full.SetResult();
                if (number == 4) fourth.SetResult();
                // One request remains pending until another has definitely finished.
                await (number == 1 ? fourth : full).Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            finally { Interlocked.Decrement(ref active); }
        };

        var uploaded = await Publish(api, values);
        Assert.Equal((17, 17, 17, 0), (api.TicketCount, api.AttemptCount, api.UploadCount, active));
        var json = JsonSerializer.Serialize(new { inference = new { bindings = uploaded } });
        Assert.DoesNotContain("sig=", json);
        var download = await api.Inputs.BuildNamedInputsAsync(json, default, Token);
        Assert.Equal(values.Select(v => v.Name), download.Select(v => v.Name));
        for (int i = 0; i < values.Length; i++)
            Assert.Equal((int[])values[i].Data!, download[i].AsTensor<int>().ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureOrCancellationStopsOutstandingRequestsBeforeReturning(bool cancelCaller)
    {
        using var api = new ArtifactLoopback();
        using var cancellation = new CancellationTokenSource();
        var full = Gate();
        int entered = 0, active = 0;
        api.BeforePut = async (_, ct) =>
        {
            int number = Interlocked.Increment(ref entered);
            Interlocked.Increment(ref active);
            try
            {
                if (number == 3) full.SetResult();
                await full.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (number == 1 && !cancelCaller) throw new InvalidDataException("Test upload rejected.");
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            finally { Interlocked.Decrement(ref active); }
        };

        var publication = Publish(api, Tensors(17), cancellation.Token);
        if (cancelCaller)
        {
            await full.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => publication);
            Assert.Equal("Test upload rejected.", error.Message);
        }
        Assert.Equal((3, 3, 0, 0), (api.TicketCount, api.AttemptCount, api.UploadCount, active));
    }

    [Fact]
    public async Task OversizedBatchDescriptorsAreRejectedBeforeRequestingTickets()
    {
        using var api = new ArtifactLoopback();
        var values = Tensors(300).Select(v => v with { Name = new string('/', 250) + v.Name }).ToArray();
        await Assert.ThrowsAsync<InvalidDataException>(() => Publish(api, values));
        Assert.Equal((0, 0), (api.TicketCount, api.AttemptCount));
    }

    [Fact]
    public async Task TooManyActivationReferencesCannotStartALargeUpload()
    {
        using var api = new ArtifactLoopback();
        var values = Tensors(300).Select(v => v with { Name = new string('/', 250) + v.Name }).ToArray();
        values[0] = new("large", "int32", [16384], new int[16384]);
        var outputs = values.Select(v => new { tensorName = v.Name, fileFormat = "igt" });
        var json = JsonSerializer.Serialize(new { inference = new { outputs } });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            api.Outputs.ProcessOutputsAsync(Guid.NewGuid(), Guid.NewGuid(), json, values, Token, default));
        Assert.Equal((0, 0), (api.TicketCount, api.AttemptCount));
    }

    [Fact]
    public async Task LargeTensorsSeparateSmallUploadGroups()
    {
        using var api = new ArtifactLoopback();
        var values = Tensors(7);
        values[3] = new("large", "int32", [16384], new int[16384]);
        api.BeforePut = (data, _) =>
        {
            if (data.Length > 65536) Assert.Equal((4, 3), (api.TicketCount, api.UploadCount));
            return Task.CompletedTask;
        };
        var results = await Publish(api, values);
        Assert.Equal(values.Select(x => x.Name), results.Select(x =>
            JsonSerializer.SerializeToElement(x).GetProperty("tensorName").GetString()));
        Assert.Equal((7, 7), (api.TicketCount, api.UploadCount));
    }

    [Fact]
    public async Task SimulatedLatencyForSeventeenIndependentOutputs()
    {
        var values = Tensors(17);
        using (var warmup = new ArtifactLoopback())
        {
            await Publish(warmup, [values[0]]);
            await Publish(warmup, values);
        }
        using var baseline = new ArtifactLoopback();
        using var parallel = new ArtifactLoopback();
        baseline.BeforePut = parallel.BeforePut = (_, ct) => Task.Delay(25, ct);
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < values.Length; i++) await Publish(baseline, [values[i]], start: i);
        double serial = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        await Publish(parallel, values);
        log.WriteLine($"17 outputs, 25 ms simulated PUT latency. Serial {serial:F1} ms, bounded {clock.Elapsed.TotalMilliseconds:F1} ms.");
        Assert.Equal((17, 17), (baseline.UploadCount, parallel.UploadCount));
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static OnnxInferenceOutput[] Tensors(int count) => Enumerable.Range(0, count)
        .Select(i => new OnnxInferenceOutput($"KV/clé:{i}", "int32", [2], new[] { i, -i })).ToArray();

    private static Task<List<object>> Publish(ArtifactLoopback api, OnnxInferenceOutput[] values,
        CancellationToken token = default, int start = 0)
    {
        var outputs = values.Select((v, i) => new { tensorName = v.Name, fileFormat = (start + i) % 2 == 0 ? "igt" : "npy" });
        var json = JsonSerializer.Serialize(new { inference = new { outputs } });
        return api.Outputs.ProcessOutputsAsync(Guid.NewGuid(), Guid.NewGuid(), json, values.Reverse().ToArray(), Token, token);
    }
}
