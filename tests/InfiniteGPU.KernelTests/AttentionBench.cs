using System.Diagnostics;
using System.Text.Json;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.KernelTests;

/// <summary>Compare grouped layouts against the original broadcast semantics on identical resident KV caches.</summary>
internal static class AttentionBench
{
    public static void Run(CancellationToken ct)
    {
        using var frozen = inference_mode();
        foreach (var (kv, group, width, count, prefix) in new[]
        {
            (3, 3, 64, 1, 0), (3, 3, 64, 1, 127), (3, 3, 64, 1, 2047), (3, 3, 64, 1, 8191),
            (8, 4, 64, 1, 2047), (2, 8, 128, 1, 4095), (1, 8, 64, 1, 4095),
            (3, 3, 64, 128, 0), (3, 3, 64, 128, 2048), (3, 3, 64, 512, 0)
        })
        {
            ct.ThrowIfCancellationRequested();
            using var storage = NewDisposeScope();
            int total = count + prefix;
            var q = randn(count, group * kv, width).transpose(0, 1).view(kv, group, count, width);
            var k = randn(kv, total + 128, width).narrow(1, 0, total).unsqueeze(1);
            var v = randn(kv, total + 128, width).narrow(1, 0, total).unsqueeze(1);
            var mask = count > 1 && prefix != 0
                ? full(new long[] { count, total }, float.NegativeInfinity).triu(prefix + 1) : null;
            bool causal = prefix == 0 && count > 1;
            var expected = F.scaled_dot_product_attention(q, k, v, mask, 0, causal);
            int iterations = count > 1 ? 3 : Math.Clamp(65_536 / total, 8, 256);
            int variants = count == 1 ? 3 : 2;
            var timings = new double[variants, 5];
            double error = 0;
            for (int repeat = -1; repeat < 5; repeat++)
            for (int offset = 0; offset < variants; offset++)
            {
                ct.ThrowIfCancellationRequested();
                int variant = (offset + repeat + 1) % variants;
                var clock = Stopwatch.StartNew();
                for (int iter = 0; iter < (repeat < 0 ? 1 : iterations); iter++)
                {
                    using var scope = NewDisposeScope();
                    var result = variant switch
                    {
                        0 => F.scaled_dot_product_attention(q, k, v, mask, 0, causal),
                        1 => F.scaled_dot_product_attention(q, k.expand(-1, group, -1, -1),
                            v.expand(-1, group, -1, -1), mask, 0, causal),
                        _ => F.scaled_dot_product_attention(q.view(1, kv, group, width), k.transpose(0, 1),
                            v.transpose(0, 1)).view(kv, group, 1, width)
                    };
                    if (repeat < 0) error = Math.Max(error, (result - expected).abs().max().item<float>());
                }
                if (repeat >= 0) timings[variant, repeat] = clock.Elapsed.TotalMicroseconds / iterations;
            }
            if (!double.IsFinite(error) || error > 2e-5) throw new ArithmeticException("GQA layout drift.");
            var microseconds = Enumerable.Range(0, variants)
                .Select(i => Enumerable.Range(0, 5).Select(j => timings[i, j]).Order().ToArray()).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new { kv, group, width, count, prefix, iterations, microseconds, error }));
        }
    }
}
