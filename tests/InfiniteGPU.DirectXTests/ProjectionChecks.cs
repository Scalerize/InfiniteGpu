using InfiniteGPU.Compute.Models;
using InfiniteGPU.DirectX;
using InfiniteGPU.HubTests;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Runtime;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

internal static class ProjectionChecks
{
    private const long Budget = 64L << 20;
    private static readonly ExecutionTarget Target = new(Processor.Gpu, "DirectX12");

    internal static void Run()
    {
        var expensiveUpload = new ProjectionSample(16, false, 100, 400, 50, true);
        Require(!expensiveUpload.PreferDevice(Target, 8, 8, 16, 1) &&
            expensiveUpload.PreferDevice(Target, 8, 8, 16, 10) &&
            !expensiveUpload.PreferDevice(Target, 8, 8, 15, 10), "Upload amortization or budget.");
        foreach (var target in new[] { Target, new ExecutionTarget(Processor.Npu, "Synthetic") })
        foreach (bool backward in new[] { false, true })
        {
            var close = new ProjectionSample(16, backward, 1000, 1100, 980, true);
            Require(!close.PreferDevice(target, 8, 8, 16, 5) &&
                !close.PreferDevice(target, 8, 8, 16, 6) &&
                close.PreferDevice(target, 8, 8, 16, 7) &&
                !(close with { ColdTicks = 1000, WarmTicks = 1000 }).PreferDevice(target, 8, 8, 16, 7) &&
                !(close with { ColdTicks = 0 }).PreferDevice(target, 8, 8, 16, 7) &&
                !(close with { Verified = false }).PreferDevice(target, 8, 8, 16, 7) &&
                !close.PreferDevice(target, 8, 8, 15, 7), "Cold tie, warm tie, evidence or memory.");
            var longRun = close with { ColdTicks = 2180 };
            Require(!longRun.PreferDevice(target, 8, 8, 16, 60) &&
                longRun.PreferDevice(target, 8, 8, 16, 61), "Measured reuse beyond 32 calls.");
        }
        Console.WriteLine("PASS synthetic GPU and NPU, forward and adjoint, CPU on exact ties, smaller measured cost at 7 and 61 uses.");
        using var gpu = DirectXProjection.Open(null, Budget, 1);
        foreach (var dtype in new[] { ScalarType.Float32, ScalarType.BFloat16 })
        {
            using var scope = NewDisposeScope();
            using var probe = DirectXProjection.Open(gpu.Luid, ProjectionCalibration.ProbeBytes, minWeightElements: 1);
            var measured = ProjectionCalibration.Measure(probe, Target, Budget, dtype, 576, 29, true, 16, default);
            Require(measured.Samples.Length == 6 && measured.CompactSamples.Length == 6 &&
                probe.ReservedBytes <= ProjectionCalibration.ProbeBytes, "Missing or unbounded probes.");
            Require(measured.Timings() is { Valid: true, Rows: 32, Width: 512, Backward: not null } offer &&
                offer.WeightBytes == (dtype == ScalarType.Float32 ? 4 : 2), "Missing native timing offer.");
            var calibrated = measured.Bind(gpu);
            foreach (int width in new[] { 512, 256 })
            {
                var weight = randn(width, width).mul_(0.005).to_type(dtype);
                foreach (var sample in width == 512 ? measured.Samples : measured.CompactSamples)
                {
                    var input = randn(sample.Rows, width).to_type(dtype);
                    bool selected = sample.Backward
                        ? calibrated.TryBackward(input, weight, out var output)
                        : calibrated.TryForward(input, weight, out output);
                    long ticks = sample.WarmTicks + Math.Max(0, sample.ColdTicks - sample.WarmTicks) / 16;
                    Console.WriteLine($"{dtype} width {width}, {sample}, selected {(selected ? "DirectX12" : "CPU")}.");
                    Require(sample.Verified && selected == (ticks < sample.CpuTicks), "Placement mismatch.");
                    if (selected) Require(output.allclose(sample.Backward ? input.mm(weight) : F.linear(input, weight),
                        .01, .003), "Calibrated result mismatch.");
                }
            }
        }
        using (var maximum = DirectXProjection.Open(gpu.Luid, ProjectionCalibration.ProbeBytes, minWeightElements: 1))
        {
            var largest = ProjectionCalibration.Measure(maximum, Target, Budget, ScalarType.Float32,
                4096, 512, true, 1, default);
            Require(largest.Timings() is { Valid: true, Width: 1024, Rows: 128, Backward: not null } &&
                maximum.ReservedBytes <= ProjectionCalibration.ProbeBytes &&
                maximum.CachedMatrices == 12 && maximum.Failure == null, "Largest training probe exceeds budget.");
            Console.WriteLine($"PASS bounded FP32 training qualification, 12 matrices, {maximum.ReservedBytes} bytes.");
        }
        CheckAutograd(gpu);
        CheckPipeline(gpu);
        var invalid = new InvalidProjection();
        var rejected = ProjectionCalibration.Measure(invalid, Target, Budget, ScalarType.Float32, 512, 4,
            true, 32, default);
        Require(!rejected.Useful && rejected.Timings() == null &&
            rejected.Samples.ToArray().All(s => !s.Verified), "Invalid probe accepted.");
        var denied = ProjectionCalibration.Measure(invalid, Target, 4096, ScalarType.Float32, 512, 4, true, 2, default);
        Require(denied.Samples.IsEmpty && denied.CompactSamples.IsEmpty, "Probe executed outside memory budget.");
        Console.WriteLine("PASS projection profiles, budget, amortization, wrong values and unsupported gradients.");
    }

    private static void CheckAutograd(DirectXProjection gpu)
    {
        using var scope = NewDisposeScope();
        long forwards = gpu.ForwardCalls, backwards = gpu.BackwardCalls;
        var input = randn(17, 512).requires_grad_(true);
        var weight = randn(256, 512).mul_(.01);
        var bias = randn(256);
        var a = randn(4, 512).mul_(.01).requires_grad_(true);
        var b = randn(256, 4).mul_(.01).requires_grad_(true);
        var output = FrozenLinear.Project(input, weight, bias, gpu) + F.linear(F.linear(input, a), b);
        var upstream = randn(17, 256);
        output.backward([upstream]);
        var combined = weight + b.mm(a);
        Require(output.allclose(F.linear(input, combined, bias), 1e-4, 5e-5) &&
            input.grad!.allclose(upstream.mm(combined), 1e-4, 5e-5) &&
            a.grad!.allclose(upstream.mm(b).t().mm(input), 1e-4, 5e-5) &&
            b.grad!.allclose(upstream.t().mm(input.mm(a.t())), 1e-4, 5e-5) && weight.grad is null &&
            gpu.ForwardCalls == forwards + 1 && gpu.BackwardCalls == backwards + 1, "Incorrect LoRA gradient.");
        Console.WriteLine("PASS frozen DirectX forward and input derivative with both trainable LoRA factors.");
    }

    private static void CheckPipeline(DirectXProjection gpu)
    {
        var temp = Directory.CreateTempSubdirectory("projection-layers-");
        try
        {
            LatentFixture.Write(temp.FullName, packed: false);
            using var scope = NewDisposeScope();
            using var mode = inference_mode();
            var archive = new SafeTensorArchive(temp.FullName);
            using var weights = new ModelWeights(archive, default) { Projection = gpu };
            const string layer = "loop_region_gate_1_0";
            var input = randn(2, 4, 8);
            var expected = F.linear(input, weights[layer + ".weight"], weights[layer + ".bias"]);
            long calls = gpu.ForwardCalls;
            Require(weights.Linear(input, layer).allclose(expected, 1e-5, 1e-6) &&
                gpu.ForwardCalls == calls + 1, "Multidimensional projection or bias.");
            Require(weights.ProjectRows(input, layer, 0, 1).allclose(expected, 1e-5, 1e-6) &&
                gpu.ForwardCalls == calls + 1, "Temporary row view entered the persistent cache.");
            using var sequential = weights.Section(layer);
            Require(sequential.Linear(input, layer).allclose(expected, 1e-5, 1e-6) &&
                gpu.ForwardCalls == calls + 1, "Sequential weights entered the persistent cache.");
            Console.WriteLine("PASS Hugging Face rank-3 projection, bias, temporary rows and sequential sections.");
        }
        finally { temp.Delete(true); }
    }

    private static void Require(bool expected, string message)
    {
        if (!expected) throw new InvalidOperationException(message);
    }

    private sealed class InvalidProjection : IFrozenLinearDevice
    {
        public bool TryForward(Tensor input, Tensor weight, out Tensor output)
        {
            output = zeros_like(input);
            return true;
        }

        public bool TryBackward(Tensor gradient, Tensor weight, out Tensor output)
        {
            output = null!;
            return false;
        }
    }
}
