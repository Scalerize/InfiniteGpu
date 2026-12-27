using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed record AudioVideoSchedule
{
    [JsonPropertyName("_class_name")] public string Kind { get; init; } = "AVSamplerConfig";
    public float VideoShift { get; init; } = 12;
    public float AudioShift { get; init; } = 3;
    public float HighNoiseGuidance { get; init; } = 3;
    public float AudioGuidance { get; init; } = 7;
    public double Threshold { get; init; } = 0.85;
    public double VideoMinimum { get; init; } = 0.5;
    public double AudioMinimum { get; init; } = 0.3;
    public double Rescale { get; init; } = 0.7;
    public double Eta { get; init; } = 0.6;
}

internal static class AudioVideoDefinition
{
    private sealed record Manifest(int TextAttentionHeads)
    {
        [JsonPropertyName("_class_name")] public string Pipeline => "SanaVideo25";
        public string[] Transformer => ["sana", "SanaVideo25Model"];
        public string[] Vae => ["diffusers", "AutoencoderKLLTX2Video"];
        public string[] TextEncoder => ["transformers", "Qwen3VLForConditionalGeneration"];
        public string[] Tokenizer => ["transformers", "Qwen2TokenizerFast"];
        public string[] Scheduler => ["sana", "AVSamplerConfig"];
        public int ComponentSchema => 1;
    }

    private sealed record AudioCodec([property: JsonPropertyName("_class_name")] string Kind, int LatentChannels);

    internal static AudioVideoTransformer Measure(IReadOnlyDictionary<string, WeightSlice> weights)
    {
        const string video = "transformer.video.", audio = "transformer.audio.";
        int layers = weights.Keys.Count(k => k.StartsWith(video + "blocks.", StringComparison.Ordinal) &&
            k.EndsWith(".attn.qkv.weight", StringComparison.Ordinal));
        int width = Size(video + "x_embedder.proj.weight");
        int dimension = Size(video + "blocks.0.attn.o_norm.weight");
        int sound = Size(audio + "x_embedder.weight");
        int soundHead = Size(audio + "blocks.0.attn.q_norm.weight");
        int channels = Size(audio + "proj_out.weight");
        if (layers < 2 || layers % 4 != 0 || dimension < 6 || dimension % 2 != 0 || width % (2L * dimension) != 0 ||
            soundHead < 2 || soundHead % 2 != 0 || sound % soundHead != 0 || channels % 2 != 0)
            throw new NotSupportedException("Invalid audio and visual attention heads.");
        // The reference leaves nn.RMSNorm.eps unset on this branch. Its
        // machine epsilon depends on the dtype used before promotion.
        double epsilon = weights[audio + "blocks.0.attn.q_norm.weight"].DType switch
        {
            "BF16" => 1.0 / 128, "F16" => 1.0 / 1024, _ => 1.0 / 8388608
        };
        return new(layers, width, dimension, sound, soundHead, channels, epsilon);

        int Size(string key) => weights.TryGetValue(key, out var item) &&
            item.Dimensions is [> 0 and <= int.MaxValue, ..] ? (int)item.Dimensions[0] :
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    internal static JsonElement Describe(List<PipelineFile> files, WeightSlice[] weights,
        IReadOnlyDictionary<string, JsonElement> components)
    {
        var language = CausalPromptSettings.VisualLanguage(components["text_encoder"].GetProperty("text_config"));
        var codec = ComponentCheckpoint.Read<LtxVideoSettings>(components["video_vae"]);
        var audio = ComponentCheckpoint.Read<AudioCodec>(components["audio_vae"]);
        var table = weights.ToDictionary(w => w.Name, StringComparer.Ordinal);
        var transformer = Measure(table);
        // Only the coupled audio state participates in RGB prediction. The
        // waveform decoder remains unassigned for a silent video destination.
        if (audio.Kind != "AutoencoderKLMiniMaxH3Audio" || audio.LatentChannels <= 0 ||
            table["audio_vae.dec_in_proj.weight"].Dimensions is not [_, var input, 1] ||
            input != audio.LatentChannels || 2 * input != transformer.AudioChannels)
            throw new NotSupportedException("The selected audio codec has incompatible latent channels.");
        var index = ComponentCheckpoint.Describe("model_index.json", new Manifest(language.NumAttentionHeads));
        files.Add(index);
        files.Add(ComponentCheckpoint.Describe("text_encoder.config.json", language));
        files.Add(ComponentCheckpoint.Describe("transformer.config.json", transformer));
        files.Add(ComponentCheckpoint.Describe("vae.config.json", codec));
        files.Add(ComponentCheckpoint.Describe("scheduler_config.json", new AudioVideoSchedule()));
        return JsonElement.Parse(index.Content!);
    }

    internal static void Validate(DenoisingStack path, AudioVideo coupled, long rows, JsonElement language,
        JsonElement transformer, JsonElement codec, JsonElement schedule)
    {
        var prompt = CausalPromptSettings.VisualLanguage(language);
        if (ComponentCheckpoint.Read<AudioVideoTransformer>(transformer) != coupled.Transformer ||
            ComponentCheckpoint.Read<AudioVideoSchedule>(schedule) != new AudioVideoSchedule())
            throw new NotSupportedException("Incompatible joint audiovisual conditioning or schedule.");
        prompt.ValidateDimensions(path, rows, coupled.KeyValueWidth, 0,
            AudioVideoTransformer.MaximumPrompt + AudioVideoTransformer.MaximumPrefix);
        ComponentCheckpoint.Read<LtxVideoSettings>(codec).Validate(coupled.Decoder);
    }
}
