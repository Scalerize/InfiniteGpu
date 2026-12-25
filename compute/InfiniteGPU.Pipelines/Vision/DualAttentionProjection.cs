using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed class DualAttentionProjection(ModelWeights weights, DualAttentionGeometry model)
{
    internal Tensor Project(Tensor state)
    {
        using var scope = NewDisposeScope();
        var shape = model.After(model.Projection - 1);
        var columns = weights[model.Position + "column_embeddings.weight"].narrow(0, 0, shape.Width);
        var rows = weights[model.Position + "row_embeddings.weight"].narrow(0, 0, shape.Height);
        // Add the two learned axes without constructing a repeated H × W position table.
        state.narrow(-1, 0, columns.size(1)).add_(columns);
        state.narrow(-1, columns.size(1), rows.size(1)).add_(rows.unsqueeze(1));
        string prefix = model.Projector;
        var time = weights.Optional(prefix + "visual_temporal_embed.pos_idx_to_embed");
        // Some exporters omit the constant sinusoid. At frame zero it is exactly (0, 1, 0, 1, ...).
        var first = time?.narrow(0, 0, 1) ?? tensor(Enumerable.Range(0, shape.Channels).Select(i => (float)(i & 1)).ToArray());
        var tokens = state.view(1, shape.Rows, shape.Channels).add_(first);
        var features = model.Sources.Select(name => name switch
        {
            "spatial_avg_pool" => tokens.mean([1], keepdim: true),
            "temporal_avg_pool" or "last_frame" => tokens,
            _ => throw new InvalidDataException("Unknown image feature source.")
        }).ToArray();
        var combined = features.Length == 1 ? features[0] : cat(features, 1);
        var projected = model.LinearProjection ? weights.Linear(combined, prefix + "image_projection") :
            weights.Linear(combined, weights[prefix + "image_projection"].transpose(0, 1));
        return weights.Norm(projected, prefix + "image_proj_norm", 1e-5).MoveToOuterDisposeScope();
    }
}
