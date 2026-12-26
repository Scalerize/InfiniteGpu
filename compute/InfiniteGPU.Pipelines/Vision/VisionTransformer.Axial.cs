using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class VisionTransformer
{
    private Tensor EmbedAxial(Tensor pixels, AxialImageGeometry model)
    {
        using var scope = NewDisposeScope();
        string stem = model.Root + "embeddings.";
        var map = nn.functional.conv2d(pixels, _weights[stem + "patch_embeddings.weight"],
            _weights.Optional(stem + "patch_embeddings.bias"), [model.PatchHeight, model.PatchWidth]);
        var x = map.flatten(2).transpose(1, 2);
        var cls = _weights[stem + "cls_token"];
        var sequence = model.Registers == 0 ? cat([cls, x], 1) : cat([cls, _weights[stem + "register_tokens"], x], 1);
        return sequence.MoveToOuterDisposeScope();
    }

    private Tensor AxialProjection(Tensor input, string prefix, AxialImageGeometry model, AxialRotation? rotation,
        int partialHeads)
    {
        using var scope = NewDisposeScope();
        var names = model.Projections;
        var (q, k, v) = _weights.Triple(input, prefix + names.Query, prefix + names.Key, prefix + names.Value);
        int heads = partialHeads == 0 ? model.Heads : partialHeads;
        if (model.Rotary)
        {
            int tile = partialHeads == 0 ? model.Patches : stage.Limits.PrefillChunkTokens;
            RotatePatches(q, model, rotation, heads, tile);
            RotatePatches(k, model, rotation, heads, tile);
        }
        var attended = Neural.AttentionRows(q, k, v, heads, stage.Limits.PrefillChunkTokens, stage.Cancellation);
        return _weights.Linear(attended, prefix + names.Output).MoveToOuterDisposeScope();
    }

    private void RotatePatches(Tensor values, AxialImageGeometry model, AxialRotation? grid, int heads, int tile)
    {
        if (grid == null) throw new InvalidDataException("Missing position grid.");
        using var scope = NewDisposeScope();
        var patches = values.narrow(1, model.Prefix, model.Patches)
            .view(model.Patches, heads, model.Channels / model.Heads).transpose(0, 1);
        // Rotation precedes contiguous K/V copies. Its four temporary half-pairs
        // fit in the two reserved copies when processed in at most half a grid.
        int batchRows = Math.Max(tile, model.Patches / 2);
        for (int first = 0; first < model.Patches;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int rows = Math.Min(batchRows, model.Patches - first);
            var current = patches.narrow(1, first, rows);
            current.copy_(rows == model.Patches ? grid.Rotate(current) : grid.RotateRows(current, first));
            first += rows;
        }
    }

    private Tensor AxialMlp(Tensor input, string prefix, AxialImageGeometry model)
    {
        var names = model.Projections;
        Tensor intermediate;
        if (names.Gated)
        {
            Tensor gate, up;
            if (names.FeedForward == ImageFeedForward.Packed)
            {
                var parts = _weights.Linear(input, prefix + names.Expand).chunk(2, -1);
                (gate, up) = (parts[0], parts[1]);
            }
            else (gate, up) = _weights.Pair(input, prefix + "gate_proj", prefix + names.Expand);
            intermediate = Neural.Activate(gate, model.Rotary ? config.HiddenAct : "silu").mul_(up);
        }
        else intermediate = Neural.Activate(_weights.Linear(input, prefix + names.Expand), config.HiddenAct);
        return _weights.Linear(intermediate, prefix + names.Contract);
    }
}
