using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;
using static TorchSharp.torch;

internal static class DepthImageChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-Depth-");
        try
        {
            if (args is [var input, var source]) await VerifyAsync(work, source, input, 96, ct);
            else if (args is [var photograph, var checkpoint, "--tile", var rows])
                await VerifyAsync(work, checkpoint, photograph, int.Parse(rows), ct);
            else if (args is [var picture, var folderName, "--compare-head"])
                await VerifyAsync(work, folderName, picture, 96, ct, compareHead: true);
            else if (args.Length == 0)
            {
                string image = Path.Combine(work.FullName, "picture.png");
                using var bitmap = new SKBitmap(19, 13);
                for (int y = 0; y < bitmap.Height; ++y)
                for (int x = 0; x < bitmap.Width; ++x)
                    bitmap.SetPixel(x, y, new SKColor((byte)(11 * x), (byte)(13 * y), (byte)(5 * x + 7 * y)));
                using (var file = File.Create(image)) bitmap.Encode(file, SKEncodedImageFormat.Png, 100);
                foreach (var projection in new[] { ImageFeedForward.Packed, ImageFeedForward.Gated, ImageFeedForward.Dense })
                {
                    var path = work.CreateSubdirectory(projection.ToString());
                    var folder = path.CreateSubdirectory("repository").FullName;
                    new ImageClassificationFixture().LearnedPatches(folder, projection, projection != ImageFeedForward.Gated,
                        projection == ImageFeedForward.Dense ? 0 : 2, true, false, depth: true);
                    using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "config.json")));
                    var weights = new SafeTensorArchive(folder).Tensors;
                    foreach (var required in new[] { "neck.convs.0.weight", "head.conv2.weight", "backbone.encoder.layer.1.norm1.weight" })
                        Reject(() => TensorSchema.Bind(config.RootElement, weights.Where(w => w.Name != required).ToArray()));
                    await VerifyAsync(path, folder, image, projection == ImageFeedForward.Dense ? 3 : 1,
                        ct, compareHead: true, pixelsLimit: 240);
                }
            }
            else throw new ArgumentException("Expected depth-images [picture snapshot [--compare-head | --tile rows]].");
        }
        finally { work.Delete(true); }
        Require(Tensor.TotalCount == baseline, "Depth estimation retained tensors.");
    }

    private static async Task VerifyAsync(DirectoryInfo path, string snapshot, string image, int tile, CancellationToken ct,
        bool compareHead = false, int? pixelsLimit = null)
    {
        using var hub = new HubClient(new RepositoryFixture(snapshot));
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct, policy), policy, ct);
        var layout = bundle.Layout ?? throw new InvalidDataException("Missing depth layout.");
        var network = layout.Network;
        var depth = network.Depth ?? throw new InvalidDataException("Missing depth geometry.");
        var grid = depth.Backbone ?? throw new InvalidDataException("Missing image backbone.");
        const string task = "depth-estimation";
        Require(bundle.Supports(task) && network.Blocks == grid.Levels[^1] + 2, "Invalid depth layout.");
        using var encoded = SKCodec.Create(image);
        int pixels = checked(encoded.Info.Width * encoded.Info.Height);
        var limits = new PipelineRuntimeLimits { InputPixels = pixels };
        if (pixelsLimit is { } maximum) limits.DepthInputPixels = maximum;
        int budget = Math.Min(limits.DepthInputPixels, limits.MaxImagePixels);
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 1, PipelineBundle.Runtime, limits);
        string Local(string name) => path.CreateSubdirectory(name).FullName;
        void Prepare(string work) => File.Copy(image, Path.Combine(work, "input.image"));
        Prepare(path.FullName);
        string model = Local("model");
        await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, model, ct);
        var weights = new SafeTensorArchive(model).Tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        long downloaded = weights.Values.Sum(t => t.Length);
        Require(!weights.Keys.Any(n => n.Contains("layers.0.residual_layer1", StringComparison.Ordinal)),
            "Unused first residual was transferred.");
        var full = PipelineRunner.Run(path.FullName, new(1, new(job, [])), ct);
        string output = Path.Combine(path.FullName, "result.bin");
        using var reference = SKBitmap.Decode(output);
        Require(full.Format == "png" && reference.Width == encoded.Info.Width && reference.Height == encoded.Info.Height,
            "Unexpected depth raster.");
        new DirectoryInfo(model).Delete(true);
        var tiled = limits with { PrefillChunkTokens = tile };
        long input = new FileInfo(image).Length;
        var workspace = depth.Workspace(network, budget, pixels, input, tile, limits.MaxImageSide);
        var dense = depth.Workspace(network, budget, pixels, input, int.MaxValue, limits.MaxImageSide);
        Require(workspace[1] < dense[1], "The attention tile was ignored.");
        var stages = PipelinePlanner.PlaceBlocks(layout, 256L << 20, long.MaxValue, network.Blocks, network.Blocks, workspace)
            .Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)).ToArray();
        Require(stages.Length == network.Blocks, "A depth layer boundary was skipped.");
        var chain = new OfflineStageChain(job with { Limits = tiled }, [], stages, 1, 1, false, Local, Prepare);
        int actual = 0;
        for (int i = 0; i < stages.Length; i++)
        {
            var range = new LayerRange(stages[i].First, stages[i].Count);
            string folder = Local($"weights-stage-{i}");
            await hub.MaterializeAsync(bundle, range, policy, folder, ct);
            foreach (var t in new SafeTensorArchive(folder).Tensors)
                Require(network.Includes(t.Name, range) && weights.Remove(t.Name, out var item) && t.Length == item.Length,
                    "Repeated or unassigned depth weight.");
            long previous = chain.ActivationBytes;
            var result = chain.Run(i, folder, false, ct);
            string frame = Path.Combine(path.FullName, $"stage-{i}-0", "result.bin");
            if (i == 0)
            {
                using var stream = File.OpenRead(frame);
                stream.Position = 25; // IGPA header, tensor count and Int32[4] descriptor.
                actual = checked(ActivationStream.ReadInteger(stream) * ActivationStream.ReadInteger(stream) * depth.PatchSize * depth.PatchSize);
            }
            Require(actual <= budget && chain.ActivationBytes - previous == depth.TransferBytes(i, actual) &&
                chain.ActivationBytes - previous <= depth.TransferBytes(i, budget), "Incorrect depth feature transfer.");
            if (i + 1 < stages.Length) continue;
            Require(weights.Count == 0 && result.Format == "png", "Incomplete reconstruction.");
            using var raster = SKBitmap.Decode(frame);
            Require(raster.Width == reference.Width && raster.Height == reference.Height, "Inconsistent raster dimensions.");
            int difference = MaxError(raster, reference);
            Require(difference <= 1, $"Depth tile drift of {difference} gray levels.");
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"PASS {grid.FeedForward}, {grid.Registers} registers, {stages.Length} stages, " +
                $"{downloaded} B weights, {chain.ActivationBytes} B activation, {actual} processed pixels, " +
                $"single {full.Seconds:F3}s vs cumulative {chain.Seconds:F3}s, raster difference {difference}, " +
                $"attention workspace {dense[1]} B vs {workspace[1]} B for {tile} rows, " +
                $"peak commit {process.PeakPagedMemorySize64 >> 20} MiB.");
            if (!compareHead) continue;
            // Keep the encoder's activations fixed to isolate the strip boundaries.
            string replay = Local("full-resolution-head");
            File.Copy(Path.Combine(path.FullName, $"stage-{i}-0", "input.activation"), Path.Combine(replay, "input.activation"));
            var unlimited = limits with { PrefillChunkTokens = int.MaxValue };
            var parameters = new PipelineParameters(job with { Limits = unlimited }, [], new(stages, i));
            var whole = PipelineRunner.RunModel(replay, folder, parameters, unlimited, 1, ct);
            using var denseHead = SKBitmap.Decode(Path.Combine(replay, "result.bin"));
            int drift = MaxError(raster, denseHead);
            Require(whole.Format == "png" && drift <= 1, $"Full convolution drift of {drift} gray levels.");
            process.Refresh();
            Console.WriteLine($"PASS dense head {whole.Seconds:F3}s, raster difference {drift}, " +
                $"peak commit with dense head {process.PeakPagedMemorySize64 >> 20} MiB.");
        }
    }

    private static int MaxError(SKBitmap raster, SKBitmap reference)
    {
        int difference = 0;
        for (int y = 0; y < raster.Height; y++)
        for (int x = 0; x < raster.Width; x++)
            difference = Math.Max(difference, Math.Abs(raster.GetPixel(x, y).Red - reference.GetPixel(x, y).Red));
        return difference;
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
        throw new InvalidDataException("Incomplete depth model accepted.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
