using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

/// <summary>Exercise the filter bank and every cut with mathematical impulses, without a recording or WAV files.</summary>
internal static class TemporalEmbeddingChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var path, ..]) throw new ArgumentException("Expected a time-delay embedding checkpoint [export].");
        string? export = args.Length > 1 ? Path.GetFullPath(args[1]) : null;
        if (export != null && (File.Exists(export) || Directory.Exists(export)))
            throw new ArgumentException("The optional sandbox fixture folder must be new.");
        using var hub = new HubClient(new RepositoryFixture(path));
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct), policy, ct);
        var layout = bundle.Layout ?? throw new InvalidDataException("Missing layout.");
        var network = layout.Network;
        var shape = network.TemporalEmbedding ?? throw new InvalidDataException("Expected a time-delay encoder.");
        const string task = "audio-feature-extraction";
        if (!bundle.Supports(task) || bundle.Supports("audio-classification") || !network.IndependentWindows(task))
            throw new InvalidDataException("Incorrect tasks for an embedding extractor.");
        VerifyRenaming(path, network);
        set_num_threads(1);
        CheckMoments();
        var limits = new PipelineRuntimeLimits { SpeechEncoderWindowSeconds = 1, SpeechEncoderOverlapMs = 0 };
        var input = new float[shape.SampleRate + shape.SampleRate / 3 + 19];
        input[0] = 1;
        input[shape.SampleRate / 2] = -0.75f;
        input[shape.SampleRate + 7] = 0.125f;
        input[^1] = -0.25f;
        var scratch = PipelinePlanner.EstimateWorkspace(layout, shape.SampleRate / shape.Hop + 1,
            1, 1, input.Length * sizeof(float));
        var plan = PipelinePlanner.PlaceBlocks(layout, 0, long.MaxValue, network.Blocks, network.Blocks,
            scratch, parallelWindows: true);
        var stages = plan.Select(p => new PipelineStage(p.Range.Start, p.Range.Count,
            p.MemoryBytes, p.DownloadBytes)).ToArray();
        var job = new PipelineJob(RepositoryFixture.Repository, bundle.Revision, task, 0, [], [], 1, PipelineBundle.Runtime, limits);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Temporal-");
        try
        {
            string Local(string name) => Directory.CreateDirectory(Path.Combine(
                name is "stage-0-0" or "weights-stage-0" ? temp.FullName : export ?? temp.FullName, name)).FullName;
            string full = temp.CreateSubdirectory("full").FullName;
            await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, full, ct);
            var baseline = Initial(temp.FullName, full, new(job, []));
            if (baseline.Json is not { } expected || expected.GetArrayLength() != 2 || expected[0].GetArrayLength() != shape.Output ||
                expected[1].GetArrayLength() != shape.Output || JsonElement.DeepEquals(expected[0], expected[1]))
                throw new InvalidDataException("Expected two distinct numerical embeddings.");

            var chain = new OfflineStageChain(job, [], stages, 2, 1, export != null, Local, _ => { });
            var wire = SpeechTransfers.Measure(network, input.Length, limits.SpeechEncoderWindowSeconds, 0, 2)
                ?? throw new InvalidDataException("Missing temporal transfer geometry.");
            var visited = new HashSet<string>();
            PipelineReply? result = null;
            long bytes = 0;
            for (int i = 0; i < stages.Length; i++)
            {
                string folder = Local($"weights-stage-{i}");
                await hub.MaterializeAsync(bundle, plan[i].Range, policy, folder, ct);
                var part = new SafeTensorArchive(folder);
                foreach (var t in part.Tensors)
                {
                    if (!network.Includes(t.Name, plan[i].Range) || !visited.Add(t.Name) ||
                        t.Name.StartsWith(shape.Head + "final.", StringComparison.Ordinal))
                        throw new InvalidDataException("Unexpected weight assignment.");
                    bytes += t.Length;
                }
                long previous = chain.ActivationBytes;
                result = chain.Run(i, folder, true, ct, Initial);
                if (wire[plan[i].Range.End - 1] != chain.ActivationBytes - previous)
                    throw new InvalidDataException("Incorrect temporal transfer size.");
            }
            if (!visited.SetEquals(new SafeTensorArchive(full).Tensors.Select(t => t.Name)) ||
                chain.Branches != 2 || result?.Json is not { } actual)
                throw new InvalidDataException("Missing tensors, windows or output.");
            double error = ProjectionChecks.Difference(expected, actual);
            if (!double.IsFinite(error) || error > 1e-5) throw new InvalidDataException($"Partition error {error}.");
            Console.WriteLine($"PASS {shape.Output} values x 2, {network.Blocks} blocks, {visited.Count} distinct tensors " +
                $"({bytes}B), max error {error:G5}, full={baseline.Seconds:F3}s, split={chain.Seconds:F3}s, " +
                $"activations={chain.ActivationBytes}B.");
        }
        finally { temp.Delete(true); }

        PipelineReply Initial(string work, string model, PipelineParameters parameters)
        {
            using var inference = inference_mode();
            using var scope = NewDisposeScope();
            using var weights = new ModelWeights(new SafeTensorArchive(model), ct);
            var stage = new StageContext(work, model, weights, parameters, limits, ct);
            var config = Configuration.Read<TemporalEmbeddingConfiguration>(model);
            if (config.TemporalEmbedding != shape) throw new InvalidDataException("Worker and server geometry disagree.");
            if (stage.Last) CheckConvolution(weights, config);
            var start = Stopwatch.GetTimestamp();
            var reply = new TemporalEmbeddingModel(stage, config).Process(input);
            if (stage.FrameEnds != null) reply = reply with { Windows = ActivationStream.Split(stage) };
            return reply with { Seconds = Stopwatch.GetElapsedTime(start).TotalSeconds };
        }
    }

    private static void VerifyRenaming(string path, PipelineNetwork model)
    {
        var config = JsonNode.Parse(File.ReadAllBytes(Path.Combine(path, "config.json")))!.AsObject();
        config["model_type"] = "new_name";
        config.Remove("architectures");
        config.Remove("auto_map");
        var tensors = new SafeTensorArchive(path).Tensors.Select(t => t with { Name = "copy." + t.Name }).ToArray();
        var renamed = TensorSchema.Bind(JsonSerializer.SerializeToElement(config), tensors);
        if (renamed.Network.Blocks != model.Blocks ||
            tensors.Any(t => renamed.Network.BlockFor(t.Name) != model.BlockFor(t.Name["copy.".Length..])))
            throw new InvalidDataException("Schema depends on the checkpoint name.");
        using var resolved = JsonDocument.Parse(renamed.ResolvedConfig!);
        if (resolved.RootElement.TryGetProperty("id2label", out _) || resolved.RootElement.TryGetProperty("label2id", out _))
            throw new InvalidDataException("Identity labels were passed to the worker.");
    }

    private static void CheckMoments()
    {
        using var scope = NewDisposeScope();
        var x = tensor(new float[] { 1, 2, 3, 4, 4, 3, 2, 1 }).view(1, 2, 4);
        var alpha = tensor(new float[] { .1f, .2f, .3f, .4f }).view(1, 1, 4);
        var weighted = Neural.Floats(TemporalLayers.Moments(x, alpha, false));
        var sample = Neural.Floats(TemporalLayers.Moments(x, null, true));
        if (weighted.Zip(new[] { 3f, 2f, 1f, 1f }).Any(p => Math.Abs(p.First - p.Second) > 1e-6) ||
            sample.Zip(new[] { 2.5f, 2.5f, MathF.Sqrt(5f / 3), MathF.Sqrt(5f / 3) }).Any(p => Math.Abs(p.First - p.Second) > 1e-6))
            throw new InvalidDataException("Incorrect weighted or unbiased moments.");
    }

    private static void CheckConvolution(ModelWeights weights, TemporalEmbeddingConfiguration config)
    {
        using var scope = NewDisposeScope();
        var shape = config.TemporalEmbedding;
        var features = new TemporalLayers(weights, shape, config.Filter);
        int length = shape.MinimumFrames + 5;
        float[] input = Enumerable.Range(0, length * shape.Features).Select(i => (i % 7 - 3) / 4f).ToArray();
        var actual = Neural.Floats(features.Layer(tensor(input).view(1, shape.Features, length), 0));
        string encoder = shape.Prefix + "encoder.";
        string projection = encoder + (shape.Residual ? "layers.0.conv_layer" : "blocks.0.conv");
        string norm = encoder + (shape.Residual ? "layers.0.bn" : "blocks.2.norm");
        var kernel = weights[projection + ".weight"];
        int taps = (int)kernel.size(2), dilation = config.Filter.Dilations[0], pad = taps / 2 * dilation;
        var matrix = Neural.Floats(kernel.select(0, 0));
        double First(string key) => weights[key].select(0, 0).item<float>();
        double bias = weights.Has(projection + ".bias") ? First(projection + ".bias") : 0;
        double scale = First(norm + ".weight") / Math.Sqrt(First(norm + ".running_var") + 1e-5);
        double error = 0;
        for (int i = 0; i < length; i++)
        {
            double dot = bias;
            for (int c = 0; c < shape.Features; c++)
            for (int t = 0; t < taps; t++)
            {
                int k = i - pad + t * dilation;
                if (shape.Residual && (k < 0 || k >= length)) continue;
                if (k < 0) k = -k;
                if (k >= length) k = 2 * length - 2 - k;
                dot += matrix[c * taps + t] * input[c * length + k];
            }
            double value = dot < 0 ? dot * (shape.Residual ? 0 : .01) : dot;
            value = (value - First(norm + ".running_mean")) * scale + First(norm + ".bias");
            error = Math.Max(error, Math.Abs(value - actual[i]));
        }
        if (!double.IsFinite(error) || error > 1e-4) throw new InvalidDataException($"Temporal reference error {error}.");
        Console.WriteLine($"PASS sample and weighted statistics, scalar convolution reference error {error:G5}.");
    }
}
