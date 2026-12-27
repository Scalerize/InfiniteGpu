using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;

internal static partial class DenoisingChecks
{
    // Use only the independently generated two-layer fixture. A deliberately
    // invalid default checkpoint proves that a replacement is never ignored.
    private static async Task PackedSelectionAsync(string reference, DirectoryInfo temporary, CancellationToken ct)
    {
        const string suggested = "MiniMaxAI/MiniMax-H3";
        string library = Path.Combine(reference, "library");
        string states = Path.Combine(reference, "states");
        string basis = temporary.CreateSubdirectory("video-base").FullName;
        long remaining = 32 << 20;
        foreach (var original in Directory.EnumerateFiles(library, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(library, original);
            if ((remaining -= new FileInfo(original).Length) < 0)
                throw new InvalidDataException("A miniature video library is required for this test.");
            string copy = Path.Combine(basis, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            if (Path.GetDirectoryName(relative) == "transformer" && relative.EndsWith(".safetensors", StringComparison.Ordinal))
                await File.WriteAllBytesAsync(copy, new byte[8], ct);
            else File.Copy(original, copy);
        }

        HubClient Open() => new(new RepositoryFixture(
            new(RepositoryFixture.Repository, RepositoryFixture.Revision, states),
            new(suggested, VideoRevision, basis), new(VideoBasis, VideoRevision, basis)));
        const string id = RepositoryFixture.Repository + "/base.safetensors", revision = RepositoryFixture.Revision;
        var configured = new Dictionary<string, string>(StringComparer.Ordinal)
            { [suggested] = suggested + "@" + VideoRevision };
        var requested = new Dictionary<string, string>(StringComparer.Ordinal) { [VideoBasis] = VideoSelection };
        var policy = new HubReadPolicy(PinnedComponents: configured) { IncludeAlternatives = true };
        var explicitPolicy = ComponentSelection.Apply(policy, requested);
        using (var hub = Open())
        {
            try
            {
                _ = await hub.InspectAsync(id, revision, ct, policy);
                throw new InvalidDataException("Server configuration silently selected a replacement library.");
            }
            catch (ModelLoadException ex) when (ex.Failure == ModelLoadFailure.NeedsBase &&
                ex.Alternatives?.Components is [{ Role: "video_base", AllowCompatibleSource: true }]) { }

            var catalog = (await hub.InspectAsync(id, revision, ct, explicitPolicy)).ForCatalog();
            var other = (await hub.InspectAsync(id, revision, ct, ComponentSelection.Apply(policy, configured))).ForCatalog();
            if (catalog.CacheKey == other.CacheKey || catalog.ComponentPins.Count != 1 ||
                catalog.ComponentPins[VideoBasis] != VideoSelection || catalog.CheckpointHeaders() is { Count: > 0 } ||
                catalog.Files.Any(f => f.Component is { } source && (source.Repository != VideoBasis ||
                    source.File.StartsWith("transformer/", StringComparison.Ordinal))) ||
                !catalog.Files.Any(f => f.Remote == "base.safetensors" && f.Component == null))
                throw new InvalidDataException("The selected denoiser lost its identity or consulted the default checkpoint.");
            var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(null);
            var worker = await hub.InspectAsync(id, revision, ct, replay);
            if (worker.CacheKey != catalog.CacheKey || worker.Bytes != catalog.Bytes ||
                worker.Network?.Denoising?.Packed != catalog.Network?.Denoising?.Packed)
                throw new InvalidDataException("A SafeTensors worker did not replay the exact selected components.");
            foreach (var invalid in new[]
            {
                new Dictionary<string, string>(configured) { [VideoBasis] = VideoSelection },
                new Dictionary<string, string> { [VideoBasis] = "" },
                new Dictionary<string, string> { [VideoBasis] = VideoBasis + "@" + revision },
                new Dictionary<string, string> { [VideoBasis] = suggested + "@" + VideoRevision },
                new Dictionary<string, string> { [RepositoryFixture.Repository] = RepositoryFixture.Repository + "@" + revision }
            })
                await ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct, replay with { PinnedComponents = invalid }));
        }

        foreach (Action<JsonObject> change in new Action<JsonObject>[]
        {
            index => index.Remove("audio_scheduler"),
            index => index["processor"]![1] = "UnknownProcessor",
            index => index["tokenizer"]![0] = 1,
            index => index["vae"]![2]!["type_hint"]![1] = "UnknownCodec",
            index => index["vae"]![2]!["subfolder"] = "../unsafe",
            index => index["transformer"]![2]!["trust_remote_code"] = true,
            index => index["transformer"]![2]!["revision"] = "main",
            index => index["text_encoder"]![2]!["variant"] = "unknown",
            index => index["text_encoder"]![2]!["repo"] = "other/encoder",
            index => index["unknown"] = new JsonArray("other", "processor")
        })
            await RejectAsync("model_index.json", change, mirror: true);
        await RejectAsync("modular_model_index.json", index => index["_class_name"] = "OtherPipeline");
        await RejectAsync("transformer/config.json", config => config["num_layers"] = 3);
        await RejectAsync("text_encoder/config.json", config => config["architectures"] = 0);
        await RejectAsync("audio_vae/config.json", config => config["latent_channels"] = 99);

        async Task RejectAsync(string file, Action<JsonObject> change, bool mirror = false)
        {
            string path = Path.Combine(basis, file);
            var model = JsonNode.Parse(await File.ReadAllBytesAsync(path, ct))!.AsObject();
            change(model);
            var data = JsonSerializer.SerializeToUtf8Bytes(model);
            await File.WriteAllBytesAsync(path, data, ct);
            const string alias = "modular_model_index.json";
            if (mirror) await File.WriteAllBytesAsync(Path.Combine(basis, alias), data, ct);
            using var hub = Open();
            await ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct, explicitPolicy));
            File.Copy(Path.Combine(library, file), path, true);
            if (mirror) File.Copy(Path.Combine(library, alias), Path.Combine(basis, alias), true);
        }
    }
}
