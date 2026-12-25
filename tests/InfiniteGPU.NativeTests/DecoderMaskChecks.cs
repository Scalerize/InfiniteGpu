using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

/// <summary>Test attention at the far end of long caches against independent one-row references.</summary>
internal static class DecoderMaskChecks
{
    internal static void Verify()
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        foreach (int window in new[] { 0, 5 })
        {
            Gradients(window, null);
            Gradients(window, [3, 1, 13]);
        }
        using var frozen = no_grad();
        foreach (var precision in new[] { ScalarType.Float32, ScalarType.BFloat16 })
        foreach (int window in new[] { 0, 7 })
        {
            Check(precision, 262144 - 21, 21, window);
            Check(precision, 0, 25, window, [7, 1, 17]);
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
    }

    private static void Gradients(int window, int[]? lengths)
    {
        using var scope = NewDisposeScope();
        using var rng = new Generator(392, CPU);
        const int rows = 17, heads = 6, kv = 2, width = 8;
        const double cap = 0.63;
        var shape = new TransformerShape(1, width * heads, 96, heads, kv, width, 128, rows, false, false, 1e4, 1e-6,
            SlidingWindow: window) { Residuals = new(false, "gelu", 1, 1, 10000, null, false, cap) };
        Tensor Sample(int groups) => randn([groups, rows, width], generator: rng).requires_grad_(true);
        var q = Sample(heads);
        var k = Sample(kv);
        var v = Sample(kv);
        var rotation = new RotaryTable([], q, 0, rows, lengths, window);
        var output = DecoderBlock.Grouped(q, k, v, rotation, shape, null, 0, rows, default);
        var upstream = randn([rows, width * heads], generator: rng);
        output.backward([upstream]);

        // Build the allowed prefix separately for every row, without sharing the mask or a tiled reduction.
        Tensor Leaf(Tensor input) => input.detach().to_type(ScalarType.Float64).requires_grad_(true);
        var query = Leaf(q);
        var key = Leaf(k);
        var value = Leaf(v);
        Tensor Repeat(Tensor input) => input.unsqueeze(1).expand(-1, heads / kv, -1, -1).reshape(heads, rows, width);
        var repeatedKeys = Repeat(key);
        var repeatedValues = Repeat(value);
        int start = 0;
        var expected = new List<Tensor>();
        foreach (int length in lengths ?? [rows])
        {
            for (int i = start; i < start + length; ++i)
            {
                int first = window == 0 ? start : Math.Max(start, i + 1 - window);
                int count = i + 1 - first;
                var scores = query.narrow(1, i, 1).bmm(repeatedKeys.narrow(1, first, count).transpose(1, 2));
                var probabilities = ((scores / Math.Sqrt(width) / cap).tanh() * cap).softmax(-1);
                expected.Add(probabilities.bmm(repeatedValues.narrow(1, first, count)).reshape(1, -1));
            }
            start += length;
        }
        var reference = cat(expected.ToArray());
        reference.backward([upstream.to_type(ScalarType.Float64)]);
        double Difference(Tensor actual, Tensor target) => (actual - target).abs().max().item<double>();
        var delta = new[] { Difference(output, reference), Difference(q.grad!, query.grad!),
            Difference(k.grad!, key.grad!), Difference(v.grad!, value.grad!) }.Max();
        if (!(delta < 3e-6)) throw new InvalidDataException($"Attention or gradient changed by {delta:E4}.");
        Console.WriteLine($"PASS capped attention, window {window}, packed={lengths != null}, max output/gradient {delta:E4}.");
    }

    private static void Check(ScalarType precision, int position, int count, int window, int[]? lengths = null)
    {
        using var scope = NewDisposeScope();
        using var rng = new Generator(392, CPU);
        const int d = 8;
        var shape = new TransformerShape(1, d, d, 1, 1, d, 32, position + count, false, false, 1e4, 1e-6);
        Tensor Sample(int rows) => rand([1, 1, rows, d], generator: rng, dtype: precision);
        var queries = Sample(count);
        var keys = Sample(position + count);
        var values = Sample(position + count);
        var first = new RotaryTable([1, .9f], queries, position, count, lengths, window);
        var second = new RotaryTable([1, .1f], queries, position, count, lengths, window, sharedMask: first);
        if (first.Mask is null || !ReferenceEquals(first.Mask, second.Mask) ||
            first.AttentionRows != second.AttentionRows || first.Mask.bytes.Length > PipelinePlanner.MaximumPrefixMaskBytes ||
            !((first.Cos - second.Cos).abs().max().to_type(ScalarType.Float32).item<float>() > .01))
            throw new InvalidDataException("A mask or rotary angle was mis-shared.");
        var actual = DecoderBlock.Attend(queries, keys, values, second, shape, position, count, default);
        double error = 0;
        int start = 0;
        foreach (int length in lengths ?? [count])
        {
            for (int i = start; i < start + length; i++)
            {
                using var row = NewDisposeScope();
                int stop = position + i + 1;
                int left = window > 0 ? Math.Max(start, stop - window) : start;
                var expected = F.scaled_dot_product_attention(queries.narrow(2, i, 1),
                    keys.narrow(2, left, stop - left), values.narrow(2, left, stop - left));
                double diff = (expected.view(d) - actual.select(0, i)).abs().max().to_type(ScalarType.Float32).item<float>();
                error = Math.Max(error, diff);
            }
            start += length;
        }
        if (!(error <= (precision == ScalarType.Float32 ? 2e-5 : .008)))
            throw new InvalidDataException($"Changed attention at {position} Δ={error:E3}.");
        Console.WriteLine($"PASS {precision} context={position + count} rows={first.AttentionRows} window={window} Δ={error:E2}.");
    }
}
