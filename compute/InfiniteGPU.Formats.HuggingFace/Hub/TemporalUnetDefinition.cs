using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private async Task<PipelineBundle> ValidateTemporalUnetAsync(PipelineBundle bundle, JsonElement index, HubReadPolicy policy,
        CancellationToken ct)
    {
        if (bundle.Layout?.Diffusion is not { } dimensions || bundle.Index is not { } entries)
            throw new InvalidDataException("A video layer index is required.");
        var settings = ReadDiffusionSettings(bundle, policy, ct);
        var model = await settings("unet.config.json");
        var schedule = await settings("scheduler_config.json");
        var text = await settings("text_encoder.config.json");
        var decoder = await settings("vae.config.json");
        var unet = ComponentCheckpoint.Read<UnetConfig>(model);
        var vae = ComponentCheckpoint.Read<StableVaeConfig>(decoder);
        var noise = ComponentCheckpoint.Read<DiffusionNoise>(schedule);
        noise.Validate();

        string? kind = index.GetProperty("unet")[1].GetString();
        if (!model.TryGetProperty("_class_name", out var declared) || kind != declared.GetString() ||
            !schedule.TryGetProperty("_class_name", out _) || noise.Scheduler != index.GetProperty("scheduler")[1].GetString() ||
            (kind == "caT" ? unet.ConditioningLayers is < 1 or > 64 : unet.ConditioningLayers != 0))
            throw new NotSupportedException("The scheduler or temporal U-Net implementation does not match the manifest.");

        int heads = Integer(text, "num_attention_heads"), depth = Integer(text, "num_hidden_layers");
        if (Integer(text, "hidden_size") != dimensions.ContextWidth ||
            Integer(text, "max_position_embeddings") != dimensions.ContextLength ||
            heads <= 0 || dimensions.ContextWidth % heads != 0 || depth < 1 ||
            entries.Count(w => w.Name.StartsWith("text_encoder.text_model.encoder.layers.", StringComparison.Ordinal) &&
                w.Name.EndsWith(".self_attn.q_proj.weight", StringComparison.Ordinal)) != depth ||
            vae.BlockOutChannels is not { Length: > 0 and <= 12 } channels || vae.SpatialScale != dimensions.SpatialScale ||
            vae.LatentChannels != dimensions.LatentChannels || channels[0] != dimensions.VaeChannels ||
            vae.LayersPerBlock is < 1 or > 64 || vae.NormNumGroups <= 0 ||
            channels.Any(c => c is <= 0 or > 65536 || c % vae.NormNumGroups != 0) || !(vae.ScalingFactor > 0) ||
            !decoder.TryGetProperty("_class_name", out var codec) || codec.GetString() != "AutoencoderKL")
            throw new NotSupportedException("The prompt or decoder dimensions do not match the selected video implementation.");
        new UnetDirectory(unet, entries).Validate(dimensions.LatentChannels, dimensions.ContextWidth);
        var settingsForPlan = dimensions with
        {
            ContextHeads = heads,
            TemporalUnet = TemporalUnetLayout.Create(unet, vae, entries)
        };
        return bundle with { Layout = bundle.Layout with { Diffusion = settingsForPlan } };
    }
}
