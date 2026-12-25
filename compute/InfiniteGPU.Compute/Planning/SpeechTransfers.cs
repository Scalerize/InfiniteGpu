namespace InfiniteGPU.Compute.Planning;

/// <summary>Encoded activation bytes on each edge. Include context rows, learned layer sums,
/// repeated branch headers and the full-resolution bank retained inside a reduced stack.</summary>
public static class SpeechTransfers
{
    // One IGPA signature + block number per branch. Every window has a tensor count,
    // then a type code, rank and int32 dimensions for each float32 or int32 tensor.
    private const int StreamHeader = 9, FrameHeader = sizeof(int), Scalar = 3 * sizeof(int);
    private const int Matrix = 4 * sizeof(int), Sequence = 5 * sizeof(int);
    private static long Headers(long windows, int branches) => checked(StreamHeader * Math.Min(windows, branches) +
        windows * FrameHeader);

    public static long[]? Measure(PipelineNetwork model, int samples, int seconds, int overlapMs, int branches)
    {
        if (samples < 1 || branches < 1) return null;
        if (model.Zipformer is { } zip)
            return Multiscale(zip, samples, seconds, overlapMs, branches);
        if (model.TemporalEmbedding is { } temporal && model.TemporalFilter is { } filter)
            return Temporal(temporal, filter, samples, seconds, overlapMs, branches);

        long windows, rows;
        bool weighted = model.SpeechTask == "audio-classification";
        int scalars = 2;
        if (model.Spectrogram is { } spectrogram)
        {
            long step = spectrogram.Window(model.SampleRate).Step;
            windows = 1 + (samples - 1) / step;
            rows = windows * model.Positions;
            scalars = 1;
            weighted = false;
        }
        else if (model.SpeechEncoder != null)
            return Broadcast(model, Projected(model, samples, branches).Bytes);
        else if (model.Waveform is { } waveform)
        {
            int receptive = waveform.InputWidth(model.Hop);
            if (receptive < 1) return null;
            var span = SpeechWindow.Create(seconds, overlapMs, model.SampleRate, model.Hop, receptive);
            (windows, rows) = span.Total(samples, n => 1L + Math.Max(0, n - receptive) / model.Hop);
            weighted &= waveform.Weighted;
        }
        else if (model.Acoustic is { } acoustic)
        {
            int hop = model.Hop / acoustic.Downsample;
            var span = SpeechWindow.Create(seconds, overlapMs, model.SampleRate, model.Hop, hop);
            (windows, rows) = span.Total(samples, n => 1L + (Math.Max(2, n / hop) - 1) / acoustic.Downsample);
            weighted = false;
        }
        else return null;

        long size = Payload(windows, rows, model.Width, branches, scalars, weighted);
        return Broadcast(model, size);
    }

    /// <summary>One fixed-size encoder record per padded window. Every non-empty
    /// branch serializes its own stream header, even when it emits several records.</summary>
    public static (int Windows, long Bytes) Projected(PipelineNetwork model, int samples, int branches)
    {
        if (samples < 1 || branches < 1 || model.SpeechEncoder is not { } encoder)
            throw new InvalidDataException("A padded speech encoder with audio input is required.");
        int length = checked(2 * model.Positions * encoder.Hop);
        int windows = 1 + (samples - 1) / length;
        bool weighted = model.SpeechTask == "audio-classification" && encoder.Weighted;
        return (windows, Payload(windows, (long)windows * model.Positions, model.Width, branches, 0, weighted));
    }

    private static long Payload(long windows, long rows, int width, int branches, int scalars, bool weighted) =>
        checked(Headers(windows, branches) + windows * Scalar * scalars +
            (weighted ? 2L : 1L) * (windows * Sequence + rows * width * sizeof(float)));

    private static long[] Broadcast(PipelineNetwork model, long size)
    {
        var bytes = new long[model.Blocks];
        Array.Fill(bytes, size, 0, bytes.Length - 1);
        return bytes;
    }

    private static long[] Multiscale(ZipformerGeometry model, int samples, int seconds, int overlapMs, int branches)
    {
        const int stride = 2 * ZipformerGeometry.FrameShift, receptive = ZipformerGeometry.Receptive;
        int alignment = model.Alignment;
        var span = SpeechWindow.Create(seconds, overlapMs, ZipformerGeometry.SampleRate, model.Hop, receptive);
        long Bank(int n) => (1L + Math.Max(0, n - receptive) / stride / alignment) * alignment;
        var (windows, rows) = span.Total(samples, Bank);
        var bytes = new long[model.Head + 1];
        long prefix = Headers(windows, branches) + windows * (Matrix + 6 * sizeof(int));
        for (int i = 0; i < model.Head; i++)
        {
            var (width, active, additional) = model.StateAfter(i);
            bytes[i] = checked(prefix + rows * width * sizeof(float));
            if (active == null || additional == 0) continue;
            long reduced = span.Total(samples, n => 1 + (Bank(n) - 1) / active.Reduction).Rows;
            bytes[i] = checked(bytes[i] + additional * (windows * Matrix + reduced * active.Width * sizeof(float)));
        }
        return bytes;
    }

    private static long[] Temporal(TemporalEmbeddingGeometry model, TemporalFilter filter,
        int samples, int seconds, int overlapMs, int branches)
    {
        // This front end pads a final partial window and emits a separate pooled vector for each window.
        var span = SpeechWindow.Create(seconds, overlapMs, model.SampleRate, model.Hop, 1);
        var (windows, rows) = span.Total(samples, n => Math.Max(model.MinimumFrames, 1L + n / model.Hop));
        var bytes = new long[model.End];
        long prefix = Headers(windows, branches);
        for (int i = 0; i < model.End - 1; ++i)
        {
            int width = filter.WidthAfter(model, i);
            bytes[i] = i < model.Pool
                ? checked(prefix + windows * (Sequence + 5 * sizeof(int)) + rows * width * sizeof(float))
                : checked(prefix + windows * (Matrix + (long)width * sizeof(float)));
        }
        return bytes;
    }
}
