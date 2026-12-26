using InfiniteGPU.Compute.Execution;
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

    private Tensor RelativePart(Tensor residual, int layer, DecoderOp phase, SequenceState state, int offset,
        int count, Tensor? shared, CancellationToken ct)
    {
        string root = _roots[layer];
        if (phase == DecoderOp.TensorFeedForward)
        {
            string feed = root + "layer.2.";
            var normalized = NormalizeRelative(residual, feed + "layer_norm");
            return RelativeBlock.Project(new Projections(this, ct), normalized, feed + "DenseReluDense.",
                _layout.Relative!.Gated, _block.Activation);
        }

        bool self = phase == DecoderOp.TensorAttention;
        string path = root + (self ? "layer.0." : "layer.1.");
        var x = NormalizeRelative(residual, path + "layer_norm");
        string prefix = path + (self ? "SelfAttention." : "EncDecAttention.");
        Tensor output;
        if (self)
        {
            var cache = state.Cache[layer];
            var (q, k, v) = Triple(x, prefix + "q", prefix + "k", prefix + "v", ct);
            var query = Heads(RelativeBlock.ScaleQuery(q, _shape.HeadWidth));
            string table = _layout.SharedTable ?? root + RelativeDecoderProjection.Table;
            if (cache.Pages != null)
                output = cache.Pages.Attend(query, Heads(k), Heads(v), _shape, offset, count, ct,
                    (first, rows) => Bias(table, first, rows, offset, count, true));
            else
            {
                var (keys, values) = cache.Append(Heads(k), Heads(v), offset, count);
                var distances = shared ?? Bias(table, 0, offset + count, offset, count, false);
                var y = nn.functional.scaled_dot_product_attention(query.unsqueeze(0),
                    keys.unsqueeze(0), values.unsqueeze(0), distances.unsqueeze(0));
                output = y.transpose(1, 2).reshape(count, _shape.QueryWidth);
            }
        }
        else
        {
            var q = RelativeBlock.ScaleQuery(Project(x, prefix + "q", ct), _shape.HeadWidth);
            output = state.Encoder![layer].ReadSource(Heads(q), count, state.SourceRows, ct);
        }
        return Project(output, prefix + "o", ct);
    }

    private Tensor Bias(string name, int first, int rows, int offset, int count, bool paged)
    {
        using var scope = NewDisposeScope();
        var projection = _layout.Relative!;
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
