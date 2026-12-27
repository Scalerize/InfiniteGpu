using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Extract hidden states from a causal feature tower. No vocabulary
/// projection or sampling is required. Captures contain complete unpadded rows.</summary>
internal static class VideoFeatureTower
{
    internal static Tensor Transform(StageContext stage, DecoderConfig config, Tensor input, int start, int end,
        Tensor? captures = null)
    {
        using var scope = NewDisposeScope();
        var hidden = input.squeeze(0);
        int length = checked((int)hidden.size(0));
        var job = new Workload(length, length, InferenceOnly: true) { StreamWeights = stage.StreamFromBytes > 0 };
        var shape = config.Shape;
        var rotation = new RotaryTable(RotaryTable.Frequencies(shape), hidden, 0, length,
            scale: shape.Scaling?.AttentionScale ?? 1);
        var local = shape.Residuals is { } residual && shape.SlidingWindow > 0
            ? new RotaryTable(RotaryTable.Frequencies(shape with
                { Theta = residual.LocalTheta, Scaling = residual.LocalScaling }), hidden, 0, length,
                window: shape.SlidingWindow, scale: residual.LocalScaling?.AttentionScale ?? 1, cachedPrefix: 0)
            : rotation;
        using var adapters = new AdapterSet(0, CPU);
        var attention = new FusionPolicy();
        var feed = new FusionPolicy();
        for (int i = start; i < end; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            var definition = new StageDefinition(config, job, new(i, 1));
            using var weights = new StageWeights(stage.Weights.Source, definition, CPU, stage.Cancellation, blocksOnly: true);
            int window = shape.WindowFor(i);
            using var cache = new LayerCache(shape, length, window);
            var block = new DecoderBlock(weights, shape, i, adapters, attention, feed);
            using var previous = hidden;
            var value = block.Forward(previous, window == 0 ? rotation : local, cache, 0, length, stage.Cancellation);
            if (i + 1 == shape.Layers)
                value = DecoderBlock.Normalize(value, weights[shape.LayerRoot + "norm.weight"], shape.Epsilon);
            captures?.narrow(2, (i + 1L) * shape.Width, shape.Width).copy_(value.unsqueeze(0));
            hidden = value.MoveToOuterDisposeScope();
        }
        return hidden.unsqueeze(0).MoveToOuterDisposeScope();
    }
}
