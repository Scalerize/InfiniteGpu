namespace InfiniteGPU.Compute.Planning;

/// <summary>One input window aligned to the encoder stride. Output rows never include adjacent windows' context.</summary>
public readonly record struct SpeechWindow(int Frames, int Hop, int Overlap, int Step, int Receptive)
{
    public int MaximumSamples => (int)Math.Min(int.MaxValue,
        (long)Step + Overlap + Math.Max(Overlap, Receptive - Hop));

    /// <summary>Maximum resident input samples for a windowed reader, or zero for a full-file reader.</summary>
    public static int ForInput(PipelineNetwork model, int seconds, int overlapMs, int frameTile)
    {
        if (model.CodecEncoder is { } encoder) return encoder.InputWindow(frameTile);
        if (model.Windows is { Acoustic: true } patches) return patches.AudioWindow(frameTile);
        if (model.Spectrogram is { } grid) return grid.Window(model.SampleRate).MaximumSamples;
        if (model.SpeechEncoder is { } padded) return checked(2 * model.Positions * padded.Hop);
        int receptive = model switch
        {
            { Zipformer: not null } => ZipformerGeometry.Receptive,
            { Waveform: { } path } => path.InputWidth(model.Hop),
            { Acoustic: { } path } => model.Hop / path.Downsample,
            { TemporalEmbedding: not null } => model.Hop,
            _ => 0
        };
        return receptive <= 0 || model.SampleRate <= 0 ? 0 :
            Create(seconds, overlapMs, model.SampleRate, model.Hop, receptive).MaximumSamples;
    }

    public static SpeechWindow Create(int seconds, int overlapMs, int sampleRate, int hop, int? receptive = null)
    {
        if (overlapMs < 0 || receptive is <= 0)
            throw new InvalidDataException("Invalid acoustic geometry.");
        int frames = FrameLimit(seconds, sampleRate, hop);
        int overlap = (int)Math.Min(frames / 3, (long)overlapMs * sampleRate / (1000L * hop));
        int step = checked((frames - 2 * overlap) * hop);
        if (step < 1) throw new InvalidDataException("Invalid acoustic window.");
        return new(frames, hop, overlap * hop, step, receptive ?? hop);
    }

    // Both the scheduler and the reader address samples with int offsets. A longer configured
    // window still accepts all addressable recordings without overflowing seconds * sampleRate.
    public static int FrameLimit(int seconds, int sampleRate, int hop)
    {
        if (seconds < 1 || sampleRate < 1 || hop < 1)
            throw new InvalidDataException("Invalid acoustic geometry.");
        return (int)(Math.Min(Array.MaxLength, (long)seconds * sampleRate) / hop);
    }

    /// <summary>A stack of unpadded convolutions has one effective stride and receptive field.</summary>
    public static (int Hop, int Receptive) Convolutions(ReadOnlySpan<int> strides, ReadOnlySpan<int> kernels)
    {
        if (kernels.IsEmpty || strides.Length != kernels.Length)
            throw new InvalidDataException("Invalid audio convolution dimensions.");
        int hop = 1, receptive = 1;
        for (int i = kernels.Length - 1; i >= 0; i--)
        {
            if (strides[i] < 1 || kernels[i] < 1) throw new InvalidDataException("Invalid audio convolution.");
            hop = checked(hop * strides[i]);
            receptive = checked((receptive - 1) * strides[i] + kernels[i]);
        }
        return (hop, receptive);
    }

    // Only recordings shorter than one receptive field are padded to the first output. Never pad at a seam.
    public int Count(int samples, long position)
    {
        long total = 1 + Math.Max(0L, (long)samples - Receptive) / Hop;
        return (int)Math.Clamp(total - position / Hop, 0, Step / Hop);
    }

    public ReadOnlySpan<float> Read(float[] samples, long position, out int first)
    {
        var (left, length) = Interval(samples.Length, position);
        first = checked((int)((position - left) / Hop));
        return samples.AsSpan(left, length);
    }

    public (int Offset, int Length) Interval(int samples, long position)
    {
        int left = (int)Math.Max(0, position - Overlap);
        int right = (int)Math.Min(samples, position + Step + Math.Max(Overlap, Receptive - Hop));
        return (left, right - left);
    }

    // Only the first window can be short on the left. On the right, the overlap is at most one step,
    // and the final valid window must itself contain the receptive field. All interior lengths are equal.
    internal (long Windows, long Rows) Total(int samples, Func<int, long> rows)
    {
        long last = Math.Max(0, samples - Receptive) / Step;
        long count = rows(Interval(samples, 0).Length);
        if (last > 0) count += rows(Interval(samples, last * Step).Length);
        if (last > 1) count += rows(Interval(samples, (last - 1) * Step).Length);
        if (last > 2) count += (last - 2) * rows(Interval(samples, Step).Length);
        return (last + 1, count);
    }
}
