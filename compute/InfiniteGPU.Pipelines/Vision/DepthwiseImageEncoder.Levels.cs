using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class DepthwiseImageEncoder
{
    private Tensor Resume(DepthwiseImageGeometry model, int[] outputs, List<Tensor> retained)
    {
        using var source = new ActivationStream(stage, false);
        int prior = outputs.Count(i => i < stage.Start - 1);
        var frame = source.Read(1 + prior);
        source.ExpectEnd();
        for (int i = 0; i < prior; i++)
        {
            Validate(frame[i + 1], model.After(outputs[i]));
            retained.Add(frame[i + 1]);
        }
        return frame[0];
    }

    private static void Validate(Tensor state, ImageFeatureShape shape)
    {
        if (state.dtype != ScalarType.Float32 ||
            !state.shape.AsSpan().SequenceEqual([1L, shape.Height, shape.Width, shape.Channels]))
            throw new InvalidDataException("Invalid image feature map.");
    }

    private Tensor Capture(DepthwiseImageGeometry model, Tensor state, int level, bool readOnly)
    {
        if (model.OutputNorms is { } norms) return _weights.Norm(state, norms[level], SpatialEpsilon);
        return readOnly ? state.alias() : state.clone();
    }

    private PipelineReply Features(DepthwiseImageGeometry model, Tensor state, List<Tensor> retained)
    {
        if (model.OutputBlocks is { } outputs)
        {
            if (retained.Count + 1 != outputs.Length)
                throw new InvalidDataException("Incomplete image feature pyramid.");
            retained.Add(Capture(model, state, retained.Count, readOnly: true));
            return ImageFeatureMaps.Encode(retained.Select(t => t.squeeze(0).permute(2, 0, 1)).ToArray());
        }
        if (model.PooledNorm is { } norm)
        {
            var pooled = state.mean([1, 2]).unsqueeze(1);
            state = _weights.Norm(cat([pooled, state.flatten(1, 2)], 1), norm, config.LayerNormEps);
        }
        return FeatureMatrixOutput.Write(stage, state.ndim == 4 ? state.flatten(1, 2) : state);
    }
}
