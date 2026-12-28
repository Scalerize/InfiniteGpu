using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // One checked Complex64 value occupies adjacent real and imaginary Float32 lanes.
    // Copying a view is safe only after the FX proof of private, nonescaping storage.
    private static void ComplexPairs(MatrixFunction function, ReadOnlyMemory<byte>[] data, Span<byte> result,
        CancellationToken token)
    {
        const int block = 4096;
        var source = data[0].Span;
        if (function is AsPair or AsComplex or Conjugate)
        {
            var pairs = MemoryMarshal.Cast<byte, ulong>(source);
            var target = MemoryMarshal.Cast<byte, ulong>(result);
            ulong sign = BitConverter.IsLittleEndian ? 1UL << 63 : 1UL << 31;
            for (int first = 0; first < pairs.Length; first += block)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(block, pairs.Length - first);
                var input = pairs.Slice(first, count);
                var output = target.Slice(first, count);
                // Toggle only the sign bit. Preserve signed zero and NaN payloads.
                if (function == Conjugate) TensorPrimitives.Xor(input, sign, output);
                else input.CopyTo(output);
            }
            return;
        }

        var a = MemoryMarshal.Cast<byte, float>(source);
        var b = data.Length == 2 ? MemoryMarshal.Cast<byte, float>(data[1].Span) : default;
        var values = MemoryMarshal.Cast<byte, float>(result);
        int length = data.Length == 2 ? a.Length : a.Length / 2;
        const int tile = MatrixLayout.PairTile;
        int n = 0;
        if (Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian && length >= Vector<float>.Count)
        {
            int scratch = MatrixLayout.PairScratch(function, length);
            Span<byte> storage = stackalloc byte[scratch];
            var temporary = MemoryMarshal.Cast<byte, float>(storage);
            while (length - n >= Vector<float>.Count)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(scratch == 0 ? block : tile, length - n);
                switch (function)
                {
                    case RoundComplexHalf:
                    {
                        var half = MemoryMarshal.Cast<byte, Half>(storage)[..(count * 2)];
                        ThroughHalf(a.Slice(2 * n, 2 * count), half, values.Slice(2 * n, 2 * count));
                        break;
                    }
                    case JoinComplex:
                        PairLanes(a.Slice(n, count), b.Slice(n, count), values[(2 * n)..]);
                        break;
                    case Polar:
                    {
                        var radius = a.Slice(n, count);
                        var angle = b.Slice(n, count);
                        if (!(TensorPrimitives.Min(radius) >= 0) || !TensorPrimitives.IsFiniteAll(angle))
                            throw new InvalidDataException("Undefined polar coordinates.");
                        var real = temporary[..count];
                        var imaginary = temporary.Slice(count, count);
                        TensorPrimitives.SinCos(angle, imaginary, real);
                        TensorPrimitives.Multiply<float>(real, radius, real);
                        TensorPrimitives.Multiply<float>(imaginary, radius, imaginary);
                        PairLanes(real, imaginary, values[(2 * n)..]);
                        break;
                    }
                    case ImaginaryPart:
                        UnpairLanes(a[(2 * n)..], default, values.Slice(n, count));
                        break;
                    case IsReal:
                    {
                        var imaginary = temporary[..count];
                        UnpairLanes(a[(2 * n)..], default, imaginary);
                        TensorPrimitives.IsZero<float>(imaginary, MemoryMarshal.Cast<byte, bool>(result.Slice(n, count)));
                        break;
                    }
                    case PhaseAngle:
                    {
                        var real = temporary[..count];
                        var imaginary = temporary.Slice(count, count);
                        UnpairLanes(a[(2 * n)..], real, imaginary);
                        TensorPrimitives.Atan2<float>(imaginary, real, values.Slice(n, count));
                        break;
                    }
                    default:
                        throw Invalid();
                }
                n += count;
            }
        }

        for (int i = n; i < length; ++i)
        {
            if ((i & (block - 1)) == 0) token.ThrowIfCancellationRequested();
            switch (function)
            {
                case RoundComplexHalf:
                    values[2 * i] = (float)(Half)a[2 * i];
                    values[2 * i + 1] = (float)(Half)a[2 * i + 1];
                    break;
                case JoinComplex:
                    values[2 * i] = a[i];
                    values[2 * i + 1] = b[i];
                    break;
                case Polar:
                    if (a[i] < 0 || float.IsNaN(a[i]) || !float.IsFinite(b[i]))
                        throw new InvalidDataException("Undefined polar coordinates.");
                    var (sine, cosine) = MathF.SinCos(b[i]);
                    values[2 * i] = a[i] * cosine;
                    values[2 * i + 1] = a[i] * sine;
                    break;
                case IsReal:
                    result[i] = a[2 * i + 1] == 0 ? (byte)1 : (byte)0;
                    break;
                case ImaginaryPart:
                    values[i] = a[2 * i + 1];
                    break;
                case PhaseAngle:
                    values[i] = MathF.Atan2(a[2 * i + 1], a[2 * i]);
                    break;
                default:
                    throw Invalid();
            }
        }
    }

    // Interpret the two lanes as bits. No floating conversion or NaN canonicalization.
    private static void PairLanes(ReadOnlySpan<float> real, ReadOnlySpan<float> imaginary, Span<float> output)
    {
        var a = MemoryMarshal.Cast<float, uint>(real);
        var b = MemoryMarshal.Cast<float, uint>(imaginary);
        var pairs = MemoryMarshal.Cast<float, ulong>(output);
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
            for (; i <= a.Length - Vector512<uint>.Count; i += Vector512<uint>.Count)
            {
                var (a0, a1) = Vector512.Widen(Vector512.Create<uint>(a[i..]));
                var (b0, b1) = Vector512.Widen(Vector512.Create<uint>(b[i..]));
                (a0 | (b0 << 32)).CopyTo(pairs[i..]);
                (a1 | (b1 << 32)).CopyTo(pairs[(i + Vector512<ulong>.Count)..]);
            }
        for (; i <= a.Length - Vector<uint>.Count; i += Vector<uint>.Count)
        {
            Vector.Widen(new Vector<uint>(a[i..]), out var a0, out var a1);
            Vector.Widen(new Vector<uint>(b[i..]), out var b0, out var b1);
            (a0 | (b0 << 32)).CopyTo(pairs[i..]);
            (a1 | (b1 << 32)).CopyTo(pairs[(i + Vector<ulong>.Count)..]);
        }
        for (; i < a.Length; ++i) pairs[i] = a[i] | ((ulong)b[i] << 32);
    }

    private static void UnpairLanes(ReadOnlySpan<float> input, Span<float> real, Span<float> imaginary)
    {
        var pairs = MemoryMarshal.Cast<float, ulong>(input);
        var a = MemoryMarshal.Cast<float, uint>(real);
        var b = MemoryMarshal.Cast<float, uint>(imaginary);
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
            for (; i <= b.Length - Vector512<uint>.Count; i += Vector512<uint>.Count)
            {
                var low = Vector512.Create<ulong>(pairs[i..]);
                var high = Vector512.Create<ulong>(pairs[(i + Vector512<ulong>.Count)..]);
                if (!a.IsEmpty) Vector512.Narrow(low, high).CopyTo(a[i..]);
                Vector512.Narrow(low >> 32, high >> 32).CopyTo(b[i..]);
            }
        for (; i <= b.Length - Vector<uint>.Count; i += Vector<uint>.Count)
        {
            var low = new Vector<ulong>(pairs[i..]);
            var high = new Vector<ulong>(pairs[(i + Vector<ulong>.Count)..]);
            if (!a.IsEmpty) Vector.Narrow(low, high).CopyTo(a[i..]);
            Vector.Narrow(low >> 32, high >> 32).CopyTo(b[i..]);
        }
        for (; i < b.Length; ++i)
        {
            if (!a.IsEmpty) a[i] = (uint)pairs[i];
            b[i] = (uint)(pairs[i] >> 32);
        }
    }
}
