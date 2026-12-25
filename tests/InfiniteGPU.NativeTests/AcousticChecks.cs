using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;

/// <summary>Replay real repository ranges offline, including cuts inside reduced stacks and ordered window joins.</summary>
internal static class AcousticChecks
{
    internal static async Task<PipelineReply> RunAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var path, var wave, ..])
            throw new ArgumentException("Expected checkpoint wave [language stages threads seconds windows task export overlapMs maxTokens tile] or checkpoint wave --schedule plan [export referencePlan [--parallel]]. Use - for metadata only.");
        var checkpoint = new DirectoryInfo(path);
        string folder = checkpoint.Parent?.FullName ?? throw new ArgumentException("Expected a checkpoint directory.");
        using var hub = new HubClient(new RepositoryFixture(folder));
        var policy = new HubReadPolicy();
        string repository = RepositoryFixture.Repository + "/" + checkpoint.Name;
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(repository, RepositoryFixture.Revision, ct), policy, ct);
        var schedule = args is [_, _, "--schedule", var planFile, ..]
            ? await AcousticSchedule.LoadAsync(planFile, repository, bundle.Revision, ct) : null;
        var comparison = schedule != null && args.Length > 5
            ? await AcousticSchedule.LoadAsync(args[5], repository, bundle.Revision, ct) : null;
        string task = schedule?.Job.Pipeline ?? (args.Length > 7 ? args[7] :
            wave == "-" ? "audio-feature-extraction" : "automatic-speech-recognition");
        int Option(int index, int fallback) => schedule == null && args.Length > index ? int.Parse(args[index]) : fallback;
        int maxTokens = schedule?.Job.MaxNewTokens ?? Option(10, 32);
        var catalog = bundle.ForCatalog().ForTask(task, maxTokens);
        bundle = bundle.ForTask(task, maxTokens);
        var layout = bundle.Layout ?? throw new InvalidDataException("Missing layout.");
        var network = layout.Network;
        if (!network.HasSpeechOutputs || catalog.Layout != layout || catalog.Network != network)
            throw new InvalidDataException("Expected a windowed speech encoder.");
        if (network.Spectrogram != null) SpectrogramChecks.Verify(path, network, bundle.Index!);
        if (wave == "-") return new();
        int output = schedule == null ? 8 : 4;
        string? export = args.Length > output && args[output] != "-" ? Path.GetFullPath(args[output]) : null;
        if (export != null && (File.Exists(export) || Directory.Exists(export)))
            throw new ArgumentException("The optional sandbox fixture folder must be new.");
        if (!bundle.Supports(task) || !network.IndependentWindows(task)) throw new InvalidDataException(TensorProgram.WrongTask);
        int stages = Option(3, Math.Min(5, network.Blocks)), threads = Option(4, 1), seconds = Option(5, 2), windows = Option(6, 2);
        var limits = new PipelineRuntimeLimits { SpeechEncoderWindowSeconds = seconds };
        if (args.Length > 9) limits.SpeechEncoderOverlapMs = Option(9, limits.SpeechEncoderOverlapMs);
        if (args.Length > 11) limits.PrefillChunkTokens = Option(11, limits.PrefillChunkTokens);
        if (schedule != null)
        {
            limits = schedule.Job.Limits!;
            seconds = limits.SpeechEncoderWindowSeconds;
            windows = schedule.Windows;
            stages = schedule.Stages.Length;
            if (comparison != null && (comparison.Job.Pipeline != task ||
                comparison.Job.MaxNewTokens != maxTokens || schedule.Language != comparison.Language ||
                comparison.Job.Limits!.SpeechEncoderWindowSeconds != seconds ||
                comparison.Job.Limits.SpeechEncoderOverlapMs != limits.SpeechEncoderOverlapMs))
                throw new InvalidDataException("A reference plan must use the same task and window settings.");
        }
        var audio = await File.ReadAllBytesAsync(wave, ct);
        int samples;
        if (FlacHeader.Recognized(audio))
        {
            if (FlacHeader.Probe(audio, audio.Length, out var decoded) != AudioProbeResult.Complete || decoded.Frames == 0)
                throw new InvalidDataException("This transfer comparison needs the FLAC frame count.");
            if (schedule == null) limits = limits with { CompressedAudioFrames = decoded.Frames };
            samples = WaveformSource.CheckLength(decoded, network.SampleRate, limits, Array.MaxLength);
        }
        else samples = WaveReference.Decode(audio, network.SampleRate, limits, ct).Length;
        var job = schedule?.Job ?? new PipelineJob(repository, bundle.Revision, task, 0, [], [], maxTokens, PipelineBundle.Runtime, limits);
        var inputs = new Dictionary<string, JsonElement>();
        if (schedule?.Language is { } language) inputs["language"] = JsonSerializer.SerializeToElement(language);
        if (schedule == null && args.Length > 2 && args[2] != "-") inputs["language"] = JsonSerializer.SerializeToElement(args[2]);
        double duration = samples / (double)network.SampleRate;
        int live = SpeechWindow.ForInput(network, seconds, limits.SpeechEncoderOverlapMs, limits.SpeechFrameTile);
        var storage = WaveformBudget.Estimate(audio.LongLength, network.SampleRate, limits.MaxAudioInputSeconds,
            limits.MinSampleRateHz, limits.MaxSampleRateHz, limits.AudioSampleLimit, live, limits.CompressedAudioFrames);
        int frames = network.SpeechEncoder != null || network.Spectrogram != null ? network.Positions :
            checked((int)Math.Min((long)seconds * network.SampleRate / network.Hop + 1,
                2L + (storage.Samples - 1) / network.Hop));
        var scratch = network.Spectrogram?.Workspace(network, limits.PrefillChunkTokens) ??
            network.SpeechEncoder?.Workspace(network, live > 0 ? 0 : audio.LongLength, limits.PrefillChunkTokens) ??
            PipelinePlanner.EstimateWorkspace(layout, frames, 1, 1, live > 0 ? 0 : audio.LongLength);
        scratch[0] = checked(scratch[0] + storage.BufferBytes);
        if (task == "audio-feature-extraction") scratch[^1] = checked(scratch[^1] + FeatureMatrixFile.WorkspaceBytes);
        var plan = schedule?.Stages ?? PipelinePlanner.PlaceBlocks(layout, 0, long.MaxValue, stages, stages, scratch, parallelWindows: windows > 1 && stages > 2)
            .Select(p => new PipelineStage(p.Range.Start, p.Range.Count, p.MemoryBytes, p.DownloadBytes)).ToArray();
        Console.WriteLine($"{bundle.Architecture} {network.Blocks} blocks, {duration:F3}s audio, {threads} threads per worker.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Acoustic-");
        try
        {
            string Local(string name)
            {
                string folder = name is "weights-full" or "single" || name.StartsWith("ref-", StringComparison.Ordinal) ||
                    name.StartsWith("weights-ref-", StringComparison.Ordinal) ? temp.FullName : export ?? temp.FullName;
                return Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
            }
            async Task<string> Materialize(string name, LayerRange range)
            {
                string source = Local("weights-" + name);
                await hub.MaterializeAsync(bundle, range, policy, source, ct);
                var actual = new SafeTensorArchive(source);
                var expected = bundle.Index!.Where(t => network.Includes(t.Name, range)).ToArray();
                if (expected.Length != actual.Tensors.Count || expected.Any(t => !actual.Contains(t.Name)) ||
                    network.Zipformer != null && File.Exists(Path.Combine(source, "tokens.json")) != network.UsesTokenizer(range))
                    throw new InvalidDataException("The staged checkpoint has missing or unassigned tensors or tokens.");
                if (network.Zipformer != null && task == "audio-feature-extraction" &&
                    actual.Tensors.Any(t => t.Name.StartsWith("decoder.") || t.Name.StartsWith("joiner.") || t.Name == "lang_dec.weight"))
                    throw new InvalidDataException("An unused transducer head was transferred.");
                if (network.Spectrogram != null && task != "audio-classification" &&
                    actual.Tensors.Any(t => t.Name.StartsWith("classifier.")))
                    throw new InvalidDataException("An unused spectrogram classifier was transferred.");
                if (network.SpeechEncoder != null)
                {
                    if (File.Exists(Path.Combine(source, "tokenizer.json")) != network.UsesTokenizer(range) ||
                        task != "automatic-speech-recognition" && actual.Tensors.Any(t => t.Name.Contains("decoder.")) ||
                        task != "audio-classification" && actual.Tensors.Any(t => t.Name.StartsWith("classifier.")))
                        throw new InvalidDataException("An unused speech output head was transferred.");
                }
                bool ctc = File.Exists(Path.Combine(source, "vocab.json")) || File.Exists(Path.Combine(source, "tokenizer.json"));
                if (network.Waveform != null && (ctc != network.UsesTokenizer(range) ||
                    task != "automatic-speech-recognition" && actual.Tensors.Any(t => t.Name.StartsWith("lm_head.")) ||
                    task != "audio-classification" && actual.Tensors.Any(t => t.Name.StartsWith("classifier."))))
                    throw new InvalidDataException("An unused waveform head was transferred.");
                long weightBytes = expected.Sum(t => t.Length);
                var measured = name.StartsWith("ref-", StringComparison.Ordinal) ? comparison : schedule;
                string budget = measured == null
                    ? $"workspace={scratch[range.Start..range.End].Max()}B"
                    : $"reservation={measured.Stages.Single(s => s.First == range.Start).MemoryBytes}B";
                Console.WriteLine($"  {name} [{range.Start},{range.End}) weights={weightBytes}B {budget}");
                return source;
            }

            int width = network.Zipformer?.Width ?? network.Width;
            async Task<FeatureMatrixFile?> Features(PipelineReply reply, string source)
            {
                if (reply.Format != "json") return null;
                await using var file = File.OpenRead(Path.Combine(source, "result.bin"));
                var result = await FeatureMatrixFile.InspectAsync(file, (long)limits.MaxOutputMiB << 20, ct);
                if (task != "audio-feature-extraction" || width != result.Width || reply.Json != null)
                    throw new InvalidDataException("Invalid feature file.");
                return result;
            }

            PipelineReply baseline;
            FeatureMatrixFile? reference;
            if (comparison != null)
            {
                var other = await comparison.ExecuteAsync(network, inputs, audio, samples, threads, false, true,
                    name => Local("ref-" + name), (name, range) => Materialize("ref-" + name, range), ct);
                baseline = other.Reply;
                reference = await Features(baseline, Local($"ref-stage-{comparison.Stages.Length - 1}-0"));
                Console.WriteLine($"  reference {comparison.Stages.Length} stages, {other.Chain.Seconds:F3}s, " +
                    $"wire={other.Chain.ActivationBytes}B, one branch at a time");
            }
            else
            {
                var full = await Materialize("full", new(0, network.Blocks));
                string directory = Local("single");
                await File.WriteAllBytesAsync(Path.Combine(directory, "input.audio"), audio, ct);
                var cold = PipelineRunner.RunModel(directory, full, new(job, inputs), limits, threads, ct);
                var coldFeatures = await Features(cold, directory);
                baseline = PipelineRunner.RunModel(directory, full, new(job, inputs), limits, threads, ct);
                reference = await Features(baseline, directory);
                Console.WriteLine($"  full cold={cold.Seconds:F3}s warm={baseline.Seconds:F3}s");
                if (!cold.Ok || coldFeatures != reference || cold.Text != baseline.Text ||
                    cold.Json?.GetRawText() != baseline.Json?.GetRawText())
                    throw new InvalidDataException("Repeated local inference produced different output.");
            }
            if (task == "audio-feature-extraction" && reference == null && (baseline.Json is not { } vectors ||
                vectors.GetArrayLength() < 1 || vectors[0].GetArrayLength() != width))
                throw new InvalidDataException("Invalid feature geometry.");
            if (reference.HasValue)
                Console.WriteLine($"  feature file {reference.Value.Rows} x {width}, {reference.Value.Bytes} JSON bytes");
            var selected = schedule ?? new AcousticSchedule(job, plan, plan.Length > 2 ? windows : 1);
            bool serial = comparison != null && !args.Skip(6).Contains("--parallel", StringComparer.Ordinal);
            var (result, chain) = await selected.ExecuteAsync(network, inputs, audio, samples, threads,
                export != null, serial, Local, Materialize, ct);
            int branches = chain.Branches;
            double secondsTotal = chain.Seconds;
            if (!baseline.Ok || result is not { Ok: true } || baseline.Text != result.Text ||
                reference != await Features(result, Local($"stage-{plan.Length - 1}-0")) ||
                baseline.OutputUnits != result.OutputUnits)
                throw new InvalidDataException("The two schedules produced different results.");
            double error = selected.ScoreError(comparison, baseline.Json, result.Json);
            string precision = error == 0 ? "exact output" : $"max score error {error:G6}";
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"PASS {task} {precision}, {stages} stages x {branches} branches, total={secondsTotal:F3}s " +
                $"wall/audio={secondsTotal / duration:F3} process peak={process.PeakWorkingSet64 >> 20}MiB units={result.OutputUnits} " +
                $"predicted and actual wire={chain.ActivationBytes}B");
            if (result.Text != null) Console.WriteLine(result.Text);
            if (task == "audio-classification") Console.WriteLine(result.Json?.GetRawText());
            return result;
        }
        finally { temp.Delete(true); }
    }
}
