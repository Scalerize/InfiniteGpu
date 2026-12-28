using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Strides for a dense binary operation. Consecutive dimensions that advance
/// the same operands are a single contiguous run. A zero stride repeats a row or channel
/// without copying or expanding its data.</summary>
internal sealed class CpuBroadcast
{
    private readonly record struct Axis(int Count, int Left, int Right, int Output);
    private readonly Axis[] _axes;

    private CpuBroadcast(ReadOnlySpan<Axis> axes) => _axes = axes.ToArray();

    internal static CpuBroadcast? Create(TensorSpec left, TensorSpec right, TensorSpec result)
    {
        if (left.Bytes == sizeof(float) || right.Bytes == sizeof(float) ||
            left.Bytes == result.Bytes && right.Bytes == result.Bytes) return null;

        var dimensions = result.Dimensions.AsSpan();
        Span<Axis> axes = stackalloc Axis[dimensions.Length];
        int used = 0, leftBytes = sizeof(float), rightBytes = sizeof(float), outputBytes = sizeof(float);
        for (int i = 1; i <= dimensions.Length; ++i)
        {
            int length = checked((int)dimensions[^i]);
            if (length == 1) continue;
            bool a = i <= left.Dimensions.Length && left.Dimensions[^i] != 1;
            bool b = i <= right.Dimensions.Length && right.Dimensions[^i] != 1;
            if (used > 0 && (axes[used - 1].Left != 0) == a && (axes[used - 1].Right != 0) == b)
            {
                ref var run = ref axes[used - 1];
                run = run with { Count = checked(run.Count * length) };
            }
            else
                axes[used++] = new(length, a ? leftBytes : 0, b ? rightBytes : 0, outputBytes);
            if (a) leftBytes = checked(leftBytes * length);
            if (b) rightBytes = checked(rightBytes * length);
            outputBytes = checked(outputBytes * length);
        }
        if (used < 2 || leftBytes != left.Bytes || rightBytes != right.Bytes || outputBytes != result.Bytes)
            throw new InvalidDataException("Inconsistent broadcast extents.");
        return new(axes[..used]);
    }

    internal void Run(OperationKind kind, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, Span<byte> output,
        CancellationToken token) => Visit(_axes.Length - 1, kind, left, right, output, token);

    // Construction has checked the rank and all byte strides. The innermost step
    // calls exactly the same SIMD kernel as a dense row or scalar broadcast.
    private void Visit(int level, OperationKind kind, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right,
        Span<byte> output, CancellationToken token)
    {
        ref readonly var axis = ref _axes[level];
        if (level == 0)
        {
            int length = axis.Count * sizeof(float);
            CpuVectors.Run(kind, left[..(axis.Left == 0 ? sizeof(float) : length)],
                right[..(axis.Right == 0 ? sizeof(float) : length)], output[..length], token);
            return;
        }
        for (int i = 0; i < axis.Count; ++i)
            Visit(level - 1, kind, left[(i * axis.Left)..], right[(i * axis.Right)..],
                output.Slice(i * axis.Output, axis.Output), token);
    }
}
