using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // ATen 2.10 uses distinct SIMD layouts for wider blocks. The only standalone
    // output accepted here is the common 16-row tail. A fused product receives
    // logical int32 codes, never an externally supplied packed byte tensor.
    private static void FourBit(MatrixRoutine op, MatrixLayout shape, ReadOnlyMemory<byte>[] data,
        Span<byte> destination, CancellationToken token)
    {
        if (shape.HighNibbleFirst || op.Function == MatrixFunction.WeightInt4Split)
        {
            StaticNibbleProduct(shape, op.Split, data, MemoryMarshal.Cast<byte, float>(destination), token);
            return;
        }
        bool pack = op.Function == MatrixFunction.PackInt4;
        var codes = MemoryMarshal.Cast<byte, int>(data[pack ? 0 : 1].Span);
        int columns = shape.Columns;
        int offset = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var limit = new Vector<uint>(15);
            for (; offset <= codes.Length - Vector<int>.Count; offset += Vector<int>.Count)
            {
                if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
                if (Vector.GreaterThanAny(Vector.AsVectorUInt32(new Vector<int>(codes[offset..])), limit)) throw Invalid();
            }
        }
        for (; offset < codes.Length; ++offset)
        {
            if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
            if ((uint)codes[offset] > 15) throw Invalid();
        }

        if (pack)
        {
            if (shape.Rows != 16) throw Invalid();
            for (int k = 0; k < columns; ++k)
            {
                if ((k & 511) == 0) token.ThrowIfCancellationRequested();
                for (int i = 0; i < 8; ++i)
                {
                    int low = 2 * i * columns + k;
                    destination[k * 8 + i] = (byte)(codes[low] | codes[low + columns] << 4);
                }
            }
            return;
        }

        var inputs = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var parameters = MemoryMarshal.Cast<byte, float>(data[2].Span);
        var output = MemoryMarshal.Cast<byte, float>(destination);
        var center = new Vector<int>(8);
        for (int i = 0; i < shape.Rows; ++i)
            for (int j = 0; j < shape.Width; ++j)
            {
                var row = inputs.Slice(i * columns, columns);
                var weights = codes.Slice(j * columns, columns);
                var lanes = Vector<float>.Zero;
                float sum = 0;
                for (int start = 0; start < columns; start += op.Split)
                {
                    if ((start & 4095) == 0) token.ThrowIfCancellationRequested();
                    int parameter = 2 * (start / op.Split * shape.Width + j);
                    float scale = parameters[parameter], zero = parameters[parameter + 1];
                    if (!float.IsFinite(scale) || !float.IsFinite(zero)) throw Invalid();
                    int k = start, end = start + op.Split;
                    if (Vector.IsHardwareAccelerated)
                    {
                        var multiplier = new Vector<float>(scale);
                        var bias = new Vector<float>(zero);
                        for (; k <= end - Vector<float>.Count; k += Vector<float>.Count)
                        {
                            var q = Vector.ConvertToSingle(new Vector<int>(weights[k..]) - center);
                            lanes += new Vector<float>(row[k..]) * (q * multiplier + bias);
                        }
                    }
                    for (; k < end; ++k) sum += row[k] * ((weights[k] - 8) * scale + zero);
                }
                output[i * shape.Width + j] = sum + Vector.Sum(lanes);
            }
    }

    // MPS supplies the high nibble first and a real offset. oneDNN/XPU
    // packs eight U4 codes per Int32, low nibble first, with an S8 zero
    // point before scaling. Both decode each panel once across all rows.
    private static void StaticNibbleProduct(MatrixLayout shape, int group, ReadOnlyMemory<byte>[] data,
        Span<float> output, CancellationToken token)
    {
        var input = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var pairs = data[1].Span;
        var scales = MemoryMarshal.Cast<byte, float>(data[2].Span);
        bool split = !shape.HighNibbleFirst;
        ReadOnlySpan<sbyte> zeros = split ? MemoryMarshal.Cast<byte, sbyte>(data[3].Span) : default;
        Span<float> weights = stackalloc float[Math.Min(256, group)];
        for (int c = 0; c < shape.Width; ++c)
            for (int start = 0; start < shape.Columns;)
            {
                token.ThrowIfCancellationRequested();
                int size = Math.Min(weights.Length, group - start % group);
                int slot = start / group * shape.Width + c;
                int center = split ? zeros[slot] : 8;
                float scale = scales[split ? slot : slot * 2], zero = split ? 0f : scales[slot * 2 + 1];
                if (!float.IsFinite(scale) || !float.IsFinite(zero)) throw Invalid();
                var packed = pairs.Slice(c * (shape.Columns / 2) + start / 2, size / 2);
                // Both formats are aligned to 32 codes. Unpack 16 adjacent
                // bytes once, retaining the nibble order of the producer.
                if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
                {
                    for (int i = 0; i < packed.Length; i += 16)
                    {
                        var (lo, hi) = Vector128.Widen(Vector128.Create<byte>(packed[i..]));
                        UnpackPairs(lo, weights[(i * 2)..], split, center, scale, zero);
                        UnpackPairs(hi, weights[(i * 2 + 16)..], split, center, scale, zero);
                    }
                }
                else
                {
                    int low = split ? 0 : 1;
                    for (int i = 0; i < packed.Length; ++i)
                    {
                        weights[2 * i + low] = ((packed[i] & 15) - center) * scale + zero;
                        weights[2 * i + 1 - low] = ((packed[i] >> 4) - center) * scale + zero;
                    }
                }
                for (int row = 0; row < shape.Rows; ++row)
                {
                    if ((row & 255) == 0) token.ThrowIfCancellationRequested();
                    int index = row * shape.Width + c;
                    float partial = TensorPrimitives.Dot(input.Slice(row * shape.Columns + start, size), weights[..size]);
                    output[index] = start == 0 ? partial : output[index] + partial;
                }
                start += size;
            }
    }

    private static void UnpackPairs(Vector128<ushort> pairs, Span<float> target,
        bool lowFirst, int center, float scale, float zero)
    {
        var low = pairs & Vector128.Create((ushort)15);
        var high = pairs >> 4;
        var codes = lowFirst ? low | (high << 8) : high | (low << 8);
        var (a, b) = Vector128.Widen(codes.AsByte());
        var offset = Vector128.Create((short)center);
        var (a0, a1) = Vector128.Widen(a.AsInt16() - offset);
        var (b0, b1) = Vector128.Widen(b.AsInt16() - offset);
        if (Vector512.IsHardwareAccelerated)
        {
            var all = Vector512.Create(Vector256.Create(a0, a1), Vector256.Create(b0, b1));
            (Vector512.ConvertToSingle(all) * Vector512.Create(scale) + Vector512.Create(zero)).CopyTo(target);
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            var multiplier = Vector256.Create(scale);
            var bias = Vector256.Create(zero);
            (Vector256.ConvertToSingle(Vector256.Create(a0, a1)) * multiplier + bias).CopyTo(target);
            (Vector256.ConvertToSingle(Vector256.Create(b0, b1)) * multiplier + bias).CopyTo(target[8..]);
        }
        else
        {
            var multiplier = Vector128.Create(scale);
            var bias = Vector128.Create(zero);
            (Vector128.ConvertToSingle(a0) * multiplier + bias).CopyTo(target);
            (Vector128.ConvertToSingle(a1) * multiplier + bias).CopyTo(target[4..]);
            (Vector128.ConvertToSingle(b0) * multiplier + bias).CopyTo(target[8..]);
            (Vector128.ConvertToSingle(b1) * multiplier + bias).CopyTo(target[12..]);
        }
    }
}
