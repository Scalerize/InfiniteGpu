using System.Diagnostics;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Speech;
using TorchSharp;
using static TorchSharp.torch;

internal static class AudioPatchChecks
{
    internal static void Verify(string wav, CancellationToken ct)
    {
        set_num_threads(1);
        long initial = Tensor.TotalCount;
        byte[] source = File.ReadAllBytes(wav);
        var limits = new PipelineRuntimeLimits();
        var samples = WaveReference.Decode(source, 16000, limits, ct);
        var defaults = new AudioPatchSettings();
        var native = WaveReference.Decode(source, defaults.SamplingRate, limits, ct);
        if (samples.Length <= 32000) throw new ArgumentException("Expected a spoken WAV longer than two seconds.");
        var normal = new AudioPatchSettings
        {
            SamplingRate = 16000, Seconds = 1, FrequencyMax = 7600, FeatureSize = 32, HopLength = 160, FftWindowSize = 400
        };
        var first = samples[..11003];
        double maximum = 0;
        int cases = 0;
        foreach (var padding in new[] { "repeatpad", "pad", "repeat" })
            Compare(first, normal with { Padding = padding }, true);
        Compare(samples, normal, true);
        Compare(samples, normal, false);
        Compare(samples, normal with { TopDb = 40 }, true);
        Compare(samples, normal with { FftWindowSize = 401, HopLength = 159, TopDb = 70 }, true);
        Compare(samples[..16000], normal, true);
        Compare(samples[..16001], normal, true);
        Compare(samples[..16160], normal, true);
        Compare(samples, normal with { HopLength = 431 }, true);
        Compare(samples, normal with { FftWindowSize = 401, HopLength = 159 }, true);

        Compare(native, defaults, true, [limits.SpeechFrameTile]);
        Compare(native, defaults, false, [limits.SpeechFrameTile]);
        Time(samples, normal, limits.SpeechFrameTile);
        Time(native, defaults, limits.SpeechFrameTile);

        long shortClip = normal.Workspace(10 * normal.Samples, true, 17);
        long longClip = normal.Workspace(int.MaxValue, true, 17);
        if (shortClip != longClip || longClip >= normal.Workspace(int.MaxValue, true, 48))
            throw new InvalidDataException("A short FFT tile retained a full recording.");
        if (initial != Tensor.TotalCount) throw new InvalidDataException("A spectrogram retained its native buffers.");
        int frames = normal.Frames(samples.Length), required = normal.RequiredFrames(frames);
        if (required != Math.Min(frames, 5 * normal.Frames(normal.Samples)) ||
            (normal with { TopDb = 60 }).RequiredFrames(frames) != frames)
            throw new InvalidDataException("Incorrect frame selection for a fused spectrogram.");
        Invalid(normal with { SamplingRate = int.MaxValue, Seconds = 2 });
        Invalid(normal with { FeatureSize = int.MaxValue });
        Invalid(normal with { HopLength = 0 });
        Invalid(normal with { FftWindowSize = normal.Samples * 2 });
        try { AudioPatchSpectrum.Read(samples, normal, true, 7, new CancellationToken(true)); }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"PASS {cases} tiled STFT comparisons, error {maximum:E4} dB, " +
                $"{required}/{frames} selected frames, 17-frame workspace {longClip} B, invalid descriptors and cancellation.");
            return;
        }
        throw new InvalidDataException("Ignored FFT cancellation.");

        static void Invalid(AudioPatchSettings settings)
        {
            try { settings.Validate(settings.FeatureSize); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid audio preprocessor accepted.");
        }

        void Compare(float[] input, AudioPatchSettings settings, bool fuse, int[]? tiles = null)
        {
            using var scope = NewDisposeScope();
            settings.Validate(settings.FeatureSize);
            var expected = Reference(input, settings, fuse);
            foreach (int tile in tiles ?? [1, 17, int.MaxValue])
            {
                using var pass = NewDisposeScope();
                var actual = AudioPatchSpectrum.Read(input, settings, fuse, tile, ct);
                if (!expected.shape.SequenceEqual(actual.shape)) throw new InvalidDataException("Wrong mel grid.");
                if (ReferenceEquals(input, samples) || ReferenceEquals(input, native))
                {
                    using var reader = new WaveformSource(new MemoryStream(source), settings.SamplingRate,
                        settings.InputWindow(tile), limits, ct);
                    var streamed = AudioPatchSpectrum.Read(reader, settings, fuse, tile, ct);
                    if ((actual - streamed).abs().max().item<float>() != 0f)
                        throw new InvalidDataException("Seeking in the original file changed the selected spectrogram.");
                }
                double error = (expected - actual).abs().max().item<float>();
                if (!(error <= 0.0001))
                    throw new InvalidDataException($"STFT error {error:E4} dB in case {cases}, tile {tile}.");
                maximum = Math.Max(maximum, error);
                ++cases;
            }
        }

        void Time(float[] input, AudioPatchSettings settings, int tile)
        {
            double[] baseline = new double[5], tiled = new double[5];
            for (int i = 0; i < baseline.Length; ++i)
            {
                if (i % 2 == 0) { baseline[i] = Measure(false); tiled[i] = Measure(true); }
                else { tiled[i] = Measure(true); baseline[i] = Measure(false); }
            }
            Array.Sort(baseline);
            Array.Sort(tiled);
            int total = settings.Frames(Math.Max(input.Length, settings.Samples));
            Console.WriteLine($"  {settings.SamplingRate} Hz, {settings.Seconds}s crop, {settings.RequiredFrames(total)}/{total} frames, " +
                $"median of five one-thread runs, full {baseline[2]:F3} ms, tiled {tiled[2]:F3} ms.");

            double Measure(bool stream)
            {
                long started = Stopwatch.GetTimestamp();
                using var output = stream ? AudioPatchSpectrum.Read(input, settings, true, tile, ct) :
                    Reference(input, settings, true);
                return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        }
    }

    // Independent full-length calculation for short, existing test recordings.
    private static Tensor Reference(float[] samples, AudioPatchSettings settings, bool fuse)
    {
        using var scope = NewDisposeScope();
        int length = settings.Samples, fft = settings.FftWindowSize, hop = settings.HopLength;
        if (samples.Length < length)
        {
            var padded = new float[length];
            int count = settings.Padding switch
            {
                "repeatpad" => length / samples.Length, "repeat" => (length - 1) / samples.Length + 1, _ => 1
            };
            for (int i = 0; i < count; ++i)
            {
                int start = i * samples.Length;
                samples.AsSpan(0, Math.Min(samples.Length, length - start)).CopyTo(padded.AsSpan(start));
            }
            samples = padded;
        }
        var audio = tensor(samples);
        if (!fuse) audio = audio.narrow(0, (samples.Length - length) / 2, length);
        var filter = MelFeatures.FilterBank(settings.FeatureSize, fft / 2 + 1, settings.SamplingRate, settings.FrequencyMin,
            settings.FrequencyMax, slaney: !fuse, normalized: !fuse);
        var spectrum = stft(audio, fft, hop, fft, hann_window(fft), center: true,
            pad_mode: PaddingModes.Reflect, normalized: false, onesided: true, return_complex: true);
        var mel = filter.matmul(spectrum.abs().square()).clamp_min_(1e-10).log10().mul_(10).transpose(0, 1);
        if (settings.TopDb is { } ceiling) mel = maximum(mel, mel.max() - ceiling);
        var raster = mel.unsqueeze(0).unsqueeze(0);
        if (!fuse) return raster.MoveToOuterDisposeScope();
        long frames = (length + 2 * (fft / 2) - fft) / hop + 1, delta = mel.size(0) - frames;
        var whole = nn.functional.interpolate(raster, [frames, settings.FeatureSize],
            mode: InterpolationMode.Bilinear, align_corners: false);
        return cat([whole, raster.narrow(2, 0, frames), raster.narrow(2, delta / 2, frames),
            raster.narrow(2, delta, frames)], 1).MoveToOuterDisposeScope();
    }
}
