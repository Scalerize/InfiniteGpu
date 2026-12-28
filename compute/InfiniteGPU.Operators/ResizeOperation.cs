using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

public enum ResizeSampling
{
    Nearest, LinearHalfPixel, LinearAligned,
    BicubicHalfPixel, BicubicAligned, AntialiasBilinear, AntialiasBicubic
}

public sealed record NearestResize : ResizeOperation
{
    public NearestResize(int rank, ReadOnlySpan<long> parameters, bool bySize, ReadOnlySpan<long> axes = default)
        : base(ResizeSampling.Nearest, rank, parameters, bySize, axes) { }
}

public sealed record LinearResize : ResizeOperation
{
    public LinearResize(int rank, ReadOnlySpan<long> parameters, bool bySize, bool alignCorners,
        ReadOnlySpan<long> axes = default)
        : base(alignCorners ? ResizeSampling.LinearAligned : ResizeSampling.LinearHalfPixel,
            rank, parameters, bySize, axes) { }
}

/// <summary>Static resampling. Linear interpolation keeps the batch and channel axes intact.</summary>
public abstract record ResizeOperation : PortableOperation
{
    private const int MaxLength = 1 << 20;
    public ResizeSampling Sampling { get; }
    public int ParameterBytes => Rank * (Sampling == ResizeSampling.Nearest ? sizeof(float) : sizeof(long));
    public int Rank { get; }
    public ImmutableArray<int> Axes { get; }
    public ImmutableArray<long> Parameters { get; }
    public bool BySize { get; }

    private protected ResizeOperation(ResizeSampling sampling, int rank, ReadOnlySpan<long> parameters,
        bool bySize, ReadOnlySpan<long> axes)
        : base(OperationKind.Resize)
    {
        if (sampling != ResizeSampling.Nearest && rank is not (3 or 4 or 5))
            throw new InvalidDataException("Linear interpolation expects one to three spatial axes.");
        Sampling = sampling;
        int length = axes.IsEmpty ? rank : axes.Length;
        if (rank is < 1 or > 32 || length > rank || parameters.Length != length)
            throw new InvalidDataException("Mismatched resize dimensions.");
        var target = new int[length];
        uint seen = 0;
        for (int i = 0; i < length; i++)
        {
            long axis = axes.IsEmpty ? i : axes[i];
            if (axis < -rank || axis >= rank) throw new InvalidDataException("Unknown resize axis.");
            int position = axis < 0 ? (int)axis + rank : (int)axis;
            uint bit = 1u << position;
            if ((seen & bit) != 0 || parameters[i] is < 1 or > MaxLength ||
                !bySize && !SupportedFactor(parameters[i]))
                throw new InvalidDataException("Invalid resize axis or extent.");
            seen |= bit;
            target[i] = position;
        }
        Rank = rank;
        Axes = [.. target];
        Parameters = [.. parameters];
        BySize = bySize;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public long[] OutputShape(ReadOnlySpan<long> input)
    {
        if (input.Length != Rank) throw new InvalidDataException("Invalid resize rank.");
        if (this is FilteredResize filtered)
        {
            if (!input.SequenceEqual(filtered.Source.AsSpan())) throw new InvalidDataException("Stale filter geometry.");
            return [input[0], input[1], Parameters[0], Parameters[1]];
        }
        var result = input.ToArray();
        foreach (long axis in input)
            if (axis is < 1 or > MaxLength) throw new InvalidDataException("Extent exceeds exact coordinate range.");
        for (int i = 0; i < Axes.Length; i++)
        {
            int axis = Axes[i];
            long size = BySize ? Parameters[i] : Parameters[i] * input[axis];
            if (size > MaxLength || Sampling != ResizeSampling.Nearest && axis < 2 && size != input[axis] ||
                Sampling != ResizeSampling.LinearAligned &&
                (size % input[axis] != 0 || !SupportedFactor(size / input[axis])))
                throw new InvalidDataException("Invalid sampling extent or coordinate transform.");
            result[axis] = size;
        }
        return result;
    }

    // Power-of-two scaling and bounded coordinates keep centers and divisions
    // exactly representable in FP32, even with half-pixel indexing.
    private static bool SupportedFactor(long value) => value is 1 or 2 or 4 or 8 or 16;
}
