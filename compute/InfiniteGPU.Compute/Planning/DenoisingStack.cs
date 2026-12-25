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
    public VideoEncoder? Encoder { get; init; }
    [JsonIgnore] public int Denoise => checked(TextLayers + 1);
    [JsonIgnore] public int Blocks => checked(Denoise + 1 + (Decoder?.Blocks ?? 1));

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
        if (name.StartsWith("vae.decoder.", StringComparison.Ordinal) ||
            name.StartsWith("vae.post_quant_conv.", StringComparison.Ordinal))
        {
            if (Decoder == null) return Blocks - 1;
            int local = VideoDecoder.BlockOf(name, Decoder.Blocks);
            return local < 0 ? PipelineNetwork.Unused : Denoise + 1 + local;
        }
        if (name.StartsWith("vae.encoder.", StringComparison.Ordinal) ||
            name.StartsWith("vae.quant_conv.", StringComparison.Ordinal) || name == Embedding) return 0;
        if (name.StartsWith(Text + "encoder.final_layer_norm.", StringComparison.Ordinal)) return TextLayers;
        if (!name.StartsWith(Stack, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        if (SharedBias && name == Stack + "0" + Bias) return PipelineNetwork.Shared;
        int layer = PipelineNetwork.Layer(name, Stack) ?? throw new InvalidDataException("Missing encoder block index.");
        if ((uint)layer >= (uint)TextLayers) throw new InvalidDataException("Unknown encoder block index.");
        return layer + 1;
    }
}
