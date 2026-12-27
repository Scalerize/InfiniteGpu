using System.IO.Compression;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;

internal static partial class DenoisingChecks
{
    private static async Task EmbeddedHeadersAsync(CancellationToken ct)
    {
        await CheckExportsAsync("", [], ModelLoadFailure.SelectVariant, ct);
        await CheckExportsAsync("choices/", [], ModelLoadFailure.SelectVariant, ct);
        await CheckExportsAsync("choices/", ["lora"], ModelLoadFailure.NeedsBase, ct);
    }

    private static async Task CheckExportsAsync(string folder, string[] tags, ModelLoadFailure failure, CancellationToken ct)
    {
        const string model = "examples/multiple";
        string revision = new('1', 40);
        static Segment Header(string name)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                __metadata__ = new { config = """{"transformer":{"_class_name":"AVTransformer3DModel"}}""" },
                w = new { dtype = "F32", shape = new[] { 1 }, data_offsets = new[] { 0, 4 } }
            });
            return new(name, 0, [.. BitConverter.GetBytes((long)bytes.Length), .. bytes]);
        }
        var files = new[] { Header(folder + "first.safetensors"), Header(folder + "second.safetensors") };
        var metadata = JsonSerializer.SerializeToElement(new
        {
            id = model, sha = revision, pipeline_tag = "text-to-video", tags, @private = false, gated = false,
            siblings = files.Select(f => new { rfilename = f.Name, size = f.Data.Length + 4 })
        });
        using var source = new HeaderRepository(new Recording(metadata, files)) { PinnedOnly = true };
        using var hub = new HubClient(source);
        var policy = new HubReadPolicy { IncludeAlternatives = true, AutoResolveComponents = false };
        try
        {
            _ = await hub.InspectAsync(model, revision, ct, policy);
            throw new InvalidDataException("A mixed repository picked a state without consent.");
        }
        catch (ModelLoadException ex) when (ex.Failure == failure &&
            ex.Alternatives?.Variants is { Length: 2 } choices && choices.SequenceEqual(files.Select(f => model + "/" + f.Name))) { }
        if (source.Transferred != 0 || HubLocation.Parse(model + "/model-00001-of-00002.safetensors").Checkpoint != null)
            throw new InvalidDataException("A checkpoint shard was offered as a complete model.");
        string selected = model + "/" + files[1].Name;
        await MissingLtxAsync(selected, revision, false, hub, policy, ct);
        await MissingLtxAsync(selected, revision, false, hub, policy.ForWorker(null), ct);
        if (source.Transferred != 2 * files[1].Data.Length)
            throw new InvalidDataException("A selection read another file or bytes beyond its directory.");
        await ExpectFailureAsync(() => hub.InspectAsync(selected, revision, ct, new(MaxHeaderBytes: 16)));
        await ExpectFailureAsync(() => hub.InspectAsync(selected, revision, ct, new(MaxMetadataBytes: 7)));
        await ExpectFailureAsync(() => hub.InspectAsync(selected, revision, ct, ComponentSelection.Apply(policy,
            new Dictionary<string, string> { ["third/encoder"] = "", ["fourth/encoder"] = "" })));
        Console.WriteLine($"PASS explicit SafeTensors export, nested={folder.Length > 0}, tagged={tags.Length > 0}, " +
            "fragment exclusion, bounded directories and replay.");
    }

    private static async Task MissingLtxAsync(string id, string revision, bool paired,
        HubClient hub, HubReadPolicy policy, CancellationToken ct)
    {
        try
        {
            _ = await hub.InspectAsync(id, revision, ct, policy);
            throw new InvalidDataException("A prompt encoder or renderer was silently replaced.");
        }
        catch (ModelLoadException ex) when (ex.Failure == ModelLoadFailure.NeedsBase &&
            ex.Alternatives?.Components is { } parts)
        {
            const string encoder = "google/gemma-3-12b-it-qat-q4_0-unquantized";
            const string renderer = "Lightricks/LTX-2.3";
            var requested = policy.SelectedComponents ?? new Dictionary<string, string>();
            var candidates = new[] { encoder }.Concat(requested.Keys.Where(k => k != renderer && k != encoder));
            var pins = ex.Alternatives.ComponentPins ?? new Dictionary<string, string>();
            if (parts.Length != (paired ? 2 : 1) ||
                parts[0] is not { Role: "text_encoder", Library: "Gemma3ForConditionalGeneration",
                    AllowCompatibleSource: true } || !parts[0].Candidates.SequenceEqual(candidates) ||
                requested.Any(p => p.Value.Length > 0 && !pins.Contains(p)) ||
                pins.Keys.Any(key => !requested.ContainsKey(key)) ||
                paired && parts[1] is not { Role: "renderer", Candidates: [renderer] })
                throw new InvalidDataException("The selected state has inaccurate dependencies.");
        }
    }

    private static async Task LtxHeadersAsync(string recording, CancellationToken ct)
    {
        await using var file = File.OpenRead(recording);
        await using var stream = new GZipStream(file, CompressionMode.Decompress);
        var records = (await JsonSerializer.DeserializeAsync<Recording[]>(stream, cancellationToken: ct))!;
        var source = new HeaderRepository(records) { PinnedOnly = true };
        using var hub = new HubClient(source);
        var policy = new HubReadPolicy { IncludeAlternatives = true, AutoResolveComponents = false };
        var world = records.Single(x => x.Id == "TianxingWu/WorldFlow");
        var exports = records.Single(x => x.Id == "SulphurAI/Sulphur-2-base");
        await MissingLtxAsync(world.Id, world.Revision, true, hub, policy, ct);
        foreach (var state in exports.Segments.Where(s => s.Name.EndsWith(".safetensors", StringComparison.Ordinal)))
            await MissingLtxAsync(exports.Id + "/" + state.Name, exports.Revision, false, hub, policy, ct);
        Console.WriteLine($"PASS paired world states and audiovisual checkpoints, {source.Transferred} metadata bytes.");
        var library = records.Single(x => x.Id == "Efficient-Large-Model/LTX-2.3-Diffusers");
        var basis = records.Single(x => x.Id == "Lightricks/LTX-2.3");
        await Check(library, "", new());
        var chosen = new Dictionary<string, string> { [library.Id] = library.Id + "@" + library.Revision };
        await Check(exports, "/sulphur_dev_bf16.safetensors", chosen);
        await Check(exports, "/sulphur_distil_bf16.safetensors", chosen);
        await Check(exports, "/sulphur_dev_fp8mixed.safetensors", chosen);
        await Check(basis, "/ltx-2.3-22b-dev.safetensors", chosen);
        chosen.Add(basis.Id, basis.Id + "@" + basis.Revision);
        await Check(world, "", chosen);
        if (File.Exists(recording + ".adapters.gz"))
        {
            await using var input = File.OpenRead(recording + ".adapters.gz");
            await using var data = new GZipStream(input, CompressionMode.Decompress);
            var adapter = (await JsonSerializer.DeserializeAsync<Recording>(data, cancellationToken: ct))!;
            var paired = new HeaderRepository(library, adapter) { PinnedOnly = true };
            using var adapted = new HubClient(paired);
            var choice = new PipelineAdapter(library.Id + "@" + library.Revision,
                adapter.Segments.Single().Name, "alphaOverRank", .75, 768);
            await VideoBindingAsync(adapted, adapter.Id + "/" + choice.File, adapter.Revision, choice,
                DiffusionArchitecture.Ltx, 1152, ct);
            Console.WriteLine($"PASS 1152 audiovisual projections, {paired.Transferred} metadata bytes including replay.");
        }

        async Task Check(Recording origin, string path, Dictionary<string, string> pins)
        {
            long before = source.Transferred;
            string id = origin.Id + path;
            var catalog = await hub.InspectAsync(id, origin.Revision, ct, ComponentSelection.Apply(policy, pins));
            if (catalog.Network?.Denoising?.Ltx is not { Transformer: { Layers: 48, Width: 4096 } geometry } ||
                catalog.Index == null || !catalog.RequiresComponentRuntime || !catalog.Supports("text-to-video") ||
                geometry.WorldChannels != (origin == world ? 1664 : 0) || catalog.ComponentPins.Count != pins.Count)
                throw new InvalidDataException("A video checkpoint advertised an invalid graph.");
            var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.ForCatalog().CheckpointHeaders());
            var worker = await hub.InspectAsync(id, origin.Revision, ct, replay);
            if (catalog.Bytes != worker.Bytes || !catalog.Index.Select(t => (t.Name, t.Offset, t.Length)).SequenceEqual(
                worker.Index!.Select(t => (t.Name, t.Offset, t.Length))))
                throw new InvalidDataException("The selected video state changed on the worker.");
            Console.WriteLine($"PASS {id}, {catalog.Index.Length} tensors, {catalog.Network.Denoising.Blocks} blocks, " +
                $"{source.Transferred - before} metadata bytes including replay.");
        }
    }
}
