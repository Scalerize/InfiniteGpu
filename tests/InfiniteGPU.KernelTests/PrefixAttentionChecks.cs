using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.KernelTests;

/// <summary>Compare every query against ordinary full-mask SDPA, with non-contiguous GQA and KV views.</summary>
internal static class PrefixAttentionChecks
{
    internal static void Run(CancellationToken ct)
    {
        using var frozen = inference_mode();
        foreach (var (precision, total, count, heads, kv, width, window) in new[]
        {
            (4, 2048, 1024, 2, 1, 16, 0),     // exact 8 MiB boundary
            (4, 8192, 1031, 4, 2, 16, 0),     // short first tile
            (4, 16384, 1024, 2, 1, 16, 0),    // eight complete tiles
            (2, 8192, 1047, 2, 1, 32, 0),     // BF16 mask
            (4, 987, 987, 4, 2, 16, 31),    // sliding prefill, no prefix
            (4, 8192, 1031, 4, 2, 16, 513), // sliding attention tiled across a cached prefix
            (4, 2097153, 3, 1, 1, 2, 37),
            (4, 2097153, 3, 1, 1, 2, 0)       // a single-row prefix needs no mask
        })
        {
            using var storage = NewDisposeScope();
            int start = total - count;
            int group = heads / kv;
            int trials = total > 100_000 ? 1 : 3;
            var dtype = precision == 4 ? ScalarType.Float32 : ScalarType.BFloat16;
            var shape = new TransformerShape(1, heads * width, heads * width, heads, kv, width, 97, total,
                false, false, 10000, 1e-5);
            var frequencies = RotaryTable.Frequencies(shape);
            var q = randn(count, heads, width, dtype).transpose(0, 1).view(kv, group, count, width);
            var k = randn(kv, total + 17, width, dtype).narrow(1, 0, total).unsqueeze(1).expand(-1, group, -1, -1);
            var v = randn(kv, total + 17, width, dtype).narrow(1, 0, total).unsqueeze(1).expand(-1, group, -1, -1);
            long maskBytes = 0;
            int rows = 0;
            double error = 0;
            var result = new double[][] { new double[trials], new double[trials] };
            for (int repeat = -1; repeat < trials; ++repeat)
            {
                ct.ThrowIfCancellationRequested();
                using var pass = NewDisposeScope();
                Tensor? got = null, expected = null;
                for (int i = 0; i < 2; i++)
                {
                    long begin = Stopwatch.GetTimestamp();
                    int variant = (repeat + i + 1) % 2;
                    using var step = NewDisposeScope();
                    if (variant == 0)
                    {
                        // Also build RoPE so the baseline includes the same trigonometric work.
                        _ = new RotaryTable(frequencies, q, 0, count);
                        var mask = full(new long[] { count, total }, float.NegativeInfinity, dtype: dtype).triu_(start + 1);
                        if (window > 0) mask.add_(full_like(mask, float.NegativeInfinity).tril_(start - window));
                        expected = F.scaled_dot_product_attention(q, k, v, mask).reshape(heads, count, width)
                            .transpose(0, 1).reshape(count, heads * width).MoveToOuterDisposeScope();
                    }
                    else
                    {
                        var table = new RotaryTable(frequencies, q, start, count, window: window);
                        rows = table.AttentionRows;
                        maskBytes = (table.Mask?.numel() ?? 0L) * precision;
                        got = DecoderBlock.Attend(q, k, v, table, shape, start, count, ct).MoveToOuterDisposeScope();
                    }
                    if (repeat >= 0) result[variant][repeat] = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                }
                error = Math.Max(error, (got! - expected!).abs().max().to_type(ScalarType.Float32).item<float>());
            }
            if (!double.IsFinite(error) || error > (precision == 4 ? 2e-5 : .002) ||
                maskBytes > RotaryTable.MaximumPrefixMaskBytes || (rows == 1) != (maskBytes == 0))
                throw new ArithmeticException($"Prefix attention error {error}, physical mask {maskBytes}.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                precision, total, count, heads, kv, width, rows, error,
                window, referenceBytes = (long)total * count * precision, maskBytes,
                referenceMs = result[0], tiledMs = result[1]
            }));
        }
    }
}
