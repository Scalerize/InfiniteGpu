using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Trusted module contract for original WanModel distributions. The reference
/// excludes patch sizes and the text width from its serialized constructor defaults.</summary>
internal sealed record WanDefinition(string ModelType, int Dim, int FfnDim, int NumHeads, int NumLayers,
    int InDim, int OutDim, int FreqDim = 256, int TextDim = 4096, int TextLen = 512, double Eps = 1e-6,
    bool QkNorm = true, bool CrossAttnNorm = true, int[]? PatchSize = null, int[]? WindowSize = null)
{
    internal static WanDefinition? TryRead(JsonElement input, string expected = "WanModel")
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("_class_name", out var name) ||
            name.ValueKind != JsonValueKind.String || name.GetString() != expected) return null;
        var source = input.Deserialize<WanDefinition>(ComponentCheckpoint.Encoding);
        if (source == null || source.ModelType is not ("ti2v" or "t2v") ||
            source.InDim != source.OutDim || source.InDim != (source.ModelType == "ti2v" ? 48 : 16) ||
            source.Dim <= 0 || source.NumHeads <= 0 || source.Dim % source.NumHeads != 0 ||
            source.NumLayers <= 0 || source.FfnDim <= 0 || source.TextDim <= 0 || source.TextLen <= 0 ||
            source.FreqDim <= 0 || !source.QkNorm || !source.CrossAttnNorm ||
            source.PatchSize is not (null or [1, 2, 2]) || source.WindowSize is not (null or [-1, -1]) ||
            !double.IsFinite(source.Eps) || source.Eps <= 0)
            throw new NotSupportedException("The selected video definition requires different conditioning or attention.");
        return source with { PatchSize = null, WindowSize = null };
    }

    private sealed record Manifest(bool ExpandTimesteps, double? BoundaryRatio, VideoStreams? VideoStreams)
    {
        [JsonPropertyName("_class_name")] public string Pipeline => "WanPipeline";
        public string[] Transformer => ["diffusers", "WanTransformer3DModel"];
        [JsonPropertyName("transformer_2")] public string[]? Second => BoundaryRatio == null ? null : Transformer;
        public string[] Vae => ["diffusers", "AutoencoderKLWan"];
        public string[] TextEncoder => ["transformers", "UMT5EncoderModel"];
        public string[] Tokenizer => ["transformers", "T5TokenizerFast"];
        public string[] Scheduler => ["diffusers",
            VideoStreams?.Paired == true ? "FlowMatchEulerDiscreteScheduler" : "UniPCMultistepScheduler"];
        // Included in the stage-cache identity. Advance when a parameter binding changes.
        public int ComponentSchema => 1;
    }

    private sealed record Transformer(int AttentionHeadDim, int NumAttentionHeads, int NumLayers, int FreqDim,
        int InChannels, int OutChannels, int TextDim, int FfnDim, double Eps, int TextLen, VideoStreams? VideoStreams)
    {
        public int[] PatchSize => [1, 2, 2];
        public bool CrossAttnNorm => true;
        public string QkNorm => "rms_norm_across_heads";
        public bool NativeProcessing => true;
        public string DefaultNegativePrompt => WanDefaults.Negative;
    }

    private sealed record Scheduler(double FlowShift, double? HighGuidance, double? LowGuidance)
    {
        [JsonPropertyName("_class_name")] public string Kind => "UniPCMultistepScheduler";
        public string PredictionType => "flow_prediction";
        public bool NativeFlow => true;
        public int NumTrainTimesteps => 1000;
        public int SolverOrder => 2;
    }

    private sealed record Encoder(int DModel, int NumHeads, int NumLayers, int RelativeAttentionNumBuckets,
        bool ScalableAttention)
    {
        public string FeedForwardProj => "gated-gelu";
        public double LayerNormEpsilon => 1e-6;
        public int RelativeAttentionMaxDistance => 128;
        public int EosTokenId => 1;
    }

    internal JsonElement Describe(List<PipelineFile> files, WeightSlice[] tensors, bool dual,
        VideoStreams? streams = null, IReadOnlyDictionary<string, JsonElement>? descriptions = null)
    {
        // Follow the module's defaults, then verify every declared dimension against
        // all mapped parameters in the same TensorSchema path used by Diffusers.
        var bias = tensors.SingleOrDefault(t => t.Name == DenoisingStack.Stack + "0" + DenoisingStack.Bias);
        if (bias?.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue] ||
            ModelType == "ti2v" && !tensors.Any(t => t.Name == "vae.encoder.conv_in.weight"))
            throw new NotSupportedException(TensorProgram.Incomplete);
        int layers = tensors.Count(t => t.Name.StartsWith(DenoisingStack.Stack, StringComparison.Ordinal) &&
            t.Name.EndsWith(".layer.0.SelfAttention.q.weight", StringComparison.Ordinal));
        var encoder = new Encoder(TextDim, (int)bias.Dimensions[1], layers, (int)bias.Dimensions[0],
            tensors.Any(t => t.Name == DenoisingStack.Stack + "1" + DenoisingStack.Bias));
        var transformer = new Transformer(Dim / NumHeads, NumHeads, NumLayers, FreqDim, InDim, OutDim,
            TextDim, FfnDim, Eps, TextLen, streams);
        var manifest = ComponentCheckpoint.Describe("model_index.json",
            new Manifest(ModelType == "ti2v" && streams == null, dual ? 0.875 : null, streams));
        files.Add(manifest);
        Add("text_encoder.config.json", "text_encoder", encoder);
        files.Add(ComponentCheckpoint.Describe("transformer.config.json", transformer));
        if (dual) files.Add(ComponentCheckpoint.Describe("transformer_2.config.json", transformer));
        Add("vae.config.json", "vae", WanDefaults.Codec(InDim));
        Add("scheduler_config.json", "scheduler", streams?.Paired == true ?
            new { _class_name = "FlowMatchEulerDiscreteScheduler", num_train_timesteps = 1000, shift = 1.0 } :
            new Scheduler(dual ? 12 : 5, dual ? 4 : null, dual ? 3 : null));
        return JsonSerializer.Deserialize<JsonElement>(manifest.Content!);

        void Add(string name, string role, object defaults)
        {
            object description = descriptions != null && descriptions.TryGetValue(role, out var value) ? value : defaults;
            files.Add(ComponentCheckpoint.Describe(name, description));
        }
    }
}
