using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private sealed record VideoLibrary(string Architecture,
        Func<List<PipelineFile>, WeightSlice[], JsonElement> Describe,
        IReadOnlyDictionary<string, string>? Dependencies = null, string? Tag = null)
    {
        public PipelineBundle Attach(PipelineBundle model, List<PipelineFile> files, HubReadPolicy policy) =>
            AttachVideoPins(model with { Architecture = Architecture, Files = files, Tag = Tag ?? model.Tag },
                Dependencies, policy);
    }

    private static PipelineBundle AttachVideoPins(PipelineBundle model, IReadOnlyDictionary<string, string>? dependencies,
        HubReadPolicy policy)
    {
        var pins = new Dictionary<string, string>(model.ComponentPins, StringComparer.Ordinal);
        if (dependencies != null)
        {
            string primary = HubLocation.Parse(model.Repository).Repository;
            foreach (var (name, value) in dependencies)
                if (ComponentLocation(name).Repository.Equals(primary, StringComparison.OrdinalIgnoreCase) ||
                    !pins.TryAdd(name, value))
                    throw new InvalidDataException("A video dependency cannot reference an enclosing component.");
        }
        if (model.Adapter != null)
        {
            ComponentSelection.Check(policy.SelectedComponents, pins);
            if (policy.CheckpointHeaders != null) ComponentSelection.Check(policy.PinnedComponents, pins);
        }
        return model with { ComponentPins = pins };
    }

    private Task<PipelineBundle> BindVideoLibraryAsync(string repository, PublicRepository manifest, VideoLibrary library,
        VideoSources parts, HubReadPolicy policy, CancellationToken ct)
    {
        var model = new PipelineBundle(repository, manifest.Revision, manifest.Tag, library.Architecture, manifest.License, []);
        return BindComponentsAsync(library.Attach(model, parts.Files, policy), library.Describe, parts.Directories, policy, ct);
    }

    private static HubReadPolicy ForLibrary(HubReadPolicy policy, string selector)
    {
        // Only a named component can supply its own dependencies. Keep the
        // immutable adapter base separate from the child choices on replay.
        var nested = policy.SelectedComponents?.Where(p => p.Key != selector)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        return policy with { SelectedComponents = nested };
    }

    // Reuse the same shard and precision choices as a direct inspection. A
    // selected subfolder is relative to the base revision, never to the adapter.
    private static async Task<VideoLibrary> LoadDiffusionLibraryAsync(string architecture, JsonElement index,
        ResolvedComponent origin, VideoSources parts, CancellationToken ct)
    {
        bool dual = DiffusionArchitecture.Boundary(index) != null;
        var selected = SelectDiffusionFiles(origin.Source, architecture, dual);
        var roles = DiffusionArchitecture.Components(architecture);
        foreach (string role in dual ? roles.Append("transformer_2") : roles)
        {
            await ReadAsync(role, role + ".config.json");
            var weights = selected.Where(item => IsWeight(item) &&
                item.Remote.StartsWith(role + "/", StringComparison.Ordinal));
            parts.AddWeights(role, weights.Select(origin.Origin));
        }
        await ReadAsync("scheduler", "scheduler_config.json");
        foreach (var vocabulary in selected.Where(item => item.Remote.StartsWith("tokenizer/", StringComparison.Ordinal)
            || item.Remote is "tokenizer_2/tokenizer.json" or LocalVocabulary.ByteConfigurationSource))
        {
            if (vocabulary.Name is not ("tokenizer_2.json" or LocalVocabulary.ByteConfiguration) && !IsVocabularyFile(vocabulary.Name))
                continue;
            parts.Files.Add(origin.Origin(vocabulary) with { ComponentVocabulary = true });
        }
        return new(architecture, Describe);

        async Task ReadAsync(string role, string name)
        {
            var file = selected.SingleOrDefault(f => f.Name == name)
                ?? throw new NotSupportedException($"Missing video library component {role}.");
            await parts.DescribeAsync(role, origin.Origin(file), ct);
        }

        JsonElement Describe(List<PipelineFile> files, WeightSlice[] _)
        {
            var descriptions = parts.Descriptions;
            var manifest = NormalizeVideoIndex(architecture, index, descriptions, dual);
            files.Add(ComponentCheckpoint.Describe("model_index.json", (object)manifest));
            foreach (var (role, description) in descriptions)
            {
                if (role == "index") continue;
                string name = role == "scheduler" ? "scheduler_config.json" : role + ".config.json";
                files.Add(ComponentCheckpoint.Describe(name, (object)description));
            }
            return manifest;
        }
    }

    private async Task<VideoLibrary> LoadNativeLibraryAsync(ResolvedComponent origin, VideoSources parts,
        HubReadPolicy policy, CancellationToken ct)
    {
        var source = origin.Source;
        bool dual = source.Files.Any(f => f.Remote == HighNoise + "config.json");
        if (dual == source.Files.Any(f => f.Remote == "config.json"))
            throw new NotSupportedException("The selected video source needs one unambiguous transformer definition.");
        WanDefinition definition;
        if (dual) (definition, _) = await ReadDefinitionAsync(origin.Selector, source, true, policy, ct);
        else
        {
            var file = source.Files.Single(f => f.Remote == "config.json");
            var address = origin.Location.Resolve(source.Revision, file.Remote);
            using var config = CheckpointDescription(await ReadDescriptionAsync(address, file, policy, ct));
            var root = config.RootElement;
            var (kind, native) = NativeVideoSignature(root);
            if (kind != null && native == null)
                return await LoadConfiguredLibraryAsync(kind, origin.Selector, source, root, parts, origin, policy, ct);
            definition = native ?? throw new NotSupportedException("The selected source needs an executable video program.");
        }
        var (files, directories) = await NativeFilesAsync(origin.Selector, source, dual, policy, ct);
        parts.Charge(directories);
        foreach (var file in files)
            parts.Files.Add(origin.Origin(file) with { ComponentVocabulary = !IsWeight(file) });
        return new(DiffusionArchitecture.Wan, (catalog, tensors) => definition.Describe(catalog, tensors, dual));
    }
}
