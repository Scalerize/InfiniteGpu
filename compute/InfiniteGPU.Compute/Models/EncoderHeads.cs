namespace InfiniteGPU.Compute.Models;

/// <summary>Bind the same projection at inspection and execution, including a
/// terminal stage which does not hold the encoder's input embeddings.</summary>
public sealed record EncoderClassifier(string? Hidden, string Output, bool Projected)
{
    public static EncoderClassifier? Resolve(Func<string, bool> has)
    {
        bool projected = has("classifier.out_proj.weight");
        if (!projected && !has("classifier.weight")) return null;
        if (projected != has("classifier.dense.weight")) throw new NotSupportedException(TensorProgram.Incomplete);
        return projected
            ? new("classifier.dense", "classifier.out_proj", true)
            : new(has("pre_classifier.weight") ? "pre_classifier" : null, "classifier", false);
    }
}

/// <summary>A masked-token projection can share the input matrix. Serialization
/// can also preserve just the decoder alias for its output bias.</summary>
public sealed record MaskedTokenHead(string Transform, string Norm, string Decoder, string Bias,
    bool Tied = false, bool DecoderBias = false)
{
    private static readonly MaskedTokenHead[] Layouts =
    [
        new("lm_head.dense", "lm_head.layer_norm", "lm_head.decoder", "lm_head.bias"),
        new("vocab_transform", "vocab_layer_norm", "vocab_projector", "vocab_projector.bias"),
        new("cls.predictions.transform.dense", "cls.predictions.transform.LayerNorm",
            "cls.predictions.decoder", "cls.predictions.bias")
    ];

    public string Output(string root) => Tied ? root + "embeddings.word_embeddings" : Decoder;

    public static MaskedTokenHead? Resolve(Func<string, bool> has)
    {
        MaskedTokenHead? head = null;
        foreach (var layout in Layouts)
        {
            if (!has(layout.Transform + ".weight")) continue;
            if (head != null) throw new NotSupportedException(TensorProgram.Incomplete);
            string alternate = layout.Decoder + ".bias";
            bool alias = !has(layout.Bias) && has(alternate);
            head = layout with
            {
                Tied = !has(layout.Decoder + ".weight"),
                Bias = alias ? alternate : layout.Bias,
                DecoderBias = alias
            };
        }
        return head;
    }
}
