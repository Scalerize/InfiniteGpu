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

internal static class PatchDetectionChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length != 0 && args.Length != 2 && !(args.Length == 21 && args[2] == "--expect"))
            throw new ArgumentException("Expected patch-detectors [image snapshot [--expect nine-logits nine-coordinates]].");
        long count = Tensor.TotalCount;
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-PatchDetector-");
        try
        {
            if (args.Length != 0)
            {
                var values = args.Skip(3).Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                await CompareAsync(work, args[0], args[1], values, ct);
            }
            else
            {
                VerifyResize();
                await FixtureAsync(work, null, """{"size":{"height":6,"width":10}}""", ct);
                await FixtureAsync(work, "interpolation.mid_position_embeddings",
                    """{"size":{"shortest_edge":8,"longest_edge":14}}""", ct);
                await FixtureAsync(work, "mid_position_embeddings", """{"do_resize":false}""", ct);
            }
        }
        finally { work.Delete(true); }
        if (Tensor.TotalCount != count) throw new InvalidDataException("A patch detector retained tensors.");
    }

    private static void VerifyResize()
    {
        static PatchDetectionResize Policy(string version) => PatchDetectionResize.FromModel(
            JsonSerializer.SerializeToElement(new { transformers_version = version }), 800, 1333, 16);
        var old = Policy("4.19.0.dev0");
        var grid = Policy("4.37.1");
        var current = Policy("4.42.0");
        var size = JsonSerializer.SerializeToElement(new { size = new { shortest_edge = 512, longest_edge = 1333 } });
        var fit = JsonSerializer.SerializeToElement(new { size = new { max_height = 720, max_width = 1280 } });
        if (old.WithProcessor(size).Resolve(480, 640, 16000000, 1536) != (512, 682) ||
            current.WithProcessor(size).Resolve(480, 640, 16000000, 1536) != (512, 672) ||
            grid.Resolve(70, 2100, 16000000, 1536) != (32, 1312) ||
            current.Resolve(70, 2100, 16000000, 1536) != (32, 1328) ||
            current.WithProcessor(fit).Resolve(480, 640, 16000000, 1536) != (720, 960))
            throw new InvalidDataException("Mismatched detector resize convention.");
        foreach (var resize in new[] { old, grid, current })
        for (int height = 37; height < 400; height += 13)
        for (int width = 32; width < 960; width += 17)
        {
            var actual = resize.Resolve(height, width, 16000000, 1536);
            if ((long)actual.Height * actual.Width > resize.PixelBound(16000000, 1536))
                throw new InvalidDataException("Resize exceeds the planner's pixel bound.");
        }
        Console.WriteLine("PASS detector aspect ratios, fixed dimensions and bounded grids.");
    }

    private static async Task FixtureAsync(DirectoryInfo root, string? positions, string processor, CancellationToken ct)
    {
        var work = root.CreateSubdirectory(positions ?? "direct");
        string input = Path.Combine(work.FullName, "picture.png");
        using (var picture = new SKBitmap(19, 13))
        using (var file = File.Create(input))
        {
            for (int y = 0; y < picture.Height; ++y)
            for (int x = 0; x < picture.Width; ++x)
                picture.SetPixel(x, y, new SKColor((byte)(11 * x), (byte)(13 * y), (byte)(5 * x + 7 * y)));
            picture.Encode(file, SKEncodedImageFormat.Png, 100);
        }
        string model = work.CreateSubdirectory("snapshot").FullName;
        new ImageClassificationFixture().Detector(model, positions);
        await File.WriteAllTextAsync(Path.Combine(model, "preprocessor_config.json"), processor, ct);
        using var description = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(model, "config.json"), ct));
        var tensors = new SafeTensorArchive(model).Tensors;
        Reject(tensors.Where(t => t.Name != "class_labels_classifier.layers.1.weight").ToArray());
        Reject(tensors.Select(t => t.Name.EndsWith(".position_embeddings", StringComparison.Ordinal)
            ? t with { Dimensions = [1, 17, 8] } : t).ToArray());
        if (positions != null)
            Reject(tensors.Select(t => t.Name.EndsWith(positions, StringComparison.Ordinal)
                ? t with { Dimensions = [1, 1, 19, 8] } : t).ToArray());
        await CompareAsync(work, input, model, null, ct);
        await TransferAudit.VerifyAsync(model, 5, [], ct);

        void Reject(WeightSlice[] weights)
        {
            try { TensorSchema.Bind(description.RootElement, weights); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("An incomplete detector was accepted.");
        }
    }

    private static async Task CompareAsync(DirectoryInfo root, string image, string snapshot, float[]? channels, CancellationToken ct)
    {
        using var hub = new HubClient(new RepositoryFixture(snapshot));
        var policy = new HubReadPolicy();
        var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct, policy);
        var layout = bundle.Layout!;
        var model = layout.Network.PatchDetection ?? throw new InvalidDataException("Missing query geometry.");
        if (!bundle.Supports("object-detection") || bundle.Supports("image-classification") ||
            layout.Shared != default || model != bundle.ForCatalog().Network!.PatchDetection)
            throw new InvalidDataException("Wrong object detection signature or shared weights.");
        bool synthetic = channels == null;
        int threads = synthetic ? 1 : 2;
        var limits = new PipelineRuntimeLimits
        {
            DetectionScoreThreshold = synthetic ? 0 : .5,
            MaxImagePixels = synthetic ? 512 : 16000000,
            MaxImageSide = synthetic ? 32 : 1536
        };
        var job = new PipelineJob(bundle.Repository, bundle.Revision, "object-detection", bundle.Bytes, [], [], 1,
            PipelineBundle.Runtime, limits);
        var directory = root.CreateSubdirectory("worker");
        File.Copy(image, Path.Combine(directory.FullName, "input.image"));
        var folder = directory.CreateSubdirectory("model");
        await hub.MaterializeAsync(bundle, new(0, model.Blocks), policy, folder.FullName, ct);
        var full = PipelineRunner.Run(directory.FullName, new(threads, new(job, [])), ct);
        var expected = full.Json ?? throw new InvalidDataException("Missing detections.");
        if (synthetic && expected.GetArrayLength() != model.Queries)
            throw new InvalidDataException("Detection queries were discarded.");
        if (channels != null) CompareChannels(directory.FullName, folder.FullName, job, channels);
        folder.Delete(true);

        int tile = synthetic ? 3 : limits.PrefillChunkTokens;
        job = job with { Limits = limits with { PrefillChunkTokens = tile } };
        var workspace = model.Workspace(new FileInfo(image).Length, limits.MaxImagePixels, limits.MaxImageSide, tile);
        var stages = PipelinePlanner.PlaceBlocks(layout, 0, long.MaxValue, model.Blocks, model.Blocks, workspace)
            .Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)
                { StreamFromBytes = synthetic ? 1 : 0 }).ToArray();
        long bytes = 0, transfers = 0;
        double seconds = 0;
        for (int i = 0; i < stages.Length; i++)
        {
            folder.Create();
            // A worker can refresh the original shard headers independently of the catalog.
            var available = i == 1 && model.Positions != null ? bundle with { Index = null } : bundle;
            await hub.MaterializeAsync(available, new(i, 1), policy, folder.FullName, ct);
            long assigned = new SafeTensorArchive(folder.FullName).Tensors.Sum(t => t.Length);
            if (assigned == 0 || assigned != layout.Blocks[i].Transfer)
                throw new InvalidDataException("Mismatched detector weight ownership.");
            bytes += assigned;
            var reply = PipelineRunner.Run(directory.FullName, new(threads, new(job, [], new(stages, i))), ct);
            seconds += reply.Seconds;
            if (i + 1 == stages.Length) CompareDetections(expected, reply.Json!.Value);
            else
            {
                string output = Path.Combine(directory.FullName, "result.bin");
                long length = new FileInfo(output).Length;
                if (reply.Format != "igpa" || length < 1 ||
                    length > model.TransferBytes(i, limits.MaxImagePixels, limits.MaxImageSide))
                    throw new InvalidDataException("Detector transfer exceeds its budget.");
                transfers += length;
                File.Move(output, Path.Combine(directory.FullName, "input.activation"), true);
            }
            folder.Delete(true);
        }
        Console.WriteLine($"PASS {expected.GetArrayLength()} objects, {stages.Length} stages, {bytes} B weights, " +
            $"{transfers} B activation, {full.Seconds:F3}s single and {seconds:F3}s staged.");
    }

    private static void CompareDetections(JsonElement expected, JsonElement actual)
    {
        if (actual.GetArrayLength() != expected.GetArrayLength())
            throw new InvalidDataException("Detection count changed.");
        for (int i = 0; i < expected.GetArrayLength(); i++)
        {
            var a = expected[i];
            var b = actual[i];
            if (a.GetProperty("label").GetString() != b.GetProperty("label").GetString() ||
                a.GetProperty("box").GetRawText() != b.GetProperty("box").GetRawText() ||
                Math.Abs(a.GetProperty("score").GetDouble() - b.GetProperty("score").GetDouble()) > 1e-5)
                throw new InvalidDataException("Detector outputs changed across a stage boundary.");
        }
    }

    private static void CompareChannels(string directory, string folder, PipelineJob job, float[] expected)
    {
        using var guard = inference_mode();
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(new SafeTensorArchive(folder), default);
        var stage = new StageContext(directory, folder, weights, new(job, []), job.Limits!, default);
        var detector = new PatchDetector(stage, Configuration.Read<PatchDetectionConfiguration>(folder));
        var (extent, queries) = detector.Encode();
        var (scores, boxes) = detector.Predict(queries);
        float[] Slice(Tensor x) => Neural.Floats(x.narrow(1, 0, 3).narrow(2, 0, 3));
        float[] values = [.. Slice(scores), .. Slice(boxes)];
        Console.WriteLine($"Detector patch grid {extent[2].item<int>()}x{extent[3].item<int>()}, " +
            $"first logits and coordinates {JsonSerializer.Serialize(values)}.");
        if (expected.Length == 0) return;
        float error = values.Zip(expected, (a, b) => Math.Abs(a - b)).Max();
        if (!float.IsFinite(error) || error > 1e-4f) throw new InvalidDataException($"Reference error {error:E4}.");
        Console.WriteLine($"PASS detector reference, maximum absolute error {error:E4}.");
    }
}
