using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static async Task LtxAsync(string reference, CancellationToken ct)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-AudioVideo-");
        try
        {
            using var hub = new HubClient(new RepositoryFixture(Path.Combine(reference, "library")));
            var catalog = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct)).ForCatalog();
            if (!catalog.RequiresComponentRuntime || catalog.Architecture != DiffusionArchitecture.Ltx ||
                catalog.Network?.Denoising is not { Layers: 2, Ltx.Transformer.AudioChannels: 8 } path ||
                path.TextLayers != (path.Ltx.Language.Unified == null ? 4 : 5) || path.Blocks != path.TextLayers + 3 ||
                catalog.Supports("image-to-video") || !catalog.Supports("text-to-video") ||
                catalog.ComponentPins.Count != 0)
                throw new InvalidDataException("Invalid audio and visual component selection.");
            var policy = new HubReadPolicy().ForWorker(catalog.CheckpointHeaders());
            var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
            if (path.Ltx.Language.Unified != null)
                CheckUnifiedPrompt(reference, path.Ltx, worker.Index!);
            await CheckNativeStagesAsync(hub, catalog, worker, policy, reference,
                root.CreateSubdirectory("library"), false, ct);
            if (Directory.Exists(Path.Combine(reference, "adapters")))
            {
                using var adapted = new HubClient(new RepositoryFixture(
                    new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(reference, "adapters")),
                    new RepositoryFixture.Snapshot(VideoBasis, VideoRevision, Path.Combine(reference, "library"))));
                var choice = new PipelineAdapter(VideoSelection, "audio.safetensors", "alphaOverRank", .75, 4);
                var pair = await VideoBindingAsync(adapted, RepositoryFixture.Repository, RepositoryFixture.Revision,
                    choice, DiffusionArchitecture.Ltx, 48, ct);
                await CheckNativeStagesAsync(adapted, pair.Catalog, pair.Worker, pair.Replay,
                    Path.Combine(reference, "adapted"), root.CreateSubdirectory("adapted"), false, ct);
            }
            if (Directory.Exists(Path.Combine(reference, "native")))
            {
                await LtxStateAsync(reference, root, "dev", "/ltx-2.3-22b-dev.safetensors", ct);
                await LtxStateAsync(reference, root, "distilled", "/small-distilled.safetensors", ct);
                if (File.Exists(Path.Combine(reference, "native", "arbitrary.safetensors")))
                    await LtxStateAsync(reference, root, "distilled", "/arbitrary.safetensors", ct);
                await LtxStateAsync(reference, root, "fp8", "/small_fp8mixed.safetensors", ct);
                await LtxStateAsync(reference, root, "world", "", ct);
            }
            if (Tensor.TotalCount != count) throw new InvalidDataException("Audiovisual diffusion leaked a tensor.");
        }
        finally { root.Delete(true); }
    }

    private static void CheckUnifiedPrompt(string reference, InfiniteGPU.Compute.Planning.LtxVideo model,
        WeightSlice[] tensors)
    {
        var tower = model.Language;
        if (tower.Unified is not { Layers: [{ LastConsumer: 2 }, { KeyEqualsValue: true, LastConsumer: 3 },
                { Source: 0, Expansion: 80 }, { Source: 1, Pairs: 2 }] } ||
            tower.Fields(0) != 16 || tower.Fields(1) != 48 || tower.Fields(2) != 96 ||
            tower.Fields(3) != 96 || tower.Fields(4) != 80 ||
            model.Transformer is not { VideoFeedBias: false, AudioFeedBias: true, KeyframeEmbedding: true })
            throw new InvalidDataException("A unified prompt would drop or duplicate shared attention states.");
        var raw = JsonNode.Parse(File.ReadAllBytes(Path.Combine(reference, "library", "text_encoder", "config.json")))!
            ["text_config"]!.AsObject();
        var equivalent = raw.DeepClone().AsObject();
        equivalent.Remove("global_head_dim");
        equivalent.Remove("num_global_key_value_heads");
        equivalent["per_layer_config"] = JsonNode.Parse("""
            { "1": { "head_dim": 16, "num_key_value_heads": 1 }, "3": { "head_dim": 16, "num_key_value_heads": 1 } }
            """);
        var overrideTower = TensorSchema.BindTextTower(JsonSerializer.SerializeToElement(equivalent), tensors);
        if (!tower.Unified.Layers.SequenceEqual(overrideTower.Unified!.Layers))
            throw new InvalidDataException("Equivalent per-layer attention descriptions resolved differently.");
        foreach (Action<JsonObject> change in new Action<JsonObject>[]
        {
            config => config["num_kv_shared_layers"] = 3,
            config => config["per_layer_config"]!["3"]!["head_dim"] = 8,
            config => config["per_layer_config"]!["1"]!["bad"] = true,
            config => config["per_layer_config"]!["01"] = new JsonObject(),
            config => config["use_bidirectional_attention"] = "all",
            config => config["rope_parameters"]!["full_attention"]!["rope_type"] = "unsupported"
        })
        {
            var invalid = equivalent.DeepClone().AsObject();
            change(invalid);
            try { TensorSchema.BindTextTower(JsonSerializer.SerializeToElement(invalid), tensors); }
            catch (Exception ex) when (ex is NotSupportedException or JsonException) { continue; }
            throw new InvalidDataException("The selected prompt configuration should have been rejected.");
        }
    }

    private static async Task LtxStateAsync(string reference, DirectoryInfo root, string export, string file,
        CancellationToken ct)
    {
        const string language = "local/encoder", renderer = "Lightricks/LTX-2.3";
        const string a = "3af9ddb77eda02834413693b40587967a5e1f764";
        const string b = "289f09e05bad7b1e0f304c58da772323d4547e13";
        var pins = new Dictionary<string, string>(StringComparer.Ordinal) { [language] = language + "@" + a };
        bool world = export == "world";
        if (world) pins.Add(renderer, renderer + "@" + b);
        using var hub = new HubClient(new RepositoryFixture(
            new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(reference, world ? "world" : "native")),
            new(language, a, Path.Combine(reference, "library")), new(renderer, b, Path.Combine(reference, "native")),
            new("local/wrong", a, Path.Combine(reference, "library", "transformer"))));
        var policy = new HubReadPolicy { IncludeAlternatives = true, AutoResolveComponents = false };
        string id = RepositoryFixture.Repository + file;
        await MissingLtxAsync(id, RepositoryFixture.Revision, world, hub, policy, ct);
        if (world)
            await MissingLtxAsync(id + "/rgb.safetensors", RepositoryFixture.Revision, true, hub, policy, ct);
        if (export == "dev")
        {
            // A server-side pin cannot silently select an alternative requested
            // by nobody. A mismatched type or unavailable commit stays actionable.
            await MissingLtxAsync(id, RepositoryFixture.Revision, false, hub, policy with { PinnedComponents = pins }, ct);
            foreach (var invalid in new[] { ("local/wrong", a), (language, b) })
                await MissingLtxAsync(id, RepositoryFixture.Revision, false, hub, ComponentSelection.Apply(policy,
                    new Dictionary<string, string> { [invalid.Item1] = invalid.Item1 + "@" + invalid.Item2 }), ct);
            var duplicate = new Dictionary<string, string>(pins) { ["local/wrong"] = "local/wrong@" + a };
            await ExpectFailureAsync(() => hub.InspectAsync(id, RepositoryFixture.Revision, ct,
                ComponentSelection.Apply(policy, duplicate)));
            const string official = "google/gemma-3-12b-it-qat-q4_0-unquantized";
            var configured = policy with
            { PinnedComponents = new Dictionary<string, string> { [official] = official + "@" + b } };
            var explicitSource = await hub.InspectAsync(id, RepositoryFixture.Revision, ct,
                ComponentSelection.Apply(configured, pins));
            if (explicitSource.ComponentPins.Count != 1 || !explicitSource.ComponentPins.Contains(pins.Single()))
                throw new InvalidDataException("A configured dependency replaced an explicitly selected source.");
            var both = new Dictionary<string, string>(pins) { [official] = official + "@" + b };
            await ExpectFailureAsync(() => hub.InspectAsync(id, RepositoryFixture.Revision, ct,
                ComponentSelection.Apply(configured, both)));
            try
            {
                _ = ComponentSelection.Apply(configured,
                    new Dictionary<string, string> { [official] = official + "@" + a });
                throw new InvalidDataException("The choice replaced an enforced revision of the same source.");
            }
            catch (ArgumentException) { }
            var empty = ComponentSelection.Replay(configured, null, null, explicitSource.CheckpointHeaders());
            await ExpectFailureAsync(() => hub.InspectAsync(id, RepositoryFixture.Revision, ct, empty));
            Console.WriteLine("PASS explicit language dependency, enforced revision, ambiguity and lease isolation.");
        }
        var catalog = (await hub.InspectAsync(id, RepositoryFixture.Revision, ct, ComponentSelection.Apply(policy, pins)))
            .ForCatalog();
        if (catalog.Network?.Denoising?.Ltx?.Transformer.WorldChannels != (world ? 12 : 0) ||
            catalog.Repository != id || !catalog.RequiresComponentRuntime || catalog.ComponentPins.Count != pins.Count ||
            catalog.ComponentPins.Any(p => !pins.Contains(p)))
            throw new InvalidDataException("Invalid state or combined encoder selection.");
        var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.CheckpointHeaders());
        await ExpectFailureAsync(() => hub.InspectAsync(id, catalog.Revision, ct, replay with { PinnedComponents = null }));
        var worker = await hub.InspectAsync(id, catalog.Revision, ct, replay);
        await CheckNativeStagesAsync(hub, catalog, worker, replay, Path.Combine(reference, export),
            root.CreateSubdirectory(file.Length == 0 ? export : Path.GetFileNameWithoutExtension(file)), false, ct);
    }
}
