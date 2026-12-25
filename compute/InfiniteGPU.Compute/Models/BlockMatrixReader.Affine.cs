using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

public sealed partial class BlockMatrixReader
{
    private void AffineTile(GroupedPacking format, ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales,
        ReadOnlySpan<byte> biases, int first, int rows, Span<float> target, Span<ushort> reduced)
    {
        if (!reduced.IsEmpty)
        {
            var sink = new Reduced(reduced.Slice(first * Columns, rows * Columns));
            AffineGroups(format, values, scales, biases, ref sink);
        }
        else
        {
            var output = target.Slice(first * Columns, rows * Columns);
            if (!SupportsBFloat16) AffineScalar(format, values, scales, biases, output);
            else
            {
                var sink = new Decoded(output);
                AffineGroups(format, values, scales, biases, ref sink);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Coefficient(string type, ReadOnlySpan<byte> bytes, int position) => type switch
    {
        "F16" => (float)BinaryPrimitives.ReadHalfLittleEndian(bytes[position..]),
        "BF16" => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadUInt16LittleEndian(bytes[position..]) << 16),
        _ => BinaryPrimitives.ReadSingleLittleEndian(bytes[position..])
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (float Scale, float Bias) Coefficients(GroupedPacking format, ReadOnlySpan<byte> scales,
        ReadOnlySpan<byte> biases, int index)
    {
        float scale = Coefficient(format.ScaleType, scales, index), bias = Coefficient(format.ScaleType, biases, index);
        if (!float.IsFinite(bias) || !float.IsFinite(scale * ((1 << format.Bits) - 1) + bias))
            throw new InvalidDataException("Non-finite affine quantization parameters.");
        return (scale, bias);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void AffineScalar(GroupedPacking format, ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales,
        ReadOnlySpan<byte> biases, Span<float> output)
    {
        int bits = format.Bits, mask = (1 << bits) - 1, bytes = format.ScaleType == "F32" ? 4 : 2;
        uint word = 0;
        int available = 0, index = 0, position = 0;
        for (int offset = 0; offset < scales.Length; offset += bytes)
        {
            var (scale, bias) = Coefficients(format, scales, biases, offset);
            for (int i = 0; i < format.GroupSize; i++)
            {
                if (available < bits)
                {
                    word |= (uint)values[position++] << available;
                    available += 8;
                }
                output[index++] = scale * (word & (uint)mask) + bias;
                word >>= bits;
                available -= bits;
            }
        }
    }

    // Eight integer codes occupy exactly 'bits' bytes, including groups straddling uint32
    // boundaries in 3-, 5- and 6-bit files. A lane shuffle combines two bytes per code.
    private readonly record struct Unpack(Vector256<byte> Shuffle, Vector256<uint> Shifts, Vector256<uint> Mask);
    private static readonly Unpack[] Formats = Enumerable.Range(0, 9).Select(Pattern).ToArray();

    private static Unpack Pattern(int bits)
    {
        var order = Vector256.Create((byte)128);
        var shifts = Vector256<uint>.Zero;
        for (int lane = 0; lane < 8; lane++)
        {
            int offset = bits * lane;
            order = order.WithElement(4 * lane, (byte)(offset / 8))
                .WithElement(4 * lane + 1, (byte)(offset / 8 + 1));
            shifts = shifts.WithElement(lane, (uint)(bits is 2 or 4 ? offset : offset % 8));
        }
        return new(order, shifts, Vector256.Create((1u << bits) - 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Expand(ReadOnlySpan<byte> source, int bits, in Unpack format)
    {
        if (bits == 8)
            return Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(
                Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(source)).AsByte()));
        Vector256<uint> packed;
        if (bits == 4) packed = Vector256.Create(BinaryPrimitives.ReadUInt32LittleEndian(source));
        else if (bits == 2) packed = Vector256.Create((uint)BinaryPrimitives.ReadUInt16LittleEndian(source));
        else
        {
            ulong word = 0;
            if (source.Length >= sizeof(ulong)) word = BinaryPrimitives.ReadUInt64LittleEndian(source);
            else for (int j = 0; j < bits; j++) word |= (ulong)source[j] << (8 * j);
            packed = Avx2.Shuffle(Vector256.Create(Vector128.CreateScalar(word).AsByte()), format.Shuffle).AsUInt32();
        }
        return Avx.ConvertToVector256Single((Avx2.ShiftRightLogicalVariable(packed, format.Shifts) & format.Mask).AsInt32());
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AffineGroups<T>(GroupedPacking format, ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales,
        ReadOnlySpan<byte> biases, ref T sink) where T : IGroups, allows ref struct
    {
        int bits = format.Bits, bytes = format.ScaleType == "F32" ? 4 : 2;
        ref readonly var pattern = ref Formats[bits];
        int position = 0, element = 0;
        for (int offset = 0; offset < scales.Length; offset += bytes)
        {
            var (scale, bias) = Coefficients(format, scales, biases, offset);
            var multiplier = Vector256.Create(scale);
            var intercept = Vector256.Create(bias);
            for (int i = 0; i < format.GroupSize; i += 16)
            {
                var low = Expand(values[position..], bits, pattern) * multiplier + intercept;
                var high = Expand(values[(position + bits)..], bits, pattern) * multiplier + intercept;
                if (Wide) sink.Add(element, Vector512.Create(low, high));
                else sink.Add(element, low, high);
                element += 16;
                position += bits * 2;
            }
        }
    }
}
