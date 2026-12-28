using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using CommunityToolkit.HighPerformance;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Reduce words by XOR along one or more axes. Floating-point inputs
/// contribute their widened IEEE 754 binary64 representation. No unpacked tensor is allocated.</summary>
internal static class CpuXorReduction
{
    internal static void Run(TensorSpec input, ReadOnlySpan<byte> data, uint axes, Span<byte> output, CancellationToken token)
    {
        Span<ulong> result = output.Cast<byte, ulong>();
        result.Clear();
        switch (input.Type)
        {
            case ScalarType.Float32: Visit(input, axes, data.Cast<byte, float>(), result, token); break;
            case ScalarType.Int32: Visit(input, axes, data.Cast<byte, int>(), result, token); break;
            case ScalarType.Int64 or ScalarType.Float64: Visit(input, axes, data.Cast<byte, ulong>(), result, token); break;
            case ScalarType.Bool: Visit(input, axes, data, result, token); break;
            default: throw new InvalidDataException("Invalid XOR operand type.");
        }
    }

    private static void Visit<T>(TensorSpec input, uint axes, ReadOnlySpan<T> data,
        Span<ulong> result, CancellationToken token) where T : unmanaged
    {
        var shape = input.Dimensions;
        int outside = shape.Length;
        bool collapse = outside == 0 || (axes & 1u << (outside - 1)) != 0;
        int run = 1;
        while (outside > 0 && ((axes & 1u << (outside - 1)) != 0) == collapse)
            run = checked(run * (int)shape[--outside]);
        for (int first = 0; first < data.Length; first += run)
        {
            int index = first / run, slot = 0, stride = collapse ? 1 : run;
            for (int d = outside - 1; d >= 0; --d)
            {
                int n = (int)shape[d];
                if ((axes & 1u << d) == 0)
                {
                    slot += index % n * stride;
                    stride *= n;
                }
                index /= n;
            }
            for (int i = 0; i < run; i += 16384)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(16384, run - i);
                Process(data.Slice(first + i, count), collapse ? result.Slice(slot, 1) : result.Slice(slot + i, count));
            }
        }
    }

    private static void Process<T>(ReadOnlySpan<T> source, Span<ulong> output) where T : unmanaged
    {
        int i = 0;
        bool fold = output.Length == 1;
        if (typeof(T) == typeof(byte) && fold)
        {
            output[0] ^= (ulong)(System.MemoryExtensions.Count(source.Cast<T, byte>(), (byte)1) & 1);
            return;
        }
        if (typeof(T) != typeof(byte) && Vector512.IsHardwareAccelerated && source.Length >= Vector512<T>.Count)
        {
            var accumulator = Vector512<ulong>.Zero;
            for (; i <= source.Length - Vector512<T>.Count; i += Vector512<T>.Count)
            {
                var values = Vector512.Create(source[i..]);
                if (typeof(T) == typeof(ulong))
                    Accumulate(ref accumulator, values.AsUInt64(), output, i);
                else if (typeof(T) == typeof(float))
                {
                    var (low, high) = Vector512.Widen(values.AsSingle());
                    Accumulate(ref accumulator, low.AsUInt64(), output, i);
                    Accumulate(ref accumulator, high.AsUInt64(), output, i + Vector512<ulong>.Count);
                }
                else
                {
                    var (low, high) = Vector512.Widen(values.AsInt32());
                    Accumulate(ref accumulator, low.AsUInt64(), output, i);
                    Accumulate(ref accumulator, high.AsUInt64(), output, i + Vector512<ulong>.Count);
                }
            }
            if (fold)
            {
                var halves = accumulator.GetLower() ^ accumulator.GetUpper();
                var pair = halves.GetLower() ^ halves.GetUpper();
                output[0] ^= pair[0] ^ pair[1];
            }
        }
        if (typeof(T) != typeof(byte) && Vector.IsHardwareAccelerated && source.Length - i >= Vector<T>.Count)
        {
            var accumulator = Vector<ulong>.Zero;
            for (; i <= source.Length - Vector<T>.Count; i += Vector<T>.Count)
            {
                var values = new Vector<T>(source[i..]);
                if (typeof(T) == typeof(ulong))
                    Accumulate(ref accumulator, Vector.AsVectorUInt64(values), output, i);
                else if (typeof(T) == typeof(float))
                {
                    Vector.Widen(Vector.AsVectorSingle(values), out var low, out var high);
                    Accumulate(ref accumulator, Vector.AsVectorUInt64(low), output, i);
                    Accumulate(ref accumulator, Vector.AsVectorUInt64(high), output, i + Vector<ulong>.Count);
                }
                else
                {
                    Vector.Widen(Vector.AsVectorInt32(values), out var low, out var high);
                    Accumulate(ref accumulator, Vector.AsVectorUInt64(low), output, i);
                    Accumulate(ref accumulator, Vector.AsVectorUInt64(high), output, i + Vector<ulong>.Count);
                }
            }
            if (fold)
                for (int n = 0; n < Vector<ulong>.Count; ++n) output[0] ^= accumulator[n];
        }

        for (; i < source.Length; ++i)
        {
            T item = source[i];
            ulong bits = typeof(T) == typeof(float) ? BitConverter.DoubleToUInt64Bits(Unsafe.As<T, float>(ref item)) :
                typeof(T) == typeof(int) ? unchecked((ulong)Unsafe.As<T, int>(ref item)) :
                typeof(T) == typeof(byte) ? Unsafe.As<T, byte>(ref item) : Unsafe.As<T, ulong>(ref item);
            output[fold ? 0 : i] ^= bits;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Accumulate(ref Vector512<ulong> sum, Vector512<ulong> items, Span<ulong> output, int offset)
    {
        if (output.Length == 1) sum ^= items;
        else (items ^ Vector512.Create((ReadOnlySpan<ulong>)output[offset..])).CopyTo(output[offset..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Accumulate(ref Vector<ulong> sum, Vector<ulong> items, Span<ulong> output, int offset)
    {
        if (output.Length == 1) sum ^= items;
        else (items ^ new Vector<ulong>(output[offset..])).CopyTo(output[offset..]);
    }
}
