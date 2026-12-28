using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

public enum BorderMode { Constant, Reflect, Edge, Wrap }

/// <summary>One leading and one trailing count per source axis, in logical storage order.</summary>
public sealed record TensorPadding : PortableOperation
{
    public ImmutableArray<long> Pads { get; }
    public BorderMode Mode { get; }
    public float Value { get; }

    public TensorPadding(ReadOnlySpan<long> pads, BorderMode mode = BorderMode.Constant, float value = 0)
        : base(OperationKind.Pad)
    {
        if (pads.Length is < 2 or > 64 || pads.Length % 2 != 0 || !Enum.IsDefined(mode) ||
            !float.IsFinite(value) || mode != BorderMode.Constant && value != 0)
            throw new InvalidDataException("Invalid tensor padding parameters.");
        foreach (long count in pads)
            if (count is < -int.MaxValue or > int.MaxValue || count < 0 && mode != BorderMode.Constant)
                throw new InvalidDataException("Unsupported padding extent.");
        Pads = [.. pads];
        Mode = mode;
        Value = value;
    }

    public override bool Accepts(int inputs) => inputs == 1;
    public bool Crops => Pads.Any(count => count < 0);
    public bool Extends => Pads.Any(count => count > 0);

    public long[] OutputShape(ReadOnlySpan<long> dimensions)
    {
        int rank = dimensions.Length;
        if (rank * 2 != Pads.Length) throw new InvalidDataException("Padding rank mismatch.");
        var result = new long[rank];
        for (int i = 0; i < rank; i++)
        {
            long n = dimensions[i], left = Pads[i], right = Pads[i + rank];
            long limit = Mode == BorderMode.Reflect ? n - 1 : Mode == BorderMode.Wrap ? n : int.MaxValue;
            if (n is < 1 or > int.MaxValue || left > limit || right > limit ||
                n + Math.Min(0, left) + Math.Min(0, right) < 1 || n + left + right > int.MaxValue)
                throw new InvalidDataException("Padding outside the supported axis extent.");
            result[i] = n + left + right;
        }
        return result;
    }
}
