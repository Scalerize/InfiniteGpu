using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Cost of a doubling scan, with shifted coordinates reused across every other dimension.</summary>
public sealed class PrefixLayout
{
    public int Axis { get; }
    public int Width { get; }
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public PrefixLayout(CumulativeExtremum op, TensorSpec input, bool paired = false)
    {
        if (input.Type != ScalarType.Float32 || paired && op.Indices)
            throw new InvalidDataException("Invalid cumulative extrema projection or input type.");
        int rank = input.Dimensions.Length;
        Axis = op.Dimension(rank);
        Width = (int)input.Dimensions[Axis];
        long stages = Width <= 1 ? 0 : 1 + System.Numerics.BitOperations.Log2((uint)(Width - 1));
        long cells = input.Bytes / sizeof(float);
        bool positions = paired || op.Indices;
        long constants = (stages * Width + (positions ? Width + rank : 0)) * sizeof(long);
        if (constants > (1 << 20))
            throw new NotSupportedException("Prefix scan coordinates would exceed one MiB.");
        Output = new(op.Indices ? ScalarType.Int64 : ScalarType.Float32, input.Dimensions.AsSpan());
        // Expanding the initial vector of positions precedes the scan. Each round shifts
        // and selects values, evaluates six predicates and optionally propagates positions.
        Workspace = constants + (positions ? cells * sizeof(long) : 0) +
            stages * cells * (2 * sizeof(float) + 6 * sizeof(bool) + (positions ? 2 * sizeof(long) : 0));
        Work = cells * (1 + stages * (positions ? 10 : 8) + (positions ? 1 : 0));
    }
}
