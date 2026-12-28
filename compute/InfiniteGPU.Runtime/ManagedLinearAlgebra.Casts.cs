using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // Only the Int32 case has an integer output. The other paths fuse an immediate
    // widening copy, proven by the FX importer, without exposing unsupported storage.
    private static void RealConversion(MatrixFunction function, ReadOnlySpan<byte> source, Span<byte> result,
        CancellationToken token)
    {
        var input = MemoryMarshal.Cast<byte, float>(source);
        var values = MemoryMarshal.Cast<byte, float>(result);
        if (function == RoundHalf)
        {
            Span<Half> scratch = stackalloc Half[Math.Min(input.Length, 2 * MatrixLayout.PairTile)];
            for (int first = 0; first < input.Length; first += scratch.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(input.Length - first, scratch.Length);
                ThroughHalf(input.Slice(first, count), scratch[..count], values.Slice(first, count));
            }
            return;
        }
        (int minimum, int maximum) = function switch
        {
            RoundByte => (byte.MinValue, (int)byte.MaxValue),
            RoundSignedByte => (sbyte.MinValue, (int)sbyte.MaxValue),
            RoundShort => (short.MinValue, (int)short.MaxValue),
            TruncateToInt32 => (int.MinValue, int.MaxValue),
            _ => throw Invalid()
        };
        const int block = 4096;
        for (int first = 0; first < input.Length; first += block)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(input.Length - first, block);
            var part = input.Slice(first, count);
            // Reject undefined overflow. Double comparisons keep the two Int32
            // boundaries distinct from the nearest out-of-range Float32.
            if (!TensorPrimitives.IsFiniteAll(part) ||
                !(TensorPrimitives.Min(part) > minimum - 1d && TensorPrimitives.Max(part) < maximum + 1d))
                throw new InvalidDataException("A narrowing conversion is outside the representable range.");
            var target = values.Slice(first, count);
            if (function == TruncateToInt32)
                TensorPrimitives.ConvertToIntegerNative<float, int>(part, MemoryMarshal.Cast<float, int>(target));
            else
            {
                TensorPrimitives.Truncate(part, target);
                TensorPrimitives.Add(target, 0f, target); // integer zero is always positive after widening
            }
        }
    }

    private static void ThroughHalf(ReadOnlySpan<float> input, Span<Half> scratch, Span<float> output)
    {
        TensorPrimitives.ConvertToHalf(input, scratch);
        TensorPrimitives.ConvertToSingle(scratch, output);
    }
}
