using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>After duration prediction, every transferred tensor contains a core and the margins still needed downstream.</summary>
internal sealed class VocoderIntervals(StageContext context, VitsConfiguration config)
{
    internal int Duration { get; } = checked(config.NumHiddenLayers + 1);
    internal VocoderBand[] Bands { get; } = config.Geometry().Bands!;
    internal long Remaining { get; private set; } = Math.Min(
        ((long)context.Limits.MaxOutputMiB << 20) - PcmWave.HeaderSize,
        checked(2L * context.Limits.MaxAudioOutputSeconds * config.SamplingRate)) / sizeof(short) / config.Hop;
    private readonly long[] _transfers = new long[context.Parameters.Partition?.Stages.Length ?? 0];

    internal void Reserve(long frames)
    {
        if (frames < 1 || frames > Remaining) throw new InvalidDataException("Audio duration exceeds server policy.");
        Remaining -= frames;
        if (context.Parameters.Partition is not { } partition) return;
        for (int i = partition.Index; i + 1 < partition.Stages.Length; ++i)
        {
            var stage = partition.Stages[i];
            int band = checked(stage.First + stage.Count - 1 - Duration);
            long bytes = Bands[band].TransferBytes(frames, context.Limits.SpeechFrameTile);
            _transfers[i] = checked(_transfers[i] + bytes);
            if (_transfers[i] > ((long)context.Limits.MaxActivationMiB << 20) - 9)
                throw new InvalidDataException("Predicted vocoder transfer exceeds MaxActivationMiB.");
        }
    }

    internal WaveformTile Read(ActivationStream source)
    {
        var previous = Bands[context.Start - Duration - 1];
        int tile = context.Limits.SpeechFrameTile;
        var block = WaveformTile.Read(source, false, previous.Channels, previous.MaximumRows(tile));
        if (block.First > previous.Margin || block.Value.size(2) - block.First - block.Count > previous.Margin ||
            block.Count % previous.Scale != 0 || block.Count / previous.Scale > tile)
            throw new InvalidDataException("Invalid vocoder tile.");
        Remaining -= block.Count / previous.Scale;
        if (Remaining < 0) throw new InvalidDataException("Audio duration exceeds server policy.");
        return block;
    }

    internal static WaveformTile Crop(WaveformTile input, Tensor output, int stride, int margin)
    {
        if (output.size(2) != checked(input.Value.size(2) * stride))
            throw new InvalidDataException("Invalid vocoder expansion.");
        int left = checked(input.First * stride), valid = checked(input.Count * stride);
        int first = Math.Min(margin, left);
        long end = Math.Min(output.size(2), (long)left + valid + margin);
        return new(output.narrow(2, left - first, end - left + first), first, valid);
    }
}
