using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Extract multi-level CLS, register and patch tokens and concatenate a parallel
/// learned projection of the same pixels. The two branches share input normalization.</summary>
internal sealed class SpatialImageEncoder(StageContext stage, SpatialEncoderConfiguration config, int expansion = 0)
{
    internal Tensor? Run()
    {
        config.Validate();
        if (stage.Start > config.NumHiddenLayers || config.Width > stage.Limits.MaxImageSide ||
            config.Height > stage.Limits.MaxImageSide || (long)config.Width * config.Height > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid image conditioning stage.");
        using var scope = NewDisposeScope();
        var encoder = new VisionLevels(stage, config.Grid(expansion) is { } grid ?
            VisionConfiguration.FromGrid(grid, config.LayerNormEps, config.HiddenAct) : new VisionConfiguration
        {
            ModelType = "dinov2",
            HiddenSize = config.HiddenSize,
            NumHiddenLayers = config.NumHiddenLayers,
            NumAttentionHeads = config.NumAttentionHeads,
            NumRegisterTokens = config.NumRegisterTokens,
            LayerNormEps = config.LayerNormEps,
            PatchSize = config.PatchSize,
            InterpolateAntialias = config.NumRegisterTokens > 0,
            // VisionLevels counts the embedding as level 0. The input specifies zero-based block numbers.
            OutIndices = Array.ConvertAll(config.LayerIndices, static i => i + 1)
        }, stage.MultiBlockStage);
        var (projected, state) = stage.First ? Project(encoder) :
            encoder.Resume(config.Tokens, ActivationLimit.Floats(3, config.Tokens, config.HiddenSize));
        if (projected.dtype != ScalarType.Float32 ||
            !projected.shape.AsSpan().SequenceEqual([1L, config.Tokens, config.HiddenSize]))
            throw new InvalidDataException("Invalid projected image tokens.");
        int patches = config.Tokens - config.NumRegisterTokens - 1;
        var features = encoder.Encode(projected, state, patches, stage.Runs(config.NumHiddenLayers));
        if (features is null) return null;

        var joint = cat(features.ToArray(), -1);
        foreach (var feature in features) feature.Dispose();
        if (config.NormalizeCombined)
        {
            var normalized = nn.functional.layer_norm(joint, [joint.size(-1)], eps: 1e-5);
            joint.Dispose();
            joint = normalized;
        }
        var condition = cat([joint, projected], -1);
        if (stage.Runs(config.Blocks)) return condition.MoveToOuterDisposeScope();
        using var output = new ActivationStream(stage, true);
        output.Write(condition);
        return null;
    }

    private (Tensor Projected, Tensor State) Project(VisionLevels encoder)
    {
        using var scope = NewDisposeScope();
        // StageContext and the encoder only retain checkpoint metadata so far. Mapping a
        // tensor can reserve the complete shard. Open no weights until the bitmap is gone.
        Tensor pixels;
        using (var stream = File.OpenRead(Path.Combine(stage.Directory, "input.image")))
        using (var image = new ImageProcessor(stage).Decode(stream))
            pixels = SpatialImageInput.Normalize(image, config.Width, config.Height, stage.Cancellation);
        using var section = stage.MultiBlockStage ? stage.Weights.Section("patch_encoder.") : null;
        var weights = section ?? stage.Weights;
        var filter = weights["patch_encoder.learnable_model.weight"];
        var padding = weights["patch_encoder.learnable_paddings"];
        int patch = config.PatchSize;
        long channels = filter.size(1);
        if (channels is not (3 or 4) ||
            !filter.shape.AsSpan().SequenceEqual([config.HiddenSize, channels, patch, patch]) ||
            !padding.shape.AsSpan().SequenceEqual([1L + config.NumRegisterTokens, config.HiddenSize]))
            throw new InvalidDataException("Incompatible spatial image projection.");
        var rgb = pixels.narrow(1, 0, 3);
        var learned = nn.functional.conv2d(channels == 4 ? pixels : rgb, filter,
            weights.Optional("patch_encoder.learnable_model.bias"), [patch, patch]);
        var projected = cat([padding.unsqueeze(0), learned.flatten(2).transpose(1, 2)], 1);
        var state = encoder.Embed(rgb);
        return (projected.MoveToOuterDisposeScope(), state.MoveToOuterDisposeScope());
    }
}
