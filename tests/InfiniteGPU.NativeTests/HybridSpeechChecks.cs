using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

/// <summary>Exercise the entire offline text-to-codec path on numerical fixtures and retain no audio.</summary>
internal static class HybridSpeechChecks
{
    private const int Frames = 5;
    private const string TaskName = "text-to-audio";

    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length > 2) throw new ArgumentException("Expected [marker-checkpoint export].");
        set_num_threads(1);
        long before = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-HybridSpeech-");
        try
        {
            if (args.Length > 0) CheckMarkers(args[0], root.FullName);
            CheckSettings(root.FullName);
            string? export = args.Length > 1 ? Path.GetFullPath(args[1]) : null;
            if (export != null && (File.Exists(export) || Directory.Exists(export)))
                throw new ArgumentException("Expected a fresh sandbox directory.");
            foreach (bool sampled in new[] { false, true })
            {
                var source = root.CreateSubdirectory(sampled ? "sample" : "greedy");
                HybridSpeechFixture.Write(source.FullName, sampled);
                await CheckAsync(source, sampled, sampled ? export : null, ct);
            }
        }
        finally { root.Delete(true); }
        Require(Tensor.TotalCount == before, "A codec stage retained native tensors.");
    }

    private static void CheckSettings(string path)
    {
        var defaults = CodebookSampling.Read(path);
        Require(defaults.Temperature == 0 && defaults.TopK == 0 && defaults.Penalty == 1, "Changed greedy fallback.");
        CodebookSampling Read(string json)
        {
            File.WriteAllText(Path.Combine(path, "generation_config.json"), json);
            return CodebookSampling.Read(path);
        }
        var filtered = Read("""{"audio_top_k":3,"audio_repetition_window":0}""");
        Require(filtered.Temperature == 1 && filtered.TopK == 3 && filtered.Window == 0, "Invalid top-k fallback.");
        Require(Read("""{"audio_temperature":0,"audio_top_k":3}""").Temperature == 0, "Changed explicit zero.");
        try { Read("""{"audio_repetition_penalty":0}"""); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("A zero repetition penalty was accepted.");
    }

    private static void CheckMarkers(string model, string directory)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(model, "config.json")));
        using var tokenizer = new CheckpointTokenizer(model, directory);
        int start = config.RootElement.GetProperty("audio_start_token_id").GetInt32();
        int marker = HybridInference.SpeechMarker(tokenizer, start, null);
        var settings = CodebookSampling.Read(model);
        Console.WriteLine($"PASS checkpoint marker {marker}, temperature {settings.Temperature}, " +
            $"top-k {settings.TopK}, penalty {settings.Penalty}, window {settings.Window}.");
        try { HybridInference.SpeechMarker(tokenizer, start, "unrelated-marker"); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("A mismatched output marker was accepted.");
    }

    private static async Task CheckAsync(DirectoryInfo source, bool sampled, string? export, CancellationToken ct)
    {
        var policy = new HubReadPolicy();
        using var hub = new HubClient(new RepositoryFixture(source.FullName));
        var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct), policy, ct);
        var bundle = catalog.ForTask(TaskName, Frames);
        var network = bundle.Network!;
        var path = network.Hybrid ?? throw new InvalidDataException("Missing hybrid speech path.");
        Require(bundle.Supports(TaskName) && path.Speaking && path.Feedback && network.Blocks == 5 &&
            catalog.ForCatalog().ForTask(TaskName, Frames).Layout == bundle.Layout, "Invalid codec assignment.");
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 2, SpeechFrameTile = 3 };
        var job = new PipelineJob(bundle.Repository, bundle.Revision, TaskName, 0, [], [], Frames, PipelineBundle.Runtime, limits);
        var inputs = new Dictionary<string, JsonElement> { ["text"] = JsonSerializer.SerializeToElement("v6 v7 v8") };
        var expected = new HashSet<string>(bundle.Index!.Where(t => network.Includes(t.Name, new(0, network.Blocks)))
            .Select(t => t.Name), StringComparer.Ordinal);
        Require(!expected.Any(name => name.StartsWith("audio_tokenizer.encoder.", StringComparison.Ordinal)),
            "A generation request selected the unused codec encoder.");
        var boundaries = new Dictionary<int, byte[]>();
        var streamed = await RunPlan([1, 1, 1, 1, 1], true, export);
        await CodebookClusterChecks.VerifyAsync(hub, source, bundle, Frames, inputs["text"].GetString()!, boundaries[1], ct);
        int plans = 1 << (network.Blocks - 1);
        for (int mask = 0; mask < plans - 1; ++mask)
        {
            int previous = 0;
            var lengths = new List<int>();
            for (int i = 1; i <= network.Blocks; ++i)
                if (i == network.Blocks || (mask & 1 << (i - 1)) != 0)
                {
                    lengths.Add(i - previous);
                    previous = i;
                }
            var alternative = await RunPlan(lengths.ToArray(), false, null);
            Require(streamed.Pcm.SequenceEqual(alternative.Pcm), "Partitioning changed the PCM stream.");
        }
        Require(streamed.Codes.Length == Frames * HybridSpeechFixture.Preferred.Length, "Wrong discrete frame count.");
        bool alternate = false;
        for (int i = 0; i < streamed.Codes.Length; ++i)
        {
            int best = HybridSpeechFixture.Preferred[i % HybridSpeechFixture.Preferred.Length];
            alternate |= streamed.Codes[i] != best;
            Require(streamed.Codes[i] == best || sampled && streamed.Codes[i] == best + 1, "Unexpected discrete symbol.");
        }
        Require(alternate == sampled, "The speech sampling policy was ignored.");
        Require(streamed.Latents.Any(x => Math.Abs(x) > .1f) && streamed.Latents.Length == Frames * 2 * 4 &&
            streamed.Latents.All(float.IsFinite), "Invalid pre-spectral activations.");
        Console.WriteLine($"PASS hybrid speech sampled={sampled}, {plans} plans with 1 to 5 stages, {expected.Count} tensors, " +
            $"{streamed.Codes.Length} codes, {boundaries.Count} byte-identical boundaries, {streamed.Pcm.Length} silent WAV bytes.");

        async Task<(byte[] Pcm, int[] Codes, float[] Latents)> RunPlan(int[] counts, bool stream, string? save)
        {
            string root = save ?? source.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
            string Local(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            int first = 0;
            var plan = new PipelineStage[counts.Length];
            for (int i = 0; i < plan.Length; ++i)
            {
                plan[i] = new(first, counts[i], long.MaxValue, 0) { StreamFromBytes = stream ? 1 : 0 };
                first += counts[i];
            }
            var chain = new OfflineStageChain(job, inputs, plan, 1, 1, save != null, Local, _ => { });
            var seen = new HashSet<string>();
            PipelineReply? result = null;
            for (int i = 0; i < plan.Length; ++i)
            {
                string folder = Local($"weights-stage-{i}");
                await hub.MaterializeAsync(bundle, new(plan[i].First, plan[i].Count), policy, folder, ct);
                var archive = new SafeTensorArchive(folder);
                Require(archive.Tensors.All(t => seen.Add(t.Name)), "Repeated speech tensor on a disjoint cut.");
                Require(File.Exists(Path.Combine(folder, "tokenizer.json")) == (i == 0) &&
                    File.Exists(Path.Combine(folder, "generation_config.json")) == (i == 0 && sampled),
                    "A codec stage requested unrelated tokenizer data.");
                result = chain.Run(i, folder, false, ct);
                if (i > 0)
                {
                    var state = await File.ReadAllBytesAsync(Path.Combine(Local($"stage-{i}-0"), "input.activation"), ct);
                    if (!boundaries.TryAdd(plan[i].First, state))
                        Require(boundaries[plan[i].First].SequenceEqual(state), "A codec boundary changed after repartitioning.");
                }
            }
            Require(seen.SetEquals(expected) && result is { Ok: true, Format: "wav", OutputUnits: Frames },
                "Missing codec weights or output frames.");
            string file = Path.Combine(Local($"stage-{plan.Length - 1}-0"), "result.bin");
            byte[] data = await File.ReadAllBytesAsync(file, ct);
            File.Delete(file);
            Require(data.Length == PcmWave.HeaderSize + Frames * 4 * sizeof(short) &&
                PcmWave.ReadRate(data, data.Length) == HybridSpeechFixture.Rate &&
                !data.AsSpan(PcmWave.HeaderSize).ContainsAnyExcept((byte)0), "Expected a silent mathematical fixture.");
            return !stream ? (data, [], []) :
                (data, Read<int>(1, ScalarType.Int32), Read<float>(plan.Length - 1, ScalarType.Float32));

            T[] Read<T>(int index, ScalarType type) where T : unmanaged
            {
                using var scope = NewDisposeScope();
                string weightsPath = Local($"weights-stage-{index}");
                using var weights = new ModelWeights(new SafeTensorArchive(weightsPath), ct);
                var context = new StageContext(Local($"stage-{index}-0"), weightsPath, weights,
                    new(job, inputs, new(plan, index)), limits, ct);
                using var reader = new ActivationStream(context, false);
                var state = reader.Read(1)[0];
                reader.ExpectEnd();
                Require(state.dtype == type, "Wrong discrete or continuous activation type.");
                return MemoryMarshal.Cast<byte, T>(state.bytes).ToArray();
            }
        }
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }
}
