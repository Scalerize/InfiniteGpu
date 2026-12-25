using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>One live grid, followed by earlier backbone levels in their declared order.</summary>
internal sealed class ImageFeatureBuffer(StageContext stage, bool channelsLast)
{
    private readonly List<Tensor> _levels = [];

    internal int Count => _levels.Count;

    internal void Validate(Tensor state, ImageFeatureShape shape)
    {
        if (state.dtype != ScalarType.Float32 || !(channelsLast
            ? state.shape.AsSpan().SequenceEqual([1L, shape.Height, shape.Width, shape.Channels])
            : state.shape.AsSpan().SequenceEqual([1L, shape.Channels, shape.Height, shape.Width])))
            throw new InvalidDataException("Invalid image feature map.");
    }

    internal Tensor Resume(ImageFeatureShape current, ImageFeatureShape[] prior)
    {
        using var source = new ActivationStream(stage, false);
        var limits = new ActivationLimit[checked(prior.Length + 1)];
        limits[0] = ActivationLimit.Floats(4, current.Rows, current.Channels);
        for (int i = 0; i < prior.Length; i++)
            limits[i + 1] = ActivationLimit.Floats(4, prior[i].Rows, prior[i].Channels);
        var frame = source.ReadBounded(limits);
        source.ExpectEnd();
        Validate(frame[0], current);
        for (int i = 0; i < prior.Length; i++)
        {
            Validate(frame[i + 1], prior[i]);
            _levels.Add(frame[i + 1]);
        }
        return frame[0];
    }

    // The caller supplies an independent tensor handle before disposing the working state.
    internal void Add(Tensor level) => _levels.Add(level);

    internal PipelineReply Forward(Tensor state)
    {
        using var output = new ActivationStream(stage, true);
        output.Write([state, .. _levels]);
        return new(Format: "igpa");
    }

    internal PipelineReply Encode(int count)
    {
        if (_levels.Count != count) throw new InvalidDataException("Incomplete image feature pyramid.");
        return ImageFeatureMaps.Encode(_levels.Select(level => channelsLast
            ? level.squeeze(0).permute(2, 0, 1) : level.squeeze(0)).ToArray());
    }
}
