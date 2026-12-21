using System.Diagnostics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.KernelTests;

/// <summary>Single-thread CPU comparison on a frozen projection. No model or checkpoint is loaded.</summary>
internal static class BFloatBench
{
    private const ScalarType Bf16 = ScalarType.BFloat16;

    public static void Run(int width, int rows, int tokens, int repeats, CancellationToken ct)
    {
        if (width <= 0 || rows <= 0 || (long)width * rows > 168_000_000 || width > 16384 ||
            rows > 152064 || tokens is < 1 or > 32 || repeats is < 1 or > 11 || get_num_threads() != 1)
            throw new ArgumentOutOfRangeException(nameof(width));
        using var storage = NewDisposeScope();
        var weight = randn(rows, width, dtype: Bf16).mul_(1 / Math.Sqrt(width));
        var input = randn(tokens, width, dtype: Bf16);
        var upstream = randn(tokens, rows, dtype: Bf16);
        var expected = Reference(upstream, weight, ct);
        var native = empty_like(input);
        var predicted = F.linear(input, weight);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            width, rows, tokens, repeats, avx2 = Avx2.IsSupported, avx512 = Avx512F.IsSupported,
            bf16 = X86Base.IsSupported && (X86Base.CpuId(7, 1).Eax & (1 << 5)) != 0,
            isaLimit = Environment.GetEnvironmentVariable("ONEDNN_MAX_CPU_ISA"),
            blocked = FrozenLinear.UseBlockedGradient(weight)
        }));
        long idle = Tensor.TotalCount;
        for (int pass = -1; pass < repeats; pass++)
        for (int offset = 0; offset < 2; offset++)
        {
            ct.ThrowIfCancellationRequested();
            bool optimized = ((Math.Max(pass, 0) + offset) & 1) != 0;
            using var iteration = NewDisposeScope();
            var x = input.detach().requires_grad_(true);
            var timer = Stopwatch.StartNew();
            var result = optimized ? FrozenLinear.Project(x, weight, null, null) : F.linear(x, weight);
            double forward = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            result.backward([upstream]);
            double backward = timer.Elapsed.TotalMilliseconds;
            using var derivative = x.grad ?? throw new InvalidOperationException("Missing input gradient.");
            if (!result.allclose(predicted, 0, 0)) throw new ArithmeticException("Forward result changed.");
            if (pass < 0 && !optimized) native.copy_(derivative);
            if (tokens <= 5 && rows % 4 == 0 && width % 8 == 0 && !derivative.allclose(native, 0, 0))
                throw new ArithmeticException("AVX2 input gradient did not match the native reduction.");
            var error = Inspect(derivative, expected);
            if (pass >= 0)
                Console.WriteLine(JsonSerializer.Serialize(new { pass, optimized, forward, backward, error }));
        }
        if (Tensor.TotalCount != idle) throw new InvalidOperationException("A backward pass retained native storage.");
        CheckDevice(ct);
    }

    private static object Inspect(Tensor derivative, Tensor target)
    {
        var fp = derivative.to_type(ScalarType.Float32);
        var difference = fp - target;
        float relative = difference.norm().item<float>() / target.norm().item<float>();
        float worst = difference.abs().max().item<float>();
        int differing = checked((int)fp.ne(target).sum().item<long>());
        if (!float.IsFinite(relative) || relative > .001 || worst > target.abs().max().item<float>() * .01)
            throw new ArithmeticException($"Excessive gradient error {relative}.");
        return new { differing, relative, worst };
    }

    // The oracle uses the full reduction dimension of each dot product. Tiling columns only
    // limits its memory and makes the summation independent from the row-wise production path.
    private static Tensor Reference(Tensor gradient, Tensor weight, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int width = (int)weight.size(1), rows = (int)weight.size(0);
        int step = Math.Max(1, (8 * 1024 * 1024) / rows);
        var g = gradient.to_type(ScalarType.Float32);
        var expected = empty(g.size(0), width, ScalarType.Float32, CPU);
        for (int start = 0; start < width; start += step)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int count = Math.Min(width - start, step);
            var block = weight.narrow(1, start, count).to_type(ScalarType.Float32);
            expected.narrow(1, start, count).copy_(g.mm(block).to_type(Bf16));
        }
        return expected.MoveToOuterDisposeScope();
    }

    private static void CheckDevice(CancellationToken ct)
    {
        foreach (var dtype in new[] { ScalarType.Float32, Bf16 })
        foreach (bool accept in new[] { true, false })
        {
            ct.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var extension = new ProjectionProbe(accept);
            var x = randn(5, 65, dtype: dtype).requires_grad_(true);
            var weight = randn(31, 65, dtype: dtype);
            var bias = randn(31, dtype: dtype);
            var upstream = randn(31, 5, dtype: dtype).transpose(0, 1);
            var y = FrozenLinear.Project(x, weight, bias, extension);
            var reference = accept ? F.linear(x.detach(), weight) + bias : F.linear(x.detach(), weight, bias);
            if (!y.allclose(reference, 0, 0)) throw new ArithmeticException("Missing or repeated projection bias.");
            y.add_(zeros_like(y));
            y.backward([upstream]);
            using var derivative = x.grad ?? throw new InvalidOperationException("Missing extension gradient.");
            if (!derivative.allclose(upstream.mm(weight), 0, 0) || extension.Forward != 1 || extension.Backward != 1 ||
                weight.grad is not null || bias.grad is not null)
                throw new ArithmeticException("Incorrect accelerator path or gradient.");
            using var frozen = inference_mode();
            FrozenLinear.Project(x, weight, bias, extension);
            if (extension.Forward != 2 || extension.Backward != 1)
                throw new InvalidOperationException("The accelerator was not used for inference.");
        }
    }

    private sealed class ProjectionProbe(bool accept) : IFrozenLinearDevice
    {
        public int Forward { get; private set; }
        public int Backward { get; private set; }

        public bool TryForward(Tensor input, Tensor weight, out Tensor output)
        {
            Forward++;
            output = accept ? F.linear(input, weight) : null!;
            return accept;
        }

        public bool TryBackward(Tensor gradient, Tensor weight, out Tensor output)
        {
            Backward++;
            output = accept ? gradient.mm(weight) : null!;
            return accept;
        }
    }
}
