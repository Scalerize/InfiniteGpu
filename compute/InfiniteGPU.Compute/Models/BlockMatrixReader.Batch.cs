using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace InfiniteGPU.Compute.Models;

public sealed partial class BlockMatrixReader
{
    // Specializing the tail avoids a branch per SIMD group and keeps the same
    // reduction order as the single-vector path.
    private ref struct DotBatch<T>(DotPair first, T tail) : IGroups where T : IGroups, allows ref struct
    {
        internal DotPair Pair = first;
        internal T Rest = tail;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector512<float> values)
        {
            Pair.Add(first, values);
            Rest.Add(first, values);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int first, Vector256<float> low, Vector256<float> high)
        {
            Pair.Add(first, low, high);
            Rest.Add(first, low, high);
        }
    }

    private void DotMany(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales, ReadOnlySpan<byte> biases,
        ReadOnlySpan<float> input, Span<float> output, int count, int stride)
    {
        int columns = Columns;
        var y = input[columns..];
        var z = y[columns..];
        var w = z[columns..];
        for (int i = 0; i < count; i++)
        {
            if (w.IsEmpty)
            {
                var dot = new DotBatch<Dot>(new(input, y), new(z));
                DecodeRow(values, scales, biases, i, ref dot);
                output[i] = dot.Pair.First.Sum();
                output[i + stride] = dot.Pair.Second.Sum();
                output[i + 2 * stride] = dot.Rest.Sum();
            }
            else
            {
                var dot = new DotBatch<DotPair>(new(input, y), new(z, w));
                DecodeRow(values, scales, biases, i, ref dot);
                output[i] = dot.Pair.First.Sum();
                output[i + stride] = dot.Pair.Second.Sum();
                output[i + 2 * stride] = dot.Rest.First.Sum();
                output[i + 3 * stride] = dot.Rest.Second.Sum();
            }
        }
    }
}
