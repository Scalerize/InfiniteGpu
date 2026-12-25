using System.Globalization;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using SkiaSharp;
using static TorchSharp.torch;

internal static class ImageClassificationChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        float[]? channels = null;
        if (args is [_, _, "--expect", .. var values] && values.Length > 0)
        {
            channels = values.Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            args = args[..2];
        }
        if (args.Length == 1) throw new ArgumentException("Expected image-classifiers [picture snapshot [snapshot...] | picture snapshot --expect logits...].");
        long count = Tensor.TotalCount;
        int threads = args.Length == 0 ? 1 : 2;
        set_num_threads(threads);
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-Classification-");
        try
        {
            if (args.Length != 0)
            {
                foreach (var source in args.Skip(1))
                    await VerifyAsync(work, source, args[0], threads, false, ct, channels);
            }
            else
            {
                string input = Path.Combine(work.FullName, "picture.png");
                using var bitmap = new SKBitmap(19, 13);
                for (int y = 0; y < bitmap.Height; ++y)
                for (int x = 0; x < bitmap.Width; ++x)
                    bitmap.SetPixel(x, y, new SKColor((byte)(11 * x), (byte)(13 * y), (byte)(5 * x + 7 * y)));
                using (var file = File.Create(input)) bitmap.Encode(file, SKEncodedImageFormat.Png, 100);
                Action<ImageClassificationFixture, string>[] variants =
                [
                    (f, path) => f.Depthwise(path, response: false),
                    (f, path) => f.Depthwise(path, response: true),
                    (f, path) => f.Depthwise(path, response: true, classifier: false),
                    (f, path) => f.Relative(path, shared: false, absolute: false, localLayers: 2),
                    (f, path) => f.Relative(path, shared: true, absolute: false, localLayers: 0),
                    (f, path) => f.Relative(path, shared: true, absolute: true, localLayers: 2),
                    (f, path) => f.Relative(path, shared: true, absolute: false, localLayers: 0, classifier: false),
                    (f, path) => f.Relative(path, shared: false, absolute: true, localLayers: 1),
                    (f, path) => f.Relative(path, shared: false, absolute: true, localLayers: 0)
                ];
                for (int i = 0; i < variants.Length; ++i)
                {
                    var folder = work.CreateSubdirectory($"snapshot{i}").FullName;
                    variants[i](new ImageClassificationFixture(), folder);
                    ValidateSchema(folder);
                    await VerifyAsync(work, folder, input, threads, true, ct);
                }
            }
        }
        finally { work.Delete(true); }
        Require(Tensor.TotalCount == count, "Image classifiers retained tensors.");
    }

    private static void ValidateSchema(string folder)
    {
        using var root = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "config.json")));
        var tensors = new SafeTensorArchive(folder).Tensors;
        var features = TensorSchema.Bind(root.RootElement, tensors.Where(t =>
            !t.Name.StartsWith("classifier.", StringComparison.Ordinal)).ToArray());
        Require(features.Program.Supports("image-feature-extraction") && !features.Program.Supports("image-classification"),
            "A feature extractor was advertised as a classifier.");
        string suffix = features.Network.DepthwiseImage == null ? ".query.weight" : ".pwconv2.weight";
        try { TensorSchema.Bind(root.RootElement, tensors.Where(t => !t.Name.EndsWith(suffix, StringComparison.Ordinal)).ToArray()); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("A missing classifier layer was accepted.");
    }

    private static async Task VerifyAsync(DirectoryInfo work, string folder, string image, int threads, bool tiny, CancellationToken ct,
        float[]? channels = null)
    {
        using var hub = new HubClient(new RepositoryFixture(folder));
        var policy = new HubReadPolicy();
        var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct, policy);
        var network = bundle.Network!;
        var layout = bundle.Layout!;
        bool classifier = bundle.Supports("image-classification");
        Require(classifier || tiny && bundle.Supports("image-feature-extraction"), "Missing image binding.");
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = tiny ? 3 : 256 };
        string operation = classifier ? "image-classification" : "image-feature-extraction";
        var job = new PipelineJob(bundle.Repository, bundle.Revision, operation, bundle.Bytes, [], [], 1,
            PipelineBundle.Runtime, limits);
        var parameters = new PipelineParameters(job, []);
        var run = work.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        File.Copy(image, Path.Combine(run.FullName, "input.image"));
        var model = run.CreateSubdirectory("model");
        await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, model.FullName, ct);
        var whole = FeatureMatrixOutputChecks.Inline(PipelineRunner.Run(run.FullName, new(threads, parameters), ct), run.FullName);
        var expected = classifier ? Labels(whole) : [];
        var features = classifier ? [] : Features(whole);
        var full = new SafeTensorArchive(model.FullName);
        if (tiny)
        {
            using var scope = NewDisposeScope();
            using var inference = inference_mode();
            using var weights = new ModelWeights(full, ct);
            var context = new StageContext(run.FullName, model.FullName, weights, parameters, limits, ct);
            var reference = new ImageClassificationReference(context).Evaluate(network.PatchImage != null);
            var values = classifier ? expected.OrderBy(e => e.Label, StringComparer.Ordinal).Select(e => e.Score).ToArray() : features;
            Console.WriteLine($"PASS dense reference, max difference {MaxError(reference, values):E4}.");
        }
        var remaining = full.Tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        long total = remaining.Values.Sum(t => t.Length);
        string detail = classifier ? $"top {expected[0].Label} {expected[0].Score:F6}" : $"{features.Length} features";
        Console.WriteLine($"{bundle.Architecture}, {network.Blocks} blocks, {total} B selected, single {whole.Seconds:F3}s, {detail}.");
        model.Delete(true);
        var workspace = network.DepthwiseImage?.Workspace(new FileInfo(image).Length, limits.MaxImagePixels, limits.PrefillChunkTokens)
            ?? network.PatchImage?.Workspace(new FileInfo(image).Length, limits.MaxImagePixels, limits.PrefillChunkTokens)
            ?? PipelinePlanner.EstimateWorkspace(layout, network.Positions, 1, 1, new FileInfo(image).Length);
        var stages = PipelinePlanner.PlaceBlocks(layout, 0, long.MaxValue, network.Blocks, network.Blocks, workspace)
            .Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)).ToArray();
        long downloaded = 0, activation = 0;
        double seconds = 0;
        for (int i = 0; i < stages.Length; i++)
        {
            var range = new LayerRange(stages[i].First, stages[i].Count);
            model.Create();
            await hub.MaterializeAsync(bundle, range, policy, model.FullName, ct);
            var archive = new SafeTensorArchive(model.FullName);
            foreach (var t in archive.Tensors)
            {
                Require(network.Includes(t.Name, range) && (remaining.Remove(t.Name) ||
                    network.BlockFor(t.Name) == PipelineNetwork.Shared), "Repeated or unassigned image tensor.");
                downloaded += t.Length;
            }
            var part = parameters with { Partition = new(stages, i) };
            var result = PipelineRunner.Run(run.FullName, new(threads, part), ct);
            seconds += result.Seconds;
            if (i + 1 == stages.Length)
            {
                Require(remaining.Count == 0, "Missing image tensors.");
                float error = classifier ? Compare(expected, Labels(result)) :
                    MaxError(features, Features(FeatureMatrixOutputChecks.Inline(result, run.FullName)));
                if (classifier && (network.PatchImage != null || network.DepthwiseImage != null))
                    ReadLogits(run.FullName, model.FullName, archive, part, limits, network.PatchImage != null, channels, ct);
                else Require(channels == null, "This network has no logit comparison case.");
                Console.WriteLine($"PASS {stages.Length} stages, {downloaded} B weights, {activation} B activation, " +
                    $"{seconds:F3}s cumulative, max output difference {error:E4}.");
            }
            else
            {
                string output = Path.Combine(run.FullName, "result.bin");
                long bytes = new FileInfo(output).Length;
                long measured = network.DepthwiseImage?.TransferBytes(range.End - 1) ??
                    network.PatchImage?.TransferBytes(range.End - 1) ?? bytes;
                Require(result.Format == "igpa" && bytes > 0 && bytes == measured, "Unexpected image activation.");
                activation += bytes;
                File.Move(output, Path.Combine(run.FullName, "input.activation"), true);
            }
            model.Delete(true);
        }
        run.Delete(true);
    }

    // Compare the unnormalized first channels to published reference vectors when replaying a public example.
    private static void ReadLogits(string run, string model, SafeTensorArchive archive, PipelineParameters parameters,
        PipelineRuntimeLimits limits, bool relative, float[]? channels, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        using var weights = new ModelWeights(archive, ct);
        var context = new StageContext(run, model, weights, parameters, limits, ct);
        using var input = new ActivationStream(context, false);
        var state = input.Read(relative ? 2 : 1)[0];
        input.ExpectEnd();
        Tensor logits;
        if (relative)
        {
            var config = Configuration.Read<VisionConfiguration>(model);
            var prefix = config.PatchImage!.Root;
            if (weights.Has(prefix + "layernorm.weight")) state = weights.Norm(state, prefix + "layernorm", config.LayerNormEps);
            var pooled = config.PatchImage.Stack == null && config.UseMeanPooling
                ? state.narrow(1, 1, state.size(1) - 1).mean([1]) : state.select(1, 0);
            if (weights.Has(prefix + "pooler.layernorm.weight")) pooled = weights.Norm(pooled, prefix + "pooler.layernorm", config.LayerNormEps);
            logits = config.PatchImage.Stack?.TwinHeads == true
                ? (weights.Linear(pooled, "cls_classifier") + weights.Linear(state.select(1, 1), "distillation_classifier")) / 2
                : weights.Linear(pooled, "classifier");
        }
        else logits = new DepthwiseImageEncoder(context, Configuration.Read<DepthwiseImageConfiguration>(model)).Logits(state);
        var values = Neural.Floats(logits);
        Console.WriteLine("First logits " + JsonSerializer.Serialize(values.Take(channels?.Length ?? 3)));
        if (channels == null) return;
        Require(values.Length >= channels.Length, "Missing reference channels.");
        float error = 0;
        for (int i = 0; i < channels.Length; i++) error = Math.Max(error, Math.Abs(values[i] - channels[i]));
        Require(error <= 1e-4f, $"Unexpected reference logits, maximum error {error:E4}.");
        Console.WriteLine($"PASS reference logits, max difference {error:E4}.");
    }

    private static float[] Features(PipelineReply reply) =>
        reply.Json?.Deserialize<float[][]>()?.SelectMany(v => v).ToArray() ?? throw new InvalidDataException("Missing image features.");

    private static float MaxError(float[] expected, float[] actual)
    {
        Require(expected.Length == actual.Length && expected.Length > 0, "Inconsistent image element count.");
        float error = 0;
        for (int i = 0; i < actual.Length; ++i) error = Math.Max(error, Math.Abs(expected[i] - actual[i]));
        Require(error <= 1e-5f, $"Image values changed by {error:E4}.");
        return error;
    }

    private static ScoredLabel[] Labels(PipelineReply reply) =>
        reply.Json?.Deserialize<ScoredLabel[]>(JsonSerializerOptions.Web) is { Length: > 0 } labels ? labels :
            throw new InvalidDataException("Missing image scores.");

    private static float Compare(ScoredLabel[] expected, ScoredLabel[] actual)
    {
        Require(expected.Length == actual.Length, "Inconsistent image score count.");
        float error = 0;
        for (int i = 0; i < actual.Length; ++i)
        {
            Require(expected[i].Label == actual[i].Label, "Classification order changed.");
            error = Math.Max(error, Math.Abs(expected[i].Score - actual[i].Score));
        }
        Require(error <= 1e-5f, $"Classification scores changed by {error:E4}.");
        return error;
    }

    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidDataException(description);
    }
}
