using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>First-order N,C,spatial interpolation derivative for the verified
/// dyadic sampling grids. No access to the original input data is needed.</summary>
public sealed record ResizeAdjoint : PortableOperation
{
    public ResizeOperation Forward { get; }
    public ImmutableArray<long> InputShape { get; }
    public ImmutableArray<long> OutputShape { get; }
    public ImmutableArray<int> Factors { get; }
    public bool Nearest => Forward.Sampling == ResizeSampling.Nearest;
    public int SpatialRank => Forward.Rank - 2;

    public ResizeAdjoint(ResizeOperation forward, ReadOnlySpan<long> inputShape) : base(OperationKind.ResizeGradient)
    {
        ArgumentNullException.ThrowIfNull(forward);
        if (inputShape.Length is < 3 or > 5 || inputShape.Length != forward.Rank)
            throw new InvalidDataException("A resize derivative expects one to three spatial dimensions.");
        long[] target = forward.OutputShape(inputShape);
        if (forward is FilteredResize)
        {
            Forward = forward;
            InputShape = [.. inputShape];
            OutputShape = [.. target];
            Factors = [];
            return;
        }
        if (!inputShape[..2].SequenceEqual(target.AsSpan(0, 2)))
            throw new InvalidDataException("A resize derivative cannot move channels or batches.");
        var factors = new int[inputShape.Length - 2];
        long constants = 0;
        for (int i = 2; i < inputShape.Length; ++i)
        {
            long from = inputShape[i], to = target[i];
            long offset = forward.Sampling == ResizeSampling.LinearAligned && from != 1 ? 1 : 0;
            long scale = (to - offset) / (from - offset);
            if (scale is not (1 or 2 or 4 or 8 or 16) || (from - offset) * scale != to - offset)
                throw new NotSupportedException("The resize derivative needs an exact power-of-two coordinate scale.");
            factors[i - 2] = checked((int)scale);
            if (forward.Sampling != ResizeSampling.Nearest && from != to)
                constants += from * Taps(from, scale, forward.Sampling) * (sizeof(long) + sizeof(float) + 1);
        }
        if (constants > 2L << 20) throw new InvalidDataException("Resize derivative coordinates exceed the region limit.");
        Forward = forward;
        InputShape = [.. inputShape];
        OutputShape = [.. target];
        Factors = [.. factors];
    }

    public override bool Accepts(int inputs) => inputs == 1;
    public int Width(int axis) => Forward is FilteredResize filter ? filter.Taps(axis, true) :
        checked((int)Taps(InputShape[axis], Factors[axis - 2], Forward.Sampling));

    private static long Taps(long size, long scale, ResizeSampling sampling) =>
        size == 1 ? scale : 2 * scale - (sampling == ResizeSampling.LinearAligned ? 1 : 0);

    public (long Workspace, long Work) Cost(int gradientBytes)
    {
        if (Forward is FilteredResize filter) return filter.Cost(gradientBytes, true);
        if (Nearest)
            return (gradientBytes + sizeof(long) * (2L + 3L * SpatialRank), gradientBytes / sizeof(float));
        long bytes = gradientBytes;
        long workspace = 0, work = 0;
        for (int axis = Forward.Rank - 1; axis >= 2; --axis)
        {
            if (InputShape[axis] == OutputShape[axis]) continue;
            int width = Width(axis);
            bytes = bytes / OutputShape[axis] * InputShape[axis];
            long gathered = width * bytes;
            // Gathered values, weighted products, masked products, the reduced
            // intermediate, indices, weights, validity flags, reduction axis and zero.
            workspace += 3 * gathered + bytes + InputShape[axis] * width * (sizeof(long) + sizeof(float) + 1)
                + sizeof(long) + sizeof(float);
            work += 4 * (gathered / sizeof(float));
        }
        // The last reduction writes directly to the result tensor. With all
        // identity scales there is only one direct copy and no intermediates.
        return work == 0 ? (0, bytes / sizeof(float)) : (workspace - bytes, work);
    }
}
