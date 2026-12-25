using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static class NormalizationBench
{
    internal static void Verify(int repeats, int threads)
    {
        if (repeats < 3 || threads < 1) throw new ArgumentOutOfRangeException(nameof(repeats));
        set_num_threads(threads);
        const double eps = 1e-5;
        long baseline = Tensor.TotalCount;
        using var guard = no_grad();
        using var rng = new Generator(7384, CPU);
        foreach (var (n, width) in new[] { (1, 5), (1, 128), (1, 576), (1, 2048), (1, 6656), (64, 128),
                     (128, 576), (128, 2048), (128, 6656), (1024, 1024), (4096, 1024), (37, 513) })
        {
            using var scope = NewDisposeScope();
            var x = randn([n, width], generator: rng);
            var weights = randn([width], generator: rng);
            var original = x.clone();
            var fp = x.to_type(ScalarType.Float64);
            var expected = (fp / (fp.square().mean([-1], keepdim: true) + eps).sqrt() *
                weights.to_type(ScalarType.Float64)).to_type(ScalarType.Float32);
            var reference = Native();
            if (!Vector.IsHardwareAccelerated) continue;
            var accelerated = Accelerated();
            var error = (expected - accelerated).abs().max().item<float>();
            var prior = (expected - reference).abs().max().item<float>();
            if (!(error <= 1e-6) || !Bytes(original).SequenceEqual(Bytes(x))) throw new ArithmeticException();
            if (n == 1)
            {
                var large = x * 1e27;
                var normalized = DecoderBlock.Normalize(large, null, eps);
                if (Math.Abs(normalized.square().mean().item<float>() - 1) > 1e-5) throw new ArithmeticException();
            }
            int batches = Math.Clamp(131072 / (n * width), 1, 50);
            var ms = GgmlBench.MedianMilliseconds([() => Repeat(Native), () => Repeat(Accelerated)], repeats);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                n, width, threads, prior, error, torchUs = ms[0] * 1000 / batches,
                cpuUs = ms[1] * 1000 / batches, speedup = ms[0] / ms[1]
            }));

            static Span<float> Bytes(Tensor input) => MemoryMarshal.Cast<byte, float>(input.bytes);

            void Repeat(Func<Tensor> f)
            {
                for (int i = 0; i < batches; i++)
                {
                    using var y = f();
                }
            }

            Tensor Native()
            {
                using var lifetime = NewDisposeScope();
                return (x * x.square().mean([-1], keepdim: true).add_(eps).rsqrt_()).mul_(weights)
                    .MoveToOuterDisposeScope();
            }

            Tensor Accelerated() => RmsNormalization.TryForward(x, weights, eps, out var output)
                ? output : throw new InvalidDataException("Expected a CPU kernel.");
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("Retained normalization tensors.");
    }
}
