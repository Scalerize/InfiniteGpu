using System.Text.Json;
using System.Text.Json.Nodes;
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
        bool experts = Active("transformer_2");
        string? known = kind switch
        {
            "WanPipeline" or "WanImageToVideoPipeline" => Wan,
            "StableDiffusionPipeline" or "StableDiffusionImg2ImgPipeline" => Stable,
            "StableVideoDiffusionPipeline" => Video,
            _ => null
        };
        if (known == null && Role("transformer", "diffusers") == "HunyuanVideoTransformer3DModel" &&
            Role("vae", "diffusers") == "AutoencoderKLHunyuanVideo" &&
            Role("text_encoder", "transformers") == "LlamaModel" &&
            Role("text_encoder_2", "transformers") == "CLIPTextModel" &&
            Role("tokenizer", "transformers") is "LlamaTokenizerFast" or "LlamaTokenizer" &&
            Role("tokenizer_2", "transformers") is "CLIPTokenizer" or "CLIPTokenizerFast" &&
            Role("scheduler", "diffusers") == "FlowMatchEulerDiscreteScheduler" &&
            !experts && !Active("controlnet") && Only(Hunyuan)) return Hunyuan;
        if (known == null && Role("transformer", "diffusers") == "HunyuanVideo15Transformer3DModel" &&
            Role("vae", "diffusers") == "AutoencoderKLHunyuanVideo15" &&
            Role("text_encoder", "transformers") == "Qwen2_5_VLTextModel" &&
            Role("text_encoder_2", "transformers") == "T5EncoderModel" &&
            Role("tokenizer", "transformers") is "Qwen2Tokenizer" or "Qwen2TokenizerFast" &&
            Role("tokenizer_2", "transformers") == "ByT5Tokenizer" &&
            (!Active("guider") || Role("guider", "diffusers") == "ClassifierFreeGuidance") &&
            Role("scheduler", "diffusers") == "FlowMatchEulerDiscreteScheduler" &&
            !experts && !Active("controlnet") && Only(GlyphVideo)) return GlyphVideo;
        if (Active("text_encoder_2") || Active("controlnet"))
            throw new NotSupportedException("The model declares a second text encoder or conditioning network.");
        if (experts && (Role("transformer", "diffusers") != "WanTransformer3DModel" ||
            Role("transformer_2", "diffusers") != "WanTransformer3DModel" ||
            Role("vae", "diffusers") != "AutoencoderKLWan" ||
            Boundary(config) == null))
            throw new NotSupportedException("The declared denoisers require an explicit compatible noise schedule.");

        // Legacy manifests can omit a role. A named pipeline never takes
        // precedence over an explicit, incompatible component declaration.
        if (known != null) return Standard(known) ? known :
            throw new NotSupportedException("The selected pipeline and its declared components disagree.");
        string? scheduler = Role("scheduler", "diffusers");
        string? codec = Role("vae", "diffusers");
        string? text = Role("text_encoder", "transformers");
        string? tokenizer = Role("tokenizer", "transformers");
        if (kind == "MiniMaxH3ModularPipeline" && codec == "AutoencoderKLMiniMaxH3" &&
            Role("transformer", "diffusers") == "MiniMaxH3Transformer3DModel" &&
            text == "Qwen3VLForConditionalGeneration" && tokenizer == "Qwen2TokenizerFast" &&
            scheduler == "MiniMaxH3Scheduler" && Only(Packed)) return Packed;
        if (codec == "AutoencoderKLLTX2Video" && Role("transformer", "diffusers") == "LTX2VideoTransformer3DModel" &&
            text is "Gemma3ForConditionalGeneration" or "Gemma4UnifiedForConditionalGeneration" &&
            tokenizer is "GemmaTokenizerFast" or "GemmaTokenizer" or "Gemma4Tokenizer" &&
            (Role("connectors", "diffusers") ?? Role("connectors", "ltx2")) == "LTX2TextConnectors" &&
            Role("audio_vae", "diffusers") == "AutoencoderKLLTX2Audio" &&
            scheduler == "FlowMatchEulerDiscreteScheduler" && Only(Ltx)) return Ltx;
        if (codec == "AutoencoderKLWan" && Role("transformer", "diffusers") == "PAN2Transformer3DModel" &&
            text == "Qwen3_5TextModel" && tokenizer == "Qwen2Tokenizer" &&
            scheduler == "FlowMatchEulerDiscreteScheduler" && Only(Parallel)) return Parallel;
        if (codec == "AutoencoderKLLTX2Video" && Role("transformer", "sana") == "SanaVideo25Model" &&
            text == "Qwen3VLForConditionalGeneration" && tokenizer == "Qwen2TokenizerFast" &&
            Role("scheduler", "sana") == "AVSamplerConfig" && Only(Sana)) return Sana;
        if (codec == "AutoencoderKLCogVideoX" && Role("transformer", "diffusers") == "CogVideoXTransformer3DModel" &&
            text == "T5EncoderModel" && tokenizer is "T5Tokenizer" or "T5TokenizerFast" &&
            scheduler == "CogVideoXDDIMScheduler" && Only(CogVideo)) return CogVideo;
        if (Standard(Wan)) return Wan;
        if (Standard(Stable)) return Stable;
        if (codec == "AutoencoderKL" && text == "CLIPTextModel" &&
            tokenizer is "CLIPTokenizer" or "CLIPTokenizerFast" &&
            scheduler is "DDIMScheduler" or "EulerDiscreteScheduler" or "PNDMScheduler" &&
            (Role("unet", "diffusers") == "UNet3DConditionModel" || Role("unet", "models.caT") == "caT") &&
            Only(TemporalUnet)) return TemporalUnet;
        if (Standard(Video)) return Video;
        throw new NotSupportedException("The diffusion component descriptions do not match a supported pipeline.");

        bool Standard(string architecture)
        {
            if (!Only(architecture)) return false;
            return architecture switch
            {
                Wan => Match("vae", "diffusers", "AutoencoderKLWan") &&
                    Match("transformer", "diffusers", "WanTransformer3DModel") &&
                    Match("text_encoder", "transformers", "UMT5EncoderModel", "T5EncoderModel") &&
                    Match("tokenizer", "transformers", "T5Tokenizer", "T5TokenizerFast") &&
                    Match("scheduler", "diffusers", "UniPCMultistepScheduler", "FlowMatchEulerDiscreteScheduler"),
                Stable => Match("vae", "diffusers", "AutoencoderKL") &&
                    Match("unet", "diffusers", "UNet2DConditionModel") &&
                    Match("text_encoder", "transformers", "CLIPTextModel") &&
                    Match("tokenizer", "transformers", "CLIPTokenizer", "CLIPTokenizerFast") &&
                    Match("scheduler", "diffusers", "PNDMScheduler", "DDIMScheduler", "EulerDiscreteScheduler"),
                Video => Match("vae", "diffusers", "AutoencoderKLTemporalDecoder") &&
                    Match("unet", "diffusers", "UNetSpatioTemporalConditionModel") &&
                    Match("image_encoder", "transformers", "CLIPVisionModelWithProjection") &&
                    Match("scheduler", "diffusers", "EulerDiscreteScheduler"),
                _ => false
            };

            bool Match(string key, string library, params ReadOnlySpan<string> classes) =>
                !config.TryGetProperty(key, out _) ? known == architecture :
                    Role(key, library) is { } type && classes.Contains(type);
        }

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
                if (item.Name == "scheduler" || item.Name == "quantization_config" && architecture is Wan or Ltx or Packed ||
                    allowed.Contains(item.Name) ||
                    item.Name == "transformer_2" && experts && architecture == Wan ||
                    item.Name == "video_streams" && architecture == Wan && Planning.VideoStreams.Read(config) != null ||
                    item.Name == "tokenizer" && architecture != Video ||
                    item.Name == "tokenizer_2" && architecture is Hunyuan or GlyphVideo ||
                    item.Name == "guider" && architecture == GlyphVideo ||
                    item.Name == "text_config" && architecture is Parallel or Ltx ||
                    architecture == Ltx && Auxiliary(item.Name) ||
                    item.Name == "feature_extractor" && Role(item.Name, "transformers") is "CLIPImageProcessor" or "CLIPFeatureExtractor")
                    continue;
                if (item.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object && Active(item.Name)) return false;
            }
            return true;
        }

        // Fixed-duration, text-only rendering uses the convolutional VAE. Optional
        // prompt enhancement, duration prediction and audio decoding are inactive.
        bool Auxiliary(string name) => name switch
        {
            "vocoder" => (Role(name, "diffusers") ?? Role(name, "ltx2")) is "LTX2Vocoder" or "LTX2VocoderWithBWE",
            "processor" => Role(name, "transformers") is "Gemma3Processor" or "Gemma4Processor" or "Gemma4UnifiedProcessor",
            "prompt_enhancer" => Role(name, "transformers") == "Gemma4ForConditionalGeneration",
            "duration_head" => (Role(name, "diffusers") ?? Role(name, "ltx2")) == "LTX2DurationHead",
            _ => false
        };
    }

    public static double? Boundary(JsonElement config)
    {
        if (!config.TryGetProperty("transformer_2", out var other) || other.ValueKind == JsonValueKind.Null ||
            other.ValueKind == JsonValueKind.Array && other.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Null))
            return null;
        if (config.TryGetProperty("boundary_ratio", out var ratio) && ratio.ValueKind == JsonValueKind.Number &&
            ratio.TryGetDouble(out var split) && split is > 0 and < 1) return split;
        throw new NotSupportedException("The two denoisers need a valid noise boundary.");
    }

    /// <summary>Component configs describe physical storage. The graph manifest describes
    /// logical operators. Build the same combined description at inspection and execution
    /// time, leaving the original pinned files and their digests intact.</summary>
    public static JsonElement WithProjectionStorage(JsonElement manifest, JsonElement first, JsonElement? second)
    {
        static JsonElement? Storage(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) throw new NotSupportedException(TensorProgram.Incomplete);
            if (!root.TryGetProperty("quantization_config", out var value) || value.ValueKind == JsonValueKind.Null)
                return null;
            if (!ByteCheckpoint.Described(root))
                throw new NotSupportedException("Unsupported component quantization.");
            return value;
        }
        var declared = Storage(first);
        if (second is { } other)
        {
            var alternative = Storage(other);
            if (declared.HasValue != alternative.HasValue || declared.HasValue &&
                !JsonElement.DeepEquals(declared.Value, alternative!.Value))
                throw new NotSupportedException("The two denoisers use incompatible quantization settings.");
        }
        if (Storage(manifest) is { } existing &&
            (declared == null || !JsonElement.DeepEquals(existing, declared.Value)))
            throw new NotSupportedException("The manifest and component disagree on weight encoding.");
        if (declared == null) return manifest;
        var result = JsonSerializer.SerializeToNode(manifest)!.AsObject();
        result["quantization_config"] = JsonSerializer.SerializeToNode(declared.Value);
        return JsonSerializer.SerializeToElement(result);
    }
}
