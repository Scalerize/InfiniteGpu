namespace InfiniteGPU.Compute.Operators;

/// <summary>One projection of frexp. A nonfinite input has no mathematical
/// exponent. Match the requester's C runtime convention even on a remote CPU.</summary>
public sealed record FloatDecomposition(bool Exponent, bool Ucrt = false) : PortableOperation(OperationKind.Frexp)
{
    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Repeat adjacent elements by a tensor of nonnegative counts.
/// The requested output size is mandatory and validated before the first copy.</summary>
public sealed record TensorRepeats : PortableOperation
{
    public long OutputSize { get; }
    public bool Indices { get; }
    public long? Axis { get; }

    public TensorRepeats(long outputSize, bool indices, long? axis = null)
        : base(OperationKind.RepeatInterleave)
    {
        if (outputSize is < 1 or > int.MaxValue || axis is < -32 or > 31 || indices && axis.HasValue)
            throw new InvalidDataException("Invalid tensor repetition.");
        OutputSize = outputSize;
        Indices = indices;
        Axis = axis;
    }

    public override bool Accepts(int inputs) => inputs == (Indices ? 1 : 2);
}
