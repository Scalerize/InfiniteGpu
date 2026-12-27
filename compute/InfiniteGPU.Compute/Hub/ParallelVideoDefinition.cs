using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Bind the exported prediction intervals and each locally declared component.
/// A training path in a modular save is provenance, never a fallback repository.</summary>
internal static class ParallelVideoDefinition
{
    private sealed record Manifest(JsonElement TextConfig)
    {
        [JsonPropertyName("_class_name")] public string Pipeline => "PAN2ModularPipeline";
        public string[] Transformer => ["diffusers", "PAN2Transformer3DModel"];
        public string[] Vae => ["diffusers", "AutoencoderKLWan"];
        public string[] TextEncoder => ["transformers", "Qwen3_5TextModel"];
        public string[] Tokenizer => ["transformers", "Qwen2Tokenizer"];
        public string[] Scheduler => ["diffusers", "FlowMatchEulerDiscreteScheduler"];
    }

    internal static DecoderConfig Language(JsonElement config, IReadOnlyCollection<WeightSlice> tensors)
    {
        if (!config.TryGetProperty("model_type", out var type) || type.GetString() != "qwen3_5_text" ||
            config.TryGetProperty("attn_output_gate", out var gate) && !gate.GetBoolean() ||
            DecoderConfig.TryFromDelta(config, tensors, encoderOnly: true) is not
                { Delta: { Prefix: DenoisingStack.Text }, NumHiddenLayers: > ParallelVideo.SkipLayers } tower ||
            tower.MaxPositionEmbeddings < ParallelVideo.MaximumPrefix + ParallelVideo.MaximumPrompt)
            throw new NotSupportedException("A compatible gated recurrent text encoder is required.");
        return tower;
    }

    internal static JsonElement Describe(List<PipelineFile> files, WeightSlice[] weights,
        IReadOnlyDictionary<string, JsonElement> components)
    {
        var text = components["text_encoder"];
        var language = Language(text, weights);
        var codec = components["vae"];
        var transformer = ComponentCheckpoint.Read<ParallelVideoSettings>(components["transformer"]);
        var sampling = ComponentCheckpoint.Read<ParallelSchedule>(components["sampling"]);
        sampling.Validate(transformer.PddSteps);
        var schedule = components["scheduler"];
        if (schedule.GetProperty("_class_name").GetString() != "FlowMatchEulerDiscreteScheduler" ||
            schedule.GetProperty("num_train_timesteps").GetInt32() != 1000 ||
            schedule.GetProperty("shift").GetDouble() != sampling.VideoSchedulerShift ||
            codec.GetProperty("_class_name").GetString() != "AutoencoderKLWan")
            throw new NotSupportedException("The selected video codec or sampler is incompatible with the trained partition.");

        var manifest = ComponentCheckpoint.Describe("model_index.json", new Manifest(text));
        files.Add(manifest);
        files.Add(ComponentCheckpoint.Describe("text_encoder.config.json", language));
        files.Add(ComponentCheckpoint.Describe("transformer.config.json", transformer));
        files.Add(ComponentCheckpoint.Describe<object>("vae.config.json", codec));
        files.Add(ComponentCheckpoint.Describe("scheduler_config.json", sampling));
        return JsonElement.Parse(manifest.Content!);
    }

    internal static void Validate(DenoisingStack path, ParallelVideo plan, JsonElement language, JsonElement denoiser,
        JsonElement schedule)
    {
        var expected = JsonSerializer.SerializeToElement(plan.Language, ComponentCheckpoint.Encoding);
        if (!JsonElement.DeepEquals(expected, language))
            throw new NotSupportedException("The recurrent text encoder does not match the selected manifest.");
        ComponentCheckpoint.Read<ParallelVideoSettings>(denoiser).Validate(path, plan);
        ComponentCheckpoint.Read<ParallelSchedule>(schedule).Validate(plan.Steps);
    }
}
