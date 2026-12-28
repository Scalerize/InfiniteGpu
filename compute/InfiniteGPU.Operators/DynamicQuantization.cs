namespace InfiniteGPU.Compute.Operators;

public enum QuantizedPort : byte { Values, Scale, ZeroPoint }

/// <summary>Asymmetric per-tensor quantization including zero in the calibrated FP32 range.
/// A single evaluation produces the byte tensor and its two scalar parameters.</summary>
public sealed record DynamicQuantization : PortableOperation
{
    public QuantizedPort Output { get; }

    public DynamicQuantization(QuantizedPort output = QuantizedPort.Values)
        : base(OperationKind.DynamicQuantizeLinear)
    {
        if (!Enum.IsDefined(output)) throw new ArgumentOutOfRangeException(nameof(output));
        Output = output;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public void Validate(ReadOnlySpan<float> values, CancellationToken token)
    {
        float min = 0, max = 0;
        for (int i = 0; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            float x = values[i];
            if (!float.IsFinite(x)) throw new InvalidDataException("A finite quantization range is required.");
            if (x < min) min = x;
            if (x > max) max = x;
        }
        // The zero tensor has a defined scale of one. A nonzero range that underflows
        // or overflows has no finite, positive FP32 scale for subsequent operations.
        float scale = min == max ? 1f : (max - min) / byte.MaxValue;
        if (!(scale > 0) || !float.IsFinite(scale))
            throw new NotSupportedException("The quantization scale cannot be represented in FP32.");
    }
}
