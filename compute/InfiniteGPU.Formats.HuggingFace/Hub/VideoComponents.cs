using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private static JsonDocumentOptions DescriptionOptions => new() { AllowDuplicateProperties = false };

    // Descriptions emitted by the original publisher use Name: ["HunyuanVideo"]
    // with an extra trailing comma. No other manifest gets relaxed parsing.
    private static JsonDocument CheckpointDescription(byte[] content)
    {
        try { return JsonDocument.Parse(content, DescriptionOptions); }
        catch (JsonException)
        {
            var document = JsonDocument.Parse(content, DescriptionOptions with { AllowTrailingCommas = true });
            if (LegacyVideo(document.RootElement)) return document;
            document.Dispose();
            throw;
        }
    }

    private static bool LegacyVideo(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Name", out var names) &&
        names.ValueKind == JsonValueKind.Array && names.GetArrayLength() == 1 &&
        names[0].ValueKind == JsonValueKind.String && names[0].GetString() == "HunyuanVideo";

    private static (string? Kind, WanDefinition? Definition) NativeVideoSignature(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object) return default;
        var native = WanDefinition.TryRead(config);
        bool legacy = LegacyVideo(config), dual = String("_class_name") == "HunyuanVideo_1_5_Pipeline";
        bool paired = String("architecture") == "UnifiedWanModel", audiovisual = String("architecture") == "SanaVideo25";
        int formats = (native != null ? 1 : 0) + (legacy ? 1 : 0) + (dual ? 1 : 0) + (paired ? 1 : 0) + (audiovisual ? 1 : 0);
        if (formats == 0) return default;
        if (formats != 1) throw new InvalidDataException("A video model declares conflicting architectures.");
        return (audiovisual ? DiffusionArchitecture.Sana : legacy ? DiffusionArchitecture.Hunyuan :
            dual ? DiffusionArchitecture.GlyphVideo : DiffusionArchitecture.Wan, native);

        string? String(string key) => config.TryGetProperty(key, out var item) &&
            item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    }

    private async Task<PipelineBundle?> InspectVideoComponentsAsync(string repository, PublicRepository manifest,
        JsonElement config, PipelineFile metadata, byte[] content, HubReadPolicy policy, CancellationToken ct)
    {
        var (kind, native) = NativeVideoSignature(config);
        if (kind == null) return null;
        // The root directory will be replaced by canonical descriptions. Verify
        // its size before using it to select any external dependencies.
        if (metadata.Digest == null) CheckDescription(metadata, content);
        if (native != null)
            return await InspectNativeDiffusionAsync(repository, manifest, native, policy, ct);
        var parts = new VideoSources(this, repository, manifest.Revision, policy);
        var library = await LoadConfiguredLibraryAsync(kind, repository, manifest, config, parts, null, policy, ct);
        return await BindVideoLibraryAsync(repository, manifest, library, parts, policy, ct);
    }

    private Task<VideoLibrary> LoadConfiguredLibraryAsync(string kind, string repository, PublicRepository manifest,
        JsonElement config, VideoSources parts, ResolvedComponent? origin, HubReadPolicy policy, CancellationToken ct) =>
        kind switch
        {
            DiffusionArchitecture.Wan => LoadPairedLibraryAsync(repository, manifest, config, parts, origin, policy, ct),
            DiffusionArchitecture.Hunyuan => LoadDualStreamLibraryAsync(repository, manifest, parts, origin, policy, ct),
            DiffusionArchitecture.GlyphVideo => LoadGlyphLibraryAsync(repository, manifest, config, parts, origin, policy, ct),
            DiffusionArchitecture.Sana => LoadAudioVideoLibraryAsync(repository, manifest, config, parts, origin, policy, ct),
            _ => throw new NotSupportedException(TensorProgram.Unknown)
        };

    private sealed class VideoSources(HubClient hub, string repository, string revision, HubReadPolicy policy)
    {
        internal VideoSources(HubClient hub, PipelineBundle bundle, HubReadPolicy policy)
            : this(hub, bundle.Repository, bundle.Revision, policy) { }
        internal readonly List<PipelineFile> Files = [];
        internal readonly Dictionary<string, JsonElement> Descriptions = new(StringComparer.Ordinal);
        internal long Directories { get; private set; }

        internal void Charge(PipelineFile file) => Charge(file.Bytes);

        internal void Charge(long bytes)
        {
            if (bytes <= 0 || checked(Directories += bytes) > policy.MaxMetadataBytes)
                throw new InvalidDataException("Component directories exceed the metadata limit.");
        }

        internal async Task DescribeAsync(string role, PipelineFile file, CancellationToken ct)
        {
            Charge(file);
            var bytes = await hub.ReadDescriptionAsync(Address(repository, revision, file), file, policy, ct);
            var config = JsonElement.Parse(bytes, DescriptionOptions);
            if (config.ValueKind != JsonValueKind.Object) throw new NotSupportedException(TensorProgram.Incomplete);
            Descriptions.Add(role, config);
        }

        internal async Task AddAsync(string role, ResolvedComponent source, CancellationToken ct,
            ComponentCheckpoint? binding = null, (string Architecture, int Index)? vocabulary = null)
        {
            var files = source.Source.Files;
            PipelineFile Find(string name) => source.Origin(files.SingleOrDefault(f => f.Remote == name) ??
                throw new NotSupportedException($"The {role} source is missing {name}."));
            await DescribeAsync(role, Find("config.json"), ct);
            AddWeights(role, files.Where(f => ComponentWeight().IsMatch(f.Remote)).Select(source.Origin), binding);
            if (vocabulary is { } tokens)
            {
                int count = DiffusionArchitecture.VocabularyCount(tokens.Architecture);
                string name = LocalVocabulary.JsonName(tokens.Index, count);
                Files.Add(Find("tokenizer.json") with { Name = name, ComponentVocabulary = true });
            }
        }

        internal void AddWeights(string role, IEnumerable<PipelineFile> entries, ComponentCheckpoint? binding = null)
        {
            var available = entries.ToArray();
            var selected = available is [var state] && !state.Name.Contains("-of-", StringComparison.Ordinal) &&
                ComponentCheckpoint.IsState(state.Remote) ? available : SelectCheckpoint(available).ToArray();
            var component = binding ?? new ComponentCheckpoint(role, new ComponentState(role, static key => key));
            for (int i = 0; i < selected.Length; ++i) Files.Add(component.Part(selected[i], i, selected.Length));
        }
    }


    private async Task<VideoLibrary> LoadDualStreamLibraryAsync(string repository, PublicRepository manifest,
        VideoSources parts, ResolvedComponent? origin, HubReadPolicy policy, CancellationToken ct)
    {
        var candidates = manifest.Files.Where(f => f.Remote.EndsWith("/vae/config.json", StringComparison.Ordinal) &&
            IsRepositoryPath(f.Remote)).Select(f => f.Remote[..^"vae/config.json".Length]).ToArray();
        if (candidates.Length != 1)
            throw new NotSupportedException("A video model requires one local autoencoder.");
        string folder = candidates[0];
        PipelineFile Find(string part)
        {
            var file = manifest.Files.SingleOrDefault(f => f.Remote == folder + part) ??
                throw new NotSupportedException("A required local video component is missing.");
            return origin?.Origin(file) ?? file;
        }
        var encoder = Find("vae/config.json");
        var selected = await ResolveComponentsAsync(repository, manifest,
            [new("text_encoder", "transformers", ["xtuner/llava-llama-3-8b-v1_1-transformers"]),
             new("text_encoder_2", "transformers", ["openai/clip-vit-large-patch14"])], policy, ct);
        parts.Charge(manifest.Files.Single(f => f.Remote == "config.json"));
        await parts.DescribeAsync("vae", encoder, ct);
        parts.AddWeights("vae", [Find("vae/pytorch_model.pt")]);
        parts.AddWeights("transformer", [Find("transformers/mp_rank_00_model_states.pt")], DualStreamState.Transformer);
        await parts.AddAsync("text_encoder", selected.Resolved["text_encoder"], ct, DualStreamState.Language,
            (DiffusionArchitecture.Hunyuan, 1));
        await parts.AddAsync("text_encoder_2", selected.Resolved["text_encoder_2"], ct,
            vocabulary: (DiffusionArchitecture.Hunyuan, 2));
        return new(DiffusionArchitecture.Hunyuan, (files, tensors) =>
            DualStreamDefinition.Describe(files, tensors, parts.Descriptions), selected.Pins);
    }


    private async Task<VideoLibrary> LoadAudioVideoLibraryAsync(string repository, PublicRepository manifest,
        JsonElement config, VideoSources parts, ResolvedComponent? origin, HubReadPolicy policy, CancellationToken ct)
    {
        string Path(JsonElement section, string key) =>
            section.ValueKind == JsonValueKind.Object && section.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= 384 } path &&
            IsRepositoryPath(path) ? path :
                throw new NotSupportedException("An audio or video component reference is missing or invalid.");
        PipelineFile Source(PipelineFile file) => origin?.Origin(file) ?? file;
        PipelineFile Find(string name) => Source(manifest.Files.SingleOrDefault(f => f.Remote == name) ??
            throw new NotSupportedException($"The video source is missing {name}."));

        if (!config.TryGetProperty("checkpoints", out var checkpoints)) throw new NotSupportedException(TensorProgram.Incomplete);
        string name = Path(checkpoints, "base");
        string folder = Path(config, "text_encoder") + "/";
        if (!ComponentCheckpoint.IsState(name)) throw new NotSupportedException(TensorProgram.Incomplete);
        var selected = await ResolveComponentsAsync(repository, manifest,
            [new("video_vae", "diffusers", [Path(config, "video_vae")]),
             new("audio_vae", "diffusers", [Path(config, "audio_vae")])], policy, ct);
        var source = Subdirectory(manifest, folder);
        parts.Charge(Find("config.json"));
        await parts.DescribeAsync("text_encoder", Find(folder + "config.json"), ct);
        parts.Files.Add(Find(folder + "tokenizer.json") with { Name = "tokenizer.json", ComponentVocabulary = true });
        parts.AddWeights("text_encoder", source.Files.Where(f => ComponentWeight().IsMatch(f.Remote))
            .Select(f => Source(f with { Remote = folder + f.Remote })), ComponentCheckpoint.Language("model.language_model."));
        parts.AddWeights("transformer", [Find(name)]);
        await parts.AddAsync("video_vae", selected.Resolved["video_vae"], ct,
            binding: new("vae", new ComponentState("vae", static key => key)));
        await parts.AddAsync("audio_vae", selected.Resolved["audio_vae"], ct);
        return new(DiffusionArchitecture.Sana, (files, tensors) =>
            AudioVideoDefinition.Describe(files, tensors, parts.Descriptions), selected.Pins);
    }
}
