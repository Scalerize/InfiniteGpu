using InfiniteGPU.Compute.Models;
using System.Text.Json;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private async Task<PipelineBundle> InspectLtxLibraryAsync(string repository, PublicRepository manifest,
        JsonElement index, HubReadPolicy policy, CancellationToken ct)
    {
        var model = new PipelineBundle(repository, manifest.Revision, manifest.Tag, DiffusionArchitecture.Ltx,
            manifest.License, []);
        var parts = new VideoSources(this, model, policy);
        parts.Charge(manifest.Files.Single(f => f.Remote == "model_index.json"));
        parts.Descriptions.Add("index", index);
        await LoadLtxLibraryAsync(repository, manifest, parts, null, policy, ct);
        return await BindComponentsAsync(model with { Files = parts.Files },
            (files, tensors) => LtxDefinition.Describe(files, tensors, parts.Descriptions), parts.Directories, policy, ct);
    }

    private async Task LoadLtxLibraryAsync(string repository, PublicRepository manifest, VideoSources parts,
        ResolvedComponent? origin, HubReadPolicy policy, CancellationToken ct)
    {
        PipelineFile Source(PipelineFile file) => origin?.Origin(file) ?? file;
        PipelineFile Find(string name) => Source(manifest.Files.SingleOrDefault(f => f.Remote == name)
            ?? throw new NotSupportedException($"The video library is missing {name}."));
        foreach (string role in new[] { "transformer", "connectors", "vae", "audio_vae", "text_encoder" })
        {
            await parts.DescribeAsync(role, Find(role + "/config.json"), ct);
            if (role == "audio_vae") continue; // Only the latent geometry is needed for a silent MP4.
            string folder = role + "/";
            var source = Subdirectory(manifest, folder);
            var weights = source.Files.Where(f => ComponentWeight().IsMatch(f.Remote)).ToArray();
            var binding = role == "text_encoder" ? LtxState.Language :
                new ComponentCheckpoint(role, new ComponentState(role, static key => key));
            if (weights.Any(w => !w.Remote.Contains("-of-", StringComparison.Ordinal)) &&
                weights.Any(w => w.Remote.Contains("-of-", StringComparison.Ordinal)) &&
                source.Files.SingleOrDefault(f => f.Remote.EndsWith(".safetensors.index.json", StringComparison.Ordinal))
                    is { } index)
            {
                // Both a complete export and volumes are present. Follow the
                // published weight map rather than concatenating alternatives.
                parts.Charge(index);
                var files = new List<PipelineFile>();
                await AddComponentAsync(repository, manifest, files, folder, binding, policy, ct);
                parts.Files.AddRange(files.Select(Source));
            }
            else parts.AddWeights(role, weights.Select(f => Source(f with { Remote = folder + f.Remote })), binding);
        }
        await parts.DescribeAsync("scheduler", Find("scheduler/scheduler_config.json"), ct);
        parts.Files.Add(Find("tokenizer/tokenizer.json") with { Name = "tokenizer.json", ComponentVocabulary = true });
    }

    private async Task<PipelineBundle> BindLtxStateAsync(string repository, PublicRepository manifest,
        EmbeddedState primary, EmbeddedState? overlay, ComponentSet selected, HubReadPolicy policy, CancellationToken ct)
    {
        var model = new PipelineBundle(repository, manifest.Revision, manifest.Tag, DiffusionArchitecture.Ltx,
            manifest.License, []) { ComponentPins = selected.Pins };
        var headers = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        EmbeddedState combined = primary;
        if (overlay != null)
        {
            var renderer = selected.Resolved["renderer"];
            // This overlay was trained against the publisher's development
            // checkpoint. A distilled export or another modality is not a base.
            var target = renderer.Source.Files.SingleOrDefault(f => f.Remote == "ltx-2.3-22b-dev.safetensors")
                ?? throw ComponentFailure(repository, manifest, selected, "The renderer checkpoint is missing.");
            var file = renderer.Origin(target);
            combined = await ReadEmbeddedStateAsync(Address(model, file), file, policy,
                checked(primary.MetadataBytes + overlay.MetadataBytes), ct);
        }
        if (combined.Description is not { } config || !LtxProgram(config))
            throw ComponentFailure(repository, manifest, selected, "The selected renderer is incompatible.");
        // The assembled catalog will charge these same preloaded headers when
        // it binds the directory. Reserve the bytes here before reading the
        // external encoder configuration so even failing requests stay bounded.
        long reserved = checked(combined.MetadataBytes +
            (overlay == null ? 0 : primary.MetadataBytes + overlay.MetadataBytes));
        if (reserved >= policy.MaxMetadataBytes)
            throw new InvalidDataException("Component directories exceed the metadata limit.");
        var parts = new VideoSources(this, model, policy with { MaxMetadataBytes = checked((int)(policy.MaxMetadataBytes - reserved)) });
        if (overlay != null)
        {
            Bind(primary, LtxState.World);
            Bind(overlay, LtxState.Overlay);
        }
        Bind(combined, LtxState.Combined(overlay != null));
        var encoder = selected.Resolved["text_encoder"];
        try
        {
            // The caller can explicitly authorize a self-contained Gemma source
            // or a library that publishes the matching encoder and tokenizer.
            if (encoder.Source.Files.Any(f => f.Remote == "config.json"))
                await parts.AddAsync("text_encoder", encoder, ct, LtxState.Language, (DiffusionArchitecture.Ltx, 1));
            else
            {
                PipelineFile Find(string path) => encoder.Origin(encoder.Source.Files.SingleOrDefault(f => f.Remote == path)
                    ?? throw new NotSupportedException("The selected source lacks an encoder or its tokenizer."));
                await parts.DescribeAsync("text_encoder", Find("text_encoder/config.json"), ct);
                var text = Subdirectory(encoder.Source, "text_encoder/");
                parts.AddWeights("text_encoder", text.Files.Where(f => ComponentWeight().IsMatch(f.Remote))
                    .Select(f => encoder.Origin(f with { Remote = "text_encoder/" + f.Remote })), LtxState.Language);
                parts.Files.Add(Find("tokenizer/tokenizer.json") with { Name = "tokenizer.json", ComponentVocabulary = true });
            }
            var language = parts.Descriptions["text_encoder"];
            if (!language.TryGetProperty("model_type", out var type) ||
                type.ValueKind != System.Text.Json.JsonValueKind.String || type.GetString() != "gemma3")
                throw new NotSupportedException("The selected source has a different text implementation.");
        }
        catch (NotSupportedException ex) when (ex is not ModelLoadException)
        {
            throw ComponentFailure(repository, manifest, selected,
                "Choose a public Gemma 3 encoder with its matching tokenizer.", cause: ex);
        }
        // Older standalone exports have identical graphs and model_version
        // metadata. Only use the selected filename when no trajectory is supplied.
        bool distilled = LtxSchedule.ExplicitTrajectory(config.GetProperty("scheduler"));
        if (distilled && overlay != null)
            throw ComponentFailure(repository, manifest, selected, "This renderer requires a full denoiser.");
        if (!distilled && overlay == null)
            distilled = Path.GetFileName(primary.File.Remote).Split('-', '_', '.')
                .Any(token => token.Equals("distil", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("distilled", StringComparison.OrdinalIgnoreCase));
        return await BindComponentsAsync(model with { Files = parts.Files },
            (files, tensors) => LtxDefinition.Describe(files, tensors, parts.Descriptions, config, combined.Quantized, distilled),
            parts.Directories, policy, ct, preloaded: headers);

        void Bind(EmbeddedState source, ComponentCheckpoint component)
        {
            var file = component.Part(source.File, 0, 1);
            headers.Add(file.Name, source.Header);
            parts.Files.Add(file);
        }
    }
}
