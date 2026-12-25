using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static class SequenceClassifierChecks
{
    private const string ZeroShot = "zero-shot-classification";
    private const string Text = "text-classification";
    private const string Example = "The team won the football match in overtime.";
    private const long MiB = 1 << 20;

    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var path, ..]) throw new ArgumentException("Expected a sequence classifier checkpoint [export].");
        bool attachHead = args.Length > 1 && args[1] == "--relative-fixture";
        int next = attachHead ? 2 : 1;
        string? export = args.Length > next ? Path.GetFullPath(args[next]) : null;
        if (export != null && (File.Exists(export) || Directory.Exists(export)))
            throw new ArgumentException("The optional sandbox fixture folder must be new.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Sequence-");
        try
        {
            if (attachHead)
                path = RelativeClassifierFixture.Attach(path, temp.CreateSubdirectory("relative").FullName);
            using var hub = new HubClient(new RepositoryFixture(path));
            var policy = new HubReadPolicy();
            var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, ct), policy, ct);
            var layout = bundle.Layout?.WithAllocationMargin(15) ?? throw new InvalidDataException("Missing layout.");
            var model = layout.Network;
            if (model.SequenceClassifier == null || !bundle.Supports(ZeroShot) || !bundle.Supports(Text) ||
                bundle.Supports("text2text-generation") || !model.IndependentWindows(ZeroShot))
                throw new InvalidDataException("Incorrect tasks for an inference head.");
            ValidateMetadata(path, model);
            var limits = new PipelineRuntimeLimits { MaxEmbeddingTokens = 64 };
            var stages = Plan(layout, limits, bundle.VocabularyBytes);
            var inputs = new Dictionary<string, JsonElement>
            {
                ["text"] = JsonSerializer.SerializeToElement(Example),
                ["labels"] = JsonSerializer.SerializeToElement(new[] { "sports", "cooking" })
            };
            var pair = new PipelineJob(RepositoryFixture.Repository, bundle.Revision, ZeroShot, 0,
                [], [], 32, PipelineBundle.Runtime, limits);
            var single = pair with { Pipeline = Text };
            var one = new Dictionary<string, JsonElement> { ["text"] = inputs["text"] };
            string Folder(string name) => Directory.CreateDirectory(Path.Combine(export ?? temp.FullName, name)).FullName;
            string Solo(string name) => temp.CreateSubdirectory("single-" + name).FullName;
            string full = Solo("full");
            await hub.MaterializeAsync(bundle, new(0, model.Blocks), policy, full, ct);
            if (model.SequenceClassifier != Configuration.Read<SequenceConfiguration>(full).SequenceClassifier)
                throw new InvalidDataException("Worker and planning geometry disagree.");
            ValidateReference(Solo("reference"), full, new(pair, inputs), limits, ct);
            PipelineReply Baseline(PipelineJob job, Dictionary<string, JsonElement> parameters) =>
                PipelineRunner.RunModel(Solo(job.Pipeline), full, new(job, parameters) { StreamFromBytes = 1 }, limits, 1, ct);
            var comparison = Baseline(pair, inputs);
            var baseline = Baseline(single, one);
            var parallel = new OfflineStageChain(pair, inputs, stages, 2, 1, export != null, Folder, _ => { });
            var ordinary = new OfflineStageChain(single, one, stages, 1, 1, false, Solo, _ => { });
            long transferred = 0;
            var assigned = new HashSet<string>();
            for (int i = 0; i < stages.Length; i++)
            {
                var stage = stages[i];
                var range = new LayerRange(stage.First, stage.Count);
                string part = Folder($"weights-stage-{i}");
                await hub.MaterializeAsync(bundle, range, policy, part, ct);
                var actual = new SafeTensorArchive(part);
                if (File.Exists(Path.Combine(part, "tokenizer.json")) != model.UsesTokenizer(range))
                    throw new InvalidDataException("Tokenizer on an incorrect stage.");
                foreach (var t in actual.Tensors)
                {
                    if (!model.Includes(t.Name, range) || !assigned.Add(t.Name) && model.BlockFor(t.Name) != PipelineNetwork.Shared)
                        throw new InvalidDataException("Foreign or duplicated weight.");
                    transferred += t.Length;
                }
                var answer = parallel.Run(i, part, true, ct);
                var result = ordinary.Run(i, part, false, ct);
                if (i + 1 != stages.Length) continue;
                Verify(ZeroShot, comparison, answer, parallel, 2);
                Verify(Text, baseline, result, ordinary, 1);
            }
            if (!assigned.SetEquals(new SafeTensorArchive(full).Tensors.Select(t => t.Name)))
                throw new InvalidDataException("Incomplete assignment.");
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"PASS {model.Blocks} blocks, {assigned.Count} distinct tensors, {transferred}B transferred, " +
                $"peak {process.PeakWorkingSet64 / MiB} MiB across all local workers.");
        }
        finally { temp.Delete(true); }
    }

    private static void Verify(string task, PipelineReply whole, PipelineReply result, OfflineStageChain chain, int workers)
    {
        if (!whole.Ok || !result.Ok || whole.Json == null || result.Json == null || workers != chain.Branches)
            throw new InvalidDataException("Missing result or input branch.");
        double error = ProjectionChecks.Difference(whole.Json.Value, result.Json.Value);
        if (!double.IsFinite(error) || error > 1e-4) throw new InvalidDataException($"Partition error {error}.");
        Console.WriteLine($"PASS {task} error={error:G5} full={whole.Seconds:F3}s split={chain.Seconds:F3}s " +
            $"branches={workers} activations={chain.ActivationBytes}B {result.Json.Value.GetRawText()}");
    }

    private static PipelineStage[] Plan(PipelineLayout layout, PipelineRuntimeLimits limits, long vocabulary)
    {
        var network = layout.Network;
        var workspace = PipelinePlanner.EstimateWorkspace(layout, limits.MaxEmbeddingTokens, 1, 1, 0);
        for (int i = 0; i < network.Blocks; i++)
            if (network.UsesTokenizer(new(i, 1))) workspace[i] += vocabulary * 16;
        int[] budgets = [420, 388, 432, 392, 400, 384];
        var devices = budgets.Select(m => new PipelineDevice(Guid.NewGuid(), m * MiB,
            64L << 30, 20, 200, 1, false)).ToArray();
        var planner = new DevicePlanner(layout, 256 * MiB, workspace, devices, 0, 0);
        var plan = planner.PlanWithStreaming(0, budgets.Length, budgets.Length, 2);
        var parts = plan.Select(p => new PipelineStage(p.Stage.Range.Start, p.Stage.Range.Count,
            p.Stage.MemoryBytes, p.Stage.DownloadBytes) { StreamFromBytes = p.StreamFromBytes }).ToArray();
        foreach (var part in parts)
            Console.WriteLine($"[{part.First},{part.First + part.Count}) RAM {part.MemoryBytes / (double)MiB:F1} MiB " +
                $"disk {part.DownloadBytes / (double)MiB:F1} MiB, stream from {part.StreamFromBytes}B");
        if (!parts.Any(p => p.First > network.EncoderLayers + 1 && p.First < network.Blocks - 1) ||
            !parts.Any(p => p.First > 0 && p.First <= network.EncoderLayers))
            throw new InvalidDataException("Expected cuts inside both transformer stacks.");
        return parts;
    }

    private static void ValidateMetadata(string path, PipelineNetwork model)
    {
        var config = JsonNode.Parse(File.ReadAllBytes(Path.Combine(path, "config.json")))!.AsObject();
        config["model_type"] = "unfamiliar";
        config.Remove("architectures");
        config.Remove("id2label");
        var tensors = new SafeTensorArchive(path).Tensors.Select(t => t with { Name = "copy." + t.Name }).ToArray();
        CheckpointBinding Bind() => TensorSchema.Bind(JsonSerializer.SerializeToElement(config), tensors);
        var renamed = Bind();
        if (!renamed.Program.Supports(ZeroShot) || renamed.Network.Blocks != model.Blocks ||
            tensors.Any(t => renamed.Network.BlockFor(t.Name) != model.BlockFor(t.Name["copy.".Length..])))
            throw new InvalidDataException("Renaming the checkpoint changed its semantics.");
        config.Remove("label2id");
        var plain = Bind();
        if (!plain.Program.Supports(Text) || plain.Program.Supports(ZeroShot))
            throw new InvalidDataException("Unlabelled classifier incorrectly admitted for inference.");
        tensors = tensors.Where(t => t.Name != "copy." + model.SequenceClassifier!.Head + "dense.weight").ToArray();
        try { Bind(); }
        catch (NotSupportedException e) when (e.Message == TensorProgram.Incomplete)
        {
            Console.WriteLine("PASS renamed classifier, inverse labels, generic classification and incomplete head.");
            return;
        }
        throw new InvalidDataException("Incomplete head was accepted.");
    }

    private static void ValidateReference(string work, string path, PipelineParameters parameters,
        PipelineRuntimeLimits limits, CancellationToken ct)
    {
        set_num_threads(1);
        using var inference = inference_mode();
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(new SafeTensorArchive(path), ct, streamFromBytes: 1);
        var stage = new StageContext(work, path, weights, parameters, limits, ct);
        var config = Configuration.Read<SequenceConfiguration>(path);
        using var tokenizer = new CheckpointTokenizer(path, work);
        var windows = new EncoderInputs(stage, Configuration.Read<EncoderConfiguration>(path), tokenizer);
        var row = windows.Read().First();
        var pair = tokenizer.Encode(Example, true, "This example is sports.").Ids.Select(id => (long)id);
        if (!pair.SequenceEqual(row.Ids)) throw new InvalidDataException("Hypothesis tokenization changed.");
        // One real decoder layer, with and without a KV cache. This verifies causality independently of partitioning.
        IPairedSequenceModel model = config.SequenceClassifier is { RelativeWidth: > 0 }
            ? new T5Transformer(stage, Configuration.Read<T5Configuration>(path) with { NumLayers = 1, NumDecoderLayers = 1 })
            : new SequenceTransformer(stage, config with { EncoderLayers = 1, DecoderLayers = 1 });
        var encoded = model.Encode(model.Embed(row.Ids));
        long[] shifted = [config.DecoderStartTokenId, .. row.Ids.AsSpan(0, 2)];
        var forward = model.Decoder(model.Embed(shifted, false, 0), encoded, 0, null);
        using var memory = new DecoderMemory(1, shifted.Length);
        double error = 0, relative = 0;
        for (int i = 0; i < shifted.Length; i++)
        {
            var step = model.Decoder(model.Embed([shifted[i]], false, i), encoded, i, memory);
            var reference = forward.narrow(1, i, 1);
            double delta = (step - reference).abs().max().item<float>();
            relative = Math.Max(relative, delta / Math.Max(1, reference.abs().max().item<float>()));
            error = Math.Max(error, (model.NormalizeDecoder(step) - model.NormalizeDecoder(reference)).abs().max().item<float>());
        }
        if (!double.IsFinite(error + relative) || error > 1e-4 || relative > 1e-5)
            throw new InvalidDataException($"Causal decoder error {error}, relative hidden error {relative}.");
        Console.WriteLine($"PASS tokenized hypothesis and cached decoder, normalized error {error:G5}, " +
            $"relative hidden error {relative:G5}.");
    }
}
