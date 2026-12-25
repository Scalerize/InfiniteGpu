using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Speech;

internal static class AudioChecks
{
    internal static void Verify()
    {
        VerifyBudget();
        var limits = new PipelineRuntimeLimits();
        float[] Decode(byte[] file) => WaveReference.Decode(file, 16000, limits, CancellationToken.None);
        foreach (int bits in new[] { 8, 16, 24, 32 })
        {
            byte[] half = new byte[bits / 8];
            half[^1] = bits == 8 ? (byte)192 : (byte)64;
            Check(Decode(Wave(1, bits, 16000, 1, half)).All(s => s == .5f));
        }
        Check(Decode(Wave(3, 32, 16000, 1, BitConverter.GetBytes(-.5f))).All(s => s == -.5f));
        Check(Decode(Wave(3, 64, 16000, 1, BitConverter.GetBytes(-.5))).All(s => s == -.5f));
        var stereo = Decode(Wave(1, 16, 48000, 2, [0, 0, 0, 64], 4800));
        Check(stereo.Length == 1600 && stereo[20..^20].All(s => Math.Abs(s - .25) < .0001));
        ExpectInvalid(() => Decode(Wave(3, 32, 16000, 1, BitConverter.GetBytes(float.NaN))));
        ExpectInvalid(() => Decode(Wave(1, 16, 16000, 0, [0, 0])));
        ExpectInvalid(() => Decode(Wave(1, 16, 16000, 1, [0, 1])[..^1]));
        ExpectInvalid(() => Decode(Wave(3, 16, 16000, 1, [0, 0])));
        string path = Path.Combine(Path.GetTempPath(), $"InfiniteGPU-{Guid.NewGuid():N}.wav");
        try
        {
            using (var pcm = new PcmOutput(path, 22050, limits))
            {
                ExpectInvalid(() => pcm.Append([float.PositiveInfinity]));
                pcm.Append([-2, -1, 0, .5f, 1, 2]);
                pcm.Complete();
            }
            byte[] file = File.ReadAllBytes(path);
            Check(BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(24)) == 22050);
            Check(MemoryMarshal.Cast<byte, short>(file.AsSpan(44)).SequenceEqual<short>([-32768, -32768, 0, 16384, 32767, 32767]));
        }
        finally { File.Delete(path); }
        foreach (int hop in new[] { 160, 320, 1280 })
        {
            var windows = SpeechWindows.Create(new PipelineRuntimeLimits { SpeechEncoderWindowSeconds = 2 }, 16000, hop);
            int length = 11 * 16000 + 73;
            float[] ramp = Enumerable.Range(0, length).Select(i => (float)i).ToArray();
            int consumed = 0;
            while (consumed < length)
            {
                var current = windows.Read(ramp, consumed, out int first);
                Check(current.Length <= windows.Frames * hop && first >= 0);
                var actual = current.Slice(first * hop, Math.Min(windows.Step, length - consumed));
                Check(actual.SequenceEqual(ramp.AsSpan(consumed, actual.Length)));
                consumed += actual.Length;
            }
            Check(consumed == length);
        }
        Check(EnglishPronunciation.Convert("1,004.5%") == EnglishPronunciation.Convert("one thousand four point five percent"));
        Check(EnglishPronunciation.Convert("InfiniteGPU").Contains("dʒiː piː juː", StringComparison.Ordinal));
        Check(EnglishPronunciation.Convert("Hello, welcome to the test.") == "həlˈoʊ, wˈɛlkəm tə ðə tˈɛst.");
        Console.WriteLine("PASS PCM 8/16/24/32, float 32/64, stereo resampling, invalid signals, PCM saturation and English pronunciation.");
    }

    internal static void VerifyBudget()
    {
        var limits = new PipelineRuntimeLimits { MaxAudioInputSeconds = 86400 };
        var empty = JsonSerializer.SerializeToElement(new { });
        Check(WaveformBudget.ReadRate(empty, WaveformBudget.SpeechRate) == new WaveformProcessor().SamplingRate);
        Check(WaveformBudget.ReadRate(empty, WaveformBudget.PatchRate) == new AudioPatchSettings().SamplingRate);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var metadata = JsonSerializer.SerializeToElement(new { sampling_rate = 22050 });
        Check(WaveformBudget.ReadRate(metadata, WaveformBudget.SpeechRate) ==
            metadata.Deserialize<WaveformProcessor>(options)!.SamplingRate);
        ExpectInvalid(() => WaveformBudget.ReadRate(JsonSerializer.SerializeToElement(new { sampling_rate = -1 }), 16000));
        const int rate = 16000, fourier = 400, hop = 160, stride = 8, positions = 17;
        int capacity = WaveformBudget.ContextSamples(positions, stride, fourier, hop);
        Check(WaveformBudget.Frames(capacity, fourier, hop) == positions * stride);
        Check(WaveformBudget.Frames(capacity + 1, fourier, hop) == positions * stride + 1);
        foreach (int source in new[] { 8000, 16000, 22050, 44100, 48000, 95999 })
        {
            int frames = checked((int)((long)capacity * source / rate));
            var file = Wave(1, 8, source, 1, [192], frames);
            var size = WaveformBudget.Estimate(file.Length, rate, limits.MaxAudioInputSeconds,
                limits.MinSampleRateHz, limits.MaxSampleRateHz, capacity);
            var samples = WaveReference.Decode(file, rate, limits, default, capacity);
            Check(samples.Length <= size.Samples && samples.Length <= capacity);
            Check(samples[64..^64].All(x => Math.Abs(x - .5) < 1e-4));
            Check(size.BufferBytes >= (frames + samples.Length) * sizeof(float));
            var excess = Wave(1, 8, source, 1, [128], frames + 1);
            ExpectInvalid(() => WaveReference.Decode(excess, rate, limits, default, capacity));
        }
        Console.WriteLine("PASS WAV admission and worker sample boundaries including non-integral ratios.");
    }

    internal static byte[] Wave(int kind, int bits, int rate, int channels, byte[] frame, int count = 160)
    {
        int length = frame.Length * count;
        using var buffer = new MemoryStream(44 + length);
        using var writer = new BinaryWriter(buffer);
        writer.Write("RIFF"u8);
        writer.Write(length + 36);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)kind);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * frame.Length);
        writer.Write((short)frame.Length);
        writer.Write((short)bits);
        writer.Write("data"u8);
        writer.Write(length);
        for (int n = 0; n < count; ++n) writer.Write(frame);
        return buffer.ToArray();
    }

    private static void ExpectInvalid(Action test)
    {
        try { test(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid audio input was accepted.");
    }

    private static void Check(bool success, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(success))] string? test = null)
    {
        if (!success) throw new InvalidOperationException($"Audio check failed: {test}.");
    }
}
