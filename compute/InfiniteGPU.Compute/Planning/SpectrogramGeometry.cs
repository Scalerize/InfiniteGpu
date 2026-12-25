using System.Numerics;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Per-window Kaldi features for a fixed time/frequency patch grid.</summary>
public sealed record SpectrogramGeometry(int Frames, int Bands, int Classes = 0)
{
    public int Positions(int patch, int frequencyStride, int timeStride)
    {
        if (frequencyStride < 1 || timeStride < 1 || patch < 1 || patch > Math.Min(Frames, Bands))
            throw new InvalidDataException("Invalid audio patch dimensions.");
        int frequency = (Bands - patch) / frequencyStride + 1;
        int time = (Frames - patch) / timeStride + 1;
        return checked(frequency * time + 2);
    }

    public SpectrogramWindow Window(int rate)
    {
        int hop = rate / 100, length = rate / 40;
        if (Frames <= 0 || Bands <= 0 || hop < 1)
            throw new InvalidDataException("Invalid audio patch geometry.");
        int fourier = checked((int)BitOperations.RoundUpToPowerOf2((uint)length));
        return new(hop, length, fourier, checked(Frames * hop));
    }

    public long[] Workspace(PipelineNetwork model, int tile)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tile);
        checked
        {
            long state = (long)model.Positions * model.Width;
            long scratch = PatchImageGeometry.LayerWorkspace(model.Positions, model.Width, model.Heads,
                model.Expansion, tile, false);
            var result = new long[model.Blocks];
            result[0] = Scratch(model.SampleRate) + 4 * state * sizeof(float);
            Array.Fill(result, scratch, 1, model.Layers);
            long logits = model.SpeechTask == "audio-feature-extraction" ? 0 : 10L * Classes;
            result[^1] = (4 * state + 5L * model.Width + logits) * sizeof(float);
            return result;
        }
    }

    private long Scratch(int rate)
    {
        var window = Window(rate);
        // Framed input, means, previous samples, pre-emphasis and windowing coexist with the
        // complex FFT, its magnitude, the filter bank and padded mel representation.
        return checked(sizeof(float) * (2L * window.MaximumSamples + (long)Frames *
            (5L * window.Length + 4L * window.Fourier + 2L * Bands + 1) +
            2L * (window.Fourier / 2 + 1) * Bands + window.Length));
    }
}

public readonly record struct SpectrogramWindow(int Hop, int Length, int Fourier, int Step)
{
    public int MaximumSamples => checked(Step + (Length - Hop));
}
