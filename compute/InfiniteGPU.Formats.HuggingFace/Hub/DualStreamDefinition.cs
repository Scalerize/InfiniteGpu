using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static InfiniteGPU.Compute.Hub.ComponentCheckpoint;

namespace InfiniteGPU.Compute.Hub;

internal static class DualStreamDefinition
{
    internal static JsonElement Describe(List<PipelineFile> files, WeightSlice[] weights,
        IReadOnlyDictionary<string, JsonElement> components)
    {
        var language = Read<CausalPromptSettings>(components["text_encoder"].GetProperty("text_config"));
        var clip = Read<PooledPromptSettings>(components["text_encoder_2"].GetProperty("text_config"));
        var codec = Read<CausalVideoSettings>(components["vae"]);
        var transformer = DualStreamSettings.FromNative(weights);
        var index = ComponentCheckpoint.Describe("model_index.json", new Dictionary<string, object>
        {
            ["_class_name"] = "HunyuanVideoPipeline",
            ["component_schema"] = 1,
            ["text_encoder"] = new[] { "transformers", "LlamaModel" },
            ["text_encoder_2"] = new[] { "transformers", "CLIPTextModel" },
            ["tokenizer"] = new[] { "transformers", "LlamaTokenizerFast" },
            ["tokenizer_2"] = new[] { "transformers", "CLIPTokenizer" },
            ["scheduler"] = new[] { "diffusers", "FlowMatchEulerDiscreteScheduler" },
            ["transformer"] = new[] { "diffusers", "HunyuanVideoTransformer3DModel" },
            ["vae"] = new[] { "diffusers", "AutoencoderKLHunyuanVideo" },
            ["text_attention_heads"] = language.NumAttentionHeads,
            ["pooled_attention_heads"] = clip.NumAttentionHeads
        });
        files.Add(index);
        files.Add(ComponentCheckpoint.Describe("text_encoder.config.json", language));
        files.Add(ComponentCheckpoint.Describe("text_encoder_2.config.json", clip));
        files.Add(ComponentCheckpoint.Describe("transformer.config.json", transformer));
        files.Add(ComponentCheckpoint.Describe("vae.config.json", codec));
        files.Add(ComponentCheckpoint.Describe("scheduler_config.json", new Dictionary<string, object>
        {
            ["_class_name"] = "FlowMatchEulerDiscreteScheduler", ["shift"] = 7.0, ["num_train_timesteps"] = 1000
        }));
        return JsonSerializer.Deserialize<JsonElement>(index.Content!);
    }

    internal static JsonElement WithHeads(JsonElement manifest, JsonElement language, JsonElement clip)
    {
        var merged = JsonSerializer.SerializeToNode(manifest)!.AsObject();
        merged["text_attention_heads"] = Read<CausalPromptSettings>(language).NumAttentionHeads;
        if (clip.TryGetProperty("model_type", out var model) && model.GetString() == "t5")
            merged["pooled_attention_heads"] = clip.GetProperty("num_heads").GetInt32();
        else merged["pooled_attention_heads"] = Read<PooledPromptSettings>(clip).NumAttentionHeads;
        return JsonSerializer.SerializeToElement(merged);
    }

    internal static void Validate(DenoisingStack path, DualStreamVideo video, Dictionary<string, WeightSlice> weights,
        JsonElement language, JsonElement clip, JsonElement transformer, JsonElement codec)
    {
        var denoiser = Read<DualStreamSettings>(transformer);
        var decoder = Read<CausalVideoSettings>(codec);
        if (video.Glyph)
            GlyphVideoDefinition.Validate(path, video, weights, language, clip, denoiser, decoder);
        else
        {
            Read<CausalPromptSettings>(language).Validate(path, video, weights[path.Embedding].Dimensions[0]);
            Read<PooledPromptSettings>(clip).Validate(video,
                weights[DualStreamVideo.Pooled + "embeddings.token_embedding.weight"].Dimensions[0]);
        }
        denoiser.Validate(path, video);
        decoder.Validate(video);
    }
}
