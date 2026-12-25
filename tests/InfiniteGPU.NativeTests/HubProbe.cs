using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;

/// <summary>Opt-in assessment against a pinned Hub checkout. The default probe reads no tensor payload.</summary>
internal static class HubProbe
{
    internal static async Task RunAsync(string settings, string id, string revision, CancellationToken ct)
    {
        using var root = JsonDocument.Parse(await File.ReadAllBytesAsync(settings, ct),
            new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var options = root.RootElement.GetProperty("TaskLimits").GetProperty("Pipelines");
        var limits = options.Deserialize<PipelineRuntimeLimits>(JsonSerializerOptions.Web)!;
        var policy = new HubReadPolicy(limits.MaxHeaderMiB << 20, limits.MaxMetadataMiB << 20,
            limits.MaxHubFiles, limits.PinnedComponents)
        {
            LegacyProbeBytes = options.TryGetProperty("LegacyProbeKiB", out var probe) ? checked(probe.GetInt32() * 1024) : 0
        };
        using var hub = new HubClient();
        var timer = Stopwatch.StartNew();
        var bundle = await hub.InspectAsync(id, revision, ct, policy);
        var network = bundle.Network!;
        var layout = bundle.Layout!;
        long payload = layout.Blocks.Sum(b => b.Transfer) + layout.Shared.Transfer - layout.Tied.Transfer;
        if (layout.Blocks.Length != network.Blocks || payload <= 0)
            throw new InvalidDataException("A bound checkpoint has no data.");
        var used = new LayerRange(0, network.Blocks);
        var items = bundle.Index!.Where(t => network.Includes(t.Name, used)).ToArray();
        Console.WriteLine($"PASS {id}@{revision} {bundle.Architecture} {string.Join(',', bundle.Program!.Tasks)} in {timer.Elapsed.TotalSeconds:F3}s.");
        Console.WriteLine($"{network.Blocks} blocks, {items.Length} selected of {bundle.Index!.Length} tensors, {payload} bytes. Shared {layout.Shared.Transfer}, metadata {layout.MetadataBytes}.");
        if (bundle.Decoder is { } decoder)
            await CheckDecoderAsync(hub, decoder, bundle.Index!, ct);
        if (network.Spatial is { } spatial)
        {
            var scratch = spatial.Workspace(limits.PrefillChunkTokens, limits.MaxOutputMiB, limits.MaxImagePixels, 0);
            long peak = Enumerable.Range(0, network.Blocks).Max(i => spatial.TransferBytes(i, limits.MaxOutputMiB));
            if (layout.Blocks.Any(b => b.Transfer == 0) || items.Sum(i => i.Length) != payload ||
                items.GroupBy(i => (i.File, i.Offset)).Any(g => g.Count() != 1))
                throw new InvalidDataException("Duplicate storage or missing geometry block.");
            var ranges = Enumerable.Range(0, network.Blocks).Select(i => new LayerRange(i, 1)).ToArray();
            if (items.Any(t => ranges.Count(r => network.Includes(t.Name, r)) != 1))
                throw new InvalidDataException("Geometry tensors must have a unique owner.");
            Console.WriteLine($"Image {spatial.Image.Blocks}, generation {spatial.Generator.BlockCount}, decoder {spatial.Decoder.BlockCount}. Max scratch {scratch.Max()}, activation {peak}.");
            SpatialCapacityChecks.Run(layout, options, limits);
        }
    }

    private static async Task CheckDecoderAsync(HubClient hub, HubRevision model, WeightSlice[] index, CancellationToken ct)
    {
        const long mib = 1 << 20;
        var shape = model.Config.Shape;
        int context = Math.Min(128, shape.Context);
        var job = new Workload(context, Math.Min(16, context), Frames: 3, ReturnToEmbedding: shape.Tied,
            SourceWeightBytes: model.Config.SourceWeightBytes)
            .WithTokenizer(model.VocabularyBytes, 16);
        WorkerOffer[] offers =
        [
            new("A", 1080 * mib, 14e9, 60e6, .001, false),
            new("B", 1062 * mib, 12e9, 48e6, .002, false),
            new("C", 768 * mib, 9.5e9, 35e6, .003, false),
            new("D", 704 * mib, 8e9, 32e6, .002, false)
        ];
        long started = Stopwatch.GetTimestamp();
        var attempt = PipelinePlanner.Fit(shape, job, offers,
            Math.Min(offers.Length, shape.Layers), new(), false, ct);
        if (attempt.Placement == null) throw new InvalidDataException("Unable to place decoder on the test profiles.");
        Console.WriteLine($"Placement {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2}ms, " +
            $"streaming={attempt.Workload.StreamWeights}, projected={attempt.Placement.ProjectedSeconds:F2}s.");
        var needed = WeightLayout.ForStage(shape, new(0, shape.Layers), false)
            .Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        // A standalone text request can omit a vision tower or auxiliary prediction head.
        var inspected = index.Where(t => model.Gguf != null || needed.Contains(t.Name))
            .ToDictionary(item => item.Name, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        long total = inspected.Values.Sum(t => t.Length);
        if (total != PipelinePlanner.ModelBytes(shape, model.Config.SourceWeightBytes) ||
            needed.Count != inspected.Count) throw new InvalidDataException("Incorrect decoder storage.");
        Console.WriteLine($"Decoder {needed.Count} of {index.Length} tensors, {total} bytes.");
        if (shape.Experts is { } experts)
            Console.WriteLine($"{experts.Selected} of {experts.Count} active experts, {experts.Pattern.Count(c => c == 'e')} routed layers.");
        Console.WriteLine("Encoding counts " + string.Join(", ", inspected.Values.GroupBy(t => t.DType)
            .OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Count()}")));
        foreach (var stage in attempt.Placement.Stages)
        {
            var definition = new StageDefinition(model.Config, attempt.Workload, stage.Layers);
            var manifest = await hub.ReadManifestAsync(model, definition, ct);
            foreach (var w in manifest.Weights)
            {
                var t = w.Slice;
                if (!inspected.TryGetValue(t.Name, out var item) ||
                    !visited.Add(t.Name) && !RotaryWeights.Includes(t.Name) ||
                    item.Offset != t.Offset || item.Length != t.Length ||
                    item.File != t.File || item.DType != t.DType || !item.Dimensions.AsSpan().SequenceEqual(t.Dimensions))
                    throw new InvalidDataException("Worker directory differs from the inspected decoder.");
            }
            long bytes = manifest.Weights.Sum(t => t.Slice.Length);
            if (bytes != PipelinePlanner.StoredBytes(shape, attempt.Workload, stage.Layers))
                throw new InvalidDataException($"Read {bytes} B instead of {PipelinePlanner.StoredBytes(shape, attempt.Workload, stage.Layers)} B for {stage.Layers}.");
            Console.WriteLine($"{stage.Worker} {stage.Layers.Start}..{stage.Layers.End}, " +
                $"files={manifest.Weights.DistinctBy(t => t.Slice.File).Count()}, weights={bytes}, peak={stage.PeakBytes}.");
        }
        if (visited.Count != inspected.Count) throw new InvalidDataException("Missing decoder tensor.");
    }
}
