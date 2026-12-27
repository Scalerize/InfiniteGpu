using System.Text.Json;
using System.Text.Json.Nodes;

namespace InfiniteGPU.Compute.Planning;

/// <summary>A sequence pair can traverse both stacks in a single forward pass.</summary>
public sealed record SequenceClassifierGeometry(string Prefix, string Head, int PositionOffset, bool NormalizeBefore,
    int HeadWidth, int Labels)
{
    public const string Implementation = "sequence_classifier";
    public int RelativeWidth { get; init; }
    public bool PerLayerBias { get; init; }
    public bool Gated { get; init; }
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal JsonNode Write() => JsonSerializer.SerializeToNode(this, Options)!;

    internal long[] Workspace(PipelineNetwork model, int sequence, long inputBytes)
    {
        checked
        {
            long tokens = Math.Min(sequence, model.Positions);
            long state = tokens * model.Width * sizeof(float);
            long attention = 2L * tokens * tokens * model.Heads * sizeof(float);
            long expansion = (Gated ? 3L : 2L) * tokens * model.Expansion * sizeof(float);
            long bias = RelativeWidth == 0 ? 0 : tokens * tokens * (model.Heads * sizeof(float) + 2L * sizeof(long));
            long projected = tokens * Math.Max(model.Width, RelativeWidth) * sizeof(float);
            // A pair stays live across each cut. Attention scopes release Q,K,V before the feed-forward layer.
            var workspace = new long[model.Blocks];
            workspace[0] = inputBytes + 6 * state + 2 * tokens * sizeof(long);
            Array.Fill(workspace, inputBytes + 6 * state + 4 * projected + bias + Math.Max(attention, expansion), 1, model.Layers);
            workspace[^1] = inputBytes + (4L * model.Width + 2L * HeadWidth + 4L * Labels) * sizeof(float);
            return workspace;
        }
    }

    internal static PipelineNetwork Read(JsonElement config)
    {
        int ReadInt(string property) => config.GetProperty(property).GetInt32();
        int encoder = ReadInt("encoder_layers");
        int decoder = ReadInt("decoder_layers");
        int encoderExpansion = ReadInt("encoder_ffn_dim"), decoderExpansion = ReadInt("decoder_ffn_dim");
        int encoderHeads = ReadInt("encoder_attention_heads"), decoderHeads = ReadInt("decoder_attention_heads");
        return new(PipelineFamily.Sequence, checked(encoder + decoder), ReadInt("d_model"),
            Math.Max(encoderExpansion, decoderExpansion), Math.Max(encoderHeads, decoderHeads),
            ReadInt("max_position_embeddings"), EncoderLayers: encoder)
        {
            ClassifierSections = (encoderHeads, encoderExpansion, decoderHeads, decoderExpansion),
            SequenceClassifier = config.GetProperty(Implementation).Deserialize<SequenceClassifierGeometry>(Options)
                ?? throw new InvalidDataException("Missing sequence classifier geometry.")
        };
    }
}

public sealed partial record PipelineNetwork
{
    public SequenceClassifierGeometry? SequenceClassifier { get; init; }
    internal (int EncoderHeads, int EncoderExpansion, int DecoderHeads, int DecoderExpansion)? ClassifierSections { get; init; }

    public bool PairedAttention(int block) => block > 0 && block <= Layers &&
        (SequenceClassifier != null && block > EncoderLayers ||
            PatchVideo is { Grid: null, Attention: PatchVideoAttention.Divided });

    public (int Width, int Heads, int Expansion) SectionShape(int block)
    {
        if (Denoising is { TextSections: true } text && block > 0 && block <= text.TextLayers)
            return (text.TextWidth, text.TextHeads, text.TextExpansion);
        if (Contrastive is { } pair)
        {
            var tower = block > pair.Bridge ? pair.Text : pair.Vision;
            return (tower.Width, tower.Heads, tower.Expansion);
        }
        if (ClassifierSections is { } stacks)
            return PairedAttention(block) ? (Width, stacks.DecoderHeads, stacks.DecoderExpansion)
                : (Width, stacks.EncoderHeads, stacks.EncoderExpansion);
        return (Width, Heads, Expansion);
    }

    private int ClassifierBlock(string name, SequenceClassifierGeometry model)
    {
        if (name.StartsWith(model.Head, StringComparison.Ordinal)) return Blocks - 1;
        if (!name.StartsWith(model.Prefix, StringComparison.Ordinal)) return Unused;
        if (name.AsSpan(model.Prefix.Length).SequenceEqual("shared.weight"))
            return SequenceTables?.VocabularyBlock(Blocks - 1, true) ?? 0;
        if (model.RelativeWidth != 0) return RelativeClassifierBlock(name, model);
        if (Layer(name, "encoder.layers.") is int enc) return checked(1 + enc);
        if (Layer(name, "decoder.layers.") is int dec) return checked(1 + EncoderLayers + dec);
        var role = name.AsSpan(model.Prefix.Length);
        if (role.StartsWith("encoder.layer_norm.", StringComparison.Ordinal)) return EncoderLayers;
        if (role.StartsWith("decoder.layer_norm.", StringComparison.Ordinal)) return Blocks - 1;
        // Both shifted and unshifted token rows are looked up at the input, even with tied embeddings.
        if (!role.StartsWith("encoder.", StringComparison.Ordinal) && !role.StartsWith("decoder.", StringComparison.Ordinal))
            return Unused;
        role = role["encoder.".Length..];
        return role.SequenceEqual("embed_tokens.weight") || role.SequenceEqual("embed_positions.weight") ||
            role.StartsWith("layernorm_embedding.", StringComparison.Ordinal) ? 0 : Unused;
    }

    private int RelativeClassifierBlock(string name, SequenceClassifierGeometry model)
    {
        var role = name.AsSpan(model.Prefix.Length);
        if (role.SequenceEqual("encoder.embed_tokens.weight") ||
            role.SequenceEqual("decoder.embed_tokens.weight")) return 0;
        if (role.SequenceEqual("encoder.final_layer_norm.weight")) return EncoderLayers;
        if (role.SequenceEqual("decoder.final_layer_norm.weight")) return Blocks - 1;
        if (role.EndsWith(".relative_attention_bias.weight", StringComparison.Ordinal))
        {
            if (!role.EndsWith(".SelfAttention.relative_attention_bias.weight", StringComparison.Ordinal)) return Unused;
            if (!model.PerLayerBias) return Shared;
        }
        if (Layer(name, "encoder.block.") is int enc) return checked(1 + enc);
        if (Layer(name, "decoder.block.") is int dec) return checked(1 + EncoderLayers + dec);
        return Unused;
    }

    private bool UsesSequenceBias(string name, LayerRange layers) =>
        name.StartsWith(SequenceClassifier!.Prefix + "encoder.", StringComparison.Ordinal)
            ? layers.End > 1 && layers.Start <= EncoderLayers
            : layers.End > 1 + EncoderLayers && layers.Start <= Layers;
}
