using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public readonly record struct SequencePaddingLayout
{
    public TensorSpec Output { get; }
    public long MaximumLength { get; }
    public long Work { get; }
    public long Workspace { get; }
    public int Padded { get; }

    public SequencePaddingLayout(SequencePadding op, IReadOnlyList<TensorSpec> inputs)
    {
        if (!op.Accepts(inputs.Count) || inputs[0].Dimensions.Length is < 1 or > 31) throw Invalid();
        var type = inputs[0].Type;
        int bytes = type switch
        {
            ScalarType.Float32 when float.IsFinite((float)op.Value) => sizeof(float),
            ScalarType.Int64 when Math.Truncate(op.Value) == op.Value &&
                Math.Abs(op.Value) <= (1L << 53) => sizeof(long),
            _ => throw new NotSupportedException("Padding requires a representable value for FP32 or Int64 data.")
        };
        var trailing = inputs[0].Dimensions.AsSpan()[1..];
        long maximum = 0;
        foreach (var input in inputs)
        {
            if (input.Type != type || input.Dimensions.IsEmpty ||
                !input.Dimensions.AsSpan()[1..].SequenceEqual(trailing)) throw Invalid();
            maximum = Math.Max(maximum, input.Dimensions[0]);
        }
        MaximumLength = maximum;
        Output = new(type, op.BatchFirst ? [inputs.Count, maximum, .. trailing] : [maximum, inputs.Count, .. trailing]);
        Padded = inputs.Count(input => input.Dimensions[0] != maximum);
        long padding = (long)Output.Bytes / inputs.Count * Padded;
        // Unsqueezed inputs, optional padded copies, one shared scalar,
        // two-element start/end vectors and shared pad/unsqueeze axes.
        Workspace = (long)Output.Bytes + padding + sizeof(long);
        if (Padded > 0) Workspace += bytes + sizeof(long) * (2 * Padded + (op.BatchFirst ? 0 : 1));
        Work = (2L * Output.Bytes + padding) / bytes;
    }

    private static InvalidDataException Invalid() =>
        new("Expected one to 64 sequences of equal rank, element type and trailing shape.");
}
