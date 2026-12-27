using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // Tensor metadata may describe a complete model, a single component or just
    // raw state. Only the trusted contracts below can turn it into a program.
    private sealed record EmbeddedState(PipelineFile File, byte[] Header,
        IReadOnlyDictionary<string, WeightSlice> Weights, JsonElement? Description, bool Quantized, ProjectionEncoding Encoding)
    {
        internal long MetadataBytes => checked(Header.LongLength + sizeof(long));
        internal AmaDirectory? Lossless { get; init; }
    }

    private async Task<EmbeddedState> ReadEmbeddedStateAsync(Uri address, PipelineFile file, HubReadPolicy policy,
        long consumed, CancellationToken ct)
    {
        var header = await ReadStateHeaderAsync(address, file.Bytes, policy, consumed, ct);
        var weights = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ParseHeader(weights, file.Name, header, file.Bytes);
        using var directory = JsonDocument.Parse(header, DescriptionOptions);
        JsonElement? description = null;
        bool quantized = false;
        string? declaration = null;
        AmaDirectory? lossless = null;
        if (directory.RootElement.TryGetProperty("__metadata__", out var metadata) &&
            metadata.ValueKind == JsonValueKind.Object)
        {
            // Unrelated header attributes may be large or opaque. Never pass them
            // to a worker, to a URL resolver or to a diagnostic payload.
            if (metadata.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.String &&
                config.GetString() is { Length: > 1 and <= 262144 } json && json.AsSpan().TrimStart().StartsWith("{"))
                description = JsonElement.Parse(json, DescriptionOptions);
            quantized = metadata.TryGetProperty("_quantization_metadata", out var calibration);
            if (metadata.TryGetProperty("amafloat", out var directoryField))
            {
                if (quantized || directoryField.ValueKind != JsonValueKind.String) throw AmaLayout.Invalid();
                lossless = AmaDirectory.Read(directoryField.GetString()!, weights);
                if (!PackedVideoState.Matches(weights))
                    throw new NotSupportedException("The selected graph requires a different lossless tensor layout.");
            }
            if (description is { } state && LtxProgram(state) && quantized)
            {
                if (calibration.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Invalid quantization metadata.");
                ProjectionCalibration.Validate(calibration.GetString()!, weights);
            }
            else if (quantized && PackedVideoState.Matches(weights))
                declaration = calibration.ValueKind == JsonValueKind.String ? calibration.GetString() :
                    throw new InvalidDataException("Invalid quantization metadata.");
        }
        var encoding = PackedVideoState.Matches(weights) ? ProjectionCalibration.Packed(weights, declaration, PackedVideoState.IsProjection) :
            ProjectionEncoding.Dense;
        if (lossless != null && encoding != ProjectionEncoding.Dense) throw AmaLayout.Invalid();
        return new(file, header, weights, description, quantized, encoding) { Lossless = lossless };
    }

    private async Task<PipelineBundle?> InspectEmbeddedStateAsync(string repository, HubLocation location,
        PublicRepository manifest, HubReadPolicy policy, CancellationToken ct)
    {
        // A repository tag describes the collection, not every file in it.
        // An explicit choice still has to prove its program from the header.
        // A PEFT configuration owns its folder even for explicit choices.
        if (manifest.IsAdapter && location.Checkpoint == null ||
            manifest.Files.Any(f => f.Remote == "adapter_config.json")) return null;
        var states = manifest.Files.Where(f => !f.Remote.Contains('/') && IsProgramFile(f.Remote) &&
            f.Remote.EndsWith(".safetensors", StringComparison.Ordinal)).ToArray();
        if (states.Length == 0) return null;
        var generator = states.SingleOrDefault(f => f.Remote == "stage1.safetensors");
        var renderer = states.SingleOrDefault(f => f.Remote == "rgb.safetensors");
        // A state generator can have multiple output heads (depth, motion,
        // pose, ...). This pipeline binds only its RGB renderer.
        bool paired = generator != null && renderer != null &&
            location.Checkpoint is null or "stage1.safetensors" or "rgb.safetensors";
        var file = location.Checkpoint == null
            ? paired ? generator : states.Length == 1 ? states[0] : null
            : states.SingleOrDefault(f => f.Remote == location.Checkpoint);
        if (file == null) return null;
        var primary = await ReadEmbeddedStateAsync(location.Resolve(manifest.Revision, file.Remote),
            file, policy, 0, ct);
        if (DirectPixelOverlay.Matches(primary.Weights))
            return await InspectDirectPixelsAsync(repository, manifest, primary, policy, ct);
        bool first = file == generator;
        if (paired && IsPart(primary, first))
        {
            var peer = first ? renderer! : generator!;
            var other = await ReadEmbeddedStateAsync(location.Resolve(manifest.Revision, peer.Remote),
                peer, policy, primary.MetadataBytes, ct);
            if (IsPart(other, !first))
                return await InspectLtxStateAsync(repository, manifest, first ? primary : other,
                    first ? other : primary, policy, ct);
        }
        if (primary.Description is { } config && LtxProgram(config))
            return await InspectLtxStateAsync(repository, manifest, primary, null, policy, ct);
        if (PackedVideoState.Matches(primary.Weights))
            return await InspectPackedStateAsync(repository, manifest, primary, policy, ct);
        return null;

        static bool IsPart(EmbeddedState state, bool generator) =>
            state.Weights.ContainsKey(generator ? "patchify_proj.weight" : "vjepa_patchify_proj.weight") &&
            state.Weights.ContainsKey("transformer_blocks.0.attn1." +
                (generator ? "to_gate_logits.weight" : "to_q.weight"));
    }

    private static bool LtxProgram(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object &&
        config.TryGetProperty("transformer", out var model) && model.ValueKind == JsonValueKind.Object &&
        model.TryGetProperty("_class_name", out var kind) && kind.ValueKind == JsonValueKind.String &&
        kind.GetString() == "AVTransformer3DModel";

    private async Task<PipelineBundle> InspectLtxStateAsync(string repository, PublicRepository manifest,
        EmbeddedState primary, EmbeddedState? overlay, HubReadPolicy policy, CancellationToken ct)
    {
        var roles = new List<ComponentRequirement>
        {
            new("text_encoder", "Gemma3ForConditionalGeneration", ["google/gemma-3-12b-it-qat-q4_0-unquantized"])
            { AllowCompatibleSource = true }
        };
        if (overlay != null) roles.Add(new("renderer", "AVTransformer3DModel", ["Lightricks/LTX-2.3"]));
        var selected = await ResolveComponentsAsync(repository, manifest, [.. roles], policy, ct);
        return await BindLtxStateAsync(repository, manifest, primary, overlay, selected, policy, ct);
    }
}
