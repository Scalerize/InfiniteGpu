namespace InfiniteGPU.Compute.Operators;

/// <summary>Position of an extremum. A missing axis means reduction over the entire input.
/// PreferNaN gives the first NaN precedence over numeric extrema, including infinities.</summary>
public sealed record IndexReduction : PortableOperation
{
    public long? Axis { get; }
    public bool KeepDimensions { get; }
    public bool SelectLast { get; }
    public bool PreferNaN { get; }

    public IndexReduction(OperationKind kind, long? axis, bool keepDimensions, bool selectLast = false, bool preferNaN = false)
        : base(kind)
    {
        if (kind is not (OperationKind.ArgMax or OperationKind.ArgMin))
            throw new ArgumentOutOfRangeException(nameof(kind));
        Axis = axis;
        KeepDimensions = keepDimensions;
        SelectLast = selectLast;
        PreferNaN = preferNaN;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public long[] OutputShape(ReadOnlySpan<long> shape)
    {
        if (Axis == null)
        {
            if (!KeepDimensions) return [];
            var ones = new long[shape.Length];
            Array.Fill(ones, 1L);
            return ones;
        }
        long axis = Axis.Value < 0 ? Axis.Value + shape.Length : Axis.Value;
        if (axis < 0 || axis >= shape.Length) throw new InvalidDataException("Invalid index reduction axis.");
        int at = (int)axis;
        if (!KeepDimensions) return [.. shape[..at], .. shape[(at + 1)..]];
        var output = shape.ToArray();
        output[at] = 1;
        return output;
    }

    // IsNaN, the FP32 mask, the numeric and NaN indices and reduced masks can coexist before Where.
    public long Workspace(int inputBytes, int outputBytes, int rank) =>
        (PreferNaN ? (long)inputBytes + inputBytes / sizeof(float) + 3L * outputBytes + sizeof(long) : 0L) +
        (Axis == null ? inputBytes + (long)outputBytes + (rank + 1) * sizeof(long) : 0L);
}
