using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Compute centered mel features a tile at a time. Reflection applies at the
/// recording boundaries only, never at the boundary between two FFT batches.</summary>
internal static class AudioPatchSpectrum
{
    internal static Tensor Read(float[] samples, AudioPatchSettings settings, bool fuse, int requested, CancellationToken ct)
    {
        using var source = new WaveformSource(samples);
        return Read(source, settings, fuse, requested, ct);
    }

    internal static Tensor Read(WaveformSource samples, AudioPatchSettings settings, bool fuse, int requested, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        int length = settings.Samples, fft = settings.FftWindowSize, hop = settings.HopLength;
        if (samples.Length == 0) throw new InvalidDataException("Empty audio input.");
        using var padded = samples.Length < length ? new WaveformSource(Pad(samples.Read(0, samples.Length), settings, ct)) : null;
        var source = padded ?? samples;
        var signal = new SpectralSlice(source, fuse ? 0 : (source.Length - length) / 2, fuse ? source.Length : length);
        int total = settings.Frames(signal.Length), frames = settings.RequiredFrames(total);
        bool gather = frames < total;
        int step = gather ? fft : hop, tile = settings.Tile(frames, requested);
        var buffer = GC.AllocateUninitializedArray<float>(checked(fft + (tile - 1) * step));
        var window = hann_window(fft);
        var bank = MelFeatures.FilterBank(settings.FeatureSize, fft / 2 + 1, settings.SamplingRate,
            settings.FrequencyMin, settings.FrequencyMax, slaney: !fuse, normalized: !fuse);
        var views = new MelViews(settings.Frames(length), total, settings.FeatureSize, fuse, gather);
        float highest = float.NegativeInfinity;
        for (int first = 0; first < frames;)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int rows = Math.Min(frames - first, tile);
            int size = checked(fft + (rows - 1) * step);
            if (gather)
            {
                // Pack the selected analysis windows consecutively and run a batched FFT.
                for (int i = 0; i < rows; ++i)
                    signal.Reflect(checked(views.Source(first + i) * hop - fft / 2), buffer.AsSpan(i * fft, fft));
            }
            else signal.Reflect(checked(first * hop - fft / 2), buffer.AsSpan(0, size));
            var input = tensor(buffer).narrow(0, 0, size);
            var spectrum = stft(input, fft, step, fft, window, center: false, normalized: false,
                onesided: true, return_complex: true);
            var amplitude = spectrum.abs();
            var values = bank.matmul(amplitude.mul_(amplitude)).clamp_min_(1e-10).log10().mul_(10).transpose(0, 1);
            if (settings.TopDb != null) highest = Math.Max(highest, values.max().item<float>());
            views.Append(first, rows, values);
            first += rows;
        }
        return views.Finish(highest, settings.TopDb).MoveToOuterDisposeScope();
    }

    private static float[] Pad(ReadOnlySpan<float> samples, AudioPatchSettings settings, CancellationToken ct)
    {
        var padded = new float[settings.Samples];
        int end = settings.Padding switch
        {
            "repeatpad" => padded.Length - padded.Length % samples.Length,
            "repeat" => padded.Length,
            "pad" => samples.Length,
            _ => throw new InvalidDataException("Unsupported audio padding.")
        };
        samples.CopyTo(padded);
        // Double the completed prefix so a very short recording still needs only logarithmically many copies.
        for (int offset = samples.Length; offset < end;)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(offset, end - offset);
            padded.AsSpan(0, count).CopyTo(padded.AsSpan(offset));
            offset += count;
        }
        return padded;
    }

    private readonly record struct SpectralSlice(WaveformSource Source, int Origin, int Length)
    {
        internal void Reflect(int first, Span<float> tile)
        {
            int left = Math.Max(0, -first);
            int right = (int)Math.Max(0, (long)first + tile.Length - Length);
            int begin = Math.Max(0, first), valid = tile.Length - left - right;
            int start = right > 0 ? Math.Min(begin, Length - right - 1) : begin;
            int end = left > 0 ? Math.Max(begin + valid, left + 1) : begin + valid;
            var samples = Source.Read(Origin + start, end - start);
            for (int i = 0; i < left; ++i) tile[i] = samples[left - i - start];
            samples.Slice(begin - start, valid).CopyTo(tile[left..]);
            for (int i = 0; i < right; ++i) tile[tile.Length - right + i] = samples[Length - 2 - i - start];
        }
    }
}
