using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Validate both affine layers and bound the feed-forward expansion
/// before allocating any intermediates or planning the attention graph.</summary>
public readonly record struct EncoderLayout
{
    public SelfAttentionLayout Attention { get; }
    public long Workspace { get; }
    public long Work { get; }
    public long Products { get; }

    public EncoderLayout(TransformerEncoder op, IReadOnlyList<TensorSpec> inputs)
    {
        if (!op.Accepts(inputs.Count) || inputs[9].Dimensions is not [var hidden, var width] ||
            op.Attention.Width != width || !inputs[9].Matches(Fp(hidden, width)) ||
            !inputs[10].Matches(Fp(hidden)) || !inputs[11].Matches(Fp(width, hidden)))
            throw new InvalidDataException("Invalid encoder feed-forward projection.");
        Attention = new(op.Attention, [inputs[0], inputs[0], inputs[0], inputs[1], inputs[2], inputs[3], inputs[4]]);
        foreach (int i in new[] { 5, 6, 7, 8, 12 })
            if (!inputs[4].Matches(inputs[i])) throw new InvalidDataException("Invalid encoder channel vector.");

        var shape = inputs[0].Dimensions;
        long source = inputs[0].Bytes;
        long expanded = Fp(shape[0], shape[1], hidden).Bytes;
        long transpose = inputs[9].Bytes + (long)inputs[11].Bytes;
        checked
        {
            // Six hidden source-sized results (both residuals, attention,
            // affine outputs and normalizations minus the exposed result).
            // Additionally reserve centered rows and two statistics for each normalization.
            Workspace = Attention.Workspace + transpose + 3 * expanded + 8 * source +
                4 * sizeof(float) * shape[0] * shape[1];
            long products = 4 * width * expanded / sizeof(float);
            Products = Attention.Products + products;
            Work = Attention.Work + products + (transpose + 19 * source +
                (op.UseGelu ? 10 : 2) * expanded) / sizeof(float);
        }

        static TensorSpec Fp(params long[] dims) => new(ScalarType.Float32, dims);
    }
}
