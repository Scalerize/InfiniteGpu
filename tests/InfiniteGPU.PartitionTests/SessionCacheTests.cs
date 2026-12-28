using Google.Protobuf;
using InfiniteGPU.Runtime;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Runtime.OnnxRuntime.Admission;
using Microsoft.ML.OnnxRuntime.Tensors;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class SessionCacheTests
{
    [Fact]
    public void StrictOrtSessionsCannotAssignTheGraphToTheDefaultCpuProvider()
    {
        var model = InferenceDevices.ProbeModel();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        InferenceDevices.ApplyPlacementPolicy(options, strict: false);
        using var permissive = new InferenceSession(model, options);
        InferenceDevices.ApplyPlacementPolicy(options, strict: true);
        Assert.Throws<OnnxRuntimeException>(() =>
        {
            using var forbidden = new InferenceSession(model, options);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedPermissivePlacementCannotSatisfyAStrictReservation(bool npu)
    {
        using var api = new ArtifactLoopback();
        var created = new List<bool>();
        InferenceSession Create(byte[] bytes, bool strict)
        {
            created.Add(strict);
            return ArtifactLoopbackTests.CreateSession(bytes);
        }
        // Simulate positive accelerator I/O even when the permissive graph could contain CPU nodes.
        using var sessions = new InferenceSessionCache(api.Settings, _ => throw new InvalidOperationException(),
            createGpu: npu ? null : Create, createNpu: npu ? Create : null, verifyGpu: _ => true, verifyNpu: _ => true);
        var model = Chain(1).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", new float[64], 1, 64);
        foreach (bool strict in new[] { false, false, true, true, false })
        {
            var result = await sessions.ExecuteAsync(model, [input], default, task,
                allowGpu: !npu, allowNpu: npu, requireAccelerator: strict);
            var attempt = Assert.Single(result.Attempts);
            var expected = npu ? Processor.Npu : Processor.Gpu;
            Assert.Equal(expected, attempt.Planned.Processor);
            Assert.Equal(strict ? expected : Processor.Unverified, attempt.Observed.Processor);
            Assert.Equal(strict ? npu ? "npu" : "gpu" : "cpu", result.Device);
            Assert.Equal((256L, 256L), (attempt.InputBytes, attempt.OutputBytes));
        }
        Assert.Equal(new[] { false, true, false }, created);
    }

    [Fact]
    public async Task RequiredNpuRejectsUnverifiedPlacementBeforeRunningAndNeverRetriesOnCpu()
    {
        using var api = new ArtifactLoopback();
        var created = new List<bool>();
        int cpu = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            ++cpu;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, createNpu: (bytes, strict) =>
        {
            created.Add(strict);
            if (created.Count == 1) return ArtifactLoopbackTests.CreateSession(bytes);
            throw new NotSupportedException("No accelerator kernel.");
        }, verifyNpu: _ => false);
        var model = Chain(1).ToByteArray();
        var task = Guid.NewGuid();
        // If a strict call dispatches before checking placement, ORT will reject this tensor name.
        var invalid = Input("missing", new float[64], 1, 64);
        await Assert.ThrowsAsync<NotSupportedException>(() => sessions.ExecuteAsync(model, [invalid], default,
            task, allowNpu: true, requireAccelerator: true));
        var input = Input("x0", new float[64], 1, 64);
        await Assert.ThrowsAsync<NotSupportedException>(() => sessions.ExecuteAsync(model, [input], default,
            task, allowNpu: true, requireAccelerator: true));
        Assert.Equal(0, cpu);
        var fallback = await sessions.ExecuteAsync(model, [input], default, task, allowNpu: true);
        Assert.Equal("cpu", fallback.Device);
        Assert.Equal(1, cpu);
        Assert.Equal(new[] { true, true, false }, created);
    }

    [Fact]
    public async Task RequiredAcceleratorRejectsCpuCacheHitsAndSkipsTheCpuRetry()
    {
        using var api = new ArtifactLoopback();
        int cpu = 0, gpu = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            ++cpu;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, (_, _) =>
        {
            ++gpu;
            throw new NotSupportedException("Unavailable GPU.");
        }, (bytes, _) => ArtifactLoopbackTests.CreateSession(bytes));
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
    public async Task OptionalNpuKeepsCpuFallbackAndCannotUseOrBillTheGpu()
    {
        using var api = new ArtifactLoopback();
        int cpu = 0, gpu = 0, npu = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            ++cpu;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, (bytes, _) =>
        {
            ++gpu;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, (bytes, _) =>
        {
            if (++npu == 1) throw new NotSupportedException("Unsupported NPU graph.");
            // A successful Run on a CPU-only session is not an NPU receipt.
            return ArtifactLoopbackTests.CreateSession(bytes);
        });
        var model = Chain(2).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", new float[64], 1, 64);
        for (int i = 0; i < 2; i++)
        {
            var result = await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true, allowNpu: true);
            Assert.Equal("cpu", result.Device);
            Assert.Collection(result.Attempts,
                first =>
                {
                    Assert.Equal(Processor.Npu, first.Planned.Processor);
                    Assert.Equal(RegionOutcome.CompilationUnavailable, first.Outcome);
                },
                last => Assert.Equal(Processor.Cpu, last.Observed.Processor));
        }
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
        }, (_, _) =>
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
            (bytes, strict) => InferenceDevices.CreateGpu(bytes, adapter.Index, strict));
        var model = Chain(2).ToByteArray();
        var task = Guid.NewGuid();
        var input = Input("x0", Enumerable.Range(-32, 64).Select(x => (float)x).ToArray(), 1, 64);
        var accelerated = await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true, requireAccelerator: true);
        Assert.Equal("gpu", accelerated.Device);
        var cached = await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true, requireAccelerator: true);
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

        Task<OnnxInferenceResult> Run(byte[] bytes, Guid? id) =>
            sessions.ExecuteAsync(bytes, [Input("x0", data, 1, 64)], default, id);
    }

    [Fact]
    public async Task DynamicBatchAndFallbackAreScopedToOneConcreteInputLayout()
    {
        using var api = new ArtifactLoopback();
        int compiled = 0, attempted = 0;
        using var sessions = new InferenceSessionCache(api.Settings, bytes =>
        {
            compiled++;
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, (bytes, _) =>
        {
            attempted++;
            if (attempted == 1) throw new NotSupportedException("Unsupported batch.");
            return ArtifactLoopbackTests.CreateSession(bytes);
        }, verifyGpu: _ => true);
        byte[] model = Chain(2).ToByteArray();
        Guid task = Guid.NewGuid();
        await Run(1);
        await Run(1);
        Assert.Equal((1, 1), (attempted, compiled));
        await Run(2);
        await Run(2);
        Assert.Equal((2, 1), (attempted, compiled));
        await Run(1);
        Assert.Equal((3, 1), (attempted, compiled));

        async Task Run(int batch)
        {
            float[] data = Enumerable.Repeat(1f, batch * 64).ToArray();
            var result = await sessions.ExecuteAsync(model, [Input("x0", data, batch, 64)], default, task, allowGpu: true);
            Assert.Equal(data, Assert.IsType<float[]>(result.Outputs.Single().Data));
        }
    }

    [Fact]
    public void LayoutSeparatesElementTypeShapeNameAndMemoryOrder()
    {
        var layout = new InferenceLayout([Input("x", new float[6], 2, 3)]);
        Assert.True(layout.Matches([Input("x", new float[6], 2, 3)]));
        Assert.False(layout.Matches([Input("x", new float[6], 3, 2)]));
        Assert.False(layout.Matches([Input("x", new int[6], 2, 3)]));
        Assert.False(layout.Matches([Input("y", new float[6], 2, 3)]));
        Assert.False(layout.Matches([NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(new float[6], [2, 3], true))]));
        Assert.False(layout.Matches([]));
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
        // The invalid name has its own layout, and its failed session must be discarded.
        Assert.Equal(4, created);
    }
}
