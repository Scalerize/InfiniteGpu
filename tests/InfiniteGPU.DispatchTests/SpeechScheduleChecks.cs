using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.DispatchTests;

/// <summary>Plan real offline speech weights with the same admission and transfer limits as the API.</summary>
internal static class SpeechScheduleChecks
{
    internal static async Task RunAsync(string[] args)
    {
        if (args is not [var path, var source, ..])
            throw new ArgumentException("Expected checkpoint audio [activationMiB capacityMiB stages newPlanPath task seconds overlapMs language maxTokens tile].");
        var checkpoint = new DirectoryInfo(path);
        string repository = RepositoryFixture.Repository + "/" + checkpoint.Name;
        using var hub = new HubClient(new RepositoryFixture(checkpoint.Parent!.FullName));
        var metadata = await hub.InspectAsync(repository, RepositoryFixture.Revision, default);
        var catalog = await hub.MeasureAsync(metadata, new(), default);
        string task = args.Length > 6 ? args[6] : "audio-feature-extraction";
        int Option(int index, int fallback) => args.Length > index ? int.Parse(args[index]) : fallback;
        int maxTokens = Option(10, 32);
        var bundle = catalog.ForCatalog().ForTask(task, maxTokens);
        var model = bundle.Network!;
        int maximum = Option(2, 1), capacity = Option(3, 512), requested = Option(4, 5);
        int seconds = Option(7, 1), overlap = Option(8, 0);
        var policy = new PipelineLimits { SpeechEncoderWindowSeconds = seconds, SpeechEncoderOverlapMs = overlap };
        policy.PrefillChunkTokens = Option(11, policy.PrefillChunkTokens);
        var definition = new TemplateDefinition("huggingface", repository, [], [], bundle.Revision, task, maxTokens,
            WorkerCount: 2, Partitioning: new PartitioningOptionsDto
                { Enabled = true, RequestedStageCount = requested, MicroBatchCount = 2 });
        await using var upload = File.OpenRead(source);
        var header = new byte[Math.Min(upload.Length, policy.MediaProbeKiB << 10)];
        await upload.ReadExactlyAsync(header);
        bool compressed = FlacHeader.Recognized(header);
        var probe = compressed ? FlacHeader.Probe(header, upload.Length, out var wave)
            : WaveHeader.Probe(header, upload.Length, out wave);
        if (probe != AudioProbeResult.Complete || wave.Frames == 0)
            throw new InvalidDataException("This transfer comparison needs a WAV or FLAC header with a frame count.");
        var row = new Dictionary<string, JsonElement> { ["audio"] = JsonSerializer.SerializeToElement("test") };
        if (args.Length > 9 && args[9] != "-") row["language"] = JsonSerializer.SerializeToElement(args[9]);
        var inputs = new BoundInputs([row], upload.Length)
            { Waves = [wave], CompressedAudioFrames = compressed ? wave.Frames : 0 };
        PipelineDevice Pc() => new(Guid.NewGuid(), (long)capacity << 20, 1L << 34, 20, 200, 8, true);
        PipelineDevice[] pcs = [Pc(), Pc()];
        var samples = checked((int)WaveformBudget.Resampled(wave.Frames, wave.SampleRate, model.SampleRate));
        var exact = SpeechTransfers.Measure(model, samples, seconds, overlap, 2) ??
            throw new InvalidDataException("This checkpoint is not a windowed speech encoder.");

        PipelineSchedule Place(int limit)
        {
            var plan = PipelineSchedule.Create(definition, inputs, bundle, policy with { MaxActivationMiB = limit }, pcs);
            var limits = plan.ExecutionLimits;
            int live = SpeechWindow.ForInput(model, seconds, overlap, limits.SpeechFrameTile);
            var input = WaveformBudget.Estimate(upload.Length, model.SampleRate, limits.MaxAudioInputSeconds,
                limits.MinSampleRateHz, limits.MaxSampleRateHz, limits.AudioSampleLimit, live, limits.CompressedAudioFrames);
            var wire = SpeechTransfers.Measure(model, input.Samples, seconds, overlap, 2)!;
            int[] edges = plan.Stages.SkipLast(1).Select(s => s.First + s.Count - 1).ToArray();
            if (input.Samples != samples || edges.Any(i => wire[i] != exact[i] || wire[i] > (long)limit << 20) ||
                plan.PeakBytes > (long)capacity << 20)
                throw new InvalidDataException("A planned cut exceeds the worker or transfer budget.");
            Console.WriteLine($"PASS {limit}MiB, {plan.Stages.Length} stages, edges=[{string.Join(',', edges)}], " +
                $"reserved=[{string.Join(',', edges.Select(i => wire[i]))}], atExactDuration=[{string.Join(',', edges.Select(i => exact[i]))}], " +
                $"peak={plan.PeakBytes}B, sample buffer={input.BufferBytes}B, tile={limits.PrefillChunkTokens}");
            return plan;
        }

        Console.WriteLine($"Runtime {policy.RuntimeMiB}MiB + {policy.AllocationMarginPercent}%, " +
            $"two workers at {capacity}MiB, {samples} samples at {model.SampleRate}Hz, windows={seconds}s, overlap={overlap}ms.");
        Place(policy.MaxActivationMiB);
        var chosen = Place(maximum);
        if (args.Length < 6) return;
        var job = new PipelineJob(repository, bundle.Revision, task, 0, [], [], maxTokens, PipelineBundle.Runtime, chosen.ExecutionLimits);
        row.Remove("audio");
        var request = new PipelineParameters(job, row, new(chosen.Stages, MaxWindows: chosen.MaxWindows));
        await using var file = new FileStream(args[5], FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(file, request, JsonSerializerOptions.Web);
    }
}
