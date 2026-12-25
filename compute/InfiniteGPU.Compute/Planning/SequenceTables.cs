namespace InfiniteGPU.Compute.Planning;

/// <summary>Token lookup uses the stack-specific table first. A shared table
/// can therefore belong to one stack, both, or neither, independently of
/// whether the decoder also uses its vocabulary as the output projection.</summary>
public sealed record SequenceTables(string Prefix, bool EncoderShared, bool DecoderShared, bool PerLayerBias,
    bool Relative, string? Projection)
{
    public bool EncoderOnly { get; init; }

    internal int VocabularyBlock(int last, bool classifier)
    {
        bool decoder = !EncoderOnly && DecoderShared;
        if (classifier) return EncoderShared || decoder ? 0 : PipelineNetwork.Unused;
        if (!decoder) return EncoderShared ? 0 : PipelineNetwork.Unused;
        return EncoderShared ? PipelineNetwork.BothEnds : last;
    }

    internal int BlockOf(string name, int layers)
    {
        int last = checked(layers + 1);
        if (name == Projection || !Relative && name == "final_logits_bias")
            return EncoderOnly ? PipelineNetwork.Unused : last;
        if (!name.StartsWith(Prefix, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var role = name.AsSpan(Prefix.Length);
        if (role.SequenceEqual("shared.weight")) return VocabularyBlock(last, false);
        if (role.EndsWith(".relative_attention_bias.weight", StringComparison.Ordinal) &&
            !role.EndsWith(".SelfAttention.relative_attention_bias.weight", StringComparison.Ordinal))
            return PipelineNetwork.Unused;
        if (role.StartsWith("decoder.", StringComparison.Ordinal))
            return EncoderOnly ? PipelineNetwork.Unused : last;
        if (!role.StartsWith("encoder.", StringComparison.Ordinal)) return PipelineNetwork.Unused;
        if (role.StartsWith("encoder.final_layer_norm.", StringComparison.Ordinal) ||
            role.StartsWith("encoder.layer_norm.", StringComparison.Ordinal)) return layers;
        if (PipelineNetwork.Layer(name, Relative ? "encoder.block." : "encoder.layers.") is not int layer) return 0;
        if ((uint)layer >= (uint)layers) throw new InvalidDataException("Invalid encoder layer.");
        if (!PerLayerBias && role.EndsWith(".relative_attention_bias.weight", StringComparison.Ordinal))
            return layer == 0 ? PipelineNetwork.Shared : PipelineNetwork.Unused;
        return checked(1 + layer);
    }
}

public sealed partial record PipelineNetwork
{
    public SequenceTables? SequenceTables { get; init; }
}
