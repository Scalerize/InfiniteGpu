namespace InfiniteGPU.Compute.Operators;

/// <summary>Batch variable-length nonempty sequences with matching trailing dimensions.
/// Length is the leading dimension of every input, regardless of the requested batch axis.</summary>
public sealed record SequencePadding : PortableOperation
{
    public bool BatchFirst { get; }
    public bool Left { get; }
    public double Value { get; }

    public SequencePadding(bool batchFirst = false, bool left = false, double value = 0)
        : base(OperationKind.PadSequence)
    {
        if (!double.IsFinite(value)) throw new InvalidDataException("A finite sequence padding value is required.");
        (BatchFirst, Left, Value) = (batchFirst, left, value);
    }

    public override bool Accepts(int inputs) => inputs is >= 1 and <= 64;
}
