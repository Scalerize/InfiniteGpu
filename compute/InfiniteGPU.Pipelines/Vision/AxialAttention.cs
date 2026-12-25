using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed class AxialAttention(StageContext stage, int heads)
{
    internal void Attend(Tensor input, Tensor output, AxialRotation rotation, string name, double? qkEpsilon = null)
    {
        using var scope = NewDisposeScope();
        int count = checked((int)input.size(0));
        var weights = stage.Weights;
        int hidden = checked((int)input.size(1));
        bool fused = weights.Has(name + "qkv.weight");
        int tile = Math.Min(count, stage.Limits.PrefillChunkTokens);
        if (fused) tile = Math.Min(tile, 2 * (hidden / heads));
        if (tile <= 0) throw new InvalidDataException("A visual attention tile cannot be empty.");
        Tensor Heads(Tensor x) => x.view(x.size(0), heads, -1).transpose(0, 1);
        Tensor Rotate(Tensor x, string norm, int first = 0)
        {
            using var stripe = NewDisposeScope();
            if (qkEpsilon is { } epsilon) x = DecoderBlock.Normalize(x, weights[name + norm + ".weight"], epsilon);
            return (x.size(1) == count ? rotation.Rotate(x) : rotation.RotateRows(x, first)).MoveToOuterDisposeScope();
        }
        if (tile >= count)
        {
            var packed = fused ? weights.Linear(input, name + "qkv").chunk(3, -1) : null;
            var (q, k, v) = packed != null ? (packed[0], packed[1], packed[2]) :
                weights.Triple(input, name + "q_proj", name + "k_proj", name + "v_proj");
            var result = AxialGrid.Attention(Rotate(Heads(q), "q_norm"), Rotate(Heads(k), "k_norm"), Heads(v),
                count, 1, 0, stage.Cancellation);
            output.copy_(result.reshape(output.shape));
            return;
        }

        // All queries in a window share K and V. Rotate K in place by row slices; only
        // the current Q tile and its attention scores coexist with the full K/V pair.
        // A physically fused checkpoint is read once per projection. The three views share storage.
        var qkv = fused ? weights.Linear(input, name + "qkv").chunk(3, -1) : null;
        var keys = Heads(qkv?[1] ?? weights.Linear(input, name + "k_proj"));
        var values = Heads(qkv?[2] ?? weights.Linear(input, name + "v_proj")).unsqueeze(0);
        for (int first = 0; first < count; first += tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var stripe = NewDisposeScope();
            var view = keys.narrow(1, first, Math.Min(tile, count - first));
            view.copy_(Rotate(view, "k_norm", first));
        }
        var key = keys.unsqueeze(0);
        var destination = output.ndim == 2 ? output : empty_like(input);
        for (int first = 0; first < count; first += tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var stripe = NewDisposeScope();
            int rows = Math.Min(tile, count - first);
            var q = Heads(qkv?[0].narrow(0, first, rows) ??
                weights.Linear(input.narrow(0, first, rows), name + "q_proj"));
            var query = Rotate(q, "q_norm", first).unsqueeze(0);
            var result = nn.functional.scaled_dot_product_attention(query, key, values).transpose(1, 2);
            destination.narrow(0, first, rows).copy_(result.reshape(rows, hidden));
        }
        if (!ReferenceEquals(destination, output)) output.copy_(destination.view(output.shape));
    }
}
