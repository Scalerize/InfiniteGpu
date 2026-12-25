using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal sealed partial class ConditionalDecoder
{
    private Tensor NormalizeRelative(Tensor x, string root) =>
        RelativeBlock.Normalize(x, weights[root + ".weight"], _shape.Epsilon);

    private Tensor RelativeOutput(Tensor hidden, RelativeDecoderProjection projection)
    {
        var normalized = NormalizeRelative(hidden, _layout.Root + "final_layer_norm");
        return projection.ScaleOutput ? normalized.mul_(1 / Math.Sqrt(_shape.Width)) : normalized;
    }

    // The fixed prefix can span several rows. Subsequent requests consume a single
    // target token, independently of the size of the encoder memory.
    private Tensor Relative(Tensor input, int count, int offset, SequenceState state, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var projection = _layout.Relative!;
        var operations = new Projections(this, ct);
        bool paged = state.Cache[0].Pages != null;
        var shared = !paged && _layout.SharedTable is { } table
            ? Bias(table, 0, offset + count) : null;
        var hidden = input;
        for (int i = 0; i < _roots.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            var attended = Attend(hidden, state.Cache[i], _roots[i] + "layer.0.", true,
                _layout.SharedTable ?? _roots[i] + RelativeDecoderProjection.Table);
            var conditioned = Attend(attended, state.Encoder![i], _roots[i] + "layer.1.", false, null);
            string feed = _roots[i] + "layer.2.";
            var normalized = NormalizeRelative(conditioned, feed + "layer_norm");
            var next = conditioned + RelativeBlock.Project(operations, normalized, feed + "DenseReluDense.",
                projection.Gated, _block.Activation);
            if (i > 0) hidden.Dispose();
            hidden = next.MoveToOuterDisposeScope();
        }
        return hidden.MoveToOuterDisposeScope();

        Tensor Attend(Tensor residual, LayerCache cache, string root, bool self, string? bias)
        {
            using var attention = NewDisposeScope();
            var x = NormalizeRelative(residual, root + "layer_norm");
            string prefix = root + (self ? "SelfAttention." : "EncDecAttention.");
            Tensor output;
            if (self)
            {
                var (q, k, v) = Triple(x, prefix + "q", prefix + "k", prefix + "v", ct);
                var query = Heads(RelativeBlock.ScaleQuery(q, _shape.HeadWidth));
                if (cache.Pages != null)
                    output = cache.Pages.Attend(query, Heads(k), Heads(v), _shape, offset, count, ct,
                        (first, rows) => Bias(bias!, first, rows));
                else
                {
                    var (keys, values) = cache.Append(Heads(k), Heads(v), offset, count);
                    var distances = shared ?? Bias(bias!, 0, offset + count);
                    var y = nn.functional.scaled_dot_product_attention(query.unsqueeze(0),
                        keys.unsqueeze(0), values.unsqueeze(0), distances.unsqueeze(0));
                    output = y.transpose(1, 2).reshape(count, _shape.QueryWidth);
                }
            }
            else
            {
                var q = RelativeBlock.ScaleQuery(Project(x, prefix + "q", ct), _shape.HeadWidth);
                output = cache.ReadSource(Heads(q), count, state.SourceRows, ct);
            }
            return (residual + Project(output, prefix + "o", ct)).MoveToOuterDisposeScope();
        }

        Tensor Bias(string name, int first, int rows)
        {
            using var bias = NewDisposeScope();
            var values = weights[name];
            var indices = DistanceBuckets.Indices(count, rows, projection.Buckets, projection.MaxDistance,
                false, offset - first);
            var distances = values.index_select(0, tensor(indices, device: values.device)).t()
                .view(_shape.Heads, count, rows);
            // Paged attention already applies the same causal mask per page.
            if (count > 1 && !paged)
                distances.add_(full(new long[] { count, rows }, float.NegativeInfinity,
                    dtype: values.dtype, device: values.device).triu_(offset + 1));
            return distances.MoveToOuterDisposeScope();
        }
    }
}
