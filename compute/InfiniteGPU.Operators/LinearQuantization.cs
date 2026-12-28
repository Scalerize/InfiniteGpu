namespace InfiniteGPU.Compute.Operators;

/// <summary>FP32 and 8-bit affine quantization. The scale and optional zero point are tensor inputs.</summary>
public sealed record LinearQuantization : PortableOperation
{
    // Null designates an older operator revision with scalar parameters only.
    public int? Axis { get; }
    public bool HasZeroPoint { get; }
    public ScalarType OutputType { get; }
    public bool Quantize => Kind == OperationKind.QuantizeLinear;

    public LinearQuantization(bool quantize, bool hasZeroPoint, int? axis = 1,
        ScalarType outputType = ScalarType.Unknown)
        : base(quantize ? OperationKind.QuantizeLinear : OperationKind.DequantizeLinear)
    {
        if (axis is < -32 or > 31) throw new ArgumentOutOfRangeException(nameof(axis));
        if (quantize ? outputType is not (ScalarType.Unknown or ScalarType.UInt8 or ScalarType.Int8) :
            outputType is not (ScalarType.Unknown or ScalarType.Float32))
            throw new NotSupportedException("Unsupported quantization output.");
        Axis = axis;
        HasZeroPoint = hasZeroPoint;
        OutputType = outputType;
    }

    public override bool Accepts(int inputs) => inputs == (HasZeroPoint ? 3 : 2);

    public int Channel(ReadOnlySpan<long> data, ReadOnlySpan<long> scale)
    {
        if (scale.IsEmpty) return -1;
        if (Axis is not int axis || scale.Length != 1 || axis < -data.Length || axis >= data.Length)
            throw new InvalidDataException("Invalid quantization axis.");
        int channel = axis < 0 ? axis + data.Length : axis;
        if (scale[0] != data[channel]) throw new InvalidDataException("Scale length does not match the quantized axis.");
        return channel;
    }

    public ScalarType Resolve(ScalarType input, ScalarType zero)
    {
        if (HasZeroPoint != (zero != ScalarType.Unknown)) throw new InvalidDataException("Invalid zero point.");
        if (!Quantize)
        {
            if (input is not (ScalarType.UInt8 or ScalarType.Int8) || HasZeroPoint && input != zero)
                throw new InvalidDataException("The zero point must use the quantized input type.");
            return ScalarType.Float32;
        }

        if (input != ScalarType.Float32 || HasZeroPoint && zero is not (ScalarType.UInt8 or ScalarType.Int8) ||
            HasZeroPoint && OutputType != ScalarType.Unknown && OutputType != zero)
            throw new InvalidDataException("Quantization types do not match.");
        return HasZeroPoint ? zero : OutputType == ScalarType.Unknown ? ScalarType.UInt8 : OutputType;
    }
}

/// <summary>Floating-point rehearsal of integer rounding and clipping during training.</summary>
public sealed record FakeQuantization : PortableOperation
{
    public float Scale { get; }
    public int ZeroPoint { get; }
    public int Minimum { get; }
    public int Maximum { get; }

    public FakeQuantization(float scale, long zeroPoint, long minimum, long maximum)
        : base(OperationKind.FakeQuantize)
    {
        if (!float.IsNormal(scale) || scale <= 0 || !float.IsNormal(1f / scale) ||
            minimum < short.MinValue || maximum > ushort.MaxValue || minimum > maximum ||
            zeroPoint < minimum || zeroPoint > maximum)
            throw new NotSupportedException("Unsupported quantization range.");
        Scale = scale;
        ZeroPoint = (int)zeroPoint;
        Minimum = (int)minimum;
        Maximum = (int)maximum;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record QuantizationGradient() : PortableOperation(OperationKind.FakeQuantizeGradient)
{
    public override bool Accepts(int inputs) => inputs == 2;
}
