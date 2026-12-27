using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // A jointly trained transformer owns both output heads. Its declared base
    // provides the codec, vocabulary and text embeddings only.
    private async Task<VideoLibrary> LoadPairedLibraryAsync(string repository, PublicRepository manifest,
        JsonElement config, VideoSources parts, ResolvedComponent? origin, HubReadPolicy policy, CancellationToken ct)
    {
        if (config.GetProperty("base_model").GetString() is not { } id || !HubRevision.ValidName(id) ||
            manifest.ComponentBase != null && id != manifest.ComponentBase ||
            !Has("tasks", "text2all") || !Has("modalities", "depth"))
            throw new NotSupportedException("The joint denoiser requires text-to-RGB and depth conditioning.");
        // The inference checkpoint is identified by its published digest. Neither
        // directory order nor an arbitrary suffix selects the training state.
        string? ema = config.GetProperty("checkpoint_sha256").GetProperty("ema").GetString();
        if (ema is not { Length: 64 } || !ema.All(char.IsAsciiHexDigit))
            throw new NotSupportedException("An inference checkpoint digest is required.");
        var candidates = manifest.Files.Where(f => f.Remote.EndsWith(".safetensors", StringComparison.Ordinal) &&
            IsRepositoryPath(f.Remote) && ema.Equals(f.Digest, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length != 1)
            throw new NotSupportedException("The declared inference weights are missing or ambiguous.");
        var sources = await ResolveComponentsAsync(repository, manifest,
            [new("video_base", "WanModel", [id])], policy, ct);
        var local = origin?.Origin(candidates[0]) ?? candidates[0];
        parts.Files.Add(WanState.Paired.Part(local, 0, 1));
        var (definition, bytes) = await AddVideoBaseAsync(id, sources.Resolved["video_base"].Source, false,
            parts.Files, policy, ct);
        if (definition.ModelType != "ti2v")
            throw ComponentFailure(repository, manifest, sources, "The selected base is incompatible with the paired latent fields.");
        parts.Charge(bytes);
        parts.Charge(manifest.Files.Single(f => f.Remote == "config.json"));
        return new(DiffusionArchitecture.Wan, (files, tensors) =>
            definition.Describe(files, tensors, false, new(Auxiliary: "depth")), sources.Pins);

        bool Has(string key, string role) => config.TryGetProperty(key, out var array) &&
            array.ValueKind == JsonValueKind.Array && array.EnumerateArray().Any(v =>
                v.ValueKind == JsonValueKind.String && v.GetString() == role);
    }

    private async Task<PipelineBundle?> InspectModularVideoAsync(string repository, PublicRepository manifest,
        HubReadPolicy policy, CancellationToken ct)
    {
        var indexFile = manifest.Files.Single(f => f.Remote == "modular_model_index.json");
        var location = HubLocation.Parse(repository);
        var content = await ReadDescriptionAsync(location.Resolve(manifest.Revision, indexFile.Remote), indexFile, policy, ct);
        using var description = JsonDocument.Parse(content, DescriptionOptions);
        return await InspectModularVideoAsync(repository, manifest, description.RootElement, indexFile, policy, ct);
    }

    private async Task<VideoLibrary> LoadCausalLibraryAsync(string repository, PublicRepository manifest,
        JsonElement index, string indexName, VideoSources parts, ResolvedComponent? origin, HubReadPolicy policy,
        CancellationToken ct)
    {
        ModularRole[] roles =
        [
            new("transformer", "diffusers", "AutoModel", Binding: WanState.High),
            new("text_encoder", "transformers", "UMT5EncoderModel"),
            new("tokenizer", "transformers", "T5TokenizerFast", ModularPart.Tokenizer),
            new("vae", "diffusers", "AutoencoderKLWan"),
            new("scheduler", "diffusers", "UniPCMultistepScheduler", ModularPart.Schedule)
        ];
        await CheckModularDirectoryAsync(index, indexName, manifest, parts, origin, roles, ct);

        var settings = new VideoStreams(BlockFrames: Integer(index, "num_frames_per_block"),
            HistoryFrames: Integer(index, "kv_cache_num_frames"));
        if (settings.BlockFrames is < 1 or > 16 || settings.HistoryFrames != settings.BlockFrames)
            throw new NotSupportedException("The causal denoiser requires equal context and prediction blocks.");
        var selected = await LoadReferencedPartsAsync(repository, manifest, index, roles, parts, origin, policy, ct);
        var configuration = parts.Descriptions["transformer"];
        if (WanDefinition.TryRead(configuration, "CausalWanModel") is not { ModelType: "t2v" } definition ||
            Integer(configuration, "local_attn_size", -1) != -1 || Integer(configuration, "sink_size") != 0)
            throw new NotSupportedException("The selected causal attention pattern is not supported.");
        if (parts.Descriptions["scheduler"].GetProperty("_class_name").GetString() != "UniPCMultistepScheduler" ||
            Integer(parts.Descriptions["scheduler"], "num_train_timesteps") != 1000)
            throw new NotSupportedException("Incompatible causal video timestep grid.");
        return new(DiffusionArchitecture.Wan, (files, tensors) =>
            definition.Describe(files, tensors, false, settings, parts.Descriptions), selected.Pins);
    }
}
