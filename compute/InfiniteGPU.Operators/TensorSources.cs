using System.Buffers.Binary;
using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>A bounded, immutable, little-endian tensor. The anchor carries no model data.</summary>
public sealed record TensorLiteral : PortableOperation
{
    public const int MaximumElements = 4096;
    public ScalarType Type { get; }
    public ImmutableArray<long> Dimensions { get; }
    public ImmutableArray<byte> Data { get; }

    public TensorLiteral(ScalarType type, ReadOnlySpan<long> dimensions, ReadOnlySpan<byte> data)
        : base(OperationKind.Constant)
    {
        if (dimensions.Length > 32) throw new ArgumentOutOfRangeException(nameof(dimensions));
        int size = 1;
        foreach (long axis in dimensions)
        {
            if (axis < 1 || axis > MaximumElements / size)
                throw new ArgumentOutOfRangeException(nameof(dimensions));
            size *= (int)axis;
        }
        int width = type switch
        {
            ScalarType.Float32 => sizeof(float),
            ScalarType.Int64 => sizeof(long),
            ScalarType.Int32 => sizeof(int),
            ScalarType.Bool when !data.ContainsAnyExcept((byte)0, (byte)1) => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        if (data.Length != width * size) throw new ArgumentException("Literal extent mismatch.", nameof(data));
        Type = type;
        Dimensions = [.. dimensions];
        Data = [.. data];
    }

    public static TensorLiteral Integers(ReadOnlySpan<long> dimensions, ReadOnlySpan<long> values)
    {
        if (values.Length > MaximumElements) throw new ArgumentOutOfRangeException(nameof(values));
        var data = new byte[values.Length * sizeof(long)];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(i * sizeof(long)), values[i]);
        return new(ScalarType.Int64, dimensions, data);
    }

    public static TensorLiteral Signed32(ReadOnlySpan<long> dimensions, ReadOnlySpan<long> values)
    {
        if (values.Length > MaximumElements) throw new ArgumentOutOfRangeException(nameof(values));
        var data = new byte[values.Length * sizeof(int)];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * sizeof(int)), checked((int)values[i]));
        return new(ScalarType.Int32, dimensions, data);
    }

    public static TensorLiteral Floats(ReadOnlySpan<long> dimensions, ReadOnlySpan<float> values)
    {
        if (values.Length > MaximumElements) throw new ArgumentOutOfRangeException(nameof(values));
        var data = new byte[values.Length * sizeof(float)];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * sizeof(float)), values[i]);
        return new(ScalarType.Float32, dimensions, data);
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Range with a proven, nonempty extent. ONNX uses an exclusive endpoint.</summary>
public sealed record ArithmeticRange : PortableOperation
{
    public ScalarType Type { get; }
    public int Count { get; }
    public (long Start, long Limit, long Step) Integers { get; }
    public (float Start, float Limit, float Step) Floats { get; }

    public static Int128 IntegerLength(long start, long stop, long step, bool inclusive = false)
    {
        if (step == 0) throw new ArgumentOutOfRangeException(nameof(step));
        Int128 distance = ((Int128)stop - start) * Math.Sign(step);
        if (distance < 0 || !inclusive && distance == 0) return 0;
        return (distance - (inclusive ? 0 : 1)) / Int128.Abs(step) + 1;
    }

    // Some providers compute the quotient in FP32, others promote it.
    // Only admit shapes that are independent of this choice.
    public static bool TryFloatingLength(double start, double stop, double step, bool single, out double length)
    {
        length = 0;
        if (!double.IsFinite(start) || !double.IsFinite(stop) || !double.IsFinite(step) || step == 0)
            return false;
        length = Math.Max(0, Math.Ceiling((stop - start) / step));
        return double.IsFinite(length) && (!single ||
            length == Math.Max(0, MathF.Ceiling(((float)stop - (float)start) / (float)step)));
    }

    public ArithmeticRange(long start, long stop, long step, bool inclusive = false) : base(OperationKind.Range)
    {
        Int128 count = IntegerLength(start, stop, step, inclusive);
        if (count == 0 || count > int.MaxValue / sizeof(long)) throw new ArgumentOutOfRangeException(nameof(stop));
        Int128 end = start + step * count;
        // The native implementation increments once after writing its last element.
        if (end > long.MaxValue || end < long.MinValue) throw new ArgumentOutOfRangeException(nameof(step));
        long limit = inclusive ? (long)end : stop;
        double quotient = ((double)limit - start) / step;
        if (Math.Ceiling(quotient) != (double)count || Int128.Abs((Int128)limit - start) > long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(stop));
        Count = (int)count;
        Type = ScalarType.Int64;
        Integers = (start, limit, step);
    }

    public ArithmeticRange(float start, float stop, float step, bool inclusive = false) : base(OperationKind.Range)
    {
        if (!float.IsFinite(start) || !float.IsFinite(stop) || !float.IsFinite(step) || step == 0)
            throw new ArgumentOutOfRangeException(nameof(step));
        double distance = ((double)stop - start) / step;
        double count = inclusive ? Math.Floor(distance) + 1 : Math.Ceiling(distance);
        if (count is < 1 or > 16777216) throw new ArgumentOutOfRangeException(nameof(stop));
        float limit = inclusive ? (float)(start + count * step) : stop;
        if (!TryFloatingLength(start, limit, step, true, out var length) || length != count)
            throw new ArgumentOutOfRangeException(nameof(stop));
        Count = (int)count;
        Type = ScalarType.Float32;
        Floats = (start, limit, step);
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
