using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed record CausalPromptSettings
{
    public string ModelType { get; init; } = "llama";
    public int HiddenSize { get; init; } = 4096;
    public int IntermediateSize { get; init; } = 11008;
    public int NumAttentionHeads { get; init; } = 32;
    public int? NumKeyValueHeads { get; init; }
    public int NumHiddenLayers { get; init; } = 32;
    public int MaxPositionEmbeddings { get; init; } = 2048;
    public int? HeadDim { get; init; }
    public double RmsNormEps { get; init; } = 1e-6;
    public double RopeTheta { get; init; } = 10000;
    public JsonElement? RopeScaling { get; init; }
    public int VocabSize { get; init; } = 32000;
    public bool AttentionBias { get; init; }
    public bool MlpBias { get; init; }
    public string HiddenAct { get; init; } = "silu";

    public static CausalPromptSettings VisualLanguage(JsonElement description,
        string expected = "qwen3_vl_text")
    {
        var prompt = ComponentCheckpoint.Read<CausalPromptSettings>(description);
        if (description.TryGetProperty("rope_parameters", out var parameters) && parameters.ValueKind != JsonValueKind.Null)
        {
            if (prompt.RopeScaling != null || parameters.ValueKind != JsonValueKind.Object ||
                !parameters.TryGetProperty("rope_theta", out var theta) || theta.ValueKind != JsonValueKind.Number ||
                description.TryGetProperty("rope_theta", out _) && theta.GetDouble() != prompt.RopeTheta)
                throw new NotSupportedException("Ambiguous causal rotary parameters.");
            prompt = prompt with { RopeTheta = theta.GetDouble(), RopeScaling = parameters.Clone() };
        }
        if (prompt.ModelType != expected || prompt.RopeScaling is { } scaling &&
            (scaling.ValueKind != JsonValueKind.Object || !scaling.TryGetProperty("rope_type", out var type) ||
                type.ValueKind != JsonValueKind.String || type.GetString() != "default"))
            throw new NotSupportedException("Unsupported visual-language rotary scaling.");
        return prompt;
    }

    [JsonIgnore] public TransformerShape Shape => new(NumHiddenLayers, HiddenSize, IntermediateSize, NumAttentionHeads,
        NumKeyValueHeads ?? NumAttentionHeads, HeadDim ?? HiddenSize / NumAttentionHeads, VocabSize,
        MaxPositionEmbeddings, false, AttentionBias, RopeTheta, RmsNormEps);

    internal void Validate(DenoisingStack path, DualStreamVideo video, long rows)
    {
        if (ModelType != "llama" || RopeScaling != null)
            throw new NotSupportedException("Expected a Llama text encoder with fixed rotary frequencies.");
        ValidateDimensions(path, rows, video.KeyValueWidth, DualStreamVideo.SkipLayers,
            DualStreamVideo.TemplateLength + DualStreamVideo.MaximumPrompt);
    }

    internal void ValidateDimensions(DenoisingStack path, long rows, int keyWidth, int skipped, int length,
        bool allowBias = false)
    {
        if (HiddenSize != path.TextWidth || IntermediateSize != path.TextExpansion ||
            NumHiddenLayers != path.TextLayers + skipped || NumAttentionHeads != path.TextHeads ||
            Shape.KeyValueHeads < 1 || NumAttentionHeads % Shape.KeyValueHeads != 0 ||
            Shape.HeadWidth < 2 || Shape.HeadWidth % 2 != 0 || (long)Shape.HeadWidth * Shape.Heads != path.TextAttention ||
            (long)Shape.HeadWidth * Shape.KeyValueHeads != keyWidth || MaxPositionEmbeddings < length ||
            VocabSize != rows || !allowBias && AttentionBias || MlpBias || HiddenAct != "silu" ||
            !double.IsFinite(RmsNormEps) || RmsNormEps <= 0 || !double.IsFinite(RopeTheta) || RopeTheta <= 0)
            throw new NotSupportedException("The selected causal text encoder is not compatible with this denoiser.");
    }
}

public sealed record PooledPromptSettings
{
    public string ModelType { get; init; } = "clip_text_model";
    public int HiddenSize { get; init; } = 512;
    public int IntermediateSize { get; init; } = 2048;
    public int NumAttentionHeads { get; init; } = 8;
    public int NumHiddenLayers { get; init; } = 12;
    public int MaxPositionEmbeddings { get; init; } = 77;
    public int VocabSize { get; init; } = 49408;
    public int EosTokenId { get; init; } = 49407;
    public double LayerNormEps { get; init; } = 1e-5;
    public string HiddenAct { get; init; } = "quick_gelu";

    internal void Validate(DualStreamVideo video, long rows)
    {
        if (ModelType != "clip_text_model" || HiddenSize != video.PoolWidth || NumHiddenLayers != video.PoolLayers ||
            IntermediateSize != video.PoolExpansion || NumAttentionHeads != video.PoolHeads ||
            MaxPositionEmbeddings != video.PoolLength || VocabSize != rows || EosTokenId < 0 || EosTokenId >= rows ||
            HiddenAct is not ("quick_gelu" or "gelu") || !double.IsFinite(LayerNormEps) || LayerNormEps <= 0)
            throw new NotSupportedException("The pooled text encoder does not match the video model.");
    }
}

public sealed record DualStreamSettings
{
    [JsonPropertyName("_class_name")] public string Model { get; init; } = "HunyuanVideoTransformer3DModel";
    public int NumAttentionHeads { get; init; } = 24;
    public int AttentionHeadDim { get; init; } = 128;
    public int InChannels { get; init; } = 16;
    public int OutChannels { get; init; } = 16;
    public int TextEmbedDim { get; init; } = 4096;
    public int PooledProjectionDim { get; init; } = 768;
    public int NumLayers { get; init; } = 20;
    [JsonIgnore] public bool Glyph => Model == "HunyuanVideo15Transformer3DModel";
    [JsonPropertyName("text_embed_2_dim")] public int TextEmbed2Dim { get; init; }
    public int ImageEmbedDim { get; init; }
    public string? TaskType { get; init; }
    public bool UseMeanflow { get; init; }
    private int? _single;
    public int NumSingleLayers { get => _single ?? (Glyph ? 0 : 40); init => _single = value; }
    public int NumRefinerLayers { get; init; } = 2;
    public int PatchSize { get; init; } = 2;
    public int PatchSizeT { get; init; } = 1;
    public int[] RopeAxesDim { get; init; } = [16, 56, 56];
    public double RopeTheta { get; init; } = 256;
    private bool? _guidance;
    public bool GuidanceEmbeds { get => _guidance ?? !Glyph; init => _guidance = value; }
    public bool NativeShiftFirst { get; init; }
    public double MlpRatio { get; init; } = 4;
    public string QkNorm { get; init; } = "rms_norm";

    internal void Validate(DenoisingStack path, DualStreamVideo video)
    {
        bool compatible = video.Glyph
            ? Glyph && TaskType == "t2v" && !UseMeanflow && !GuidanceEmbeds && NumSingleLayers == 0 &&
              InChannels == 2L * video.LatentChannels + 1 && TextEmbed2Dim == video.PoolWidth
            : Model == "HunyuanVideoTransformer3DModel" && GuidanceEmbeds &&
              InChannels == video.LatentChannels && PooledProjectionDim == video.PoolWidth;
        if (!compatible || AttentionHeadDim != video.HeadWidth ||
            (long)NumAttentionHeads * AttentionHeadDim != path.Channels ||
            NumLayers != path.Layers - video.SingleLayers || NumSingleLayers != video.SingleLayers ||
            NumRefinerLayers != video.Refiners || OutChannels != video.LatentChannels ||
            PatchSize != video.Patch || PatchSizeT != 1 || MlpRatio != 4 || QkNorm != "rms_norm" ||
            TextEmbedDim != path.TextWidth ||
            RopeAxesDim is not [> 0, > 0, > 0] || RopeAxesDim.Any(d => d % 2 != 0) ||
            RopeAxesDim.Sum(x => (long)x) != AttentionHeadDim || !double.IsFinite(RopeTheta) || RopeTheta <= 0)
            throw new NotSupportedException("The dual-stream attention dimensions or embedding operators are incompatible.");
    }

    internal static DualStreamSettings FromNative(WeightSlice[] weights)
    {
        var shapes = weights.ToDictionary(w => w.Name, w => w.Dimensions, StringComparer.Ordinal);
        int Dimension(string name, int axis)
        {
            if (!shapes.TryGetValue("transformer." + name + ".weight", out var shape) || shape.Length <= axis ||
                shape[axis] is < 1 or > int.MaxValue) throw new NotSupportedException(TensorProgram.Incomplete);
            return (int)shape[axis];
        }
        int Count(string root, string tail) => shapes.Keys.Count(k =>
            k.StartsWith("transformer." + root + ".", StringComparison.Ordinal) &&
            k.EndsWith("." + tail + ".weight", StringComparison.Ordinal));
        int head = Dimension("transformer_blocks.0.attn.norm_q", 0);
        if (head % 32 != 0) throw new NotSupportedException("Invalid dual-stream rotary head size.");
        return new()
        {
            NumAttentionHeads = Dimension("x_embedder.proj", 0) / head,
            AttentionHeadDim = head, RopeAxesDim = [head / 8, head / 16 * 7, head / 16 * 7],
            InChannels = Dimension("x_embedder.proj", 1), OutChannels = Dimension("x_embedder.proj", 1),
            PatchSize = Dimension("x_embedder.proj", 3), NativeShiftFirst = true,
            TextEmbedDim = Dimension("context_embedder.proj_in", 1),
            PooledProjectionDim = Dimension("time_text_embed.text_embedder.linear_1", 1),
            NumLayers = Count("transformer_blocks", "attn.to_q"),
            NumSingleLayers = Count("single_transformer_blocks", "attn.to_q"),
            NumRefinerLayers = Count("context_embedder.token_refiner.refiner_blocks", "attn.to_q")
        };
    }
}

public sealed record CausalVideoSettings
{
    [JsonPropertyName("_class_name")] public string Model { get; init; } = "AutoencoderKLHunyuanVideo";
    public int[] BlockOutChannels { get; init; } = [128, 256, 512, 512];
    public string[]? UpBlockTypes { get; init; }
    public int OutChannels { get; init; } = 3;
    public int LatentChannels { get; init; } = 16;
    public int LayersPerBlock { get; init; } = 2;
    public string ActFn { get; init; } = "silu";
    public int NormNumGroups { get; init; } = 32;
    public int? TimeCompressionRatio { get; init; }
    public int TemporalCompressionRatio { get; init; } = 4;
    public int SpatialCompressionRatio { get; init; } = 8;
    public double ScalingFactor { get; init; } = 0.476986;
    public bool MidBlockAddAttention { get; init; } = true;
    public bool UpsampleMatchChannel { get; init; }

    internal void Validate(DualStreamVideo layout)
    {
        bool compatible = layout.Glyph ? Model == "AutoencoderKLHunyuanVideo15" && UpsampleMatchChannel :
            Model is "AutoencoderKLHunyuanVideo" or "AutoencoderKLCausal3D";
        if (!compatible ||
            OutChannels != 3 || LatentChannels != layout.LatentChannels || BlockOutChannels == null ||
            !BlockOutChannels.Reverse().SequenceEqual(layout.Widths) || !MidBlockAddAttention ||
            UpBlockTypes != null && (UpBlockTypes.Length != layout.Widths.Length ||
                UpBlockTypes.Any(t => t is not ("HunyuanVideoUpBlock3D" or "UpDecoderBlockCausal3D"))) ||
            !layout.Glyph && (NormNumGroups <= 0 || layout.Widths.Any(w => w % NormNumGroups != 0)) ||
            ActFn != "silu" ||
            LayersPerBlock != layout.Residuals - 1 || TemporalCompressionRatio != DualStreamVideo.TemporalScale ||
            TimeCompressionRatio.HasValue && TimeCompressionRatio != TemporalCompressionRatio ||
            SpatialCompressionRatio != 1 << (layout.Widths.Length - 1) ||
            !double.IsFinite(ScalingFactor) || ScalingFactor <= 0)
            throw new NotSupportedException("The selected causal autoencoder has incompatible geometry.");
    }
}
