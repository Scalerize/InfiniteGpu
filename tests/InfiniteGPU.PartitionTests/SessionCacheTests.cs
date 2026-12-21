using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class SessionCacheTests
{
    [Fact]
    public async Task RequiredAcceleratorRejectsCpuCacheHitsAndSkipsTheCpuRetry()
    {
        using var api = new ArtifactLoopback();
        int cpu = 0, gpu = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            ++cpu;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, _ =>
        {
            ++gpu;
            throw new NotSupportedException("Unavailable GPU.");
        }, ArtifactLoopbackTests.CreateSession);
        var model = Chain(1).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", new float[64], 1, 64);
        Assert.Equal("cpu", (await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true)).Device);
        await Assert.ThrowsAsync<NotSupportedException>(() => sessions.ExecuteAsync(model, [input], default,
            task, allowGpu: true, requireAccelerator: true));
        Assert.Equal((1, 2), (cpu, gpu));
        await Assert.ThrowsAsync<NotSupportedException>(() => sessions.ExecuteAsync(model, [input], default,
            task, allowNpu: true, requireAccelerator: true));
        await Assert.ThrowsAsync<NotSupportedException>(() => sessions.ExecuteAsync(model, [input], default,
            task, requireAccelerator: true));
        Assert.Equal((1, 2), (cpu, gpu));
    }

    [Fact]
    public void PassThroughOutputsRemainValidWhenCollectionCompactsManagedInputsAfterRun()
    {
        var graph = Chain(1);
        graph.Graph.Output.Add(Tensor("x0", 1, "batch", 64));
        using var session = ArtifactLoopbackTests.CreateSession(graph.ToByteArray());
        var values = Enumerable.Range(-32, 64).Select(i => (float)i).ToArray();
        var input = TensorCodec.DecodeOwned("x0", TensorCodec.Encode(values, [1, 64], 2048));
        using var pins = new PinnedInferenceInputs([input]);
        using var options = new RunOptions();
        using var result = session.Run(pins.Names, pins.Values, session.OutputNames, options);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var direct = InferenceTensors.Copy(result.Single(item => item.Name == "x0"), 4096);
        Assert.Equal(values, (float[])direct.Data!);
        var computed = InferenceTensors.Copy(result.Single(item => item.Name == "x1"), 4096);
        Assert.Equal(values.Select(value => Math.Max(value, 0)), (float[])computed.Data!);
    }

    [Fact]
    public async Task NpuReservationKeepsCpuFallbackAndCannotUseOrBillTheGpu()
    {
        using var api = new ArtifactLoopback();
        int cpu = 0, gpu = 0, npu = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            ++cpu;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, bytes =>
        {
            ++gpu;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, bytes =>
        {
            if (++npu == 1) throw new NotSupportedException("Unsupported NPU graph.");
            // A successful Run on a CPU-only session is not an NPU receipt.
            return ArtifactLoopbackTests.CreateSession(bytes);
        });
        var model = Chain(2).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", new float[64], 1, 64);
        for (int i = 0; i < 2; i++)
            Assert.Equal("cpu", (await sessions.ExecuteAsync(model, [input], default, task,
                allowGpu: true, allowNpu: true)).Device);
        Assert.Equal((1, 0, 1), (cpu, gpu, npu));
        Assert.Equal("cpu", (await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true)).Device);
        Assert.Equal("cpu", (await sessions.ExecuteAsync(model, [input], default, task, allowNpu: true)).Device);
        Assert.Equal((1, 1, 2), (cpu, gpu, npu));
    }

    [Fact]
    public async Task CpuReservationsDoNotTouchGpuAndUnsupportedGpuFallsBackOnlyOnce()
    {
        using var api = new ArtifactLoopback();
        int cpu = 0, gpu = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            cpu++;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, _ =>
        {
            gpu++;
            throw new NotSupportedException("Unsupported GPU graph.");
        });
        var model = Chain(2).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", new float[64], 1, 64);
        Assert.False(InferenceDevices.Probe(-1));
        Assert.Equal("cpu", (await sessions.ExecuteAsync(model, [input], default, task, allowGpu: false)).Device);
        Assert.Equal(0, gpu);
        Assert.Equal("cpu", (await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true)).Device);
        Assert.Equal("cpu", (await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true)).Device);
        Assert.Equal(1, gpu);
        Assert.Equal(2, cpu);
        Assert.Equal("cpu", (await sessions.ExecuteAsync(model, [input], default, task, allowGpu: false)).Device);
        Assert.Equal(3, cpu);
    }

#if TEST_DIRECTML
    [Fact]
    public async Task RealAdapterProbeAndSessionPlacementReportActualGpuUse()
    {
        var adapter = DirectMlProfile.Adapter;
        Assert.True(InferenceDevices.Probe(adapter.Index), "No hardware DirectML assignment on the selected adapter.");
        using var api = new ArtifactLoopback();
        using var sessions = new InferenceSessionCache(api.Settings, ArtifactLoopbackTests.CreateSession,
            bytes => InferenceDevices.CreateGpu(bytes, adapter.Index));
        var model = Chain(2).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", Enumerable.Range(-32, 64).Select(x => (float)x).ToArray(), 1, 64);
        var accelerated = await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true);
        Assert.Equal("gpu", accelerated.Device);
        var cached = await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true);
        Assert.Equal("gpu", cached.Device);
        var cpu = await sessions.ExecuteAsync(model, [input], default, task, allowGpu: false);
        Assert.Equal("cpu", cpu.Device);
        Assert.Equal((float[])cpu.Outputs.Single().Data!, (float[])accelerated.Outputs.Single().Data!);
    }
#endif

    [Fact]
    public async Task VerifiedDigestsAreBoundToOneTaskAndRetainedByValue()
    {
        using var api = new ArtifactLoopback();
        int created = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            created++;
            return ArtifactLoopbackTests.CreateSession(bytes);
        });
        var model = Chain(2).ToByteArray();
        var id = Guid.NewGuid();
        var input = Input("x0", new float[64], 1, 64);
        var digest = System.Security.Cryptography.SHA256.HashData(model);
        await sessions.ExecuteAsync(model, [input], default, id, verifiedHash: digest);
        Array.Clear(digest);
        await sessions.ExecuteAsync(model, [input], default, id);
        Assert.Equal(1, created);
        await sessions.ExecuteAsync(model, [input], default, Guid.NewGuid());
        Assert.Equal(2, created);
        await Assert.ThrowsAsync<ArgumentException>(() => sessions.ExecuteAsync(model, [input], default, id, verifiedHash: [0]));
    }

    [Fact]
    public async Task ReuseIsRestrictedToSameTaskAndSameBytes()
    {
        using var api = new ArtifactLoopback();
        int created = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            created++;
            return ArtifactLoopbackTests.CreateSession(bytes);
        });
        Guid task = Guid.NewGuid(), other = Guid.NewGuid();
        var data = Enumerable.Repeat(1f, 64).ToArray();
        var model = Chain(2).ToByteArray();
        var another = Chain(3).ToByteArray();
        var old = await Run(model, task);
        data[0] = 123f;
        var current = await Run(model.ToArray(), task);
        Assert.Equal(1, created);
        Assert.Equal(1f, ((float[])old.Outputs.Single().Data!)[0]);
        Assert.Equal(123f, ((float[])current.Outputs.Single().Data!)[0]);
        await Run(another, task);
        Assert.Equal(2, created);
        await Run(another, other);
        Assert.Equal(3, created);
        sessions.Release();
        await Run(another, other);
        Assert.Equal(4, created);
        await Run(another, null);
        await Run(another, null);
        Assert.Equal(6, created);
        api.Settings.MaxSessionModelMiB = 0;
        await Run(model, task);
        await Run(model, task);
        Assert.Equal(8, created);
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sessions.ExecuteAsync(model, [Input("x0", data, 1, 64)], cancelled, task));
        Assert.Equal(8, created);

        Task<InfiniteGPU.Desktop.Services.OnnxInferenceResult> Run(byte[] bytes, Guid? id) =>
            sessions.ExecuteAsync(bytes, [Input("x0", data, 1, 64)], default, id);
    }

    [Fact]
    public async Task ReleaseDuringExecutionPreventsReinsertingTheRunningSession()
    {
        using var api = new ArtifactLoopback();
        using var started = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int created = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            if (Interlocked.Increment(ref created) == 1)
            {
                started.Set();
                Assert.True(resume.Wait(TimeSpan.FromSeconds(15)));
            }
            return ArtifactLoopbackTests.CreateSession(bytes);
        });
        var model = Chain(2).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", new float[64], 1, 64);
        var running = Task.Run(() => sessions.ExecuteAsync(model, [input], default, task));
        Assert.True(started.Wait(TimeSpan.FromSeconds(15)));
        sessions.Release();
        resume.Set();
        await running;
        await sessions.ExecuteAsync(model, [input], default, task);
        Assert.Equal(2, created);
    }

    [Fact]
    public async Task ExpirationAndFailedRunsCannotPoisonLaterJobs()
    {
        using var api = new ArtifactLoopback();
        api.Settings.SessionIdleSeconds = 1;
        int created = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            created++;
            return ArtifactLoopbackTests.CreateSession(bytes);
        });
        var model = Chain(2).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", new float[64], 1, 64);
        await sessions.ExecuteAsync(model, [input], default, task);
        await Task.Delay(TimeSpan.FromMilliseconds(1120));
        await sessions.ExecuteAsync(model, [input], default, task);
        Assert.Equal(2, created);
        var invalid = Input("missing", new float[64], 1, 64);
        await Assert.ThrowsAsync<OnnxRuntimeException>(() => sessions.ExecuteAsync(model, [invalid], default, task));
        await sessions.ExecuteAsync(model, [input], default, task);
        Assert.Equal(3, created);
    }
}
