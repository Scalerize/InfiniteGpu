using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public DenoisingStack? Denoising { get; init; }
    public bool TextConditionOnly { get; init; }
}

/// <summary>Token lookup, individual text encoder layers, iterative prediction and decoding.
/// A shared relative bias belongs only to assignments that contain text attention.</summary>
public sealed record DenoisingStack(int TextLayers, int TextWidth, int TextExpansion, int TextAttention,
    int TextHeads, bool SharedBias, string Embedding, int Layers, int Channels, int Expansion, int TimeWidth)
{
    internal const string Text = "text_encoder.";
    internal const string Stack = Text + "encoder.block.";
    internal const string Bias = ".layer.0.SelfAttention.relative_attention_bias.weight";
    public VideoDecoder? Decoder { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AdapterWorkspace { get; init; }
    public VideoEncoder? Encoder { get; init; }
    public JointVideo? Joint { get; init; }
    public DualStreamVideo? DualStream { get; init; }
    public AudioVideo? AudioVideo { get; init; }
    public LtxVideo? Ltx { get; init; }
    public PackedVideo? Packed { get; init; }
    public ParallelVideo? Parallel { get; init; }
    public VideoStreams? Streams { get; init; }
    // Only the typed T5/UMT5 binder can opt into projection intervals.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TextSections { get; init; }
    public double? ExpertBoundary { get; init; }
    // A missing revision preserves the original one-block denoising plan.
    // The second phase is advertised only by component-runtime checkpoints.
    public const int ExpertVersion = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExpertPartitionVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int HighNoiseFactors { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LowNoiseFactors { get; init; }
    [JsonIgnore] public int Denoise => checked(TextLayers + 1);
    [JsonIgnore] public int LastDenoise => ExpertPartitionVersion switch
    {
        null => Denoise,
        ExpertVersion when ExpertBoundary is > 0 and < 1 => checked(Denoise + 1),
        _ => throw new InvalidDataException("Invalid denoising phase descriptor.")
    };
    [JsonIgnore] public int Blocks => checked(LastDenoise + 1 + (Decoder?.Blocks ?? 1));

    public static bool IsTextBlock(string name, int block, int layers, bool sharedBias)
    {
        if (block < 1 || block > layers) return false;
        if (name == Stack + "0" + Bias && sharedBias) return true;
        if (name.StartsWith(Stack, StringComparison.Ordinal)) return PipelineNetwork.Layer(name, Stack) == block - 1;
        return block == layers && name.StartsWith(Text + "encoder.final_layer_norm.", StringComparison.Ordinal);
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith("transformer.", StringComparison.Ordinal)) return Denoise;
        if (ExpertBoundary.HasValue && name.StartsWith("transformer_2.", StringComparison.Ordinal)) return LastDenoise;
        if (name.StartsWith("vae.decoder.", StringComparison.Ordinal) ||
            name.StartsWith("vae.post_quant_conv.", StringComparison.Ordinal))
        {
            if (Decoder == null) return Blocks - 1;
            int local = VideoDecoder.BlockOf(name, Decoder.Blocks);
            return local < 0 ? PipelineNetwork.Unused : LastDenoise + 1 + local;
        }
        if (Ltx != null) return Ltx.Block(name, this);
        if (AudioVideo != null)
        {
            if (name is "vae.latents_mean" or "vae.latents_std") return Blocks - 1;
            if (name == Text + "norm.weight") return TextLayers;
        }
        if (DualStream != null || AudioVideo != null || Packed != null) return DualStreamVideo.TextBlock(name, this);
        if (name.StartsWith("vae.encoder.", StringComparison.Ordinal) ||
            name.StartsWith("vae.quant_conv.", StringComparison.Ordinal) || name == Embedding) return 0;
        if (Parallel != null) return DualStreamVideo.TextBlock(name, this);
        if (name.StartsWith(Text + "encoder.final_layer_norm.", StringComparison.Ordinal)) return TextLayers;
        if (!name.StartsWith(Stack, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        if (SharedBias && name == Stack + "0" + Bias) return PipelineNetwork.Shared;
        int layer = PipelineNetwork.Layer(name, Stack) ?? throw new InvalidDataException("Missing encoder block index.");
        if ((uint)layer >= (uint)TextLayers) throw new InvalidDataException("Unknown encoder block index.");
        return layer + 1;
    }
}
