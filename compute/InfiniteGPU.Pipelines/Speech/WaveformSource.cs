using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Seekable waveform windows. A returned span stays valid until the next window.
/// Both the input halo and resampled overlap retain the phase relative to the whole recording.</summary>
internal sealed class WaveformSource : IDisposable
{
    private readonly Stream? _source;
    private readonly FlacSamples? _flac;
    private readonly CancellationToken _token;
    private readonly WaveHeader _wave;
    private readonly PolyphaseFilter? _filter;
    private readonly byte[] _buffer = [];
    private readonly float[][] _decoded, _output = [];
    private (int Offset, int Length) _decodedRange, _outputRange;
    internal int Length { get; }
    internal int Channels { get; }

    internal static WaveformSource Open(StageContext stage, int rate, int maximum, int contextSamples = int.MaxValue,
        int channels = 1)
    {
        var file = new FileStream(Path.Combine(stage.Directory, "input.audio"), FileMode.Open, FileAccess.Read,
            FileShare.Read, WaveformBudget.FileBufferBytes);
        try { return new(file, rate, maximum, stage.Limits, stage.Cancellation, contextSamples, channels); }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal WaveformSource(float[] samples)
    {
        _decoded = [samples];
        Length = samples.Length;
        Channels = 1;
    }

    internal WaveformSource(Stream source, int rate, int maximum, PipelineRuntimeLimits limits, CancellationToken ct,
        int contextSamples = int.MaxValue, int channels = 1)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        contextSamples = Math.Min(contextSamples, limits.AudioSampleLimit);
        if (source.Length > (long)limits.MaxAudioMiB << 20) throw new InvalidDataException("Audio exceeds server policy.");
        _buffer = GC.AllocateUninitializedArray<byte>(WaveformBudget.ReadBytes);
        if (limits.CompressedAudioFrames > 0 && FlacSamples.Recognized(source))
        {
            _flac = new FlacSamples(source, _buffer, rate, contextSamples, limits, ct);
            _wave = _flac.Header;
        }
        else if (!WaveHeader.TryRead(source, out _wave, ct)) throw new InvalidDataException("Invalid WAVE header.");
        try
        {
            if (channels != 1 && _wave.Channels != 1 && channels != _wave.Channels)
                throw new InvalidDataException("The selected model and source have incompatible audio channels.");
            Length = CheckLength(_wave, rate, limits, contextSamples);
        }
        catch
        {
            _flac?.Abort();
            throw;
        }
        _source = source;
        _token = ct;
        Channels = channels;
        int tracks = Math.Min(channels, _wave.Channels);
        int live = Math.Min(Length, maximum);
        int frames = live;
        if (_wave.SampleRate != rate)
        {
            _filter = new(_wave.SampleRate, rate, Length, ct);
            _output = Allocate(tracks, live);
            frames = (int)Math.Min(_wave.Frames, WaveformBudget.SourceCapacity(live, _wave.SampleRate, rate));
        }
        _decoded = Allocate(tracks, frames);
    }

    internal static int CheckLength(WaveHeader wave, int targetRate, PipelineRuntimeLimits limits, int contextSamples)
    {
        if (wave.SampleRate < limits.MinSampleRateHz || wave.SampleRate > limits.MaxSampleRateHz ||
            wave.Frames > (long)wave.SampleRate * limits.MaxAudioInputSeconds ||
            targetRate < limits.MinSampleRateHz || targetRate > limits.MaxSampleRateHz)
            throw new InvalidDataException("Invalid or oversized WAVE input.");
        long count = WaveformBudget.Resampled(wave.Frames, wave.SampleRate, targetRate);
        if (count > Math.Min(contextSamples, limits.AudioSampleLimit))
            throw new InvalidDataException("The audio exceeds the encoder context.");
        return (int)count;
    }

    private static float[][] Allocate(int channels, int length)
    {
        var tracks = new float[channels][];
        for (int i = 0; i < channels; i++) tracks[i] = GC.AllocateUninitializedArray<float>(length);
        return tracks;
    }

    internal ReadOnlySpan<float> Read(SpeechWindow window, long position, out int first)
    {
        var (offset, count) = window.Interval(Length, position);
        first = checked((int)((position - offset) / window.Hop));
        return Read(offset, count);
    }

    internal ReadOnlySpan<float> Read(int offset, int count, int channel = 0)
    {
        _token.ThrowIfCancellationRequested();
        if (offset < 0 || count < 1 || count > Length - offset || (uint)channel >= Channels ||
            count > (_filter == null ? _decoded[0].Length : _output[0].Length))
            throw new InvalidDataException("Invalid audio window.");
        if (_source == null) return _decoded[0].AsSpan(offset, count);
        // A mono source used by a stereo encoder shares the same immutable output across both tracks.
        int track = _decoded.Length == 1 ? 0 : channel;
        if (_filter == null)
        {
            if (_decodedRange != (offset, count)) Decode(offset, count);
            return _decoded[track].AsSpan(0, count);
        }
        if (_outputRange != (offset, count)) Resample(offset, count);
        return _output[track].AsSpan(0, count);
    }

    private void Resample(int offset, int count)
    {
        int filled = Retain(_output, offset, count, _outputRange);
        _outputRange = default;
        if (filled < count)
        {
            var (start, length) = _filter!.Required(offset + filled, count - filled, _wave.Frames);
            Decode(start, length);
            for (int i = 0; i < _output.Length; i++)
                _filter.Convert(_decoded[i].AsSpan(0, length), start, _output[i].AsSpan(filled, count - filled),
                    offset + filled, _token);
        }
        _outputRange = (offset, count);
    }

    private static int Retain(float[][] tracks, int first, int count, (int Offset, int Length) previous)
    {
        int shift = first - previous.Offset;
        if (shift < 0 || shift >= previous.Length) return 0;
        int retained = Math.Min(count, previous.Length - shift);
        if (shift > 0)
            foreach (var track in tracks) track.AsSpan(shift, retained).CopyTo(track);
        return retained;
    }

    private void Decode(int first, int count)
    {
        int filled = Retain(_decoded, first, count, _decodedRange);
        _decodedRange = default;
        int stride = _wave.FrameBytes;
        long offset = _wave.Offset + (long)(first + filled) * stride;
        if (_flac == null && _source!.Position != offset) _source.Position = offset;
        while (filled < count)
        {
            _token.ThrowIfCancellationRequested();
            int frames = Math.Min(_buffer.Length / stride, count - filled);
            var data = _buffer.AsSpan(0, frames * stride);
            if (_flac == null) _source!.ReadExactly(data);
            else _flac.Read(offset, data);
            offset += data.Length;
            for (int i = 0; i < _decoded.Length; i++)
                WaveSamples.Decode(data, _decoded[i].AsSpan(filled, frames), _wave, i, Channels == 1, _token);
            filled += frames;
        }
        _decodedRange = (first, count);
    }

    public void Dispose()
    {
        try { _flac?.Dispose(); }
        finally { _source?.Dispose(); }
    }
}
