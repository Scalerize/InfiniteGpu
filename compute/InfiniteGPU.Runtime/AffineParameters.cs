using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Runtime;

/// <summary>Checked wire representation of an affine 8-bit tensor. The prefix preserves the
/// original scale as a double. Per-channel tensors use one prefix per channel, then contiguous bytes.</summary>
public readonly record struct AffineParameters
{
    public const int PrefixBytes = sizeof(double) + sizeof(long);
    public double Scale { get; }
    public int ZeroPoint { get; }
    public bool Signed { get; }
    public int Minimum => Signed ? sbyte.MinValue : byte.MinValue;
    public int Maximum => Signed ? sbyte.MaxValue : byte.MaxValue;

    public AffineParameters(double scale, long zeroPoint, bool signed)
    {
        Signed = signed;
        if (!float.IsNormal((float)scale) || scale <= 0 || !float.IsNormal(1f / (float)scale) ||
            zeroPoint < Minimum || zeroPoint > Maximum)
            throw Invalid();
        Scale = scale;
        ZeroPoint = (int)zeroPoint;
    }

    public void Write(Span<byte> destination)
    {
        if (destination.Length <= PrefixBytes || Scale <= 0) throw Invalid();
        BinaryPrimitives.WriteDoubleLittleEndian(destination, Scale);
        BinaryPrimitives.WriteInt64LittleEndian(destination[sizeof(double)..], ZeroPoint);
    }

    public static AffineParameters Read(ReadOnlySpan<byte> data, bool signed)
    {
        if (data.Length <= PrefixBytes) throw Invalid();
        return new(BinaryPrimitives.ReadDoubleLittleEndian(data),
            BinaryPrimitives.ReadInt64LittleEndian(data[sizeof(double)..]), signed);
    }

    public static void Validate(ReadOnlySpan<byte> data, int count, bool signed, CancellationToken token = default)
    {
        if (count < 1 || (long)count * PrefixBytes >= data.Length) throw Invalid();
        for (int i = 0; i < count; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            _ = Read(data[(i * PrefixBytes)..], signed);
        }
    }

    internal int Raw(byte value) => Signed ? unchecked((sbyte)value) : value;
    internal float Real(byte value) => (Raw(value) - ZeroPoint) * (float)Scale;

    internal byte Quantize(float value)
    {
        if (!float.IsFinite(value)) throw Invalid();
        float bin = MathF.Round(value * (1f / (float)Scale));
        return unchecked((byte)(int)Math.Clamp(bin + ZeroPoint, Minimum, Maximum));
    }

    // Match the pinned ATen quantizer for the full, engine-independent 8-bit range.
    // The reduced range is engine-specific and is rejected by the binder.
    internal static AffineParameters Dynamic(ReadOnlySpan<float> input, bool signed, CancellationToken token)
    {
        var (low, high) = Extrema(input, token);
        int first = signed ? -128 : 0;
        var (scale, zero) = Range(low, high, first, first + 255, false);
        return new(scale, zero, signed);
    }

    internal static (float Min, float Max) Extrema(ReadOnlySpan<float> input, CancellationToken token)
    {
        if (input.IsEmpty) throw Invalid();
        float low = input[0], high = input[0];
        int n = 0;
        if (Avx512F.IsSupported && input.Length >= Vector512<float>.Count)
        {
            var min = Vector512.Create(low);
            var max = min;
            var finite = Vector512.Create(float.MaxValue);
            for (; n <= input.Length - Vector512<float>.Count; n += Vector512<float>.Count)
            {
                if ((n & 4095) == 0) token.ThrowIfCancellationRequested();
                var values = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(input), (nuint)n);
                if (!Vector512.LessThanOrEqualAll(Vector512.Abs(values), finite)) throw Invalid();
                min = Vector512.Min(min, values);
                max = Vector512.Max(max, values);
            }
            for (int i = 0; i < Vector512<float>.Count; ++i)
            {
                low = Math.Min(low, min[i]);
                high = Math.Max(high, max[i]);
            }
        }
        else if (Vector.IsHardwareAccelerated && input.Length >= Vector<float>.Count)
        {
            var min = new Vector<float>(low);
            var max = min;
            for (; n <= input.Length - Vector<float>.Count; n += Vector<float>.Count)
            {
                if ((n & 4095) == 0) token.ThrowIfCancellationRequested();
                var values = new Vector<float>(input[n..]);
                if (!Vector.LessThanOrEqualAll(Vector.Abs(values), new Vector<float>(float.MaxValue))) throw Invalid();
                min = Vector.Min(min, values);
                max = Vector.Max(max, values);
            }
            for (int i = 0; i < Vector<float>.Count; ++i)
            {
                low = Math.Min(low, min[i]);
                high = Math.Max(high, max[i]);
            }
        }
        for (; n < input.Length; ++n)
        {
            if ((n & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!float.IsFinite(input[n])) throw Invalid();
            low = Math.Min(low, input[n]);
            high = Math.Max(high, input[n]);
        }
        return (low, high);
    }

    internal static (double Scale, int Zero) Range(float low, float high, int first, int last, bool symmetric,
        bool packedActivation = false)
    {
        if (!float.IsFinite(low) || !float.IsFinite(high) || low > high || last - first < 2) throw Invalid();
        bool centered = symmetric && low < 0 && high > 0;
        if (centered)
        {
            int positive = (last - first) / 2;
            float unit = MathF.Max(-low / (positive + 1), high / positive);
            low = (float)(-(positive + 1) * (double)unit);
            high = (float)(positive * (double)unit);
        }
        low = Math.Min(0, low);
        high = Math.Max(0, high);
        double scale = ((double)high - low) / (last - first);
        // The FBGEMM packed matrix API rounds the step before deriving
        // the zero point. The ordinary ATen quantizer uses double precision.
        if (packedActivation) scale = (float)scale;
        const float minimum = 6.1e-5f;
        if ((float)scale == 0 || !float.IsFinite(1f / (float)scale)) scale = .1;
        if (scale < minimum)
        {
            if (low == 0) high = minimum * (last - first);
            else if (high == 0) low = -minimum * (last - first);
            else
            {
                float ratio = minimum / (float)scale;
                low *= ratio;
                high *= ratio;
            }
            scale = minimum;
        }
        if (!float.IsNormal((float)scale) || !float.IsNormal(1f / (float)scale)) throw Invalid();
        // FBGEMM minimizes the sum of endpoint magnitudes, whereas the
        // engine-independent ATen quantizer uses their difference.
        double zero = packedActivation && first == 0 ? -low / scale :
            packedActivation ? Math.Abs(first) + Math.Abs(low / scale) < Math.Abs(last) + Math.Abs(high / scale)
                ? first - low / scale : last - high / scale :
            centered ? (first + last) * .5 :
            Math.Abs(first) - Math.Abs(low / scale) < Math.Abs(last) - Math.Abs(high / scale) ?
            first - low / scale : last - high / scale;
        return (scale, (int)Math.Clamp(Math.Round(zero), first, last));
    }

    private static InvalidDataException Invalid() => new("Invalid per-tensor affine metadata.");
}
