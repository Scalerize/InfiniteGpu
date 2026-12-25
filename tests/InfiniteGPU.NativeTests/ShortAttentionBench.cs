using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

internal static class ShortAttentionBench
{
    internal static void Verify(int repeats, int threads)
    {
        if (repeats < 3 || threads < 1) throw new ArgumentOutOfRangeException(nameof(repeats));
        set_num_threads(threads);
        long baseline = Tensor.TotalCount;
        using var guard = no_grad();
        using var rng = new Generator(111, CPU);
        foreach (var (heads, kv, d) in new[] { (6, 2, 14), (9, 3, 64), (24, 8, 128), (32, 4, 128) })
        foreach (var (count, columns) in new[] { (1, 1), (1, 3), (2, 2), (1, 16), (4, 8), (8, 8),
                     (1, 64), (8, 16), (16, 16), (1, 128), (32, 32), (32, 64), (64, 64) })
        {
            using var scope = NewDisposeScope();
            var model = new TransformerShape(1, heads * d, 512, heads, kv, d, 1000, 256, false, false, 1e4, 1e-6);
            var q = randn([heads, count, d], generator: rng);
            var k = randn([kv, 256, d], generator: rng).narrow(1, 0, columns);
            var v = randn([kv, 256, d], generator: rng).narrow(1, 0, columns);
            var mask = count > 1 && count < columns
                ? TorchSharp.torch.full(new long[] { count, columns }, float.NegativeInfinity).triu_(columns - count + 1)
                : null;
            var expected = Native(ScalarType.Float64);
            var native = Native(ScalarType.Float32);
            var direct = ShortAttention.Forward(q, k, v, model, 0, default);
            double diff = (direct - expected).abs().max().item<float>();
            double prior = (native - expected).abs().max().item<float>();
            if (!(diff <= 1e-6)) throw new ArithmeticException($"Attention mismatch {diff}.");
            int batches = Math.Clamp(131072 / (count * columns * heads * d), 1, 15);
            var ms = GgmlBench.MedianMilliseconds([() => Repeat(() => Native(ScalarType.Float32)),
                () => Repeat(() => Native(ScalarType.Float64)),
                () => Repeat(() => ShortAttention.Forward(q, k, v, model, 0, default))], repeats);
            Console.WriteLine(FormattableString.Invariant(
                $"{model.QueryWidth} {count}x{columns} d={d} err {prior:E2}/{diff:E2} fp32={ms[0] * 1000 / batches:F2} fp64={ms[1] * 1000 / batches:F2} direct={ms[2] * 1000 / batches:F2}"));

            void Repeat(Func<Tensor> apply)
            {
                for (int i = 0; i < batches; i++)
                {
                    using var result = apply();
                }
            }

            Tensor Native(ScalarType type)
            {
                using var lifetime = NewDisposeScope();
                bool wide = type == ScalarType.Float64;
                var query = wide ? q.to_type(type) : q;
                var keys = (wide ? k.to_type(type) : k).unsqueeze(count == 1 ? 0 : 1);
                var values = (wide ? v.to_type(type) : v).unsqueeze(count == 1 ? 0 : 1);
                var input = count == 1 ? query.view(1, kv, heads / kv, d) : query.view(kv, heads / kv, count, d);
                if (count > 1)
                {
                    keys = keys.expand(-1, heads / kv, -1, -1);
                    values = values.expand(-1, heads / kv, -1, -1);
                }
                var y = F.scaled_dot_product_attention(input, keys, values, wide ? mask?.to_type(type) : mask,
                    0, columns == count && count != 1);
                y = count == 1 ? y.reshape(1, heads * d) :
                    y.reshape(heads, count, d).transpose(0, 1).reshape(count, heads * d);
                return (wide ? y.to_type(ScalarType.Float32) : y).MoveToOuterDisposeScope();
            }
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("Short attention benchmark retained tensors.");
    }
}
