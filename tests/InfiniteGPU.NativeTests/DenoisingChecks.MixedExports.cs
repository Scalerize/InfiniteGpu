using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;

internal static partial class DenoisingChecks
{
    // One tagged collection, two unnamed export types. Only the chosen header
    // distinguishes a complete denoiser from a low-rank pair.
    private static async Task MixedExportsAsync(string reference, string adapters, DirectoryInfo root, CancellationToken ct)
    {
        const string model = RepositoryFixture.Repository, revision = RepositoryFixture.Revision;
        const string state = "exports/a.safetensors", delta = "exports/b.safetensors";
        const string configured = "managed/adapter_model.safetensors";
        var mixed = root.CreateSubdirectory("mixed-source");
        mixed.CreateSubdirectory("exports");
        mixed.CreateSubdirectory("managed");
        string checkpoint = Path.Combine(reference, "states", "base.safetensors");
        CopyFixture(checkpoint, state);
        CopyFixture(Path.Combine(adapters, "adapters", "direct.safetensors"), delta);
        // Even a structurally complete state cannot bypass its PEFT declaration.
        CopyFixture(checkpoint, configured);
        await File.WriteAllTextAsync(Path.Combine(mixed.FullName, "managed/adapter_config.json"),
            """{"peft_type":"LORA","base_model_name_or_path":"local/video"}""", ct);
        await File.WriteAllBytesAsync(Path.Combine(mixed.FullName, "exports/part-00001-of-00002.safetensors"),
            new byte[8], ct);
        using var source = new RepositoryFixture(new(model, revision, mixed.FullName)
            { Tag = "text-to-video", Tags = ["lora"] },
            new RepositoryFixture.Snapshot(VideoBasis, VideoRevision, Path.Combine(reference, "library")));
        using var hub = new HubClient(source);
        var policy = new HubReadPolicy { IncludeAlternatives = true, AutoResolveComponents = false };
        var pins = new Dictionary<string, string>(StringComparer.Ordinal) { [VideoBasis] = VideoSelection };
        var options = await ChoicesAsync(model);
        if (source.Requests != 1 || options is not { CanCombine: true, AdapterFiles: [state, delta] } ||
            !options.Variants.SequenceEqual([model + "/" + state, model + "/" + delta]))
            throw new InvalidDataException("Mixed exports must be discoverable without probing weights, shards or PEFT folders.");

        string selected = options.Variants[0];
        if ((await ChoicesAsync(selected)).Components is not [{ Role: "video_base", AllowCompatibleSource: true }] ||
            await ChoicesAsync(options.Variants[1]) is not { AdapterFiles: ["b.safetensors"], Variants: [], Components: null } ||
            await ChoicesAsync(model + "/" + configured) is not
                { CanCombine: true, AdapterFiles: null, Variants: [], BaseModels: [VideoBasis] })
            throw new InvalidDataException("Selecting a file changed its role, scope or declared adapter configuration.");

        var choice = PackedChoice("direct") with { File = delta };
        var plain = await RenderAsync(selected, null, reference, "mixed-state");
        var adapted = await RenderAsync(model, choice, Path.Combine(adapters, "direct"), "mixed-adapter");
        if (plain.CacheKey == adapted.CacheKey) throw new InvalidDataException("An adapter reused a plain checkpoint.");
        var replay = WorkerPolicy(plain);
        await ExpectFailureAsync(() => hub.InspectAsync(options.Variants[1], revision, ct, replay));
        await ExpectFailureAsync(() => hub.InspectAsync(model + "/" + configured, revision, ct, replay));
        await ExpectFailureAsync(() => hub.InspectAsync(model, revision, ct,
            ComponentSelection.Apply(policy, pins, choice with { File = state })));
        Console.WriteLine("PASS tagged mixed exports, explicit state and factor roles, PEFT exclusion and exact replay.");

        void CopyFixture(string path, string destination)
        {
            if (new FileInfo(path).Length > 4 << 20) throw new InvalidDataException("Expected miniature weights.");
            File.Copy(path, Path.Combine(mixed.FullName, destination));
        }

        async Task<ModelAlternatives> ChoicesAsync(string id)
        {
            try { _ = await hub.InspectAsync(id, revision, ct, policy); }
            catch (ModelLoadException ex) when (ex.Failure == ModelLoadFailure.NeedsBase &&
                ex.Alternatives is { Repository: model, Revision: revision } alternatives) { return alternatives; }
            throw new InvalidDataException("A mixed export used an implicit base or checkpoint.");
        }

        static HubReadPolicy WorkerPolicy(PipelineBundle catalog) => ComponentSelection.Replay(
            new(PinnedComponents: catalog.ComponentPins), catalog.ComponentPins, catalog.Adapter, catalog.CheckpointHeaders());

        async Task<PipelineBundle> RenderAsync(string id, PipelineAdapter? adapter, string expected, string output)
        {
            var inspected = await hub.InspectAsync(id, revision, ct, ComponentSelection.Apply(policy, pins, adapter));
            var catalog = inspected.ForCatalog();
            var replay = WorkerPolicy(catalog);
            var worker = await hub.InspectAsync(id, revision, ct, replay);
            if (catalog.Repository != id || catalog.Adapter != adapter || !catalog.RequiresComponentRuntime ||
                catalog.ComponentPins.Count != 1 || catalog.ComponentPins[VideoBasis] != VideoSelection ||
                worker.CacheKey != catalog.CacheKey || worker.Adapter != adapter || worker.Bytes != catalog.Bytes ||
                !worker.SupportsAssignment("text-to-video", catalog.RequiredRuntime) ||
                !worker.Index!.Select(t => (t.Name, t.Offset, t.Length)).SequenceEqual(
                    inspected.Index!.Select(t => (t.Name, t.Offset, t.Length))))
                throw new InvalidDataException("A selected mixed export changed on the worker.");
            await CheckNativeStagesAsync(hub, catalog, worker, replay, expected, root.CreateSubdirectory(output), false, ct);
            return catalog;
        }
    }
}
