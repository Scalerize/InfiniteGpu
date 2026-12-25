using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? HybridProgram(JsonElement? codec)
    {
        var decoder = DecoderConfig.TryFromHybrid(_config, _tensors.Values);
        if (decoder?.Hybrid is not { } tower) return null;
        var text = _config.TryGetProperty("text_config", out var nested) ? nested : _config;
        const string suffix = "language_model.";
        string prefix = tower.Prefix.EndsWith(suffix, StringComparison.Ordinal)
            ? tower.Prefix[..^suffix.Length] : tower.Prefix;
        HybridGeometry? audio = null;
        HybridVisionGeometry? vision = null;
        FoldedPatches? folded = null;
        HybridCodeGeometry? codes = null;
        HybridCodecGeometry? output = null;
        int filters = 0, channels = 0;
        if (_config.TryGetProperty("vision_config", out var image) && image.ValueKind == JsonValueKind.Object &&
            Has(prefix + "vision_tower.patchifier.weight"))
            vision = BindHybridVision(_config, prefix);
        else if (Prefix("vision_tower.embeddings.patch_embedding.weight") is { } visualRoot &&
            Has(visualRoot + "multi_modal_projector.linear_1.weight"))
            folded = BindFoldedPatches(visualRoot + "vision_tower.", visualRoot + "multi_modal_projector",
                tower.Geometry.Width);
        if (_config.TryGetProperty("audio_encoder_config", out var sound) && sound.ValueKind == JsonValueKind.Object &&
            Has(prefix + "audio_encoder.downsample.conv_in.weight"))
        {
            audio = BindHybridAudio(sound, prefix, tower.Geometry.Width);
            filters = sound.GetProperty("num_mel_bins").GetInt32();
            channels = sound.GetProperty("conv_channels").GetInt32();
        }
        if (codec is { } config && _config.TryGetProperty("depth_config", out var depth) &&
            depth.ValueKind == JsonValueKind.Object && Has(prefix + "codebook_embedding.weight"))
        {
            codes = BindHybridCodes(_config, prefix);
            output = BindHybridCodec(config);
            output.Validate(codes);
        }
        var model = new HybridModel(tower, prefix, tower.Token(text, "bos_token_id"), tower.Token(text, "eos_token_id"),
            tower.Token(_config, "image_token_id"), tower.Token(_config, "video_token_id"), tower.Token(_config, "audio_token_id"),
            tower.AudioStartToken, audio, vision, codes, output, filters, channels) { Folded = folded };
        _decoder = decoder;
        Resolved["hybrid"] = JsonSerializer.SerializeToNode(model, HybridModel.Options);
        return new(HybridModel.Implementation, model.Tasks());
    }
}
