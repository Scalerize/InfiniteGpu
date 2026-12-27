using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

internal static class PackedVideoDefinition
{
    private sealed record Manifest(int TextAttentionHeads, int DecoderHeads)
    {
        [JsonPropertyName("_class_name")] public string Pipeline => "MiniMaxH3ModularPipeline";
        public string[] Transformer => ["diffusers", "MiniMaxH3Transformer3DModel"];
        public string[] Vae => ["diffusers", "AutoencoderKLMiniMaxH3"];
        public string[] TextEncoder => ["transformers", "Qwen3VLForConditionalGeneration"];
        public string[] Tokenizer => ["transformers", "Qwen2TokenizerFast"];
        public string[] Scheduler => ["diffusers", "MiniMaxH3Scheduler"];
    }

    private sealed record AudioCodec([property: JsonPropertyName("_class_name")] string Kind,
        int LatentChannels, int SamplingRate);

    internal static JsonElement Describe(List<PipelineFile> files, IReadOnlyDictionary<string, JsonElement> components,
        IReadOnlyDictionary<string, WeightSlice>? state = null, ProjectionEncoding encoding = ProjectionEncoding.Dense,
        DirectPixelOverlay? direct = null)
    {
        var source = components["text_encoder"];
        if (!source.TryGetProperty("model_type", out var family) || family.ValueKind != JsonValueKind.String ||
            !family.ValueEquals("qwen3_vl") || !source.TryGetProperty("architectures", out var models) ||
            models.ValueKind != JsonValueKind.Array || models.GetArrayLength() != 1 ||
            models[0].ValueKind != JsonValueKind.String || !models[0].ValueEquals("Qwen3VLForConditionalGeneration") ||
            !source.TryGetProperty("text_config", out var language) || language.ValueKind != JsonValueKind.Object)
            throw new NotSupportedException("The selected conditioner is not a Qwen3-VL language tower.");
        var prompt = CausalPromptSettings.VisualLanguage(language);
        var model = ComponentCheckpoint.Read<PackedTransformerSettings>(components["transformer"]).Geometry(prompt.HiddenSize);
        if (state != null) model = PackedVideoState.Read(model, state);
        var decoder = ComponentCheckpoint.Read<PatchDecoderSettings>(components["vae"]);
        var audio = ComponentCheckpoint.Read<AudioCodec>(components["audio_vae"]);
        if (audio.Kind != "AutoencoderKLMiniMaxH3Audio" || audio.LatentChannels != model.AudioChannels ||
            audio.SamplingRate != 32000)
            throw new NotSupportedException("Incompatible latent audio specification.");
        var schedule = PackedSchedule.From(components["scheduler"], components["audio_scheduler"]);
        if (decoder.DirectPixels) throw new InvalidDataException("A video library cannot select a direct readout.");
        if (direct != null)
        {
            if (model.Layers != direct.Layers || model.CurveRows == 0 || !model.Stacked ||
                decoder.DecoderNumLayers < direct.DecoderDepth || encoding != ProjectionEncoding.Int8)
                throw new InvalidDataException("The selected pruned denoiser and direct head are incompatible.");
            decoder = decoder with { DecoderNumLayers = direct.DecoderDepth, DirectPixels = true };
            schedule = PackedSchedule.Direct;
        }
        var index = ProjectionCalibration.Describe("model_index.json", new Manifest(prompt.NumAttentionHeads,
            decoder.DecoderNumAttentionHeads), encoding);
        files.Add(index);
        files.Add(ComponentCheckpoint.Describe("text_encoder.config.json", prompt));
        files.Add(ProjectionCalibration.Describe("transformer.config.json", model, encoding));
        files.Add(ComponentCheckpoint.Describe("vae.config.json", decoder));
        files.Add(ComponentCheckpoint.Describe("scheduler_config.json", schedule));
        return JsonElement.Parse(index.Content!);
    }

    internal static void Validate(DenoisingStack path, PackedVideo plan, long rows, JsonElement language,
        JsonElement transformer, JsonElement codec, JsonElement schedule)
    {
        var prompt = CausalPromptSettings.VisualLanguage(language);
        prompt.ValidateDimensions(path, rows, plan.KeyValueWidth, plan.TextDepth - path.TextLayers,
            PackedGeometry.MaximumPrompt);
        var timing = ComponentCheckpoint.Read<PackedSchedule>(schedule);
        if (ComponentCheckpoint.Read<PackedGeometry>(transformer) != plan.Transformer ||
            ComponentCheckpoint.Read<PatchDecoderSettings>(codec).Geometry(plan.Transformer.Channels) != plan.Decoder ||
            timing.DirectPixels != plan.Decoder.DirectPixels || timing.DirectPixels && timing != PackedSchedule.Direct ||
            !(timing.VideoShift > 0) || !(timing.AudioShift > 0))
            throw new NotSupportedException("The packed component descriptors differ from their parameter shapes.");
    }
}
