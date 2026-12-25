using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Speech;

internal static class FlacChecks
{
    internal static void VerifyAlignment()
    {
        Span<byte> block = stackalloc byte[5 * sizeof(int)];
        Span<float> actual = stackalloc float[5];
        for (int bits = 4; bits <= 32; ++bits)
        {
            long amplitude = 1L << (bits - 1);
            long[] basis = [-amplitude, -1, 0, 1, amplitude - 1];
            var wave = FlacHeader.Samples(16000, 1, bits, basis.Length);
            int width = wave.FrameBytes;
            var data = block[..(width * basis.Length)];
            for (int i = 0; i < basis.Length; ++i)
                for (int j = 0; j < width; ++j)
                    data[i * width + j] = (byte)(basis[i] >> (8 * j));
            FlacSamples.Align(data, width, bits);
            WaveSamples.Decode(data, actual, wave, 0, true, default);
            for (int i = 0; i < basis.Length; ++i)
                if (actual[i] != (float)((double)basis[i] / amplitude))
                    throw new InvalidDataException("The FLAC sample sign or scale changed at a non-byte depth.");
        }
        Console.WriteLine("PASS signed FLAC alignment for every bit depth from 4 to 32.");
    }

    internal static void Verify(string wav, string flac)
    {
        byte[] source = File.ReadAllBytes(wav), encoded = File.ReadAllBytes(flac);
        if (!WaveHeader.TryRead(source, source.Length, out var original) ||
            FlacHeader.Probe(encoded, encoded.Length, out var header) != AudioProbeResult.Complete ||
            header.Frames != original.Frames || header.SampleRate != original.SampleRate ||
            header.Channels != original.Channels || !encoded.AsSpan().StartsWith("fLaC"u8))
            throw new InvalidDataException("Expected the same recording as WAV and FLAC.");
        var limits = new PipelineRuntimeLimits { CompressedAudioFrames = header.Frames };
        var unknown = (byte[])encoded.Clone();
        unknown[21] &= 0xf0;
        unknown.AsSpan(22, 4).Clear();
        var tagged = new byte[encoded.Length + 138];
        "ID3"u8.CopyTo(tagged);
        tagged[3] = 4;
        tagged[8] = 1; // Synchsafe size of 128 bytes.
        encoded.CopyTo(tagged, 138);
        if (FlacHeader.Probe(tagged.AsSpan(0, 100), tagged.Length, out _) != AudioProbeResult.Incomplete ||
            FlacHeader.Probe(tagged, tagged.Length, out var before) != AudioProbeResult.Complete || before != header)
            throw new InvalidDataException("A leading ID3 tag changed the recording length.");
        long samples = 0;
        foreach (var input in new[] { encoded, unknown, tagged })
        foreach (int rate in new[] { header.SampleRate, 8000, 44100 })
        {
            var reference = WaveReference.Decode(source, rate, limits, default);
            using var audio = new WaveformSource(new MemoryStream(input), rate, 1539, limits, default);
            if (audio.Length != reference.Length) throw new InvalidDataException("A FLAC stream changed length.");
            void Compare(int offset)
            {
                int count = Math.Min(1539, audio.Length - offset);
                if (!MemoryMarshal.AsBytes(audio.Read(offset, count)).SequenceEqual(
                    MemoryMarshal.AsBytes(reference.AsSpan(offset, count))))
                    throw new InvalidDataException("Lossless audio changed during windowing.");
                samples += count;
            }
            for (int i = 0; i < reference.Length; i += 1103) Compare(i);
            Compare(reference.Length / 3);
            Compare(0);
        }

        void Reject(byte[] data, PipelineRuntimeLimits policy)
        {
            try
            {
                using var file = new WaveformSource(new MemoryStream(data), header.SampleRate, 1, policy, default);
                file.Read(0, 1);
            }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Damaged or unbudgeted recording reached completion.");
        }
        Reject(encoded, new());
        Reject(encoded, limits with { CompressedAudioFrames = header.Frames - 1 });
        Reject(unknown, limits with { CompressedAudioFrames = header.Frames - 1 });
        foreach (var input in new[] { encoded, unknown, source })
            Reject(input, limits with { InputAudioSamples = header.Frames - 1 });
        tagged[9] = 128;
        if (FlacHeader.Probe(tagged, tagged.Length, out _) != AudioProbeResult.Invalid)
            throw new InvalidDataException("A malformed tag size was accepted.");
        Reject(tagged, limits);
        // Clear the optional MD5 before lying about the sample count. Integrity must still use decoded frames.
        foreach (var frames in new[] { header.Frames - 1, header.Frames + 1 })
        {
            var altered = (byte[])encoded.Clone();
            altered.AsSpan(26, 16).Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(altered.AsSpan(22), frames);
            Reject(altered, limits with { CompressedAudioFrames = frames, InputAudioSamples = frames });
        }
        Reject(encoded[..^1], limits);
        foreach (int index in new[] { 4, 26, encoded.Length - 1 })
        {
            var damaged = (byte[])encoded.Clone();
            damaged[index] ^= 1;
            Reject(damaged, limits);
        }
        using var token = new CancellationTokenSource();
        using var cancelled = new WaveformSource(new MemoryStream(encoded), header.SampleRate, 1, limits, token.Token);
        token.Cancel();
        try { cancelled.Read(0, 1); }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"PASS {samples} bit-exact WAV/FLAC values across windows and seeks. Counts, limits, CRC, checksum, cancellation.");
            return;
        }
        throw new InvalidDataException("Cancelled FLAC continued reading.");
    }
}
