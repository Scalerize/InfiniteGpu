using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>A bounded interval and its convolutional context, optionally with a recurrent residual.</summary>
internal readonly record struct WaveformTile(Tensor Value, int First, int Count, Tensor? Residual = null)
{
    internal static WaveformTile Read(ActivationStream source, bool carried, int channels, long maxRows)
    {
        var features = ActivationLimit.Floats(3, maxRows, channels);
        var bounds = ActivationLimit.Integers(2);
        var values = carried ? source.ReadBounded(features, bounds, features) : source.ReadBounded(features, bounds);
        var input = values[0];
        if (input.shape is not [1, var width, var rows] || width != channels || values[1].shape is not [2] ||
            carried && !values[2].shape.AsSpan().SequenceEqual(input.shape))
            throw new InvalidDataException("Invalid waveform activation.");
        int first = values[1][0].item<int>(), count = values[1][1].item<int>();
        if (first < 0 || count < 1 || (long)first + count > rows)
            throw new InvalidDataException("Invalid waveform interval.");
        return new(input, first, count, carried ? values[2] : null);
    }

    internal void Write(ActivationStream sink)
    {
        var interval = tensor(new[] { First, Count });
        if (Residual is null) sink.Write(Value, interval);
        else sink.Write(Value, interval, Residual);
    }
}
