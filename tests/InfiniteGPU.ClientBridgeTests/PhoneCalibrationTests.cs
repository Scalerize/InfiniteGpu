using System.Diagnostics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Mobile.Bridge;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;
using InfiniteGPU.Runtime.OnnxRuntime;

internal static class PhoneCalibrationTests
{
    public static async Task RunAsync()
    {
        await PhoneCalibrationCacheTests.RunAsync();
        PhoneMatrixChainTests.CheckSelection();
        Check(PhoneConvolution.NnapiProcessor(2) == Processor.Cpu);
        Check(PhoneConvolution.NnapiProcessor(3) == Processor.Gpu);
        foreach (var type in new[] { 0, 1, 4, 99 }) Check(PhoneConvolution.NnapiProcessor(type) == Processor.Unverified);
        var choices = new PhoneAccelerators(() => true);
        var invalid = new PhoneConvolution(new(Processor.Gpu, "stale"), () => true,
            (_, _, _, _) => ConvolutionSample.Expected);
        var unknown = new PhoneConvolution(new(Processor.Unverified, "generic"), () => true,
            (_, image, weights, _) => Reference(image, weights));
        var blocked = new PhoneConvolution(new(Processor.Npu, "denied"), () => false,
            (_, _, _, _) => throw new Exception("Unavailable backend ran."));
        var measured = choices.Measure([new(OrtRegionBackend.Cpu(1), "reference"),
            new(invalid, "stale"), new(unknown, "unknown"), new(blocked, "blocked")], default);
        Check(measured is [{ Verified: true, Selected: true }, { Verified: false, Selected: false },
            { Kind: "Accelerator", Verified: true, Selected: false }, { Verified: false, Selected: false }]);
        var summary = PhoneCalibration.Measure(null, [unknown, invalid, blocked], () => true, default).Summary;
        Check(summary is { MetricsVersion: 2, CalibratedAt: not null, CpuGflops: > 0, NpuVerified: false,
            GpuName: null, GpuGflops: null, NpuGflops: null });
        var limits = new InfiniteGPU.MobileProvider.PhoneResources(8L << 30, 4L << 30, 1L << 30, 64L << 30, 40L << 30, 8,
            90, true, false, true, true, true, false, summary, SharingAllowed: true, Idle: true);
        var offer = limits.Offer(new(1, 1, 1, false, false, 0, 2));
        Check(offer.Measurements?.CpuGflops == summary.CpuGflops && offer.Measurements?.CalibratedAt == summary.CalibratedAt);
        Console.WriteLine("PASS CPU reference, variable convolution inputs, NNAPI device classes, driver refusal and median ranking.");

        var disabled = new VulkanMatrixBackend("absent", () => false);
        Check(MatrixCalibration.Measure(disabled, () => true, default) == null);
        Check(MatrixCalibration.Measure(disabled, () => false, default) == null);
        foreach (var (rows, inner, columns) in new[] { (513, 2, 8), (9, 8, 513), (8, 513, 8), (520, 1, 8) })
        {
            try
            {
                _ = new VulkanMatrixBackend("absent", () => true).Compile(Matrix(rows, inner, columns), default);
                throw new Exception("Invalid Vulkan matrix shape accepted.");
            }
            catch (RegionUnavailableException) { }
        }
        if (Environment.GetEnvironmentVariable("IG_VERIFY_VULKAN") != "1") return;
        var sizes = new[] { (8, 3, 16), (24, 7, 8), (64, 32, 96), (384, 384, 384), (512, 512, 512) };
        await ValidateAsync(ConvSpirv.Build(new Convolution(2, 1, false, [], [], [])));
        foreach (var (rows, inner, columns) in sizes) await ValidateAsync(ConvSpirv.Matrix(rows, inner, columns));
        Console.WriteLine("PASS spirv-val --target-env vulkan1.0, convolution and five static matrix dimensions.");
        var sample = await VulkanProbe.IdentifyAsync(GpuProbeBudget.AllocationLimit, () => true);
        Check(sample.Output.AsSpan().SequenceEqual(ConvolutionSample.Expected));
        bool permitted = true;
        var vulkan = new VulkanMatrixBackend(sample.Renderer, () => permitted);
        await PhoneMatrixChainTests.CheckGpuAsync(vulkan, ValidateAsync);
        foreach (var (rows, inner, columns) in sizes)
        {
            using var compiled = vulkan.Compile(Matrix(rows, inner, columns), default);
            var left = new float[rows * inner];
            var right = new float[inner * columns];
            var expected = new float[rows * columns];
            for (int pass = 0; pass < 2; pass++)
            {
                Array.Clear(expected);
                for (int i = 0; i < left.Length; i++) left[i] = (i * 13 + pass) % 17 - 8;
                for (int i = 0; i < right.Length; i++) right[i] = (i * 7 - pass) % 19 - 9;
                for (int y = 0; y < rows; y++)
                for (int k = 0; k < inner; k++)
                for (int x = 0; x < columns; x++)
                    expected[y * columns + x] += left[y * inner + k] * right[k * columns + x];
                var values = compiled.Run([Bytes(left), Bytes(right)], default);
                Check(values.Length == 1 && MemoryMarshal.Cast<byte, float>(values[0]).SequenceEqual(expected));
            }
            permitted = false;
            try
            {
                compiled.Run([Bytes(left), Bytes(right)], default);
                throw new Exception("Matrix budget veto ignored.");
            }
            catch (InvalidDataException) { }
            finally { permitted = true; }
            Console.WriteLine($"PASS {sample.Renderer} Vulkan MatMul {rows}×{inner}×{columns} twice, every FP32 element exact.");
        }
        var report = PhoneCalibration.Measure(sample.Renderer, [], () => true, default, includeMatrixChain: true);
        Check(report.Summary.GpuGflops is > 0 && report.Summary.NpuVerified == false);
        Check(report.MatrixChains is [{ Supported: true, Target.Processor: Processor.Cpu },
            { Supported: true, Target.Processor: Processor.Gpu }]);
        foreach (var row in report.MatrixChains)
            Console.WriteLine($"PASS {row.Target.Provider} matrix, bias and ReLU · {row.InputBytes} B in, {row.OutputBytes} B out · " +
                $"compile {row.Compilation.TotalMilliseconds:F3} ms · cold {row.FirstRun.TotalMilliseconds:F3} ms · median {row.Run.TotalMilliseconds:F3} ms.");
        Console.WriteLine($"PASS shared 384×384 calibration CPU {report.Summary.CpuGflops:F2} GPU {report.Summary.GpuGflops:F2} GFLOP/s.");
        Check(report.Proven.Contains(vulkan.Target));
        int lookups = 0;
        var acceleration = new PhoneAcceleration(report.Proven, (program, allowed) =>
        {
            lookups++;
            return [new VulkanMatrixBackend(sample.Renderer, allowed, program)];
        }, () => true);
        var profile = (limits with { Calibration = report.Summary, Acceleration = acceleration })
            .Offer(new(1, 1, 1, false, true, 0, 2));
        var product = Matrix(24, 7, 8);
        byte[][] inputs = [Bytes(Enumerable.Repeat(1f, 24 * 7).ToArray()), Bytes(Enumerable.Repeat(2f, 7 * 8).ToArray())];
        Check(acceleration.TryExecute(product, inputs, profile, null, default) == null && lookups == 0);
        var routed = acceleration.TryExecute(product, inputs, profile, new(true, false), default) ??
            new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(product, inputs, new(Processor.Cpu, false), default);
        Check(lookups == 1 && MemoryMarshal.Cast<byte, float>(routed.Tensors[0]).SequenceEqual(Enumerable.Repeat(14f, 24 * 8).ToArray()));
        Console.WriteLine($"PASS portable lease GPU grant with Vulkan candidate and actual {routed.Target.Processor} result.");
        const int n = MatrixCalibration.Dimension;
        var wire = PortableRegionGraph.Compile(Matrix(n, n, n), default);
        var received = PortableRegionGraph.Read(wire, default);
        PhoneKernel.RequireBudget(received, profile.AvailableRamBytes, profile.AvailableDiskBytes,
            received.TensorBytes, wire.Length);
        byte[][] payload = [Bytes(Enumerable.Repeat(0.125f, n * n).ToArray()),
            Bytes(Enumerable.Repeat(0.25f, n * n).ToArray())];
        var placed = await PhoneKernel.ExecuteAsync(received, payload, KernelLimits.For(profile, new(true, false)),
            acceleration, default);
        Check(lookups == 2 && placed.Target.Processor is Processor.Cpu or Processor.Gpu &&
            !MemoryMarshal.Cast<byte, float>(placed.Tensors.Single()).ContainsAnyExcept(n / 32f));
        Console.WriteLine($"PASS portable {n}³ region via strict GPU/CPU selection, actual {placed.Target.Processor} result.");
        await PhoneMatrixChainTests.CheckRoutedGpuAsync(acceleration, KernelLimits.For(profile, new(true, false)));
        Check(lookups == 3);
        var forward = Matrix(n, n, n, RegionPhase.Forward);
        var backward = Matrix(n, n, n, RegionPhase.Backward);
        var diagnostic = new VulkanMatrixBackend(sample.Renderer, () => true, forward);
        RejectPhase(vulkan, forward);
        RejectPhase(diagnostic, backward);
        RejectPhase(diagnostic, Matrix(n, n, n, RegionPhase.Forward));
        var verified = profile with { LogicalRegionPhases = true };
        foreach (var phase in new[] { forward, backward })
        {
            int before = lookups;
            var bytes = PortableRegionGraph.Compile(phase, default);
            var program = PortableRegionGraph.Read(bytes, default);
            Check(program.Phase == phase.Phase);
            Check(acceleration.TryExecute(program, payload, profile, new(true, false), default) == null);
            Check(acceleration.TryExecute(program, payload, verified, null, default) == null);
            Check(lookups == before);
            // Exercise the real isolated candidate even when its cold cost makes the
            // automatic decision prefer CPU for the payload. This is diagnostic data.
            using (var candidate = new VulkanMatrixBackend(sample.Renderer, () => true, program).Compile(program, default))
            {
                var values = candidate.Run(payload, default);
                Check(candidate.ObservedTarget == vulkan.Target &&
                    !MemoryMarshal.Cast<byte, float>(values.Single()).ContainsAnyExcept(n / 32f));
            }
            var decision = await PhoneKernel.ExecuteAsync(program, payload, KernelLimits.For(verified, new(true, false)),
                acceleration, default);
            Check(lookups == before + 1 && decision.Attempts is [{ Phase: var used }] && used == program.Phase &&
                decision.ObservedTarget == decision.Target &&
                !MemoryMarshal.Cast<byte, float>(decision.Tensors.Single()).ContainsAnyExcept(n / 32f));
            Console.WriteLine($"PASS {program.Phase}, Vulkan diagnostic, observed automatic payload {decision.Target.Provider}, no cross-phase reuse.");
        }
        var actual = report.Calibration;
        Check(actual.Count(c => c.Selected) == 1 && actual.Any(c => c.Provider == "Vulkan" && c.Verified));
        foreach (var device in actual)
            Console.WriteLine($"PASS {device.Device} {device.Provider} · FP32 median {device.MedianMs:F2} ms · selected {device.Selected}.");

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

        static void RejectPhase(IRegionBackend backend, TensorRegion region)
        {
            try { using var unexpected = backend.Compile(region, default); }
            catch (RegionUnavailableException) { return; }
            throw new InvalidDataException("A phase inherited another program's qualification.");
        }

        static TensorRegion Matrix(int rows, int inner, int columns, RegionPhase phase = RegionPhase.Inference) => new(
            [new(ScalarType.Float32, [rows, inner]), new(ScalarType.Float32, [inner, columns])],
            [new(new TensorOperation(OperationKind.MatMul), [0, 1])], [2], GpuProbeBudget.AllocationLimit) { Phase = phase };

        static async Task ValidateAsync(uint[] module)
        {
            var validator = Environment.GetEnvironmentVariable("IG_SPIRV_VAL");
            if (string.IsNullOrEmpty(validator) || !Path.IsPathFullyQualified(validator) || !File.Exists(validator))
                throw new InvalidOperationException("Set IG_SPIRV_VAL to the spirv-val executable.");
            var file = Path.Combine(Path.GetTempPath(), $"igpu-{Guid.NewGuid():N}.spv");
            try
            {
                File.WriteAllBytes(file, MemoryMarshal.AsBytes(module.AsSpan()));
                using var process = Process.Start(new ProcessStartInfo(validator)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    ArgumentList = { "--target-env", "vulkan1.0", file }
                }) ?? throw new InvalidOperationException();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) { process.Kill(); throw; }
                Check(process.ExitCode == 0);
            }
            finally { File.Delete(file); }
        }

        static float[] Reference(float[] image, float[] weights)
        {
            var result = new float[4];
            for (int i = 0; i < result.Length; i++)
                for (int j = 0; j < weights.Length; j++)
                    result[i] += image[(i / 2 + j / 2) * 3 + i % 2 + j % 2] * weights[j];
            return result;
        }
        static void Check(bool ok)
        {
            if (!ok) throw new Exception("Unexpected phone calibration.");
        }
    }
}
