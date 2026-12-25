using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

public sealed partial class BlockMatrixReader
{
    internal static ActivationQuantization? Calibration(GroupedPacking format, WeightSlice? scalar)
    {
        if (format.Scales?.Input is not { } input) return null;
        if (input.ScaleType == null) return new(input.Precision, input.GroupSize, null);
        int size = input.ScaleType == "F32" ? 4 : 2;
        if (scalar == null || scalar.DType != input.ScaleType || scalar.Length != size)
            throw new InvalidDataException("A static input calibration is missing.");
        using var file = Open(scalar);
        Span<byte> bytes = stackalloc byte[4];
        TensorFile.ReadExactly(file, bytes[..size], scalar.Offset);
        float scale = Coefficient(input.ScaleType, bytes, 0);
        if (!float.IsFinite(scale) || scale <= 0) throw new InvalidDataException("Invalid input calibration.");
        return new(input.Precision, 0, scale);
    }

    // Read each distinct scale row once, even at unaligned tile boundaries.
    // Expand repeated scales backwards in the existing source buffer. The layout
    // consumed by the ordinary projection, matvec and gradient paths is identical.
    private void ReadGrid(int first, int rows, Span<byte> target)
    {
        int start = _matrix.ScaleIndex(first);
        int count = 1 + _matrix.ScaleIndex(first + rows - 1) - start;
        TensorFile.ReadExactly(_scales, target[..checked(count * _factorBytes)],
            checked(_matrix.Scales.Offset + (long)start * _factorBytes));
        if (count == rows) return;
        for (int i = rows - 1; i > 0; i--)
        {
            int from = _matrix.ScaleIndex(first + i) - start;
            if (from == i) return;
            target.Slice(from * _factorBytes, _factorBytes).CopyTo(target[(i * _factorBytes)..]);
        }
    }

    private void ByteTile(GroupedPacking format, Tile tile, int first, int rows, Span<float> target, Span<ushort> reduced)
    {
        for (int i = 0; i < rows; ++i)
        {
            var values = tile.Values.Slice(i * Columns, Columns);
            var scales = tile.Scales.Slice(i * _factorBytes, _factorBytes);
            int start = (first + i) * Columns;
            if (!reduced.IsEmpty)
            {
                var sink = new Reduced(reduced.Slice(start, Columns));
                ByteGroups(format, values, scales, ref sink);
            }
            else
            {
                var output = target.Slice(start, Columns);
                if (!SupportsBFloat16) ByteScalar(format, values, scales, output);
                else
                {
                    var sink = new Decoded(output);
                    ByteGroups(format, values, scales, ref sink);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Factor(GroupedPacking format, ReadOnlySpan<byte> scales, int group)
    {
        int width = format.ScaleType == "F32" ? 4 : 2;
        float value = Coefficient(format.ScaleType, scales, group * width);
        return float.IsFinite(value) && value >= 0 ? value : throw new InvalidDataException("Invalid weight scale.");
    }

    private static void ByteScalar(GroupedPacking format, ReadOnlySpan<byte> values,
        ReadOnlySpan<byte> scales, Span<float> output)
    {
        for (int start = 0, group = 0; start < values.Length; group++)
        {
            float factor = Factor(format, scales, group);
            int end = start + Math.Min(values.Length - start, format.GroupSize);
            for (; start < end; start++)
            {
                byte packed = values[start];
                float value = (format.Order == PackingOrder.Int8 ? unchecked((sbyte)packed) : E4M3[packed]) * factor;
                output[start] = float.IsFinite(value) ? value : throw new InvalidDataException("Invalid byte weight.");
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ByteGroups<T>(GroupedPacking format, ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales,
        ref T sink) where T : IGroups, allows ref struct
    {
        var codes = MemoryMarshal.Cast<byte, Vector128<byte>>(values);
        bool integer = format.Order == PackingOrder.Int8;
        for (int start = 0, group = 0; start < codes.Length; group++)
        {
            float factor = Factor(format, scales, group);
            int end = start + Math.Min(codes.Length - start, format.GroupSize / 16);
            for (; start < end; ++start)
            {
                var packed = codes[start];
                if (!integer && Vector128.EqualsAny(packed & Vector128.Create((byte)127), Vector128.Create((byte)127)))
                    throw new InvalidDataException("Invalid E4M3 weight.");
                if (Wide)
                {
                    var decoded = integer ? Vector512.ConvertToSingle(Avx512F.ConvertToVector512Int32(packed.AsSByte()))
                        : Expand(Avx512F.ConvertToVector512Int32(packed).AsUInt32());
                    var weights = decoded * factor;
                    if (factor >= float.MaxValue / 448f &&
                        !Vector512.LessThanOrEqualAll(Vector512.Abs(weights), Vector512.Create(float.MaxValue)))
                        throw new InvalidDataException("Overflowing byte weight.");
                    sink.Add(start * 16, weights);
                }
                else
                {
                    var low = ExpandBytes(packed, integer) * factor;
                    var high = ExpandBytes(Sse2.ShiftRightLogical128BitLane(packed, 8), integer) * factor;
                    if (factor >= float.MaxValue / 448f &&
                        !Vector256.LessThanOrEqualAll(Vector256.Max(Vector256.Abs(low), Vector256.Abs(high)),
                            Vector256.Create(float.MaxValue))) throw new InvalidDataException("Overflowing byte weight.");
                    sink.Add(start * 16, low, high);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> ExpandBytes(Vector128<byte> packed, bool integer) =>
        integer ? Vector256.ConvertToSingle(Avx2.ConvertToVector256Int32(packed.AsSByte()))
            : Expand(Avx2.ConvertToVector256Int32(packed).AsUInt32());
}
