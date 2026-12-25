using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-Axial-");
        try
        {
            if (args is ["--budget", var directory, var header, var length])
                Budget(directory, header, long.Parse(length, System.Globalization.CultureInfo.InvariantCulture));
            else if (args is ["--features", var photo, .. var images] && images.Length > 0)
            {
                foreach (string snapshot in images)
                    await VerifyFeatureRoute(work.CreateSubdirectory(Guid.NewGuid().ToString("N")), snapshot, photo, false, ct);
            }
            else if (args is ["--reference", var pinned, var tensors])
                await PublishedAsync(work, pinned, tensors, ct);
            else if (args is ["--expect", var pictureFile, var modelPath, .. var values] && values.Length > 0)
                await VerifyAsync(work, modelPath, pictureFile, ct, stream: true,
                    channels: values.Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray());
            else if (args is ["--aliases", var aliasImage, .. var ordinary] && ordinary.Length > 0)
            {
                foreach (string snapshot in ordinary)
                {
                    var target = work.CreateSubdirectory(Guid.NewGuid().ToString("N"));
                    string direct = DirectProjections(snapshot, target.CreateSubdirectory("alias"));
                    var a = await VerifyAsync(target.CreateSubdirectory("original"), snapshot, aliasImage, ct, stream: true);
                    var b = await VerifyAsync(target.CreateSubdirectory("direct"), direct, aliasImage, ct, stream: true);
                    Require(JsonElement.DeepEquals(a, b), "Renaming projections changed the output.");
                }
            }
            else if (args is ["--stream", var picture, .. var snapshots] && snapshots.Length > 0)
            {
                foreach (string snapshot in snapshots)
                    await VerifyAsync(work.CreateSubdirectory(Guid.NewGuid().ToString("N")), snapshot, picture, ct, stream: true);
            }
            else if (args is [var input, var source, "--export", var destination])
            {
                if (Directory.Exists(destination)) throw new ArgumentException("Expected a fresh export path.");
                await VerifyAsync(Directory.CreateDirectory(destination), source, input, ct, true);
            }
            else if (args.Length > 1)
            {
                foreach (string snapshot in args.Skip(1))
                    await VerifyAsync(work.CreateSubdirectory(Guid.NewGuid().ToString("N")), snapshot, args[0], ct);
            }
            else if (args.Length == 0) await FixturesAsync(work, ct);
            else throw new ArgumentException("Expected axial-images [--stream | --aliases] [picture snapshot [snapshot...]].");
        }
        finally { work.Delete(true); }
        Require(Tensor.TotalCount == baseline, "Image features retained tensors.");
    }

    private static async Task FixturesAsync(DirectoryInfo work, CancellationToken ct)
    {
        VerifyProjectionBatches();
        string image = Path.Combine(work.FullName, "picture.png");
        using var bitmap = new SKBitmap(19, 13);
        for (int y = 0; y < bitmap.Height; ++y)
        for (int x = 0; x < bitmap.Width; ++x)
            bitmap.SetPixel(x, y, new SKColor((byte)(11 * x), (byte)(13 * y), (byte)(5 * x + 7 * y)));
        using (var file = File.Create(image)) bitmap.Encode(file, SKEncodedImageFormat.Png, 100);
        await VerifyPyramids(work, image, ct);
        await PackedImagesAsync(work, image, ct);
        foreach (bool relative in new[] { false, true })
        {
            var path = work.CreateSubdirectory(relative ? "relative-output" : "depthwise-output");
            string source = path.CreateSubdirectory("source").FullName;
            if (relative) new ImageClassificationFixture().Relative(source, true, false, 0);
            else new ImageClassificationFixture().Depthwise(source, false);
            await VerifyFeatureRoute(path.CreateSubdirectory("features"), source, image, true, ct);
        }
        Action<ImageClassificationFixture, string>[] variants =
        [
            (f, p) => f.RotatedPatches(p, null, 0, true, true),
            (f, p) => f.RotatedPatches(p, [0, 1, -1], 3, false, false),
            (f, p) => f.RotatedPatches(p, [0, 2], 2, true, true),
            (f, p) => f.RotatedPatches(p, [1, 2], 0, false, false),
            (f, p) => f.RotatedPatches(p, [0], 0, false, false),
            (f, p) => f.LearnedPatches(p, ImageFeedForward.Packed, true, 0, false, false),
            (f, p) => f.LearnedPatches(p, ImageFeedForward.Dense, true, 3, false, false),
            (f, p) => f.LearnedPatches(p, ImageFeedForward.Gated, false, 1, true, true),
            (f, p) => f.LearnedPatches(p, ImageFeedForward.Dense, false, 0, true, false),
            (f, p) => f.IntegratedConvolutions(p, null),
            (f, p) => f.IntegratedConvolutions(p, [0, 1, 2]),
            (f, p) => f.IntegratedConvolutions(p, [0, 1]),
            (f, p) => f.IntegratedConvolutions(p, [-2, -1]),
            (f, p) => f.Depthwise(p, false, false, [0]),
            (f, p) => f.Depthwise(p, false, false, [0, 1]),
            (f, p) => f.Depthwise(p, true, false, [0, 1, 2]),
            (f, p) => f.Depthwise(p, true, false, [0, 2]),
            (f, p) => f.AbsolutePatches(p, true, false, false),
            (f, p) => f.AbsolutePatches(p, false, false, true),
            (f, p) => f.AbsolutePatches(p, true, true, true),
            (f, p) => f.AbsolutePatches(p, true, true, true, true),
            (f, p) => f.AbsolutePatches(p, false, true, false),
            (f, p) => f.ResidualGroups(p, false, false, true, [0, 1, -1]),
            (f, p) => f.ResidualGroups(p, false, false, false, [0]),
            (f, p) => f.ResidualGroups(p, true, false, true, [1]),
            (f, p) => f.ResidualGroups(p, true, true, false, null),
            (f, p) => f.WindowedImage(p, true, false, [0, 1, -1]),
            (f, p) => f.WindowedImage(p, true, false, null),
            (f, p) => f.WindowedImage(p, false, false, [0]),
            (f, p) => f.WindowedImage(p, false, false, [1]),
            (f, p) => f.WindowedImage(p, false, true, [0, 1, -1]),
            (f, p) => f.WindowedImage(p, false, true, null)
        ];
        for (int i = 0; i < variants.Length; ++i)
        {
            var path = work.CreateSubdirectory($"snapshot{i}");
            string folder = path.CreateSubdirectory("source").FullName;
            variants[i](new ImageClassificationFixture(), folder);
            RejectInvalid(folder);
            await VerifyAsync(path, folder, image, ct, stream: true);
            await VerifyFeatureRoute(path.CreateSubdirectory("features"), folder, image, true, ct);
        }
    }

    private static void RejectInvalid(string folder)
    {
        var description = JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, "config.json")))!.AsObject();
        var tensors = new SafeTensorArchive(folder).Tensors;
        var model = TensorSchema.Bind(JsonSerializer.SerializeToElement(description), tensors).Network;
        string suffix = model.Windows != null ? "." + model.Windows.Projections.Key + ".weight" :
            model.ResidualImage != null ? ".layer.1.normalization.running_var" :
            model.DepthwiseImage is { } depthwise ? "." + depthwise.Kernels.Project + ".weight" :
            ".attention." + (model.AxialImage?.Projections ?? model.PatchImage!.Stack!.Projections).Query + ".weight";
        Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description),
            tensors.Where(t => !t.Name.EndsWith(suffix, StringComparison.Ordinal)).ToArray()));
        void RejectField(string field, JsonNode value)
        {
            var copy = description.DeepClone().AsObject();
            copy[field] = value;
            Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(copy), tensors));
        }
        RejectField("image_size", new JsonArray(4, -1));
        if (model.PatchImage?.Stack is { } stack)
        {
            RejectField("num_attention_heads", 3);
            RejectField("patch_size", new JsonArray(3, 2));
            RejectField("image_size", new JsonArray(12, 16));
            Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description),
                tensors.Where(t => !t.Name.EndsWith("position_embeddings", StringComparison.Ordinal)).ToArray()));
            if (stack.TwinHeads)
                Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description),
                    tensors.Where(t => t.Name != "distillation_classifier.weight").ToArray()));
        }
        if (model.AxialImage != null)
        {
            RejectField("num_register_tokens", "2");
            RejectField("num_register_tokens", int.MaxValue);
            RejectField("num_attention_heads", 8);
            RejectField("patch_size", 3);
            if (model.AxialImage.Rotary) RejectField("rope_theta", 0);
            else
            {
                Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description), tensors.Where(t =>
                    !t.Name.EndsWith("position_embeddings", StringComparison.Ordinal)).ToArray()));
                RejectField("use_swiglu_ffn", !model.AxialImage.Gated);
            }
        }
        if (model.ResidualImage != null)
        {
            RejectField("embedding_size", 0);
            RejectField("depths", new JsonArray(1, 2));
            RejectField("layer_type", model.ResidualImage.Bottleneck ? "basic" : "bottleneck");
            Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description),
                tensors.Where(t => !t.Name.EndsWith(".shortcut.convolution.weight", StringComparison.Ordinal)).ToArray()));
        }
        if (model.Windows?.Image is { } local)
        {
            RejectField("window_size", 0);
            RejectField("depths", new JsonArray(1, 2));
            RejectField("num_heads", new JsonArray(2, 1));
            RejectField("use_absolute_embeddings", false);
            if (local.Continuous)
            {
                RejectField("pretrained_window_sizes", new JsonArray(1, 0));
                Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description),
                    tensors.Where(t => !t.Name.EndsWith(".continuous_position_bias_mlp.2.weight", StringComparison.Ordinal)).ToArray()));
            }
        }
        if (model.Windows?.Pyramid == true || model.AxialImage?.Backbone == true || model.DepthwiseImage?.OutputBlocks != null ||
            model.ResidualImage?.OutputBlocks != null)
        {
            RejectField("out_indices", new JsonArray(2, 1));
            RejectField("out_indices", new JsonArray(1, 1));
            RejectField("out_features", new JsonArray("missing"));
        }
        if (model.DepthwiseImage?.OutputNorms is { } norms)
        {
            Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description),
                tensors.Where(t => t.Name != norms[^1] + ".weight").ToArray()));
            RejectField("stage_names", new JsonArray("patches", "low", "low"));
        }
    }

    private static async Task<JsonElement> VerifyAsync(DirectoryInfo path, string snapshot, string image, CancellationToken ct,
        bool export = false, bool stream = false, float[]? channels = null)
    {
        using var hub = new HubClient(new RepositoryFixture(snapshot));
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct, policy), policy, ct);
        var layout = bundle.Layout ?? throw new InvalidDataException("Missing image layout.");
        var network = layout.Network;
        var grid = network.AxialImage;
        var convolution = network.DepthwiseImage;
        var patches = network.PatchImage;
        var residual = network.ResidualImage;
        var mobile = network.Mobile;
        if (channels != null && mobile is not ({ Classes: > 0 } or { Mask: not null }))
            throw new InvalidDataException("This reference requires a mobile classifier.");
        var windows = network.Windows;
        bool classifier = grid?.Classifier != null || convolution?.Classes > 0 || patches?.Classes > 0 ||
            residual?.Classes > 0 || mobile?.Classes > 0 || windows?.Image?.Classes > 0;
        string task = classifier ? "image-classification" : mobile?.Mask != null ? "image-segmentation" : "image-feature-extraction";
        Require(bundle.Supports(task) && bundle.Supports("image-feature-extraction") &&
            bundle.Supports("image-classification") == classifier &&
            (grid?.Blocks ?? convolution?.Blocks ?? patches?.Blocks ?? residual?.Blocks ?? mobile?.Blocks ?? windows?.ImageBlocks) == network.Blocks,
            "Invalid image task or block count.");
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = network.Positions };
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 1, PipelineBundle.Runtime, limits);
        var parameters = new PipelineParameters(job, []);
        string Local(string name) => path.CreateSubdirectory(name).FullName;
        void Prepare(string work) => File.Copy(image, Path.Combine(work, "input.image"));
        Prepare(path.FullName);
        var model = path.CreateSubdirectory("model");
        await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, model.FullName, ct);
        var archive = new SafeTensorArchive(model.FullName);
        var all = archive.Tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        if (network.ImageLayout != null)
        {
            var canonical = archive.Tensors.ToArray();
            Require(ReferenceEquals(canonical, network.StageIndex(canonical)), "Transformed a native index twice.");
        }
        if (mobile?.Mask != null)
            Require(!all.Keys.Any(key => key.StartsWith("mobile.head.", StringComparison.Ordinal)),
                "A mask worker received the unused classification projection.");
        if (patches?.Stack != null)
            Require(!all.Keys.Any(key => key.StartsWith(patches.Root + "pooler.", StringComparison.Ordinal) ||
                key.EndsWith(".mask_token", StringComparison.Ordinal)), "A classifier received unused weights.");
        long downloaded = all.Values.Sum(t => t.Length);
        Reject(() => PipelineRunner.Run(path.FullName, new(1, parameters with
        {
            Pipeline = job with { Limits = limits with { MaxImageSide = 1 } }
        }), ct));

        var full = FeatureMatrixOutputChecks.Inline(PipelineRunner.Run(path.FullName, new(1, parameters), ct), path.FullName);
        Expected reference;
        using (var weights = new ModelWeights(archive, ct))
        {
            var context = new StageContext(path.FullName, model.FullName, weights, parameters, limits, ct);
            reference = windows != null ? Windows(context, windows) :
                residual != null ? Residual(context, residual) : mobile != null ? Mobile(context, mobile, channels) :
                patches != null ? AbsolutePatches(context, patches) :
                grid == null ? Depthwise(context, convolution!) : Patches(context, grid);
        }
        float direct = reference.Compare(full, path.FullName);
        File.Delete(Path.Combine(path.FullName, "input.image"));
        model.Delete(true);
        int tile = network.ImageLayout == null ? 3 : 96;
        if (network.ImageLayout == null && (grid != null || patches?.Stack != null))
            tile = Math.Clamp(network.Heads / 2, 1, tile);
        var tiled = limits with { PrefillChunkTokens = tile };
        long input = new FileInfo(image).Length;
        var workspace = grid?.Workspace(tiled.PrefillChunkTokens, input, tiled.SourcePixels)
            ?? patches?.Workspace(input, tiled.SourcePixels, tiled.PrefillChunkTokens, !classifier)
            ?? residual?.Workspace(input, tiled.SourcePixels, !classifier)
            ?? mobile?.Workspace(input, tiled.SourcePixels, task == "image-feature-extraction", tiled.PrefillChunkTokens)
            ?? windows?.ImageWorkspace(input, tiled.SourcePixels, tiled.PrefillChunkTokens, !classifier)
            ?? convolution!.Workspace(input, tiled.SourcePixels, tiled.PrefillChunkTokens);
        var stages = PipelinePlanner.PlaceBlocks(layout, 256L << 20, long.MaxValue, network.Blocks, network.Blocks, workspace)
            .Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)
                { StreamFromBytes = stream ? 1 : 0 }).ToArray();
        Require(stages.Length == network.Blocks, "A feature boundary was skipped.");
        var chain = new OfflineStageChain(job with { Limits = tiled }, [], stages, 1, 1, export, Local, Prepare);
        for (int i = 0; i < stages.Length; i++)
        {
            var range = new LayerRange(stages[i].First, stages[i].Count);
            string folder = Local($"weights-stage-{i}");
            var available = network.ImageLayout != null ? bundle with { Index = null } : bundle;
            await hub.MaterializeAsync(available, range, policy, folder, ct);
            foreach (var t in new SafeTensorArchive(folder).Tensors)
                Require(network.Includes(t.Name, range) && all.Remove(t.Name, out var item) && t.Length == item.Length,
                    "Repeated or unassigned image weight.");
            long previous = chain.ActivationBytes;
            var result = chain.Run(i, folder, export, ct);
            long expected = grid?.TransferBytes(i) ?? patches?.TransferBytes(i) ??
                residual?.TransferBytes(i) ?? mobile?.TransferBytes(i) ?? windows?.ImageTransferBytes(i) ?? convolution!.TransferBytes(i);
            Require(chain.ActivationBytes - previous == expected, "Incorrect image transfer length.");
            if (i + 1 < stages.Length) continue;
            Require(all.Count == 0, "Missing image weights.");
            string directory = Path.Combine(path.FullName, $"stage-{i}-0");
            float error = reference.Compare(FeatureMatrixOutputChecks.Inline(result, directory), directory);
            Console.WriteLine($"PASS {bundle.Architecture}, {task}, stream={stream}, {stages.Length} stages, " +
                $"{downloaded} B weights, {chain.ActivationBytes} B activation, single {full.Seconds:F3}s vs cumulative " +
                $"{chain.Seconds:F3}s, dense errors {direct:E4} and {error:E4}.");
        }
        if (reference.Raster != null) return JsonSerializer.SerializeToElement(reference.Raster.Length);
        return full.Json ?? throw new InvalidDataException("Missing image output.");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
        throw new InvalidDataException("An invalid image model or stage was accepted.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
