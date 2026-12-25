using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Stacked filter-bank features or a raw convolutional stem, followed by Conformer layers.</summary>
public sealed record WaveformConformer(int Channels, int Kernel, bool Causal, string Position,
    int Left, int Right, double RotaryBase)
{
    public const int DefaultBands = 80;
    public const int DefaultStride = 2;
    public const int Window = 400;
    public const int Step = 160;
    public const int Fourier = 512;

    public static int Receptive(int hop) => checked(hop + (Window - Step));

    internal int Hop(JsonElement processor)
    {
        int Read(string name, int fallback) =>
            processor.ValueKind == JsonValueKind.Object && processor.TryGetProperty(name, out var item)
                ? item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int n) ? n : 0 : fallback;
        int bands = Read("num_mel_bins", Read("feature_size", DefaultBands));
        return Hop(bands, Read("stride", DefaultStride), Read("feature_size", bands));
    }

    public int Hop(int bands, int stride, int features)
    {
        if (bands <= 0 || bands != features || stride <= 0 || (long)bands * stride != Channels ||
            stride > (int.MaxValue - Window + Step) / Step)
            throw new InvalidDataException("The stacked mel features do not match the audio projection width.");
        return Step * stride;
    }

    internal long StemWorkspace(int hop, int frames)
    {
        checked
        {
            long stride = hop / Step;
            long time = ((long)frames + 1) * stride;
            long bands = Channels / stride;
            return time * (6L * Fourier + 4 * bands) + (Fourier / 2 + 1) * bands;
        }
    }

    internal long LayerWorkspace(PipelineNetwork model, int frames, long scores) =>
        checked(AttentionWorkspace(model, frames, scores) + (Causal ? (long)Kernel * model.Width : 0) +
            (Position == "relative_key" ? Math.Min(2L * frames - 1, (long)Left + Right + 1) *
                (model.Width / model.Heads) : 0));

    // The projected relative table occupies at most twice the sequence length. It and
    // the dense attention fallback are sliced on the same query boundaries.
    internal static long AttentionWorkspace(PipelineNetwork model, int frames, long scores) =>
        checked((long)frames * (18L * model.Width + 2L * model.Expansion) + 5 * scores);
}
