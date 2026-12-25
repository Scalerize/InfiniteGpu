using System.Buffers.Binary;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Speech;

internal static class WaveHeaderChecks
{
    internal static void Verify()
    {
        foreach (var (code, expected) in new[] { (0x55, -8), (0xd5, 8), (0x2a, -32256), (0xaa, 32256), (0x00, -5504) })
            Level(6, code, expected);
        foreach (var (code, expected) in new[] { (0x7f, 0), (0xff, 0), (0x00, -32124), (0x80, 32124), (0xfe, 8), (0x7e, -8) })
            Level(7, code, expected);

        byte[] source = AudioChecks.Wave(1, 24, 16000, 1, [0, 0, 64], 2);
        var extended = new byte[source.Length + 24];
        source.AsSpan(0, 36).CopyTo(extended);
        source.AsSpan(36).CopyTo(extended.AsSpan(60));
        BinaryPrimitives.WriteInt32LittleEndian(extended.AsSpan(4), extended.Length - 8);
        extended[16] = 40;
        extended[20] = 254;
        extended[21] = 255;
        extended[36] = 22;
        extended[38] = 16;
        extended[40] = 4;
        new Guid("00000001-0000-0010-8000-00aa00389b71").TryWriteBytes(extended.AsSpan(44));
        if (!WaveHeader.TryRead(extended, extended.Length, out var complete) || complete.Frames != 2 ||
            !WaveHeader.TryRead(new MemoryStream(extended), out var streamed) || streamed != complete ||
            !WaveHeader.TryRead(extended.AsSpan(0, 68), extended.Length, out var bounded) || complete != bounded ||
            WaveHeader.Probe(extended.AsSpan(0, 67), extended.Length, out _) != AudioProbeResult.Incomplete ||
            WaveReference.Decode(extended, 16000, new(), default).Any(item => item != .5f))
            throw new InvalidDataException("A valid extensible PCM header was misread.");
        for (int length = 0; length < complete.Offset; ++length)
        {
            if (WaveHeader.Probe(extended.AsSpan(0, length), extended.Length, out _) != AudioProbeResult.Incomplete ||
                WaveHeader.Probe(extended.AsSpan(0, length), length, out _) != AudioProbeResult.Invalid)
                throw new InvalidDataException("The file length must distinguish a short probe from actual truncation.");
        }
        MetadataBeforeSamples(source);
        foreach (int index in new[] { 4, 28, 32, 36, 38, 40, 44, 58, 64 })
        {
            var damaged = (byte[])extended.Clone();
            damaged[index] ^= 0x40;
            Reject(damaged);
        }
        Reject(AudioChecks.Wave(6, 16, 8000, 1, [0, 0]));
        Reject(AudioChecks.Wave(7, 24, 8000, 1, [0, 0, 0]));
        var doubled = new byte[source.Length + 8 + 6];
        source.CopyTo(doubled, 0);
        BinaryPrimitives.WriteInt32LittleEndian(doubled.AsSpan(4), doubled.Length - 8);
        source.AsSpan(36).CopyTo(doubled.AsSpan(source.Length));
        Reject(doubled);
        Console.WriteLine("PASS G.711 reconstruction, extensible WAVE, partial/complete probes, alignment, GUID and duplicate data rejection.");
    }

    private static void MetadataBeforeSamples(byte[] original)
    {
        const int probe = 16 << 10;
        var metadata = new byte[original.Length + 8 + probe];
        original.AsSpan(0, 36).CopyTo(metadata);
        BinaryPrimitives.WriteInt32LittleEndian(metadata.AsSpan(4), metadata.Length - 8);
        "JUNK"u8.CopyTo(metadata.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(metadata.AsSpan(40), probe);
        original.AsSpan(36).CopyTo(metadata.AsSpan(44 + probe));
        if (WaveHeader.Probe(metadata.AsSpan(0, probe), metadata.Length, out _) != AudioProbeResult.Incomplete)
            throw new InvalidDataException("The admission probe should defer a valid WAVE with long metadata.");
        using var audio = new WaveformSource(new MemoryStream(metadata), 16000, 2, new(), default);
        if (audio.Length != 2 || audio.Read(0, 2).ContainsAnyExcept(.5f))
            throw new InvalidDataException("The worker did not seek through the complete WAVE metadata.");
    }

    private static void Level(int tag, int code, int expected)
    {
        var file = AudioChecks.Wave(tag, 8, 8000, 1, [(byte)code], 1);
        var samples = WaveReference.Decode(file, 8000, new PipelineRuntimeLimits(), default);
        if (samples.Length != 1 || samples[0] * 32768 != expected) throw new InvalidDataException("Invalid G.711 level.");
    }

    private static void Reject(byte[] file)
    {
        if (WaveHeader.Probe(file, file.LongLength, out _) != AudioProbeResult.Invalid ||
            WaveHeader.TryRead(new MemoryStream(file), out _))
            throw new InvalidDataException("Invalid WAVE header was accepted.");
        try { WaveReference.Decode(file, 16000, new(), default); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Worker ignored the WAVE header.");
    }
}
