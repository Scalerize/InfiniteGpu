using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // E4M3FN has finite exponent-15 numbers through ±448, two signed
    // NaN encodings, signed zero, and no infinities. Its least subnormal is 2^-9.
    internal static float ExpandE4M3FN(byte bits)
    {
        int magnitude = bits & 127;
        int exponent = magnitude >> 3;
        uint absolute = magnitude == 127 ? 0x7fc00000u :
            exponent == 0 ? BitConverter.SingleToUInt32Bits(magnitude / 512f) :
            (uint)((exponent + 120) << 23 | (magnitude & 7) << 20);
        return BitConverter.UInt32BitsToSingle(absolute | ((uint)(bits & 128) << 24));
    }

    internal static ushort RoundBFloat(float value)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        if (float.IsNaN(value)) return (ushort)((bits >> 16) | 0x40u);
        return (ushort)((bits + 0x7fffu + ((bits >> 16) & 1u)) >> 16);
    }

    private static class Float8Table
    {
        internal static readonly float[] Values = Enumerable.Range(0, 256).Select(i => ExpandE4M3FN((byte)i)).ToArray();
    }

    private static void DecodedProduct(MatrixRoutine op, MatrixLayout shape, ReadOnlyMemory<byte>[] data,
        Span<byte> destination, CancellationToken token)
    {
        bool mixed = op.MixedPrecision;
        bool grouped = op.Function == MatrixFunction.GroupedFloat8;
        bool half = shape.Output.Type == ScalarType.Float16;
        var a = data[0].Span;
        var b = data[1].Span;
        var scaleA = mixed ? default : MemoryMarshal.Cast<byte, float>(data[2].Span);
        var scaleB = mixed ? default : MemoryMarshal.Cast<byte, float>(data[3].Span);
        var factors = mixed ? MemoryMarshal.Cast<byte, ushort>(data[2].Span) : default;
        var bias = mixed && data.Length == 4 ? MemoryMarshal.Cast<byte, ushort>(data[3].Span) : default;
        var bf = MemoryMarshal.Cast<byte, ushort>(destination);
        var fp = MemoryMarshal.Cast<byte, float>(destination);
        int m = shape.Rows, k = shape.Columns, n = shape.Width;
        var table = Float8Table.Values;
        int tile = shape.DecodedColumns;
        float[] workspace = GC.AllocateUninitializedArray<float>(k * (1 + tile));
        var row = workspace.AsSpan(0, k);
        var panel = workspace.AsSpan(k);
        for (int g = 0; g < shape.Batch; ++g)
            for (int start = 0; start < n; start += tile)
            {
                int width = Math.Min(n - start, tile);
                // Decode each column once, with contiguous operands for Dot.
                for (int j = 0; j < width; ++j)
                {
                    token.ThrowIfCancellationRequested();
                    if (mixed)
                    {
                        float scale = Widen16(factors[start + j], half);
                        if (!float.IsFinite(scale)) throw Invalid();
                        DecodeCutlassColumn(b, panel.Slice(j * k, k), n, start + j, half, scale);
                        continue;
                    }
                    if (!float.IsFinite(scaleB[grouped ? g * n + start + j : 0])) throw Invalid();
                    for (int p = 0; p < k; ++p) panel[j * k + p] = table[b[(g * k + p) * n + start + j]];
                }
                for (int i = 0; i < m; ++i)
                {
                    token.ThrowIfCancellationRequested();
                    int index = g * m + i;
                    float left = mixed ? 1f : scaleA[grouped ? index : 0];
                    if (!float.IsFinite(left)) throw Invalid();
                    if (m != 1 || start == 0)
                    {
                        if (mixed) WidenRow(MemoryMarshal.Cast<byte, ushort>(a).Slice(index * k, k), half, row);
                        else for (int p = 0; p < k; ++p) row[p] = table[a[index * k + p]];
                    }
                    for (int j = 0; j < width; ++j)
                    {
                        float sum = TensorPrimitives.Dot(row, panel.Slice(j * k, k));
                        if (mixed)
                        {
                            if (!bias.IsEmpty) sum += Widen16(bias[start + j], half);
                            sum = op.Function switch
                            {
                                MatrixFunction.MixedProductRelu => Math.Max(sum, 0f),
                                MatrixFunction.MixedProductSilu => sum / (1 + MathF.Exp(-sum)),
                                _ => sum
                            };
                            bf[index * n + start + j] = Narrow16(sum, half);
                            continue;
                        }
                        float value = sum * left * scaleB[grouped ? g * n + start + j : 0];
                        if (grouped) bf[index * n + start + j] = RoundBFloat(value);
                        else fp[index * n + start + j] = value;
                    }
                }
            }
    }

    private static float Widen16(ushort bits, bool half) => half
        ? (float)BitConverter.UInt16BitsToHalf(bits)
        : BitConverter.UInt32BitsToSingle((uint)bits << 16);

    private static ushort Narrow16(float value, bool half) =>
        half ? BitConverter.HalfToUInt16Bits((Half)value) : RoundBFloat(value);

    private static void WidenRow(ReadOnlySpan<ushort> source, bool half, Span<float> destination)
    {
        if (half)
        {
            TensorPrimitives.ConvertToSingle(MemoryMarshal.Cast<ushort, Half>(source), destination);
            return;
        }
        int i = 0;
        var bits = MemoryMarshal.Cast<float, uint>(destination);
        if (Vector512.IsHardwareAccelerated)
            for (; i <= source.Length - Vector512<ushort>.Count; i += Vector512<ushort>.Count)
            {
                var (low, high) = Vector512.Widen(Vector512.Create<ushort>(source[i..]));
                (low << 16).CopyTo(bits[i..]);
                (high << 16).CopyTo(bits[(i + Vector512<uint>.Count)..]);
            }
        if (Vector.IsHardwareAccelerated)
            for (; i <= source.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
            {
                Vector.Widen(new Vector<ushort>(source[i..]), out var low, out var high);
                (low << 16).CopyTo(bits[i..]);
                (high << 16).CopyTo(bits[(i + Vector<uint>.Count)..]);
            }
        for (; i < source.Length; ++i) bits[i] = (uint)source[i] << 16;
    }

    // Inverse of torch.quantization._quantized_conversions, 2.10.
    // Weight columns interleave in groups of two S8 or four S4 vectors.
    // Each group of 64 along K occupies 128 bytes across the interleave.
    private static void DecodeCutlassColumn(ReadOnlySpan<byte> packed, Span<float> values,
        int columns, int column, bool half, float scale)
    {
        int depth = values.Length;
        bool nibble = packed.Length / depth != columns;
        int interleave = nibble ? 4 : 2;
        int baseOffset = column / interleave * depth * 2 + column % interleave * (128 / interleave);
        Span<Half> scratch = half ? stackalloc Half[64] : default;
        for (int start = 0; start < depth; start += 64)
        {
            var chunk = packed.Slice(baseOffset + start * 2, 128 / interleave);
            if (Vector128.IsHardwareAccelerated)
            {
                var target = values.Slice(start, 64);
                for (int offset = 0; offset < chunk.Length; offset += 16)
                {
                    // A 128-bit load gives eight code pairs (S8) or quads (S4).
                    var fields = Vector128.Create<byte>(chunk[offset..]).AsUInt16();
                    var mask = Vector128.Create(nibble ? (ushort)15 : (ushort)255);
                    var center = Vector128.Create(nibble ? (short)8 : (short)128);
                    for (int j = 0; j < interleave; ++j)
                    {
                        var decoded = (fields & mask).AsInt16() - center;
                        var (lo, hi) = Vector128.Widen(decoded);
                        var part = target[(offset * (nibble ? 2 : 1) + j * 8)..];
                        if (Vector256.IsHardwareAccelerated)
                            (Vector256.ConvertToSingle(Vector256.Create(lo, hi)) * Vector256.Create(scale)).CopyTo(part);
                        else
                        {
                            (Vector128.ConvertToSingle(lo) * Vector128.Create(scale)).CopyTo(part);
                            (Vector128.ConvertToSingle(hi) * Vector128.Create(scale)).CopyTo(part[4..]);
                        }
                        fields = nibble ? fields >> 4 : fields >> 8;
                    }
                }
                // Dequantized weights are rounded before the FP32 dot product.
                if (half) ThroughHalf(target, scratch, target);
                else RoundPanelToBFloat(target);
                continue;
            }
            for (int p = 0; p < 64; ++p)
            {
                int period = 8 * interleave;
                int index = p / period * period + p % 8 * interleave + p % period / 8;
                int code = nibble ? ((chunk[index / 2] >> ((index & 1) * 4)) & 15) - 8 : chunk[index] - 128;
                values[start + p] = Widen16(Narrow16(code * scale, half), half);
            }
        }
    }

    // Only products of finite scales and signed integers reach this helper.
    // Round ties to even while preserving signed zero and possible overflow to infinity.
    private static void RoundPanelToBFloat(Span<float> values)
    {
        var bits = MemoryMarshal.Cast<float, uint>(values);
        if (Vector512.IsHardwareAccelerated)
        {
            foreach (ref var word in MemoryMarshal.Cast<uint, Vector512<uint>>(bits))
                word = (word + Vector512.Create(0x7fffu) + ((word >> 16) & Vector512.Create(1u))) & Vector512.Create(0xffff0000u);
            return;
        }
        foreach (ref var word in MemoryMarshal.Cast<uint, Vector<uint>>(bits))
            word = (word + new Vector<uint>(0x7fffu) + ((word >> 16) & new Vector<uint>(1u))) & new Vector<uint>(0xffff0000u);
    }
}
