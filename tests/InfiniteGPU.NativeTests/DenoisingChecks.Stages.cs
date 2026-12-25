using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using SkiaSharp;

internal static partial class DenoisingChecks
{
    private const long MiB = 1L << 20;

    private sealed record Resources(int RuntimeMiB, int VocabularyExpansion, int AllocationMarginPercent, int VideoCodecMiB);

    private static async Task ExportAsync(string snapshot, string source, string destination, bool stream,
        string? settings, CancellationToken ct)
    {
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new ArgumentException("Expected a new recording directory.");
        bool image = source != "-";
        string task = image ? "image-to-video" : "text-to-video";
        using var hub = new HubClient(new RepositoryFixture(snapshot));
        var policy = new HubReadPolicy();
        var full = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct),
            policy, ct);
        var bundle = full.ForTask(task, 32);
        var layout = bundle.Layout!;
        var network = layout.Network;
        var path = network.Denoising ?? throw new InvalidDataException("Expected a layered diffusion transformer.");
        if (!bundle.Supports(task) || network.TextConditionOnly == image || network.Blocks != path.TextLayers + 2 + path.Decoder!.Blocks ||
            network.Blocks != layout.Blocks.Length || path.Denoise != network.Blocks - path.Decoder.Blocks - 1)
            throw new InvalidDataException("Incompatible video architecture or task.");
        var limits = new PipelineRuntimeLimits
        {
            DiffusionSteps = 3, DiffusionGuidance = 3, DiffusionSeed = 1234, DiffusionTextLength = 32,
            DiffusionVideoWidth = 96, DiffusionVideoHeight = 64, DiffusionVideoFrames = 9,
            PrefillChunkTokens = stream ? 3 : 256
        };
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 32, PipelineBundle.Runtime, limits);
        var prompt = JsonSerializer.SerializeToElement("A quiet forest in winter.");
        var inputs = new Dictionary<string, JsonElement> { ["prompt"] = prompt };
        var size = new RenderExtent(limits.DiffusionVideoWidth, limits.DiffusionVideoHeight,
            limits.DiffusionVideoFrames, limits.DiffusionTextLength, image);
        var dimensions = image ? SKBitmap.DecodeBounds(source) : default;
        long sourceBytes = image ? new FileInfo(source).Length : 0;
        var workspace = layout.Diffusion!.Estimate(size, sourceBytes, limits.PrefillChunkTokens,
            checked(dimensions.Width * dimensions.Height));
        // A reduced codec reservation exercises the streaming fallback on the small test hosts.
        var resources = settings == null ? new Resources(256, 16, 15, 128)
            : JsonSerializer.Deserialize<JsonElement>(await File.ReadAllBytesAsync(settings, ct))
                .GetProperty("TaskLimits").GetProperty("Pipelines").Deserialize<Resources>()
                ?? throw new InvalidDataException("Missing planning settings.");
        var peak = workspace.PeakBytes.ToArray();
        peak[0] += checked(resources.VocabularyExpansion * bundle.VocabularyBytes);
        peak[^1] += checked(resources.VideoCodecMiB * MiB);
        int[] budgets = settings == null ? [560, 552] : [1080, 1062];
        var devices = budgets.Select(m => new PipelineDevice(Guid.NewGuid(), m * MiB, 64L << 30, 20, 200, 1, false)).ToArray();
        var planner = new DevicePlanner(layout.WithAllocationMargin(resources.AllocationMarginPercent),
            resources.RuntimeMiB * MiB, peak, devices, 0, sourceBytes);
        Console.WriteLine($"Video codec reserve {resources.VideoCodecMiB} MiB, device budgets {string.Join("/", budgets)} MiB.");
        var plan = planner.PlanWithStreaming(0, network.Blocks, network.Blocks, 1);
        CheckCapacity(new(256, 256, 17, 512, image));
        CheckCapacity(new(512, 512, 17, 512, image));

        void CheckCapacity(RenderExtent extent)
        {
            long[] Peak(int tile)
            {
                var value = layout.Diffusion.Estimate(extent, sourceBytes, tile,
                    checked(dimensions.Width * dimensions.Height)).PeakBytes;
                value[0] += checked(resources.VocabularyExpansion * bundle.VocabularyBytes);
                value[^1] += checked(resources.VideoCodecMiB * MiB);
                return value;
            }
            var boundaries = layout.Diffusion.Estimate(extent, sourceBytes);
            var baseline = Peak(256);
            var compact = Peak(1);
            if (compact[^1] >= baseline[^1] || !compact.Zip(baseline, (a, b) => a <= b).All(x => x))
                throw new InvalidDataException("A video slab did not bound the workspace.");
            var placement = new DevicePlanner(layout.WithAllocationMargin(resources.AllocationMarginPercent),
                resources.RuntimeMiB * MiB, baseline, devices, 0, sourceBytes);
            TiledPlan selected;
            try
            {
                selected = placement.PlanWithTiles(0, 0, network.Blocks, 1, new(extent.TextLength, 32, 256), Peak,
                    i => boundaries.TransferBytes(i));
            }
            catch (InvalidOperationException) when (compact.Max() + resources.RuntimeMiB * MiB + layout.MetadataBytes >
                devices.Max(d => d.MemoryBytes))
            {
                Console.WriteLine($"Dry plan {extent.Width}x{extent.Height}x{extent.Frames} exceeds the physical " +
                    "memory budget even at the smallest tile.");
                return;
            }
            if (selected.Stages.Any(s => s.Stage.MemoryBytes > s.MemoryLimit))
                throw new InvalidDataException("Video reservation exceeds a device.");
            Console.WriteLine($"Dry plan {extent.Width}x{extent.Height}x{extent.Frames}, {selected.Stages.Length} stages, " +
                $"tile={selected.PrefillChunkTokens}, max={selected.Stages.Max(s => s.Stage.MemoryBytes) / (double)MiB:F1} MiB, " +
                $"decoder workspace={baseline[^1] / (double)MiB:F1} to {compact[^1] / (double)MiB:F1} MiB.");
        }
        if (plan.Length != network.Blocks || plan.Any(p => p.Stage.MemoryBytes > p.MemoryLimit))
            throw new InvalidDataException("The budget cannot accommodate all requested cuts.");
        var stages = plan.Select(s => new PipelineStage(s.Stage.Range.Start, s.Stage.Range.Count,
            s.Stage.MemoryBytes, s.Stage.DownloadBytes) { StreamFromBytes = stream ? ProjectionTiles.All : s.StreamFromBytes }).ToArray();
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(destination, name)).FullName;
        var chain = new OfflineStageChain(job, inputs, stages, 1, 1, true, Folder,
            work => { if (image) File.Copy(source, Path.Combine(work, "input.image")); });
        var assigned = new HashSet<string>();
        long weights = 0;
        for (int i = 0; i < plan.Length; ++i)
        {
            var range = plan[i].Stage.Range;
            string directory = Folder($"weights-stage-{i}");
            await hub.MaterializeAsync(bundle, range, policy, directory, ct);
            if (!File.Exists(Path.Combine(directory, "text_encoder.config.json")) ||
                File.Exists(Path.Combine(directory, "scheduler_config.json")) != (i == path.Denoise) ||
                File.Exists(Path.Combine(directory, "tokenizer.json")) != (i == 0))
                throw new InvalidDataException("A stage received unassigned conditioning metadata.");
            var part = new SafeTensorArchive(directory);
            foreach (var t in part.Tensors)
            {
                if (!network.Includes(t.Name, range) || !assigned.Add(t.Name) && network.BlockFor(t.Name) != PipelineNetwork.Shared ||
                    !image && (t.Name.StartsWith("vae.encoder.", StringComparison.Ordinal) ||
                        t.Name.StartsWith("vae.quant_conv.", StringComparison.Ordinal)))
                    throw new InvalidDataException("Unassigned video weight " + t.Name);
                weights += t.Length;
            }
            if (part.Tensors.Count != bundle.Index!.Count(t => network.Includes(t.Name, range)))
                throw new InvalidDataException("A stage missed an assigned tensor.");
            long previous = chain.ActivationBytes;
            var reply = chain.Run(i, directory, true, ct);
            if (chain.ActivationBytes - previous > workspace.TransferBytes(i) ||
                reply.Format != (i + 1 == stages.Length ? "mp4" : "igpa"))
                throw new InvalidDataException("Incorrect output type or underestimated boundary volume.");
            Console.WriteLine($"  {stages[i].MemoryBytes / (double)MiB:F1} MiB, stream from {stages[i].StreamFromBytes}B, " +
                $"{part.Tensors.Sum(t => t.Length)}B weights.");
        }
        if (assigned.Count != bundle.Index!.Count(t => network.Includes(t.Name, new(0, network.Blocks))))
            throw new InvalidDataException("An assigned component was skipped.");
        string result = Path.Combine(Folder($"stage-{stages.Length - 1}-0"), "result.bin");
        VideoChecks.VerifyGenerated(result, limits);
        using var output = File.OpenRead(result);
        Console.WriteLine($"PASS {task} {stages.Length} stages, {weights}B weights, {assigned.Count} tensors, " +
            $"{chain.ActivationBytes}B activations, {chain.Seconds:F3}s total, {Convert.ToHexString(SHA256.HashData(output))}.");
    }
}
