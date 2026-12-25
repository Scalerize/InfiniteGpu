using System.Diagnostics;
using System.Text.Json;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.KernelTests;

/// <summary>Compare individual, concatenated and one-level Strassen projections with frozen rectangular weights.</summary>
internal static class ProjectionBench
{
    internal static void Run(int threads, CancellationToken ct)
    {
        using var frozen = inference_mode();
        foreach (var (width, sizes) in new (int, int[])[]
        {
            (576, [576, 192, 192]), (576, [1536, 1536]),
            (1024, [2048, 1024, 1024]), (1024, [3072, 3072]),
            (2048, [2048, 512, 512]), (2048, [5504, 5504])
        })
        {
            using var storage = NewDisposeScope();
            int rows = sizes.Sum();
            var weight = randn(rows, width).mul_(1 / Math.Sqrt(width));
            var parts = weight.split(sizes.Select(v => (long)v).ToArray(), 0);
            var fixedTerms = new FrozenStrassen(weight);
            foreach (int tokens in new[] { 1, 16, 128, 512, 1024 })
            {
                ct.ThrowIfCancellationRequested();
                using var pass = NewDisposeScope();
                var input = randn(tokens, width);
                var expected = F.linear(input, weight);
                float Check(Tensor actual)
                {
                    float error = (actual - expected).square().sum().div_(expected.square().sum()).sqrt().item<float>();
                    if (!float.IsFinite(error) || error > 1e-4) throw new ArithmeticException("Unstable projection.");
                    return error;
                }
                float separateError;
                float? fastError;
                using (NewDisposeScope()) separateError = Check(cat(parts.Select(p => F.linear(input, p)).ToArray(), 1));
                using (NewDisposeScope()) fastError = tokens < 128 ? null : Check(fixedTerms.Multiply(input));
                expected.Dispose();
                var sections = sizes.Select(s => (long)s).ToArray();
                int variants = fastError.HasValue ? 3 : 2;
                var timings = Enumerable.Range(0, variants).Select(_ => new List<double>()).ToArray();
                int iterations = Math.Clamp((int)(120_000_000L / ((long)tokens * rows * width)), 1, 24);
                for (int passIndex = -2; passIndex < 7; passIndex++)
                for (int n = 0; n < variants; n++)
                {
                    int variant = (passIndex + 2 + n) % variants;
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < iterations; i++)
                    {
                        using var step = NewDisposeScope();
                        if (variant == 0) foreach (var part in parts) _ = F.linear(input, part);
                        else if (variant == 1) _ = F.linear(input, weight).split(sections, 1);
                        else _ = fixedTerms.Multiply(input);
                    }
                    if (passIndex >= 0) timings[variant].Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds / iterations);
                }
                var medians = timings.Select(values => values.Order().ElementAt(values.Count / 2)).ToArray();
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    threads, tokens, width, sizes, separateError, fastError,
                    additionalWeightBytes = 5L * rows * width,
                    separateMs = medians[0], fusedMs = medians[1], strassenMs = variants > 2 ? (double?)medians[2] : null
                }));
            }
        }
    }

    private sealed class FrozenStrassen
    {
        private readonly Tensor[] _terms;
        internal FrozenStrassen(Tensor weight)
        {
            long rows = weight.size(0) / 2, inner = weight.size(1) / 2;
            // weight stores B transposed, so B12 occupies the lower left of weight.
            Tensor B(int i, int j) => weight.narrow(0, j * rows, rows).narrow(1, i * inner, inner);
            var b11 = B(0, 0);
            var b12 = B(0, 1);
            var b21 = B(1, 0);
            var b22 = B(1, 1);
            _terms = [b11 + b22, b11, b12 - b22, b21 - b11, b22, b11 + b12, b21 + b22];
        }

        internal Tensor Multiply(Tensor input)
        {
            using var scope = NewDisposeScope();
            long m = input.size(0) / 2, k = input.size(1) / 2;
            Tensor A(int i, int j) => input.narrow(0, i * m, m).narrow(1, j * k, k);
            var a = A(0, 0);
            var b = A(0, 1);
            var c = A(1, 0);
            var d = A(1, 1);
            var p1 = F.linear(a + d, _terms[0]);
            var p2 = F.linear(c + d, _terms[1]);
            var p3 = F.linear(a, _terms[2]);
            var p4 = F.linear(d, _terms[3]);
            var p5 = F.linear(a + b, _terms[4]);
            var p6 = F.linear(c - a, _terms[5]);
            var p7 = F.linear(b - d, _terms[6]);
            var result = empty(2 * m, 2 * p1.size(1));
            void Copy(int row, int col, Tensor block) =>
                result.narrow(0, row * m, m).narrow(1, col * block.size(1), block.size(1)).copy_(block);
            Copy(0, 0, p7.add_(p1).add_(p4).sub_(p5));
            p7.Dispose();
            Copy(1, 1, p6.add_(p1).add_(p3).sub_(p2));
            p6.Dispose();
            p1.Dispose();
            Copy(0, 1, p5.add_(p3));
            Copy(1, 0, p2.add_(p4));
            return result.MoveToOuterDisposeScope();
        }
    }
}
