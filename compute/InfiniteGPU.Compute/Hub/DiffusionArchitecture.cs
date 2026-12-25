using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public static partial class DiffusionArchitecture
{
    internal static bool IsManifest(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("vae", out _) &&
        (root.TryGetProperty("_class_name", out _) || root.TryGetProperty("scheduler", out _) &&
            (root.TryGetProperty("transformer", out _) || root.TryGetProperty("unet", out _)));

    public static string Read(JsonElement config)
    {
        if (!IsManifest(config)) throw new NotSupportedException(TensorProgram.Missing);
        string? kind = config.TryGetProperty("_class_name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString() : null;
        if (Active("transformer_2") || Active("text_encoder_2") || Active("controlnet"))
            throw new NotSupportedException("The model declares a second denoiser, text encoder or conditioning network.");

        // Legacy manifests can omit the loader descriptors. For custom manifests require
        // every operation to be described by a supported component in a known role.
        if (kind is "WanPipeline" or "WanImageToVideoPipeline") return Wan;
        if (kind is "StableDiffusionPipeline" or "StableDiffusionImg2ImgPipeline") return Stable;
        if (kind == "StableVideoDiffusionPipeline") return Video;
        string? scheduler = Role("scheduler", "diffusers");
        string? codec = Role("vae", "diffusers");
        string? text = Role("text_encoder", "transformers");
        string? tokenizer = Role("tokenizer", "transformers");
        if (codec == "AutoencoderKLWan" && Role("transformer", "diffusers") == "WanTransformer3DModel" &&
            text is "UMT5EncoderModel" or "T5EncoderModel" && tokenizer is "T5Tokenizer" or "T5TokenizerFast" &&
            scheduler is "UniPCMultistepScheduler" or "FlowMatchEulerDiscreteScheduler" && Only(Wan)) return Wan;
        if (codec == "AutoencoderKL" && Role("unet", "diffusers") == "UNet2DConditionModel" &&
            text == "CLIPTextModel" && tokenizer is "CLIPTokenizer" or "CLIPTokenizerFast" &&
            scheduler is "PNDMScheduler" or "DDIMScheduler" or "EulerDiscreteScheduler" && Only(Stable)) return Stable;
        if (codec == "AutoencoderKLTemporalDecoder" && Role("unet", "diffusers") == "UNetSpatioTemporalConditionModel" &&
            Role("image_encoder", "transformers") == "CLIPVisionModelWithProjection" &&
            scheduler == "EulerDiscreteScheduler" && Only(Video)) return Video;
        throw new NotSupportedException("The diffusion component descriptions do not match a supported pipeline.");

        string? Role(string key, string library) =>
            config.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array &&
            value.GetArrayLength() == 2 && value[0].ValueKind == JsonValueKind.String && value[0].GetString() == library &&
            value[1].ValueKind == JsonValueKind.String ? value[1].GetString() : null;

        bool Active(string key) => config.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null &&
            (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Null));

        bool Only(string architecture)
        {
            var allowed = Components(architecture);
            foreach (var item in config.EnumerateObject())
            {
                if (item.Name == "scheduler" || allowed.Contains(item.Name) ||
                    item.Name == "tokenizer" && architecture != Video ||
                    item.Name == "feature_extractor" && Role(item.Name, "transformers") is "CLIPImageProcessor" or "CLIPFeatureExtractor")
                    continue;
                if (item.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object && Active(item.Name)) return false;
            }
            return true;
        }
    }
}
