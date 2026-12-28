using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using PureFlac;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Expose FLAC as an aligned PCM byte range. Adjacent reads share one decoder.
/// A backward seek starts a fresh pass over the same read-only file.</summary>
internal sealed class FlacSamples : IDisposable
{
    private readonly Stream _stream;
    private readonly CancellationToken _token;
    private readonly byte[] _scratch;
    private FlacStreamDecoder _decoder;
    private long _position;
    private bool _failed, _verified;
    internal WaveHeader Header { get; }

    internal static bool Recognized(Stream source)
    {
        if (source.Length < 4) return false;
        Span<byte> prefix = stackalloc byte[4];
        source.Position = 0;
        source.ReadExactly(prefix);
        return FlacHeader.Recognized(prefix);
    }

    internal FlacSamples(Stream source, byte[] scratch, int targetRate, int contextSamples, PipelineRuntimeLimits limits,
        CancellationToken token)
    {
        _stream = source;
        _scratch = scratch;
        _token = token;
        _decoder = Open();
        try
        {
            int rate = _decoder.SampleRate;
            if (rate < limits.MinSampleRateHz || rate > limits.MaxSampleRateHz ||
                targetRate < limits.MinSampleRateHz || targetRate > limits.MaxSampleRateHz || targetRate <= 0)
                throw new InvalidDataException("Invalid audio sample rate.");
            long bound = Math.Min(limits.CompressedAudioFrames, (long)rate * limits.MaxAudioInputSeconds);
            bound = Math.Min(bound, (long)Math.Min(Array.MaxLength, contextSamples) * rate / targetRate);
            long frames = _decoder.StreamInfo.TotalSamples;
            if (frames == 0)
            {
                // A zero count means unknown. Count and verify without retaining the samples.
                while (Next(_scratch) != 0)
                    if (_decoder.SamplesDecoded > bound) throw new InvalidDataException("FLAC exceeds the sample limit.");
                frames = _decoder.SamplesDecoded;
                _verified = true;
                Restart();
            }
            if (frames <= 0 || frames > bound) throw new InvalidDataException("Invalid or oversized FLAC input.");
            Header = FlacHeader.Samples(rate, _decoder.Channels, _decoder.BitsPerSample, checked((int)frames));
        }
        catch
        {
            _decoder.Dispose();
            throw;
        }
    }

    private FlacStreamDecoder Open()
    {
        _token.ThrowIfCancellationRequested();
        _stream.Position = 0;
        try { return new FlacStreamDecoder(new CheckedReads(_stream, _token)); }
        catch (FlacDecodeException error) { throw new InvalidDataException("Invalid FLAC metadata.", error); }
    }

    private void Restart()
    {
        _decoder.Dispose();
        _decoder = Open();
        _position = 0;
    }

    private int Next(Span<byte> target)
    {
        _token.ThrowIfCancellationRequested();
        try { return _decoder.Read(target); }
        catch (FlacDecodeException error) { throw new InvalidDataException("Invalid FLAC stream.", error); }
    }

    private void Fill(Span<byte> target)
    {
        while (!target.IsEmpty)
        {
            int count = Next(target);
            if (count == 0) throw new InvalidDataException("Truncated FLAC data.");
            target = target[count..];
            _position += count;
        }
    }

    private void Advance(long offset)
    {
        while (offset > _position)
            Fill(_scratch.AsSpan(0, (int)Math.Min(_scratch.Length, offset - _position)));
    }

    internal void Read(long offset, Span<byte> target)
    {
        try
        {
            if (offset < _position) Restart();
            Advance(offset);
            Fill(target);
            Align(target, _decoder.BytesPerSample, _decoder.BitsPerSample);
        }
        catch
        {
            _failed = true;
            throw;
        }
    }

    // FLAC stores signed samples right aligned. WAV is left aligned, unsigned for 8-bit containers.
    internal static void Align(Span<byte> data, int bytes, int bits)
    {
        int shift = 8 * bytes - bits;
        if (bytes == 1)
        {
            for (int i = 0; i < data.Length; ++i) data[i] = (byte)((data[i] << shift) ^ 0x80);
            return;
        }
        if (shift == 0) return;
        for (int start = 0; start < data.Length; start += bytes)
        {
            int carry = 0;
            for (int i = start; i < start + bytes; ++i)
            {
                int word = (data[i] << shift) | carry;
                data[i] = (byte)word;
                carry = word >> 8;
            }
        }
    }

    internal void Abort() => _decoder.Dispose();

    public void Dispose()
    {
        try
        {
            if (_failed || _verified || _token.IsCancellationRequested) return;
            // Some encoders discard the final incomplete frame or use only a crop.
            // End-of-stream is where PureFlac checks total samples and the optional checksum.
            Advance((long)Header.Frames * Header.FrameBytes);
            if (Next(_scratch.AsSpan(0, 1)) != 0) throw new InvalidDataException("FLAC has excess decoded samples.");
            _verified = true;
        }
        finally { _decoder.Dispose(); }
    }

    // Read cancellation covers long metadata blocks, before the first frame is returned.
    private sealed class CheckedReads(Stream source, CancellationToken token) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            return source.Read(buffer, offset, count);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
