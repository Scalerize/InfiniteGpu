using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Exercise the Hub path and protocol through modality, prompt, causal and output boundaries.</summary>
internal static class HybridPipelineChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        set_num_threads(1);
        long before = Tensor.TotalCount;
        if (args is [var path, var task, var input, var tokens, var number, ..])
        {
            await VerifyAsync(path, task, input, int.Parse(tokens), int.Parse(number), ct,
                args.Length > 5 ? args[5] : null);
            return;
        }
        foreach (bool compressed in new[] { false, true })
        {
            var root = Directory.CreateTempSubdirectory("InfiniteGPU-HybridPaths-");
            try
            {
                HybridPipelineFixture.Write(root.FullName, compressed);
                foreach (int count in new[] { 1, 3 })
                {
                    await VerifyAsync(root.FullName, "image-text-to-text", Path.Combine(root.FullName, "input.image"), count, 0, ct);
                    await VerifyAsync(root.FullName, "video-text-to-text", Path.Combine(root.FullName, "input.video"), count, 0, ct);
                    if (args is [var audio])
                    {
                        await VerifyAsync(root.FullName, "automatic-speech-recognition", audio, count, 0, ct);
                        await VerifyAsync(root.FullName, "audio-text-to-text", audio, count, 0, ct);
                    }
                }
            }
            finally { root.Delete(true); }
        }
        if (Tensor.TotalCount != before) throw new InvalidDataException("A hybrid path retained a native tensor.");
    }

    internal static async Task VerifyAsync(string path, string task, string input, int tokens, int stages,
        CancellationToken ct, string? export = null)
    {
        bool fixture = stages == 0;
        var handler = new RepositoryFixture(path);
        using var hub = new HubClient(handler);
        var policy = new HubReadPolicy();
        var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct), policy, ct);
        var bundle = catalog.ForTask(task, tokens);
        var layout = bundle.Layout ?? throw new InvalidDataException("Missing hybrid layout.");
        var network = layout.Network;
        var route = network.Hybrid;
        if (route == null && network.GridPrompt == null && network.PatchPrompt == null)
            throw new InvalidDataException("Missing media path.");
        if (!bundle.Supports(task) || catalog.ForCatalog().ForTask(task, tokens).Layout != layout)
            throw new InvalidDataException("Lost model metadata on the server.");
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = fixture ? 7 : 128 };
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, 0, [], [], tokens, PipelineBundle.Runtime, limits);
        var inputs = new Dictionary<string, JsonElement>
        {
            ["prompt"] = JsonSerializer.SerializeToElement(fixture ? "v1 v8" :
                task == "audio-text-to-text" ? "Describe what you hear." :
                route?.Listening == true ? "Transcribe the audio." : "Describe what you see.")
        };
        var all = new SafeTensorArchive(path);
        var expected = all.Tensors.Where(s => network.Includes(s.Name, new(0, network.Blocks)))
            .Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        if (expected.Count == 0 || expected.Any(name => route?.Visual == true && name.Contains("audio_", StringComparison.Ordinal) ||
                route?.Listening == true && name.Contains("vision_tower", StringComparison.Ordinal)))
            throw new InvalidDataException("The selected task requires unrelated tensors.");
        string kind = task == "video-text-to-text" ? "video" : route?.Listening == true ? "audio" : "image";
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-HybridStage-");
        try
        {
            if (export != null && Directory.Exists(export)) throw new ArgumentException("Expected a fresh export path.");
            var whole = await RunPlan([new(0, network.Blocks)], !fixture, null);
            int n = fixture ? network.Blocks : Math.Clamp(stages, 1, network.Blocks);
            var ranges = Enumerable.Range(0, n).Select(i => new LayerRange(i * network.Blocks / n,
                (i + 1) * network.Blocks / n - i * network.Blocks / n)).ToArray();
            var split = await RunPlan(ranges, true, export);
            if (!whole.Reply.Ok || !split.Reply.Ok || split.Reply.Text != whole.Reply.Text ||
                split.Reply.InputUnits != whole.Reply.InputUnits || split.Reply.OutputUnits != whole.Reply.OutputUnits ||
                split.Reply.InputUnits < 3 || split.Reply.OutputUnits < 1)
                throw new InvalidDataException("The result changed after partitioning or streaming.");
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"PASS {task} packed={route?.Model.Text.Quantized == true || network.PackedRows != null}, {n} stages, {expected.Count} tensors, " +
                $"tokens={whole.Reply.InputUnits}+{split.Reply.OutputUnits} whole={whole.Seconds:F3}s split={split.Seconds:F3}s " +
                $"transfers={split.Activations} bytes weights={split.Bytes} bytes peak={process.PeakWorkingSet64 >> 20}MiB");
            if (!fixture) Console.WriteLine(split.Reply.Text);
        }
        finally { temp.Delete(true); }

        async Task<(PipelineReply Reply, double Seconds, long Activations, long Bytes)> RunPlan(
            LayerRange[] ranges, bool stream, string? save)
        {
            var plan = ranges.Select(r => new PipelineStage(r.Start, r.Count, long.MaxValue, 0)
                { StreamFromBytes = stream ? 1 : 0 }).ToArray();
            var root = save ?? temp.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
            var names = new HashSet<string>(StringComparer.Ordinal);
            int windows = network.IndependentWindows(task) && plan.Length > 2 ? 3 : 1;
            var chain = new OfflineStageChain(job, inputs, plan, windows, fixture ? 1 : 2, save != null,
                name => Directory.CreateDirectory(Path.Combine(root, name)).FullName,
                work => File.Copy(input, Path.Combine(work, "input." + kind)));
            PipelineReply? reply = null;
            long bytes = 0;
            for (int i = 0; i < plan.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var range = ranges[i];
                var model = Directory.CreateDirectory(Path.Combine(root, $"weights-stage-{i}")).FullName;
                var elapsed = Stopwatch.GetTimestamp();
                await hub.MaterializeAsync(bundle, range, policy, model, ct);
                var assigned = new SafeTensorArchive(model);
                foreach (var t in assigned.Tensors)
                {
                    bytes += t.Length;
                    if (!network.Includes(t.Name, range) || !names.Add(t.Name) &&
                        (route == null || !t.Name.StartsWith(route.Model.Text.Tokens, StringComparison.Ordinal)))
                        throw new InvalidDataException($"Wrong or duplicate weight {t.Name}.");
                }
                if (File.Exists(Path.Combine(model, "tokenizer.json")) != network.UsesTokenizer(range))
                    throw new InvalidDataException("Tokenizer is on the wrong worker.");
                if (!fixture) Console.WriteLine($"  [{range.Start}..{range.End}) {assigned.Tensors.Count} tensors, " +
                    $"staged in {Stopwatch.GetElapsedTime(elapsed).TotalSeconds:F2}s");
                reply = chain.Run(i, model, !fixture, ct);
                if (save == null) Directory.Delete(model, true);
            }
            if (!names.SetEquals(expected)) throw new InvalidDataException("The pipeline left some expected weights unassigned.");
            if (fixture && windows > 1 && chain.Branches <= 1)
                throw new InvalidDataException("Expected independent media windows.");
            return (reply!, chain.Seconds, chain.ActivationBytes, bytes);
        }
    }
}
