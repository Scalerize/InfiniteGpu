using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Each ordered subset shares the normalized input and reduces
/// the parameter gradients over the leading dimensions only.</summary>
public readonly record struct LayerGradientLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public LayerGradientLayout(LayerNormAdjoint op, IReadOnlyList<TensorSpec> inputs, bool shared = false)
    {
        if (!op.Accepts(inputs.Count) || inputs[0].Type != ScalarType.Float32 ||
            !inputs[0].Matches(inputs[1]) || !op.Rms && (!inputs[2].Matches(inputs[3]) || !inputs[4].Matches(inputs[5])))
            throw Invalid();
        var input = inputs[0];
        var shape = input.Dimensions.AsSpan();
        int leading = shape.Length - op.TrailingRank;
        var scale = inputs[op.Rms ? 3 : 4];
        if (leading < 0 || !scale.Matches(new(ScalarType.Float32, shape[leading..]))) throw Invalid();
        long[] kept = input.Dimensions.ToArray();
        kept.AsSpan(leading).Fill(1);
        if (!inputs[2].Matches(new(ScalarType.Float32, kept))) throw Invalid();
        long bytes = input.Bytes;
        Output = op.Projection == 0 ? input : scale;
        bool reduce = leading != 0;
        var axes = sizeof(long) * leading;
        Workspace = op.Projection switch
        {
            // Centered and normalized inputs, weighted seed, dot product,
            // residual, correlation and its subtraction. dX is the public value.
            0 => (op.Rms ? 5L : 7L) * bytes + (op.Rms ? 1L : 2L) * inputs[2].Bytes + sizeof(long) * op.TrailingRank,
            1 => (shared ? 0 : (op.Rms ? 1L : 2L) * bytes) + (reduce ? bytes + axes : 0),
            _ => axes
        };
        Work = bytes / sizeof(float) * (op.Projection switch
        {
            0 => op.Rms ? 7 : 10,
            1 => (shared ? 0 : op.Rms ? 1 : 2) + (reduce ? 2 : 1),
            _ => 1
        });
    }

    private static InvalidDataException Invalid() =>
        new("Incompatible LayerNorm adjoint input, saved statistics or affine parameters.");
}
