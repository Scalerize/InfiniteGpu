using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.DispatchTests;

/// <summary>Exercise admission with different PC capacities, without creating any media or remote jobs.</summary>
internal static class AudioScheduleChecks
{
    private const long MiB = 1L << 20;
    private static readonly PipelineLimits Limits = new()
    {
        RuntimeMiB = 128, AllocationMarginPercent = 0, SpeechFrameTile = 2048,
        MaxActivationMiB = 256, MaxAudioInputSeconds = 4, MaxAudioOutputSeconds = 9,
        SpeechPreprocessingMiB = 0, MinSampleRateHz = 16000, MaxSampleRateHz = 48000
    };

    internal static void Verify()
    {
        var encoder = new CodecEncoderGeometry([
            new("in.", CodecOperation.Input, 2, 64, 7),
            new("small.", CodecOperation.Downsample, 64, 128, 4, Stride: 2),
            new("large.", CodecOperation.Downsample, 128, 128, 8, Stride: 4),
            new("out.", CodecOperation.Output, 128, 32, 7)
        ], 16000, 2, 8, 8, 8, 0, 0, 0, false, false, false, false, true);
        var audio = new PipelineNetwork(PipelineFamily.AudioFeatures, 2, 128, 128, 1, int.MaxValue,
            Hop: encoder.Hop, SampleRate: encoder.SampleRate) { CodecEncoder = encoder };
        var narrow = Place(audio, Limits, 164);
        var broad = Place(audio, Limits, 512);
        if (narrow.MaxWindows != 2 || narrow.Stages.Length < 3 ||
            narrow.ExecutionLimits.SpeechFrameTile >= broad.ExecutionLimits.SpeechFrameTile ||
            broad.ExecutionLimits.SpeechFrameTile != Limits.SpeechFrameTile)
            throw new InvalidDataException("Acoustic tile size did not adapt to advertised capacity.");
        VerifyLargeTransfer(audio);
        VerifyCeiling(audio, narrow);
        VerifyDuration(audio);
        VerifyCompressed(audio);
        VerifySpeechEncoder();
        VerifyReducedStacks();

        var config = new VocoderConfiguration { PriorEncoderNumFlows = 2 };
        var vocoder = new PipelineNetwork(PipelineFamily.Vits, 2, 192, 768, 2, 1024, config.PriorEncoderNumFlows,
            config.Hop, 22050, Vocoder: config.Geometry());
        var local = Place(vocoder, Limits, 512);
        var split = Place(vocoder, Limits, 164);
        VerifyCeiling(vocoder, split);
        var forced = Place(vocoder, Limits, 512, vocoder.Blocks);
        int duration = vocoder.Layers + 1;
        if (local.Stages[^1].First > duration || split.Stages[^1].First <= duration ||
            split.ExecutionLimits.MaxAudioOutputSeconds != Limits.MaxAudioOutputSeconds ||
            forced.Stages.Length != vocoder.Blocks)
            throw new InvalidDataException("Missing vocoder capacity or explicit stage preference.");
        Console.WriteLine($"PASS waveform tiles {broad.ExecutionLimits.SpeechFrameTile}/{narrow.ExecutionLimits.SpeechFrameTile}, " +
            $"vocoder stages {local.Stages.Length}/{split.Stages.Length}/{forced.Stages.Length}, duration, transfer and explicit limits.");
    }

    private static void VerifyReducedStacks()
    {
        // A cut inside a projected stack carries two more tensors than a cut between stacks.
        ZipformerStack Group(int index, int first, int layers, int reduction) =>
            new(index, first, layers, reduction * 512, reduction, 4, 48, 64, 4, 31, 1024, 128, false);
        var shape = new ZipformerGeometry(
            [Group(0, 1, 3, 1), Group(1, 4, 4, 2), Group(2, 8, 12, 2), Group(3, 20, 4, 2)],
            true, 2, 16, 64, 128, 384, 0, 0, 0, 0, ["x"], 0, 0, true, 1);
        var network = new PipelineNetwork(PipelineFamily.Conformer, shape.Head - 1, shape.Width, 1024, 4,
            int.MaxValue, Hop: shape.Hop, SampleRate: ZipformerGeometry.SampleRate) { Zipformer = shape };
        var policy = Limits with { SpeechEncoderWindowSeconds = 1, SpeechEncoderOverlapMs = 0 };
        var source = new WaveHeader(WaveEncoding.Pcm, 1, network.SampleRate, 8, 1, 44, network.SampleRate * 4);
        var baseline = Place(network, policy with { WindowSearchSteps = 0 }, 512, 5, waves: [source]);
        var high = Place(network, policy, 512, 5, waves: [source]);
        var low = Place(network, policy with { MaxActivationMiB = 1 }, 512, 5, waves: [source]);
        var traffic = SpeechTransfers.Measure(network, source.Frames, 1, 0, 2)!;
        int[] Cuts(PipelineSchedule plan) => plan.Stages.SkipLast(1).Select(s => s.First + s.Count - 1).ToArray();
        if (!Cuts(baseline).Any(i => traffic[i] > MiB) || Cuts(low).Any(i => traffic[i] > MiB) ||
            Cuts(high).Sum(i => traffic[i]) >= Cuts(baseline).Sum(i => traffic[i]) ||
            high.Stages.Length != 5 || high.MaxWindows != 2 || low.Stages.Length != 5 || low.MaxWindows != 2)
            throw new InvalidDataException("A cheaper cut between projected stacks was missed.");
        Console.WriteLine($"PASS speech cuts [{string.Join(',', Cuts(baseline))}] to [{string.Join(',', Cuts(high))}], " +
            $"with a 1 MiB ceiling [{string.Join(',', Cuts(low))}].");
        VerifyStreaming(network, policy);
    }

    private static void VerifyStreaming(PipelineNetwork model, PipelineLimits policy)
    {
        var limits = policy with { MaxAudioMiB = 2047, MaxAudioInputSeconds = int.MaxValue,
            MinSampleRateHz = 8000, MaxOutputMiB = 2047 };
        const int frames = 48000 * 400;
        var source = new WaveHeader(WaveEncoding.Pcm, 8, 48000, 32, 32, 44, frames);
        long bytes = source.Offset + (long)source.Frames * source.FrameBytes;
        var plan = Place(model, limits, 512, 5, waves: [source], mediaBytes: bytes);
        if (plan.ExecutionLimits.MaxAudioInputSeconds != 400 || bytes <= 512 * MiB ||
            plan.PeakBytes >= 512 * MiB || plan.Stages.Length != 5)
            throw new InvalidDataException("The scheduler retained the full recording in worker memory.");
        var excess = new WaveHeader(WaveEncoding.Pcm, 1, 8000, 8, 1, 44, (2047 << 20) - 44);
        try { Place(model, limits, 512, 5, waves: [excess], mediaBytes: 2047 * MiB); }
        catch (AdmissionException error) when (error.Status == 422 && error.Message.Contains("sample range", StringComparison.Ordinal))
        {
            Console.WriteLine($"PASS streaming {bytes} B on 512 MiB workers in 5 stages, peak {plan.PeakBytes} B, sample overflow refused.");
            return;
        }
        throw new InvalidDataException("The projected sample count exceeds encoder addressing.");
    }

    private static void VerifySpeechEncoder()
    {
        var decoder = new SpeechEncoderGeometry("model.", true, false, false, 80, 512, 0)
            { Languages = ["en", "fr"], Vocabulary = 128 };
        var model = new PipelineNetwork(PipelineFamily.SpeechEncoder, 4, 384, 1536, 6, 1500, SampleRate: 16000)
            { SpeechEncoder = decoder };
        var dense = decoder.Workspace(model, 0);
        var tiled = decoder.Workspace(model, 0, 256);
        if (dense[0] != tiled[0] || dense[^1] != tiled[^1] || tiled[1] >= dense[1])
            throw new InvalidDataException("A speech attention tile changed the input or decoder workspace.");
        BoundInputs Batch(string language) => new([new() { ["language"] = JsonSerializer.SerializeToElement("fr") },
            new() { ["language"] = JsonSerializer.SerializeToElement(language) }], 0);
        AudioAdmission.ValidateLanguage(model, Batch(" <|EN|> "));
        foreach (var invalid in new[] { "zz", "", "  " })
        {
            try { AudioAdmission.ValidateLanguage(model, Batch(invalid)); }
            catch (AdmissionException error) when (error.Status == 422) { continue; }
            throw new InvalidDataException("An unsupported language was accepted in a speech batch.");
        }
        Console.WriteLine($"PASS language validation and speech encoder workspace {dense[1]} to {tiled[1]} B.");
    }

    private static void VerifyDuration(PipelineNetwork model)
    {
        var shortClip = new WaveHeader(WaveEncoding.Pcm, 1, 16000, 16, 2, 44, 16000);
        var longer = shortClip with { SampleRate = 44100, Frames = 44101 };
        var limit = shortClip with { Frames = Limits.MaxAudioInputSeconds * 16000 };
        if (Place(model, Limits, 512, waves: [shortClip]).ExecutionLimits is not
                { MaxAudioInputSeconds: 1, MinSampleRateHz: 16000, MaxSampleRateHz: 16000, InputAudioSamples: 16000 } ||
            Place(model, Limits, 512, waves: [shortClip, longer]).ExecutionLimits is not
                { MaxAudioInputSeconds: 2, MinSampleRateHz: 16000, MaxSampleRateHz: 44100, InputAudioSamples: 16001 } ||
            Place(model, Limits, 512, waves: [shortClip, default]).ExecutionLimits is not
                { MaxAudioInputSeconds: 4, MinSampleRateHz: 16000, MaxSampleRateHz: 48000, InputAudioSamples: 0 } ||
            AudioAdmission.Measure(model with { SampleRate = 48000 }, [longer], Limits) is not
                { MinSampleRateHz: 44100, MaxSampleRateHz: 48000 } ||
            AudioAdmission.Measure(model with { SampleRate = 0 }, [longer], Limits) is not
                { MinSampleRateHz: 16000, MaxSampleRateHz: 48000, InputAudioSamples: 0 } ||
            AudioAdmission.Measure(model with { SampleRate = 96000 }, [longer], new()) is not
                { MinSampleRateHz: 44100, MaxSampleRateHz: 96000 } ||
            Place(model, Limits, 512, waves: [limit]).ExecutionLimits.MaxAudioInputSeconds != 4 ||
            Limits is not { MaxAudioInputSeconds: 4, MinSampleRateHz: 16000, MaxSampleRateHz: 48000 })
            throw new InvalidDataException("A recording changed another request's duration limit.");
        foreach (var invalid in new[] { limit with { Frames = limit.Frames + 1 },
                     shortClip with { SampleRate = 8000 }, shortClip with { Channels = 3 } })
        {
            try { Place(model, Limits, 512, waves: [default, invalid]); }
            catch (AdmissionException error) when (error.Status == 422) { continue; }
            throw new InvalidDataException("An unsuitable recording was accepted.");
        }
        foreach (int target in new[] { 8000, 96000 })
        {
            try { Place(model with { SampleRate = target }, Limits, 512, waves: [default]); }
            catch (AdmissionException error) when (error.Status == 422 && error.Message.Contains("model's audio sample rate", StringComparison.Ordinal))
            { continue; }
            throw new InvalidDataException("The selected rate would fail at the worker when the upload probe is disabled.");
        }
        Console.WriteLine("PASS per-batch audio durations 1/2/4 s, truncated probe fallback, rate and channel checks.");
    }

    private static void VerifyCompressed(PipelineNetwork model)
    {
        // Only STREAMINFO. 54,400 mono frames at 16 kHz, independent of the encoded byte length.
        var prefix = new byte[42];
        Convert.FromHexString("664C6143800000220480048000000000000003E800F00000D480").CopyTo(prefix, 0);
        const int bytes = 4096;
        if (FlacHeader.Probe(prefix, bytes, out var wave) != AudioProbeResult.Complete ||
            wave is not { Frames: 54400, SampleRate: 16000, Bits: 16, Channels: 1 } ||
            FlacHeader.Probe(prefix.AsSpan(0, 41), bytes, out _) != AudioProbeResult.Incomplete ||
            FlacHeader.Probe(prefix, 42, out _) != AudioProbeResult.Invalid)
            throw new InvalidDataException("A short FLAC probe changed sample geometry.");
        var budget = WaveformBudget.Estimate(bytes, 16000, 4, 16000, 16000, windowSamples: 1024, compressedFrames: wave.Frames);
        if (budget.Samples != wave.Frames || budget.BufferBytes < FlacHeader.DecoderBufferBytes + 1024 * sizeof(float))
            throw new InvalidDataException("The scheduler used compressed bytes to bound the number of decoded frames.");
        var actual = Place(model, Limits, 512, waves: [wave], mediaBytes: bytes, compressedFrames: wave.Frames);
        var unknown = Place(model, Limits, 512, waves: [wave with { Frames = 0 }], mediaBytes: bytes,
            compressedFrames: Array.MaxLength);
        if (actual.ExecutionLimits is not { CompressedAudioFrames: 54400, MaxAudioInputSeconds: 4, InputAudioSamples: 54400 } ||
            unknown.ExecutionLimits.InputAudioSamples != 0 ||
            unknown.ExecutionLimits.MaxAudioInputSeconds != Limits.MaxAudioInputSeconds ||
            unknown.ExecutionLimits.CompressedAudioFrames != Array.MaxLength)
            throw new InvalidDataException("The worker lost the compressed audio reservation.");
        Console.WriteLine("PASS FLAC frame bounds independent of file size, including a missing sample count.");
    }

    private static void VerifyCeiling(PipelineNetwork model, PipelineSchedule narrow)
    {
        var capped = Place(model, Limits, 512, ceiling: 164);
        if (capped.Stages.Length != narrow.Stages.Length ||
            capped.ExecutionLimits.SpeechFrameTile != narrow.ExecutionLimits.SpeechFrameTile ||
            capped.PeakBytes > 164 * MiB)
            throw new InvalidDataException("A large worker ignored the explicit per-stage memory cap.");
        try { Place(model, Limits, 512, ceiling: Limits.RuntimeMiB); }
        catch (AdmissionException error) when (error.Status == 422 && error.Message.Contains("memory limit", StringComparison.Ordinal))
        { return; }
        throw new InvalidDataException("The selected model cannot fit in a runtime-only stage.");
    }

    private static PipelineSchedule Place(PipelineNetwork model, PipelineLimits policy, long capacity,
        int? requested = null, long ceiling = 0, WaveHeader[]? waves = null, long mediaBytes = 128000, int compressedFrames = 0)
    {
        bool voice = model.Family == PipelineFamily.Vits;
        string task = voice ? "text-to-audio" : "audio-feature-extraction";
        var layout = new PipelineLayout(model, Enumerable.Repeat(new BlockFootprint(6 * MiB, 6 * MiB), model.Blocks).ToArray(),
            default, 1024);
        var bundle = new PipelineBundle("local/fixture", new string('a', 40), task, "", "", [])
            { Network = model, Layout = layout };
        if (model.Zipformer is { } shape)
        {
            var layers = shape.Stacks.SelectMany(g => Enumerable.Range(0, g.Layers).Select(i => $"{g.LayerPrefix}{i}.weight"));
            var tensors = layers.Prepend("encoder_embed.weight").Append("encoder.out_norm.scale")
                .Select((name, i) => new WeightSlice(name, "model", i * 6 * MiB, 6 * MiB, "F32", [6 * MiB / sizeof(float)]))
                .ToArray();
            bundle = (bundle with { Program = new TensorProgram("test", [task]) }).MeasurePaths(tensors, 1024);
        }
        var definition = new TemplateDefinition("huggingface", bundle.Repository, [], [], bundle.Revision, task,
            WorkerCount: 2, Partitioning: requested == null && ceiling == 0 ? null :
                new PartitioningOptionsDto
                {
                    Enabled = true, RequestedStageCount = requested ?? 0, MicroBatchCount = 2,
                    TargetStageMemoryBytes = ceiling * MiB
                });
        var row = new Dictionary<string, JsonElement> { [voice ? "text" : "audio"] = JsonSerializer.SerializeToElement("test") };
        var inputs = new BoundInputs([row], voice ? 0 : mediaBytes)
            { Waves = waves ?? [], CompressedAudioFrames = compressedFrames };
        PipelineDevice Pc() => new(Guid.NewGuid(), capacity * MiB, 1L << 34, 20, 200, 8, true);
        var plan = PipelineSchedule.Create(definition, inputs, bundle, policy, [Pc(), Pc()]);
        if (plan.PeakBytes > capacity * MiB || plan.ExecutionLimits.PrefillChunkTokens != policy.PrefillChunkTokens)
            throw new InvalidDataException("The selected tile exceeds the device or changed the text prefill policy.");
        return plan;
    }

    private static void VerifyLargeTransfer(PipelineNetwork model)
    {
        var limits = Limits with { MaxActivationMiB = 1 };
        var local = Place(model, limits, 512);
        if (local.Stages.Length != 1 || local.MaxWindows != 1)
            throw new InvalidDataException("A redundant oversized activation was scheduled.");
        try { Place(model, limits, 164); }
        catch (AdmissionException e) when (e.Status == 422 && e.Message.Contains("MaxActivationMiB", StringComparison.Ordinal))
        { return; }
        throw new InvalidDataException("The whole encoder does not fit the smaller worker.");
    }
}
