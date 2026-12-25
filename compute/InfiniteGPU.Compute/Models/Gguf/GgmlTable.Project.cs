using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

internal readonly ref partial struct GgmlTable
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Project(ReadOnlySpan<float> input, Span<float> output, CancellationToken cancellation = default)
    {
        if (input.Length != _layout.Columns || output.Length != _layout.Rows || input.Overlaps(output))
            throw new ArgumentException("Incompatible lookup projection.");
        int group = _layout.Group;
        var tables = MemoryMarshal.Cast<float, Vector256<float>>(_table);
        int index = 0;
        for (int g = 0; g < _sum.Length; g++)
        {
            float sum = 0;
            for (int j = g * group; j < (g + 1) * group; j += 4)
            {
                float a = input[j], b = input[j + 1], c = input[j + 2], d = input[j + 3];
                float ab = a + b, diff = a - b, cd = c + d, tail = c - d;
                var lower = Vector256.Create(-ab - cd, diff - cd, -diff - cd, ab - cd,
                    -ab + tail, diff + tail, -diff + tail, ab + tail) * .5f;
                tables[index++] = lower;
                if (GgmlTableLayout.Wide) tables[index++] = lower + Vector256.Create(d);
                sum += ab + cd;
            }
            _sum[g] = sum;
        }
        if (GgmlTableLayout.Wide) Wide(output, cancellation);
        else Narrow(output, cancellation);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Wide(Span<float> output, CancellationToken cancellation)
    {
        var tables = MemoryMarshal.Cast<float, Vector512<float>>(_table);
        var indices = MemoryMarshal.Cast<byte, Vector128<byte>>(_indices);
        var scales = MemoryMarshal.Cast<float, Vector512<float>>(_scale);
        var offsets = MemoryMarshal.Cast<float, Vector512<float>>(_offset);
        int index = 0, scaleIndex = 0, groups = _layout.Group / 4;
        bool four = _layout.Pairs == 2;
        for (int row = 0; row < _layout.Rows; row += 16)
        {
            cancellation.ThrowIfCancellationRequested();
            var accumulator = Vector512<float>.Zero;
            for (int g = 0; g < _sum.Length; ++g)
            {
                var low = Vector512<float>.Zero;
                var high = Vector512<float>.Zero;
                for (int j = g * groups; j < (g + 1) * groups; ++j)
                {
                    low += Pair(tables[j], indices[index++]);
                    if (four) high += Pair(tables[j], indices[index++]);
                }
                if (four) low = Avx512F.FusedMultiplyAdd(high, Vector512.Create(4f), low);
                accumulator = Avx512F.FusedMultiplyAdd(low, scales[scaleIndex], accumulator);
                accumulator = Avx512F.FusedMultiplyAdd(Vector512.Create(_sum[g]), offsets[scaleIndex++], accumulator);
            }
            accumulator.CopyTo(output[row..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Pair(Vector512<float> table, Vector128<byte> packed)
    {
        var first = Avx512F.ConvertToVector512Int32(packed);
        var second = Avx512F.ShiftRightLogical(first, 4);
        var a = Avx512F.PermuteVar16x32(table, first);
        var b = Avx512F.PermuteVar16x32(table, second);
        return Avx512F.FusedMultiplyAdd(b, Vector512.Create(2f), a);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Narrow(Span<float> output, CancellationToken cancellation)
    {
        var tables = MemoryMarshal.Cast<float, Vector256<float>>(_table);
        var indices = MemoryMarshal.Cast<byte, ulong>(_indices);
        var scales = MemoryMarshal.Cast<float, Vector256<float>>(_scale);
        var offsets = MemoryMarshal.Cast<float, Vector256<float>>(_offset);
        int index = 0, scaleIndex = 0, groups = _layout.Group / 4;
        bool four = _layout.Pairs == 2;
        for (int row = 0; row < _layout.Rows; row += 8)
        {
            cancellation.ThrowIfCancellationRequested();
            var accumulator = Vector256<float>.Zero;
            for (int g = 0; g < _sum.Length; ++g)
            {
                var low = Vector256<float>.Zero;
                var high = Vector256<float>.Zero;
                for (int j = g * groups; j < (g + 1) * groups; ++j)
                {
                    low += Pair(tables[j], indices[index++]);
                    if (four) high += Pair(tables[j], indices[index++]);
                }
                if (four) low = Fma.MultiplyAdd(high, Vector256.Create(4f), low);
                accumulator = Fma.MultiplyAdd(low, scales[scaleIndex], accumulator);
                accumulator = Fma.MultiplyAdd(Vector256.Create(_sum[g]), offsets[scaleIndex++], accumulator);
            }
            accumulator.CopyTo(output[row..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Pair(Vector256<float> table, ulong packed)
    {
        // AVX2 holds eight combinations per register. The mirrored half differs only by sign.
        var first = Avx2.ConvertToVector256Int32(Vector128.CreateScalar(packed).AsByte());
        var second = Avx2.ShiftRightLogical(first, 4);
        var sign = Vector256.Create(int.MinValue);
        var a = Avx2.PermuteVar8x32(table, first).AsInt32() ^ (Avx2.ShiftLeftLogical(first, 28) & sign);
        var b = Avx2.PermuteVar8x32(table, second).AsInt32() ^ (Avx2.ShiftLeftLogical(second, 28) & sign);
        return Fma.MultiplyAdd(b.AsSingle(), Vector256.Create(2f), a.AsSingle());
    }
}
