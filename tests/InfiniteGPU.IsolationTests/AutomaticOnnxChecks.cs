using Google.Protobuf;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static async Task VerifyAutomaticOnnxAsync()
    {
        var dual = new WorkerDevice(DeviceKind.Automatic, Index: 63, Luid: long.MaxValue, Vendor: 0x10de,
            Hardware: uint.MaxValue, Provider: "OpenVINOExecutionProvider", Rates: new(100, 1000, 10000, 0x8086));
        Check(dual.Select(16, 32, 1, false, false).Kind == DeviceKind.Cpu, "A tiny graph paid for compilation.");
        Check(dual.Select(2e9, 1e6, 1, false, false) is { Kind: DeviceKind.Gpu, Required: true },
            "The GPU should win this calibrated graph.");
        Check(dual.Select(2e11, 1e6, 1, false, false) is { Kind: DeviceKind.Npu, Required: true, Vendor: 0x8086 },
            "The NPU should win this calibrated graph.");
        Check(dual.Select(2e9, 1e9, 1, false, false).Kind == DeviceKind.Cpu, "Transfer cost ignored.");
        Check(dual.Select(2e11, 1e6, 1, false, true).Kind == DeviceKind.Gpu &&
            dual.Select(2e11, 1e6, 1, true, true).Kind == DeviceKind.Cpu, "Failed EP retried.");
        var gpuOnly = dual with { Rates = new(100, 1000, 0) };
        Check(!gpuOnly.Accepts(DeviceKind.Npu) && !gpuOnly.Accepts(DeviceKind.Automatic), "Invalid report accepted.");
        using (var stream = new MemoryStream())
        {
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true);
            InferenceProtocol.WriteStartup(writer, dual with { Rates = new(double.NaN, 1, 0) }, new(10, 4, 20), [1]);
            stream.Position = 0;
            await Reject<InvalidDataException>(() => Task.FromResult(InferenceProtocol.ReadStartup(reader, () => 20)));
        }
        Console.WriteLine("PASS calibrated CPU/GPU/NPU ranking, transfers, strict placement and pipe validation.");
        await VerifyArithmeticAsync(dual);
        await VerifyManagedProgramsAsync();

        const int size = ComputeCalibration.Dimension;
        var model = InferenceDevices.ProbeModel(size);
        NamedOnnxValue[] feeds = [Feed("x", Enumerable.Repeat(0.125f, size * size).ToArray(), size, size)];
        const int budget = 32 << 20;
        var admission = new ExecutionAdmission(model, budget, budget, default);
        admission.Verify(feeds, default);
        Check(admission.Operations == 2d * size * size * size && admission.Steps == 1 &&
            admission.Arithmetic.MatMul == admission.Operations &&
            admission.TensorBytes == 8d * size * size, "The concrete graph has the wrong FP32 work estimate.");
        using (var cache = new InferenceSessionCache(Settings(), bytes => InferenceDevices.CreateCpu(bytes, 1)))
        {
            var owner = Guid.NewGuid();
            var hash = System.Security.Cryptography.SHA256.HashData(model);
            for (int i = 0; i < 3; i++)
            {
                await cache.ExecuteAsync(model, feeds, default, owner);
                Check(cache.Resident(owner, hash, feeds, WorkerDevice.Cpu) is { } sample &&
                    sample.Repeated == (i == 2) && (sample.Seconds > 0) == (i != 0),
                    "The first execution cannot be counted as a warm observation.");
            }
            Check(cache.Resident(Guid.NewGuid(), hash, feeds, WorkerDevice.Cpu) == null &&
                cache.Resident(owner, new byte[32], feeds, WorkerDevice.Cpu) == null &&
                cache.Resident(owner, hash, [Feed("x", new float[] { 1 }, 1)], WorkerDevice.Cpu) == null &&
                cache.Resident(owner, hash, feeds, dual) == null,
                "A resident cost escaped its execution scope.");
            cache.Release();
            Check(cache.Resident(owner, hash, feeds, WorkerDevice.Cpu) == null,
                "A released program retained measured execution times.");
            Console.WriteLine("PASS measured warm execution, cache keys, changed shape and release.");
        }
        using var pool = new InferenceWorkerPool(Settings());
        var id = Guid.NewGuid();
        async Task<string> Run(WorkerDevice device, params Processor[] planned)
        {
            var result = await pool.ExecuteAsync(model, feeds, id, null, device, budget, default);
            Check(result.Outputs.Single().Data is float[] values && values.Length == size * size &&
                values.All(x => x == size / 64f), "Inaccurate automatic MatMul.");
            var proof = result.Attempts;
            Check(proof.Select(a => a.Planned.Processor).SequenceEqual(planned),
                "The receipt lost an accelerator attempt or retried a rejected target.");
            Check(proof.Take(proof.Count - 1).All(a => a.Outcome == RegionOutcome.MissingProvider &&
                a.Observed == RegionAttempt.Unknown && a.InputBytes == 0 && a.OutputBytes == 0),
                "Rejected hardware reported tensor work or a confirmed processor.");
            var end = proof[^1];
            Check(end.Planned == end.Observed && end.Outcome == RegionOutcome.Executed &&
                end.InputBytes == sizeof(float) * size * size && end.OutputBytes == end.InputBytes &&
                end.Execution > TimeSpan.Zero && end.StepCount == 1, "Invalid final provider or transfer accounting.");
            Console.WriteLine($"PASS {string.Join(" -> ", proof.Select(a => $"{a.Planned.Processor} {a.Outcome}"))}, " +
                $"observed {end.Observed.Provider}, {end.InputBytes} B in + {end.OutputBytes} B out.");
            return result.Device;
        }
        var missing = dual with { Rates = new(.01, 1, 100, 0x8086) };
        Check(await Run(missing, Processor.Npu, Processor.Gpu, Processor.Cpu) == "cpu" &&
            await Run(missing, Processor.Cpu) == "cpu" && pool.Reuses == 1,
            "Changed adapters did not fall back to a reusable CPU session.");
        Console.WriteLine("PASS AppContainer automatic MatMul, missing adapters, verified CPU output and session reuse.");
        var discovered = AcceleratorSelection.SelectGpu(-2);
        if (discovered?.Info.Gflops is not > 0 || !(discovered.Info.AvailableGb * 1073741824d >= budget))
        {
            Console.WriteLine("SKIP physical GPU: no verified DirectML adapter and memory.");
            return;
        }
        var gpu = new WorkerDevice(DeviceKind.Automatic, Index: discovered.Index, Luid: discovered.Luid,
            Vendor: discovered.VendorId, Rates: new(.01, discovered.Info.Gflops.Value, 0));
        Check(await Run(gpu, Processor.Gpu) == "gpu", "A verified DirectML adapter could not execute the calibrated workload.");
        Console.WriteLine("PASS physical DirectML automatic placement and numerical parity with low synthetic CPU rate.");

        var current = global::Onnx.ModelProto.Parser.ParseFrom(model);
        current.OpsetImport[0].Version = 26;
        current.IrVersion = 13;
        model = current.ToByteArray();
        id = Guid.NewGuid();
        Check(await Run(gpu, Processor.Gpu) == "gpu", "A compatible opset 26 model stayed on CPU.");
        Check(await Run(WorkerDevice.Cpu, Processor.Cpu) == "cpu", "A compatible opset 26 model lost CPU parity.");
        Console.WriteLine("PASS opset 26 MatMul, CPU and physical DirectML with automatic placement.");

        // Submit raw ONNX, bypassing the common region emitter. DirectML 1.24.4
        // returned [6, 4] for this particular product without vector promotion.
        var raw = global::Onnx.ModelProto.Parser.ParseFrom(InferenceDevices.ProbeModel());
        var vector = raw.Graph.Input[0].Clone();
        vector.Name = "vector";
        vector.Type.TensorType.Shape.Dim.RemoveAt(1);
        raw.Graph.Input.Add(vector);
        raw.Graph.Node[0].Input[1] = vector.Name;
        raw.Graph.Output[0].Type = vector.Type.Clone();
        var strict = new WorkerDevice(DeviceKind.Gpu, true, discovered.Index, discovered.Luid, discovered.VendorId);
        var vectorResult = await pool.ExecuteAsync(raw.ToByteArray(),
            [Feed("x", [1f, 2f, -1f, 3f], 2, 2), Feed("vector", [2f, 3f], 2)],
            Guid.NewGuid(), null, strict, budget, default);
        Check(vectorResult.Device == "gpu" && vectorResult.Outputs.Single().Data is float[] vectorData &&
            vectorData.AsSpan().SequenceEqual([8f, 7f]), "Raw matrix-vector product changed on DirectML.");
        Console.WriteLine("PASS raw ONNX MatMul on strict DirectML, [8, 7], one public operation.");

        var product = global::Onnx.ModelProto.Parser.ParseFrom(InferenceDevices.ProbeModel());
        product.IrVersion = 13;
        product.OpsetImport[0].Version = 26;
        product.Graph.Node[0].Output[0] = "matrix";
        product.Graph.Initializer.Add(new global::Onnx.TensorProto { Name = "axis", DataType = 7, Int64Data = { 1 } });
        product.Graph.Node.Add(new global::Onnx.NodeProto
        {
            OpType = "CumProd", Input = { "matrix", "axis" }, Output = { "y" }
        });
        // x*x = [-1, 8, -4, 7]. The inclusive product is evaluated along each row.
        foreach (var target in new[] { WorkerDevice.Cpu, strict })
        {
            var sequence = await pool.ExecuteAsync(product.ToByteArray(), [Feed("x", [1f, 2f, -1f, 3f], 2, 2)],
                Guid.NewGuid(), null, target, budget, default);
            var expected = target.Kind == DeviceKind.Gpu ? Processor.Gpu : Processor.Cpu;
            Check(sequence.Attempts is [{ Outcome: RegionOutcome.Executed } final] &&
                final.Observed.Processor == expected && final.Planned == final.Observed &&
                sequence.Outputs.Single().Data is float[] items && items.AsSpan().SequenceEqual([-1f, -8f, -4f, -28f]),
                "A translated product returned the wrong values or reported an unverified processor.");
            Console.WriteLine($"PASS opset 26 MatMul and CumProd, observed {expected}, [-1, -8, -4, -28].");
        }
        var cpuRate = ComputeCalibration.Measure(null, default);
        Check(cpuRate > 0, "The CPU calibration did not produce a usable rate.");
        var measurements = await MeasureDesktopAsync(cpuRate!.Value, discovered.Info.Gflops.Value, discovered.Luid);
        var measured = gpu with { Rates = new(cpuRate.Value, discovered.Info.Gflops.Value, 0, Measurements: measurements) };
        const int large = 1024;
        model = InferenceDevices.ProbeModel(large);
        feeds = [Feed("x", Enumerable.Repeat(0.125f, large * large).ToArray(), large, large)];
        long work = 2L * large * large * large;
        var chosen = measured.Select(work, 8d * large * large, 1, false, false, new(work, 0, 0, 0, 0));
        var actual = await pool.ExecuteAsync(model, feeds, Guid.NewGuid(), null, measured, budget, default);
        Check(actual.Device == (chosen.Kind == DeviceKind.Gpu ? "gpu" : "cpu") &&
            actual.Outputs.Single().Data is float[] values && values.Length == large * large &&
            values.All(x => x == large / 64f), "Measured placement or FP32 parity failed.");
        Console.WriteLine($"PASS measured automatic 1024x1024 MatMul on {actual.Device}, FP32 numerical parity.");
    }
}
