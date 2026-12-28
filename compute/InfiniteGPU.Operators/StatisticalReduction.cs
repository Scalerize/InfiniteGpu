using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Logical reductions, NaN-skipping arithmetic and centered moments.
/// Empty axes mean all dimensions except when an explicit logical empty tuple
/// asks only for the truth value of each element.</summary>
public sealed record StatisticalReduction : PortableOperation
{
    public ImmutableArray<long> Axes { get; }
    public bool KeepDimensions { get; }
    public double Correction { get; }
    public bool Elementwise { get; }
    /// <summary>Second projection of a variance/mean or standard-deviation/mean pair.</summary>
    public bool ReturnMean { get; }
    public bool Logical => Kind is OperationKind.ReduceAll or OperationKind.ReduceAny;
    public bool Centered => Kind is OperationKind.Variance or OperationKind.StandardDeviation;

    public StatisticalReduction(OperationKind kind, ReadOnlySpan<long> axes, bool keepDimensions,
        double correction = 0, bool elementwise = false, bool returnMean = false) : base(kind)
    {
        if (!Logical && !Centered && kind is not (OperationKind.NaNSum or OperationKind.NaNMean))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (axes.Length > 32 || elementwise && (!Logical || !axes.IsEmpty) ||
            !double.IsFinite(correction) || !Centered && (correction != 0 || returnMean))
            throw new InvalidDataException("Invalid reduction arguments.");
        Axes = [.. axes];
        KeepDimensions = keepDimensions;
        Correction = correction;
        Elementwise = elementwise;
        ReturnMean = returnMean;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public double Divisor(int samples)
    {
        // A nonpositive denominator has warning semantics in PyTorch that a
        // pure region cannot reproduce. Decline the call before compilation.
        double count = samples - Correction;
        return double.IsFinite(count) && count > 0 ? count :
            throw new InvalidDataException("Insufficient degrees of freedom.");
    }

    public long Workspace(int elements, int outputs)
    {
        if (ReturnMean) return Axes.Length * sizeof(long) + ((long)elements + outputs) * sizeof(double);
        long fixedBytes = Axes.Length * sizeof(long) + sizeof(double);
        // Include all intermediates, even where an execution provider can reuse memory.
        return fixedBytes + (Kind switch
        {
            OperationKind.ReduceAll or OperationKind.ReduceAny => elements * 6L + outputs * 4L,
            OperationKind.NaNSum => elements * 5L,
            OperationKind.NaNMean => elements * 14L + outputs * 16L,
            _ => (3L * elements + 4L * outputs) * sizeof(double)
        });
    }
}
