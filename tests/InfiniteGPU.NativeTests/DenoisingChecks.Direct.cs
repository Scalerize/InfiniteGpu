using InfiniteGPU.Compute.Hub;
using System.IO.Compression;
using System.Text.Json;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private const string ReadoutBasis = "Comfy-Org/MiniMax-H3";

    private static async Task DirectHeadersAsync(Recording library, string recording, CancellationToken ct)
    {
        await using var file = File.OpenRead(recording);
        await using var stream = new GZipStream(file, CompressionMode.Decompress);
        var recordings = (await JsonSerializer.DeserializeAsync<Recording[]>(stream, cancellationToken: ct))!;
        var primary = recordings[0];
        var basis = recordings[1];
        using var source = new HeaderRepository(primary, basis, library) { PinnedOnly = true };
        using var hub = new HubClient(source);
        var pins = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [library.Id] = library.Id + "@" + library.Revision,
            [basis.Id] = basis.Id + "@" + basis.Revision
        };
        var (_, worker, _) = await DirectPipelineAsync(hub, primary.Id, primary.Revision, pins, ct);
        await ExplicitComponentsAsync(source, hub, primary, pins, ct);
        if (worker.Network!.Denoising!.Packed is not { Transformer: { Width: 5376, Layers: 50 }, Decoder.Layers: 8 } ||
            LowRankProjection.Bind(worker.Index!, null, directPixels: true).Count != 138 ||
            worker.Index!.Count(t => t.DType == "I8") != 12)
            throw new InvalidDataException("A mixed readout lost its low-rank or INT8 projections.");
        Console.WriteLine($"PASS offline {primary.Id}, {worker.Index!.Length} tensors, 138 low-rank and 12 INT8 projections, " +
            $"{source.Transferred} metadata bytes including synthetic base and replay.");
    }

    private static async Task ExplicitComponentsAsync(HeaderRepository source, HubClient hub, Recording primary,
        Dictionary<string, string> pins, CancellationToken ct)
    {
        var choices = pins.ToDictionary(p => p.Key, _ => "", StringComparer.Ordinal);
        var policy = ComponentSelection.Apply(new HubReadPolicy { IncludeAlternatives = true }, choices);
        source.PinnedOnly = false;
        var inspected = await hub.InspectAsync(primary.Id, primary.Revision, ct, policy);
        source.PinnedOnly = true;
        if (inspected.ComponentPins.Count != pins.Count || inspected.ComponentPins.Any(p => !pins.Contains(p)))
            throw new InvalidDataException("A selected public component was not pinned.");
        var invalid = new HubReadPolicy(PinnedComponents: choices).ForWorker(inspected.CheckpointHeaders());
        await ExpectFailureAsync(() => hub.InspectAsync(primary.Id, primary.Revision, ct, invalid));
    }

    private static async Task<(PipelineBundle Catalog, PipelineBundle Worker, HubReadPolicy Replay)> DirectPipelineAsync(
        HubClient hub, string id, string revision, Dictionary<string, string> pins, CancellationToken ct)
    {
        var policy = new HubReadPolicy { IncludeAlternatives = true };
        try
        {
            _ = await hub.InspectAsync(id, revision, ct, policy);
            throw new InvalidDataException("A video library was silently substituted.");
        }
        catch (ModelLoadException ex) when (ex.Failure == ModelLoadFailure.NeedsBase &&
            ex.Alternatives?.Components is [{ Role: "video_base", AllowCompatibleSource: true },
                { Role: "denoiser", Library: "Ref2VAPruned", Candidates: [ReadoutBasis] }]) { }

        var catalog = (await hub.InspectAsync(id, revision, ct, ComponentSelection.Apply(policy, pins))).ForCatalog();
        if (!catalog.RequiresComponentRuntime || catalog.Network?.Denoising is not
            { Packed.Decoder.DirectPixels: true, Packed.Transformer.Stacked: true, AdapterWorkspace: > 0 } ||
            catalog.ComponentPins.Count != 2 || catalog.ComponentPins.Any(p => !pins.Contains(p)) || catalog.Adapter != null ||
            catalog.Files.Any(f => f.Component?.File.StartsWith("vae/", StringComparison.Ordinal) == true ||
                f.Component?.File.StartsWith("transformer/", StringComparison.Ordinal) == true))
            throw new InvalidDataException("Unexpected source, codec or unpinned weights in the direct readout.");
        var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.CheckpointHeaders());
        var worker = await hub.InspectAsync(id, revision, ct, replay);
        if (worker.Bytes != catalog.Bytes || worker.ComponentPins.Any(p => !pins.Contains(p)) ||
            worker.Network?.Denoising?.Packed != catalog.Network.Denoising.Packed)
            throw new InvalidDataException("The readout changed at replay.");
        return (catalog, worker, replay);
    }

    private static async Task DirectPixelsAsync(string reference, CancellationToken ct)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Pixels-");
        try
        {
            string folder = Path.Combine(reference, "direct");
            using var hub = new HubClient(new RepositoryFixture(
                new(RepositoryFixture.Repository, RepositoryFixture.Revision, folder),
                new(VideoBasis, VideoRevision, Path.Combine(reference, "library")),
                new(ReadoutBasis, VideoRevision, Path.Combine(reference, "pruned"))));
            const string id = RepositoryFixture.Repository + "/pixels.safetensors";
            var pins = new Dictionary<string, string>(StringComparer.Ordinal)
                { [VideoBasis] = VideoSelection, [ReadoutBasis] = ReadoutBasis + "@" + VideoRevision };
            var (catalog, worker, replay) = await DirectPipelineAsync(hub, id, RepositoryFixture.Revision, pins, ct);
            var factors = LowRankProjection.Bind(worker.Index!, null, directPixels: true);
            if (factors.Count != 3 || factors.Values.Any(f => f.Swap) || worker.Index!.Count(t => t.DType == "I8") != 3)
                throw new InvalidDataException("The projection order changed or an INT8 replacement disappeared.");
            foreach (string error in new[] { "wrong", "policy", "partial" })
                await ExpectFailureAsync(() => hub.InspectAsync(RepositoryFixture.Repository + "/" + error + ".safetensors",
                    catalog.Revision, ct, replay));
            foreach (string key in pins.Keys)
            {
                var missing = new Dictionary<string, string>(pins);
                missing.Remove(key);
                await ExpectFailureAsync(() => hub.InspectAsync(id, catalog.Revision, ct, replay with { PinnedComponents = missing }));
            }
            await ExpectFailureAsync(() => hub.InspectAsync(id, catalog.Revision, ct, replay with { MaxMetadataBytes = 1024 }));
            await CheckNativeStagesAsync(hub, catalog, worker, replay, folder, root.CreateSubdirectory("pixels"), false, ct);
            if (Tensor.TotalCount != count) throw new InvalidDataException("The direct decoder leaked a tensor.");
        }
        finally { root.Delete(true); }
    }
}
