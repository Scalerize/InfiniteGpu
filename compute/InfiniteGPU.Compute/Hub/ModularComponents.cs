using System.Text.Json;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private static string ModularSource(JsonElement index, string role, string library, string type, bool local)
    {
        if (!index.TryGetProperty(role, out var field) || field.ValueKind != JsonValueKind.Array ||
            field.GetArrayLength() != 3 || !Matches(field[0], local ? library : null) ||
            !Matches(field[1], local ? type : null) ||
            field[2].ValueKind != JsonValueKind.Object)
            throw new NotSupportedException("Invalid modular component declaration.");
        var part = field[2];
        string? id = Name(local ? "pretrained_model_name_or_path" : "repo");
        string? folder = Name("subfolder");
        if (!part.TryGetProperty("type_hint", out var hint) || hint.ValueKind != JsonValueKind.Array ||
            hint.GetArrayLength() != 2 || !Matches(hint[0], library) || !Matches(hint[1], type) ||
            id == null || !HubRevision.ValidName(id) || folder == null || !IsRepositoryPath(folder) ||
            local && folder != role || part.TryGetProperty(local ? "repo" : "pretrained_model_name_or_path", out _) ||
            part.TryGetProperty("variant", out var variant) && variant.ValueKind != JsonValueKind.Null ||
            part.TryGetProperty("revision", out var revision) && revision.ValueKind != JsonValueKind.Null ||
            part.TryGetProperty("trust_remote_code", out var trust) && trust.ValueKind != JsonValueKind.False)
            throw new NotSupportedException("Unsupported modular component source or operation.");
        return local ? folder : id + "/" + folder;

        string? Name(string name) => part.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static bool Matches(JsonElement input, string? expected) => expected == null
            ? input.ValueKind == JsonValueKind.Null : input.ValueKind == JsonValueKind.String && input.ValueEquals(expected);
    }

    private static bool ModularVideo(JsonElement index, string pipeline, string program) =>
        index.ValueKind == JsonValueKind.Object && index.TryGetProperty("_class_name", out var name) &&
        name.ValueKind == JsonValueKind.String && name.ValueEquals(pipeline) &&
        index.TryGetProperty("_blocks_class_name", out var blocks) &&
        blocks.ValueKind == JsonValueKind.String && blocks.ValueEquals(program);

    private enum ModularPart { Parameters, Configuration, Tokenizer, Schedule, Inactive }
    private sealed record ModularRole(string Name, string Library, string Type,
        ModularPart Part = ModularPart.Parameters, ComponentCheckpoint? Binding = null);

    // Direct imports, adapters and replacement denoisers must agree on every
    // role. Identifiers inside local exports can predate the final repository
    // name, so read each file exclusively from the selected immutable source.
    private static async Task CheckModularDirectoryAsync(JsonElement index, string indexName, PublicRepository manifest,
        VideoSources parts, ResolvedComponent? origin, ModularRole[] roles, CancellationToken ct)
    {
        string alias = indexName == "model_index.json" ? "modular_model_index.json" : "model_index.json";
        if (manifest.Files.SingleOrDefault(f => f.Remote == alias) is { } other)
        {
            await parts.DescribeAsync("mirror", origin?.Origin(other) ?? other, ct);
            if (!JsonElement.DeepEquals(index, parts.Descriptions["mirror"]))
                throw new NotSupportedException("The selected video pipeline has conflicting component directories.");
        }
        if (index.EnumerateObject().Any(item => item.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
            !roles.Any(role => role.Name == item.Name)))
            throw new NotSupportedException("An additional modular operation is required.");
    }

    private static async Task LoadModularComponentsAsync(JsonElement index, string indexName, PublicRepository manifest,
        VideoSources parts, ResolvedComponent? origin, ModularRole[] roles, CancellationToken ct)
    {
        await CheckModularDirectoryAsync(index, indexName, manifest, parts, origin, roles, ct);
        foreach (var role in roles)
        {
            if (role.Part == ModularPart.Inactive && !index.TryGetProperty(role.Name, out _)) continue;
            string folder = ModularSource(index, role.Name, role.Library, role.Type, local: true) + "/";
            if (role.Part != ModularPart.Inactive)
                await LoadModularPartAsync(role, manifest, folder, parts, origin, ct);
        }
    }

    // A modular index may combine sibling folders and declared dependencies. Pin
    // external sources together, even when the external role holds the main weights.
    private async Task<ComponentSet> LoadReferencedPartsAsync(string repository, PublicRepository manifest,
        JsonElement index, ModularRole[] roles, VideoSources parts, ResolvedComponent? origin, HubReadPolicy policy,
        CancellationToken ct)
    {
        var root = HubLocation.Parse(repository);
        var folders = new Dictionary<string, string>(StringComparer.Ordinal);
        var requirements = new List<ComponentRequirement>();
        foreach (var role in roles)
        {
            string selector = ModularSource(index, role.Name, role.Library, role.Type, local: false);
            var source = ComponentLocation(selector);
            if (!source.Repository.Equals(root.Repository, StringComparison.OrdinalIgnoreCase))
            {
                requirements.Add(new(role.Name, role.Library, [selector]));
                continue;
            }

            // The manifest is already scoped to root.Folder. Never escape that scope.
            if (!source.Folder.StartsWith(root.Folder, StringComparison.Ordinal))
                throw new NotSupportedException("A modular component is outside the selected folder.");
            folders.Add(role.Name, source.Folder[root.Folder.Length..]);
        }

        var components = await ResolveComponentsAsync(repository, manifest, [.. requirements], policy, ct);
        foreach (var role in roles)
        {
            if (folders.TryGetValue(role.Name, out var folder))
                await LoadModularPartAsync(role, manifest, folder, parts, origin, ct);
            else
            {
                var external = components.Resolved[role.Name];
                await LoadModularPartAsync(role, external.Source, "", parts, external, ct);
            }
        }
        return components;
    }

    // An external component has already been scoped to its selected subfolder.
    // Once scoped, it uses exactly the same config and parameter reader as a
    // sibling folder in a self-contained export.
    private static async Task LoadModularPartAsync(ModularRole role, PublicRepository manifest, string folder,
        VideoSources parts, ResolvedComponent? origin, CancellationToken ct)
    {
        if (role.Part == ModularPart.Tokenizer)
        {
            if (folder.Length == 0)
            {
                var files = new List<PipelineFile>();
                AddTokenizer(manifest.Files, files);
                parts.Files.AddRange(files.Select(f => Source(f) with { ComponentVocabulary = true }));
            }
            else parts.Files.Add(Find("tokenizer.json") with { Name = "tokenizer.json", ComponentVocabulary = true });
            return;
        }
        string description = role.Part == ModularPart.Schedule ? "scheduler_config.json" : "config.json";
        await parts.DescribeAsync(role.Name, Find(description), ct);
        if (role.Part != ModularPart.Parameters) return;
        var weights = manifest.Files.Where(f => f.Remote.StartsWith(folder, StringComparison.Ordinal) &&
            ComponentWeight().IsMatch(f.Remote.AsSpan(folder.Length)));
        parts.AddWeights(role.Name, weights.Select(Source), role.Binding);

        PipelineFile Source(PipelineFile file) => origin?.Origin(file) ?? file;
        PipelineFile Find(string name) => Source(manifest.Files.SingleOrDefault(f => f.Remote == folder + name) ??
            throw new NotSupportedException($"The modular component {role.Name} is missing {name}."));
    }

    private async Task<PipelineBundle?> InspectModularVideoAsync(string repository, PublicRepository manifest,
        JsonElement index, PipelineFile indexFile, HubReadPolicy policy, CancellationToken ct)
    {
        var parts = new VideoSources(this, repository, manifest.Revision, policy);
        var library = await LoadModularLibraryAsync(repository, manifest, index, indexFile.Remote, parts, null, policy, ct);
        if (library == null) return null;
        return await BindVideoLibraryAsync(repository, manifest, library, parts, policy, ct);
    }

    // Both routes accept the same declared program. A replacement checkpoint
    // must supply exactly the denoiser contract its reader has validated.
    private async Task<VideoLibrary?> LoadModularLibraryAsync(string repository, PublicRepository manifest,
        JsonElement index, string name, VideoSources parts, ResolvedComponent? origin, HubReadPolicy policy,
        CancellationToken ct, bool direct = false)
    {
        if (origin == null) parts.Charge(manifest.Files.Single(f => f.Remote == name));
        if (ModularVideo(index, "MiniMaxH3ModularPipeline", "MiniMaxH3Blocks"))
        {
            await LoadPackedComponentsAsync(index, name, manifest, parts, origin, ct,
                replaceTransformer: origin != null && policy.Adapter == null, direct: direct);
            return new(DiffusionArchitecture.Packed, (files, _) =>
                PackedVideoDefinition.Describe(files, parts.Descriptions));
        }
        if (origin != null && (policy.Adapter == null || direct)) return null;
        if (ModularVideo(index, "PAN2ModularPipeline", "PAN2Blocks"))
            return await LoadParallelLibraryAsync(index, name, manifest, parts, origin, ct);
        if (ModularVideo(index, "WanModularPipeline", "WanRTBlocks"))
            return await LoadCausalLibraryAsync(repository, manifest, index, name, parts, origin, policy, ct);
        return null;
    }

    private static async Task<VideoLibrary> LoadParallelLibraryAsync(JsonElement index, string name, PublicRepository manifest,
        VideoSources parts, ResolvedComponent? origin, CancellationToken ct)
    {
        await LoadModularComponentsAsync(index, name, manifest, parts, origin,
        [
            new("transformer", "diffusers", "PAN2Transformer3DModel"),
            new("vae", "diffusers", "AutoencoderKLWan"),
            new("text_encoder", "transformers", "Qwen3_5TextModel"),
            new("tokenizer", "transformers", "Qwen2Tokenizer", ModularPart.Tokenizer),
            new("scheduler", "diffusers", "FlowMatchEulerDiscreteScheduler", ModularPart.Schedule)
        ], ct);
        CheckSchedule(parts.Descriptions["scheduler"]);
        var settings = manifest.Files.SingleOrDefault(f => f.Remote == "fastvideo_inference.json") ??
            throw new NotSupportedException("The prediction schedule is missing.");
        await parts.DescribeAsync("sampling", origin?.Origin(settings) ?? settings, ct);
        return new(DiffusionArchitecture.Parallel,
            (files, weights) => ParallelVideoDefinition.Describe(files, weights, parts.Descriptions));
    }
}
