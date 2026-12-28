using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Bound all temporaries of the packed input, attention and output
/// projections, including a hidden context when only weights leave the region.</summary>
public readonly record struct SelfAttentionLayout
{
    public TensorSpec Output { get; }
    public TensorSpec Projected { get; }
    public long Workspace { get; }
    public long Work { get; }
    public long Products { get; }
    public long AttentionWork { get; }

    public SelfAttentionLayout(ProjectedSelfAttention op, IReadOnlyList<TensorSpec> inputs, bool shared = false)
    {
        if (inputs.Count != 7 || inputs[0].Type != ScalarType.Float32 ||
            inputs[0].Dimensions is not [var batch, var tokens, var width] || op.Width != width ||
            !inputs[0].Matches(inputs[1]) || !inputs[0].Matches(inputs[2]) ||
            !inputs[3].Matches(Fp(3 * width, width)) || !inputs[4].Matches(Fp(3 * width)) ||
            !inputs[5].Matches(Fp(width, width)) || !inputs[6].Matches(Fp(width)) ||
            shared && !op.ReturnWeights)
            throw new InvalidDataException("Incompatible self-attention geometry or affine parameters.");

        var packed = Fp(batch, tokens, 3 * width);
        var query = new AttentionProjectionLayout(new(op.Heads, 0), packed, inputs[4]);
        var key = new AttentionProjectionLayout(new(op.Heads, 1), packed, inputs[4], true);
        Projected = query.Output;
        var attention = new Attention(scale: 1);
        var layout = AttentionLayout.Resolve(attention, [Projected, Projected, Projected]);
        var weights = Fp(batch, op.Heads, tokens, tokens);
        Output = !op.ReturnWeights ? inputs[0] : op.AverageWeights ? Fp(batch, tokens, tokens) : weights;
        long source = inputs[0].Bytes;
        checked
        {
            if (!shared)
            {
                Workspace = inputs[3].Bytes + (long)packed.Bytes + query.Workspace +
                    2 * key.Workspace + 3 * source + layout.Workspace(attention) + source;
                Products = 6 * width * source / sizeof(float);
                AttentionWork = layout.Work(attention);
                Work = inputs[3].Bytes / sizeof(float) + Products + query.Work + 2 * key.Work + AttentionWork;
            }
            if (!op.ReturnWeights)
            {
                Workspace += 3 * source + 3 * sizeof(long) + inputs[5].Bytes;
                long projection = 2 * width * source / sizeof(float);
                Products += projection;
                Work += projection + (inputs[5].Bytes + 3 * source) / sizeof(float);
            }
            else if (op.AverageWeights)
            {
                Workspace += weights.Bytes + (long)sizeof(long);
                Work += weights.Bytes / sizeof(float);
            }
        }

        static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    }
}
