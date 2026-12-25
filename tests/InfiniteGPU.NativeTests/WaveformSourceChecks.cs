using System.Buffers.Binary;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Speech;

internal static class WaveformSourceChecks
{
    internal static void Verify()
    {
        int comparisons = 0;
        foreach (var (from, to) in new[] { (16000, 16000), (8000, 16000), (16000, 22050),
            (44100, 16000), (95999, 16000), (48000, 44100) })
        {
            // Basis vectors near overlapping filter windows and 64 KiB read boundaries.
            const int frames = 100003;
            var bytes = AudioChecks.Wave(1, 16, from, 2, [0, 0, 0, 0], frames);
            for (int i = 0; i < frames; i += 251)
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(PcmWave.HeaderSize + 4 * i), (short)(i + 1));
            bytes[^1] = 64;
            var reference = WaveReference.Decode(bytes, to, new(), default);
            foreach (int overlap in new[] { 0, 235 })
            {
                var window = SpeechWindow.Create(1, overlap, to, 320, 400);
                using var token = new CancellationTokenSource();
                using var source = new WaveformSource(new MemoryStream(bytes), to, window.MaximumSamples, new(), token.Token);
                if (source.Length != reference.Length) throw new InvalidDataException("Sample count changed.");
                for (long offset = 0; offset < source.Length; offset += window.Step)
                {
                    if (window.Count(source.Length, offset) == 0) break;
                    var clip = source.Read(window, offset, out int first);
                    var expected = window.Read(reference, offset, out int expectedFirst);
                    if (first != expectedFirst) throw new InvalidDataException("Shifted encoder window.");
                    Equal(clip, expected);
                    comparisons += clip.Length;
                }
                int tail = Math.Min(37, source.Length);
                foreach (int start in new[] { 0, source.Length - tail, source.Length / 3, 1 })
                {
                    Equal(source.Read(start, tail), reference.AsSpan(start, tail));
                    comparisons += tail;
                }
                token.Cancel();
                try { source.Read(0, 1); }
                catch (OperationCanceledException) { continue; }
                throw new InvalidDataException("A cancelled window was read.");
            }
            comparisons += Stereo(from, to);
        }
        Console.WriteLine($"PASS {comparisons} bit-exact resident/streamed mono and stereo values, filter overlap, seeking and cancellation.");
        VerifyLargeSource();
    }

    private static int Stereo(int from, int to)
    {
        const int frames = 5703, count = 251;
        var bytes = AudioChecks.Wave(1, 16, from, 2, [0, 0, 0, 0], frames);
        float[][] expected = new float[2][];
        for (int channel = 0; channel < 2; ++channel)
        {
            var basis = new float[frames];
            for (int i = channel; i < frames; i += 29 + channel)
            {
                short value = (short)(channel == 0 ? i + 1 : -i);
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(PcmWave.HeaderSize + 4 * i + 2 * channel), value);
                basis[i] = value / 32768f;
            }
            expected[channel] = WaveReference.Resample(basis, from, to, default);
        }
        using var source = new WaveformSource(new MemoryStream(bytes), to, count, new(), default, channels: 2);
        int comparisons = 0;
        for (int offset = 0; offset < source.Length; offset += count - 44)
        {
            int live = Math.Min(count, source.Length - offset);
            for (int i = 0; i < 2; i++)
            {
                int channel = (offset + i) & 1;
                Equal(source.Read(offset, live, channel), expected[channel].AsSpan(offset, live));
                comparisons += live;
            }
        }
        return comparisons;
    }

    private static void Equal(ReadOnlySpan<float> actual, ReadOnlySpan<float> expected)
    {
        if (!MemoryMarshal.AsBytes(actual).SequenceEqual(MemoryMarshal.AsBytes(expected)))
            throw new InvalidDataException("Windowing changed resampling taps.");
    }

    private static void VerifyLargeSource()
    {
        const int rate = 16000, from = 8000, size = 2047 << 20;
        var limits = new PipelineRuntimeLimits { MaxAudioMiB = 2047, MaxAudioInputSeconds = int.MaxValue };
        var header = new byte[PcmWave.HeaderSize];
        PcmWave.WriteHeader(header, from, size - header.Length);
        using var stream = new SparseStream(header, size);
        var budget = WaveformBudget.Estimate(size, rate, int.MaxValue, from, rate, windowSamples: rate);
        long initial = GC.GetAllocatedBytesForCurrentThread();
        using var source = new WaveformSource(stream, rate, rate, limits, default);
        source.Read(0, rate);
        source.Read(source.Length - rate, rate);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - initial;
        if (source.Length != size - header.Length || stream.Bytes > 2L * rate + header.Length + 128 ||
            allocated > budget.BufferBytes || stream.Largest > WaveformBudget.ReadBytes)
            throw new InvalidDataException("A bounded waveform read exceeded its live buffer.");
        Console.WriteLine($"PASS sparse 2047 MiB input, {source.Length} samples, first and last windows read " +
            $"{stream.Bytes} B, allocated {allocated} B within {budget.BufferBytes} B.");
    }

    private sealed class SparseStream(byte[] prefix, long length) : Stream
    {
        internal long Bytes { get; private set; }
        internal int Largest { get; private set; }
        public override long Length => length;
        public override long Position { get; set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;

        public override int Read(Span<byte> buffer)
        {
            int read = (int)Math.Min(buffer.Length, Length - Position);
            buffer[..read].Clear();
            if (Position < prefix.Length)
                prefix.AsSpan((int)Position, Math.Min(prefix.Length - (int)Position, read)).CopyTo(buffer);
            Position += read;
            Bytes += read;
            Largest = Math.Max(Largest, read);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => Position = offset + (origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        });
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
