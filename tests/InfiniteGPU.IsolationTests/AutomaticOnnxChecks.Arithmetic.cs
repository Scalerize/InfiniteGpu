using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static async Task VerifyArithmeticAsync(WorkerDevice dual)
    {
        var family = new KernelTiming("MatMul", 100, 1000000, 100, 20000, 50, 20, .02);
        var convolution = family with { Operation = "Conv" };
        var unavailable = family with { LargeRun = 0 };
        var timings = new OnnxTimingsDto([family, convolution],
            [family with { LargeRun = 10000 }, convolution with { LargeRun = 80000 }],
            [unavailable, convolution with { LargeRun = 90000 }]);
        var profile = dual with { Rates = dual.Rates! with { Measurements = timings } };
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, true);
        using var reader = new BinaryReader(buffer, System.Text.Encoding.UTF8, true);
        InferenceProtocol.WriteStartup(writer, profile, new(1024, 512, 2048), [1, 2]);
        buffer.Position = 0;
        var (device, _, _, model) = InferenceProtocol.ReadStartup(reader, () => 2048);
        Check(model.AsSpan().SequenceEqual(new byte[] { 1, 2 }) && buffer.Position == buffer.Length &&
            device.Rates?.Measurements is { } read && read.Cpu.SequenceEqual(timings.Cpu) &&
            read.Gpu.SequenceEqual(timings.Gpu) && read.Npu.SequenceEqual(timings.Npu),
            "The local pipe changed an arithmetic probe.");
        var matrix = new Fp32Workload(1000000, 0, 0, 0, 0);
        Check(device.Select(1e6, 10000, 1, false, false, matrix).Kind == DeviceKind.Gpu &&
            device.Select(1e6, 10000, 1, false, false, new(0, 0, 1000000, 0, 0)).Kind == DeviceKind.Cpu &&
            device.Select(1e6, 10000, 1, true, false, matrix).Kind == DeviceKind.Cpu,
            "Target selection ignored the measured operator, failed sample or failed adapter.");

        // A confirmed hot session pays dispatch and copy, never another compilation.
        var slowSetup = family with { Setup = 10_000_000, SmallRun = 50, LargeRun = 5000 };
        var warmChoice = profile with { Rates = profile.Rates! with
        {
            Measurements = new([family], [slowSetup], [unavailable])
        }};
        var gpu = new ResidentExecution(DeviceKind.Gpu, 0, false);
        var slow = gpu.Observe(.07).Observe(.08);
        Check(warmChoice.Select(1e6, 10000, 1, false, false, matrix).Kind == DeviceKind.Cpu &&
            warmChoice.Select(1e6, 10000, 1, false, false, matrix, gpu).Kind == DeviceKind.Gpu &&
            warmChoice.Select(1e6, 10000, 1, false, false, matrix, slow).Kind == DeviceKind.Cpu &&
            warmChoice.Select(1e6, 10000, 1, true, false, matrix, gpu).Kind == DeviceKind.Cpu &&
            warmChoice.Select(1e6, 10000, 1, false, false, matrix,
                new ResidentExecution(DeviceKind.Npu, 1e-8, true)).Kind == DeviceKind.Cpu,
            "The warm-session estimate ignored compilation, a slower run or an invalidated adapter.");
        var npu = warmChoice with { Rates = warmChoice.Rates! with
        {
            Measurements = new([family], [unavailable], [slowSetup])
        }};
        Check(npu.Select(1e6, 10000, 1, false, false, matrix,
            new ResidentExecution(DeviceKind.Npu, 0, false)).Kind == DeviceKind.Npu,
            "A resident NPU session paid for a second compilation.");
        Console.WriteLine("PASS resident CPU/GPU/NPU ranking, failed measurements and slower warm runs.");

        buffer.SetLength(0);
        writer.Write((byte)(OnnxTimingsDto.MaximumFamilies + 1));
        buffer.Position = 0;
        await Reject<InvalidDataException>(() => Task.FromResult(InferenceTimings.Read(reader)));
        buffer.SetLength(0);
        writer.Write((byte)1);
        writer.Write(byte.MaxValue);
        buffer.Position = 0;
        await Reject<InvalidDataException>(() => Task.FromResult(InferenceTimings.Read(reader)));
        await Reject<InvalidDataException>(() =>
        {
            InferenceTimings.Write(writer, timings with { Cpu = [family, family] });
            return Task.CompletedTask;
        });

        var forward = new WorkerDevice(DeviceKind.Gpu, true, 0, 123, 0x8086)
        {
            Phase = RegionPhase.Forward, PhaseTimings = new([family, convolution], [family], [])
        };
        buffer.SetLength(0);
        InferenceProtocol.WriteStartup(writer, forward, new(1024, 512, 2048), [1, 2]);
        buffer.Position = 0;
        var measured = InferenceProtocol.ReadStartup(reader, () => 2048).Device;
        Check(measured.Phase == forward.Phase && measured.Covers(matrix) &&
            !measured.Covers(matrix with { Conv = 1 }) && !measured.Covers(default),
            "The pipe changed a phase-specific qualification.");
        foreach (var invalid in new[] {
            forward with { Required = false }, forward with { PhaseTimings = null },
            forward with { Phase = (RegionPhase)27 }, forward with { PhaseTimings = new([family], [unavailable], []) },
            profile with { Phase = RegionPhase.Backward }
        })
        {
            buffer.SetLength(0);
            InferenceProtocol.WriteStartup(writer, invalid, new(1024, 512, 2048), [1, 2]);
            buffer.Position = 0;
            await Reject<InvalidDataException>(() => Task.FromResult(InferenceProtocol.ReadStartup(reader, () => 2048)));
        }

        VerifyOp(new Gemm(true, false, false), 60, [5, 2], [5, 3]);
        VerifyOp(new Convolution(2, 1, false, [], [], []), 1440, [1, 2, 7, 5], [3, 2, 3, 2]);
        VerifyOp(new TransposedConvolution(2, 1, false, [], [], [], []), 1512, [1, 2, 3, 7], [2, 3, 2, 3]);
        VerifyOp(new Attention(), 2 * 4 * (5 + 2 * (3 + 6)), [1, 1, 2, 3], [1, 1, 4, 3], [1, 1, 4, 6]);
        VerifyOp(new Attention(), 2 * 2 * (5 + 2 * (3 + 3)), [1, 1, 2, 3], [1, 1, 2, 3], [1, 1, 2, 3]);
        Console.WriteLine("PASS IGN5 phase and family timings, invalid frames, concrete FP32 work and CPU/GPU/NPU ranking.");

        static void VerifyOp(PortableOperation op, long operations, params long[][] shapes)
        {
            const int bytes = 16 << 20;
            var region = new Region(shapes.Select(shape => new TensorSpec(ScalarType.Float32, shape)).ToArray(),
                [new(op, [.. Enumerable.Range(0, shapes.Length)])], [shapes.Length], bytes);
            Check(RegionWork.Estimate(region, out var hint) == operations &&
                hint[op.Kind.ToString()] == operations, "Incorrect work for a typed region.");
            var model = global::Onnx.ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
            if (op is Attention)
            {
                // Check the source operator before the portable region lowers the attention.
                model.OpsetImport.Single().Version = 24;
                model.Graph.Node.Clear();
                model.Graph.Initializer.Clear();
                model.Graph.Node.Add(new global::Onnx.NodeProto
                {
                    OpType = "Attention", Input = { "t0", "t1", "t2" }, Output = { model.Graph.Output.Single().Name }
                });
            }
            var admission = new ExecutionAdmission(model.ToByteArray(), bytes, bytes, default);
            var inputs = shapes.Select((shape, i) => Feed(RegionModel.Name(i),
                new float[region.Values[i].Bytes / sizeof(float)], Array.ConvertAll(shape, d => checked((int)d)))).ToArray();
            admission.Verify(inputs, default);
            Check(admission.Operations == operations && admission.Arithmetic == hint,
                $"ONNX and typed work differ for {op.Kind}.");
            if (op is Attention && shapes.All(shape => shape.SequenceEqual(shapes[0])))
            {
                var node = model.Graph.Node.Single();
                node.Input[1] = node.Input[2] = node.Input[0];
                model.Graph.Input.RemoveAt(2);
                model.Graph.Input.RemoveAt(1);
                var shared = new ExecutionAdmission(model.ToByteArray(), bytes, bytes, default);
                shared.Verify([inputs[0]], default);
                Check(shared.Arithmetic == hint && shared.TensorBytes < admission.TensorBytes,
                    "Repeated Q, K, V ports must keep their arithmetic but share one input allocation.");
            }
        }
    }

    private static async Task<OnnxTimingsDto> MeasureDesktopAsync(double cpu, double gpu, long adapter)
    {
        var settings = Settings();
        settings.SharingThreads = 1;
        settings.SharingMemoryBytes = 1024L << 20;
        using var service = new OnnxRuntimeService(settings);
        Check(await service.InitializeOnnxRuntimeAsync() && service.SelectedGpuLuid == adapter,
            "Automatic discovery did not keep the measured adapter.");
        var engines = new WorkerEngineProfileDto(WorkerEngineProfileDto.Revision)
        {
            OnnxInference = true, OnnxTraining = true, GpuVerified = true, AcceleratorsAllowed = true
        };
        var offer = new HardwareCapabilitiesDto
        {
            Engines = engines, LogicalRegionPhases = true, AutomaticOnnx = true, CpuEstimatedTops = cpu / 1000, GpuEstimatedTops = gpu / 1000,
            AvailableRamBytes = settings.SharingMemoryBytes, AvailableVideoMemoryBytes = 128L << 20
        };
        var qualified = await service.QualifyOnnxAsync(offer, default);
        for (int pass = 1; pass < 4 && service.CanContinueCalibration(TimeSpan.Zero); ++pass)
        {
            Console.WriteLine($"Continuing unfinished synthetic probes in idle window {pass + 1}.");
            qualified = await service.QualifyOnnxAsync(offer, default, resume: true);
        }
        Check(qualified.Engines?.OnnxTimings is { Valid: true, Gpu.Length: > 0 },
            "Desktop calibration did not measure the verified GPU.");
        var timings = qualified.Engines!.OnnxTimings!;
        var training = qualified.Engines.TrainingTimings;
        var work = new Fp32Workload(16, 0, 0, 0, 0);
        Check(training is { Valid: true } && training.Covers("forward", "gpu", work) &&
            training.Covers("backward", "gpu", work), "Missing independent GPU training measurements.");
        await VerifyIsolatedPhase(RegionPhase.Forward);
        await VerifyIsolatedPhase(RegionPhase.Backward);
        var restricted = await service.QualifyOnnxAsync(offer with
        {
            Engines = engines with { AcceleratorsAllowed = false, GpuVerified = false },
            AutomaticOnnx = false, GpuEstimatedTops = null
        }, default);
        Check(restricted.Engines?.TrainingTimings == null && restricted.Engines?.OnnxTimings is { Gpu.Length: 0, Npu.Length: 0 },
            "Withdrawing accelerator consent retained accelerator measurements.");
        foreach (var sample in timings.Gpu)
            Console.WriteLine($"DirectML {sample.Operation}: small {sample.SmallRun}, large {sample.LargeRun}, " +
                $"setup {sample.Setup} ticks (zero run means unverified).");
        await Reject<NotSupportedException>(() => VerifyIsolatedPhase(RegionPhase.Backward));
        return timings;

        async Task VerifyIsolatedPhase(RegionPhase phase)
        {
            var matrix = new TensorSpec(ScalarType.Float32, [2, 2]);
            bool backward = phase == RegionPhase.Backward;
            int n = backward ? 3 : 2;
            var activation = backward
                ? new RegionStep(new ActivationGradient(OperationKind.ThresholdGradient), [n, 2])
                : new RegionStep(new TensorOperation(OperationKind.Relu), [n]);
            var program = new Region(Enumerable.Repeat(matrix, n).ToArray(),
                [new(new TensorOperation(OperationKind.MatMul), [0, 1]), activation], [n + 1], 4096) { Phase = phase };
            var model = RegionModel.Compile(program, default);
            var inputs = new[] {
                Feed(RegionModel.Name(0), new float[] { 1, -2, 3, 0 }, 2, 2),
                Feed(RegionModel.Name(1), new float[] { 4, 0, 0, 1 }, 2, 2),
                Feed(RegionModel.Name(2), new float[] { -1, 1, 1, 0 }, 2, 2)
            };
            var result = await service.ExecuteOnnxModelAsync(model, inputs[..n], taskId: Guid.NewGuid(),
                allowGpu: true, requireAccelerator: true, memoryBudgetBytes: 32 << 20, phase: phase);
            float[] expected = backward ? [0, -2, 12, 0] : [4, 0, 12, 0];
            Check(result.Device == "gpu" && result.Outputs.Single().Data is float[] values &&
                values.SequenceEqual(expected) && result.Attempts is [{ Outcome: RegionOutcome.Executed } receipt] &&
                receipt.Phase == phase && receipt.Observed.Processor == Processor.Gpu &&
                result.WorkingBytes > 0 && result.AcceleratorBytes is > 0 and <= (32 << 20) &&
                result.ComputeSeconds > 0, "Incorrect output, meter or placement in the isolated training phase.");
            Console.WriteLine($"PASS {phase} in AppContainer, strict DirectML, {result.AcceleratorBytes} tensor bytes.");
        }
    }
}
