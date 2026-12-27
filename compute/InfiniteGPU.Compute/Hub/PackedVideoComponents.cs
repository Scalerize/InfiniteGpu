using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{

    private Task<PipelineBundle> InspectPackedStateAsync(string repository, PublicRepository manifest,
        EmbeddedState primary, HubReadPolicy policy, CancellationToken ct)
    {
        var binding = PackedVideoState.Combined(primary.Encoding, PackedVideoState.Separated(primary.Weights), primary.Lossless);
        var file = binding.Part(primary.File, 0, 1);
        return BindVideoSourceAsync(repository, manifest, [file], primary.Weights, primary.Encoding,
            primary.MetadataBytes, policy, ct, preloaded: new Dictionary<string, byte[]> { [file.Name] = primary.Header });
    }

    private Task<PipelineBundle> InspectPackedVolumesAsync(string repository, PublicRepository manifest,
        PipelineFile[] files, GgufVolume[] volumes, HubReadPolicy policy, CancellationToken ct)
    {
        // Some exporters label all video denoisers as Wan. The operation
        // signature and dimensions determine the graph. The selected GGUF
        // always supplies the denoiser, including its sampled time curve.
        if (volumes[0].Header.Number("general.quantization_version", 2) != 2)
            throw new NotSupportedException("Incompatible quantization version.");
        _ = GgufArchive.Collect(volumes);
        var template = PackedVideoState.Combined(ProjectionEncoding.Dense);
        var directories = new Dictionary<string, GgufHeader>(StringComparer.Ordinal);
        var logical = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        for (int i = 0; i < volumes.Length; ++i)
        {
            files[i] = template.Part(files[i], i, volumes.Length);
            var header = volumes[i].Header;
            directories.Add(files[i].Name, header);
            foreach (var weight in GgmlRows.Component(header, files[i].Name))
                logical.Add(weight.Name, GgmlRows.Logical(weight));
        }
        return BindVideoSourceAsync(repository, manifest, files, logical, ProjectionEncoding.Dense,
            directories.Values.Sum(h => h.DataOffset), policy, ct, inspected: directories);
    }

    private async Task<PipelineBundle> BindVideoSourceAsync(string repository, PublicRepository manifest,
        PipelineFile[] state, IReadOnlyDictionary<string, WeightSlice> weights, ProjectionEncoding encoding,
        long bytes, HubReadPolicy policy, CancellationToken ct, IReadOnlyDictionary<string, GgufHeader>? inspected = null,
        IReadOnlyDictionary<string, byte[]>? preloaded = null)
    {
        var adapter = policy.Adapter;
        var role = new ComponentRequirement("video_base", adapter == null ? "MiniMaxH3ModularPipeline" : "DiffusionPipeline",
            [adapter == null ? "MiniMaxAI/MiniMax-H3" : adapter.Basis[..^41]]) { AllowCompatibleSource = adapter == null };
        // The adapter names its own base. Nested codec and encoder pins belong
        // to that base and are checked against its declarations separately.
        var request = adapter == null ? policy : policy with
        {
            SelectedComponents = new Dictionary<string, string>(StringComparer.Ordinal)
                { [role.Candidates[0]] = adapter.Pin().Value }
        };
        var selected = await ResolveComponentsAsync(repository, manifest, [role], request, ct, requireSelection: true);
        var origin = selected.Resolved[role.Role];
        var model = new PipelineBundle(repository, manifest.Revision, manifest.Tag, DiffusionArchitecture.Packed,
            manifest.License, []) { ComponentPins = selected.Pins, Adapter = adapter };
        var remaining = policy.MaxMetadataBytes - bytes;
        if (remaining < 1) throw new InvalidDataException("Component directories exceed the metadata limit.");
        var sourcePolicy = policy with { MaxMetadataBytes = checked((int)remaining) };
        if (adapter != null) sourcePolicy = ForLibrary(sourcePolicy, origin.Selector);
        var parts = new VideoSources(this, model, sourcePolicy);
        parts.Files.AddRange(state);
        var library = await LoadVideoLibraryAsync(repository, manifest, selected, origin, parts, sourcePolicy, ct);
        return await BindComponentsAsync(library.Attach(model, parts.Files, policy), (files, tensors) =>
        {
            if (adapter == null) return PackedVideoDefinition.Describe(files, parts.Descriptions, weights, encoding);
            if (tensors.Count(t => LowRankProjection.IsFactor(t.Name)) != weights.Count)
                throw new InvalidDataException("Adapter names overlap the base transformer.");
            _ = LowRankProjection.Bind(tensors, adapter);
            return library.Describe(files, tensors);
        }, parts.Directories, policy, ct, inspected, preloaded);
    }

    private async Task<VideoLibrary> LoadVideoLibraryAsync(string repository, PublicRepository manifest, ComponentSet selected,
        ResolvedComponent origin, VideoSources parts, HubReadPolicy policy, CancellationToken ct, bool direct = false)
    {
        try
        {
            var directory = origin.Source.Files.SingleOrDefault(f => f.Remote == "model_index.json") ??
                origin.Source.Files.SingleOrDefault(f => f.Remote == "modular_model_index.json");
            if (directory == null)
            {
                if (policy.Adapter != null && !direct) return await LoadNativeLibraryAsync(origin, parts, policy, ct);
                throw new NotSupportedException("The selected video source lacks a modular index.");
            }
            await parts.DescribeAsync("index", origin.Origin(directory), ct);
            var index = parts.Descriptions["index"];
            var modular = await LoadModularLibraryAsync(origin.Selector, origin.Source, index, directory.Remote, parts,
                origin, policy, ct, direct);
            if (modular != null) return modular;
            if (policy.Adapter != null && !direct && directory.Remote == "model_index.json")
            {
                string architecture = DiffusionArchitecture.Read(index);
                if (architecture == DiffusionArchitecture.Ltx)
                {
                    await LoadLtxLibraryAsync(origin.Selector, origin.Source, parts, origin, policy, ct);
                    return new(architecture, (files, tensors) => LtxDefinition.Describe(files, tensors, parts.Descriptions));
                }
                if (architecture is not (DiffusionArchitecture.Packed or DiffusionArchitecture.Parallel) && DiffusionArchitecture.SupportsAdapter(architecture))
                    return await LoadDiffusionLibraryAsync(architecture, index, origin, parts, ct);
            }
            throw new NotSupportedException("Incompatible video source.");
        }
        catch (NotSupportedException ex) when (ex is not ModelLoadException)
        {
            throw ComponentFailure(repository, manifest, selected, "Select a compatible video library.", cause: ex);
        }
    }

    private static Task LoadPackedComponentsAsync(JsonElement index, string indexName, PublicRepository manifest,
        VideoSources parts, ResolvedComponent? origin, CancellationToken ct, bool replaceTransformer = false,
        bool direct = false) => LoadModularComponentsAsync(index, indexName, manifest, parts, origin,
        [
            new("transformer", "diffusers", "MiniMaxH3Transformer3DModel",
                replaceTransformer ? ModularPart.Configuration : ModularPart.Parameters),
            new("vae", "diffusers", "AutoencoderKLMiniMaxH3", direct ? ModularPart.Configuration : ModularPart.Parameters),
            new("audio_vae", "diffusers", "AutoencoderKLMiniMaxH3Audio", ModularPart.Configuration),
            new("text_encoder", "transformers", "Qwen3VLForConditionalGeneration",
                Binding: ComponentCheckpoint.Language("model.language_model.")),
            new("tokenizer", "transformers", "Qwen2TokenizerFast", ModularPart.Tokenizer),
            new("scheduler", "diffusers", "MiniMaxH3Scheduler", ModularPart.Schedule),
            new("audio_scheduler", "diffusers", "MiniMaxH3Scheduler", ModularPart.Schedule),
            new("processor", "transformers", "Qwen3VLProcessor", ModularPart.Inactive),
            new("transformer_ref", "diffusers", "MiniMaxH3Transformer3DModel", ModularPart.Inactive)
        ], ct);
}
