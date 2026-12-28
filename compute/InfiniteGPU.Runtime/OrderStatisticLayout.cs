using System.Collections.Immutable;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class OrderStatisticLayout
{
    public TensorSpec Output { get; }
    public int Rows { get; }
    public int Width { get; }
    public ImmutableArray<long> Permutation { get; }
    public RankedSelection Selection { get; }
    public long Workspace { get; }
    public long Work { get; }
    private readonly int _stride;

    public OrderStatisticLayout(OrderStatistic op, TensorSpec input)
    {
        int rank = input.Dimensions.Length;
        long axis = op.Axis < 0 ? op.Axis + Math.Max(1, rank) : op.Axis;
        if (input.Type != ScalarType.Float32 || axis < 0 || axis >= Math.Max(1, rank))
            throw new InvalidDataException("Invalid input shape or type for order statistics.");
        Width = rank == 0 ? 1 : (int)input.Dimensions[(int)axis];
        if (op.K > Width) throw new InvalidDataException("An order statistic exceeds the selected dimension.");
        int n = input.Bytes / sizeof(float);
        if (n > int.MaxValue / sizeof(long) || op.K != null && Width > 1 << 16)
            throw new NotSupportedException("The selected order statistic exceeds the portable workspace.");
        Rows = n / Width;
        List<long> output = [];
        List<long> order = [];
        _stride = 1;
        for (int i = 0; i < rank; ++i)
        {
            if (i != axis)
            {
                output.Add(input.Dimensions[i]);
                order.Add(i);
                if (i > axis) _stride *= (int)input.Dimensions[i];
            }
            else if (op.KeepDimensions) output.Add(1);
        }
        if (axis + 1 < rank) order.Add(axis);
        else order.Clear();
        Permutation = [.. order];
        Output = new(op.Indices ? ScalarType.Int64 : ScalarType.Float32, [.. output]);
        Selection = new(1, Width, largest: false, nanHigh: op.K == null, indices: true);
        if (op.Mode)
        {
            // Compare all pairs on small rows. The last occurrence of a repeated
            // value is selected on the CPU's small-array insertion sort path.
            if (Width > 8 || (long)n * Width * sizeof(float) > int.MaxValue)
                throw new NotSupportedException("Mode requires bounded rows of one to eight values.");
            Workspace = (long)n * Width * (sizeof(bool) + sizeof(float)) +
                (long)n * (7 * sizeof(float) + 2 * sizeof(bool)) +
                (long)Rows * (3 * sizeof(float) + sizeof(long)) + (8 + output.Count) * sizeof(long) + sizeof(float);
            Work = (long)n * (3 * Width + 9) + Rows * 4L;
            return;
        }
        // Account for sorted indices, NaN handling, reordered samples, row-wise
        // gathers and a bounded uniqueness check on explicit k-th selections.
        Workspace = Selection.Workspace(input.Bytes, n * sizeof(long), paired: false) +
            2L * input.Bytes + (long)n * (2 * sizeof(long) + sizeof(bool)) +
            (long)Rows * (10 * sizeof(long) + sizeof(float) + sizeof(bool)) +
            (12 + output.Count) * sizeof(long) + (op.K == null ? 0 : (long)Width * sizeof(uint));
        int depth = System.Numerics.BitOperations.Log2((uint)Width);
        Work = (long)n * (12 + depth + (op.K == null ? 0 : depth + 1)) + Rows * 14L;
    }

    // kthvalue does not promise a stable index on ties. Do not silently substitute
    // the TopK tie order. Reject ambiguous rows before executing a remote region.
    internal void ValidateDistinct(ReadOnlySpan<byte> buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (buffer.Length != Rows * Width * sizeof(float))
            throw new InvalidDataException("Incorrect order statistic buffer length.");
        var source = MemoryMarshal.Cast<byte, float>(buffer);
        // Sort unsigned representations for a bounded comparison cost regardless of
        // the input bit patterns. Both signs of zero denote the same sample.
        var bits = new uint[Width];
        for (int row = 0; row < Rows; ++row)
        {
            int offset = row / _stride * Width * _stride + row % _stride;
            for (int i = 0; i < Width; ++i)
            {
                if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                float x = source[offset + i * _stride];
                if (!float.IsFinite(x)) throw new NotSupportedException("A k-th selection needs finite samples.");
                bits[i] = x == 0 ? 0u : BitConverter.SingleToUInt32Bits(x);
            }
            Array.Sort(bits);
            for (int i = 1; i < bits.Length; ++i)
                if (bits[i] == bits[i - 1])
                    throw new NotSupportedException("A k-th selection needs distinct values in each row.");
        }
    }

    internal static void ValidateMode(ReadOnlySpan<byte> buffer, CancellationToken ct)
    {
        var samples = MemoryMarshal.Cast<byte, float>(buffer);
        for (int i = 0; i < samples.Length; ++i)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (!float.IsFinite(samples[i]) || float.IsSubnormal(samples[i]))
                throw new NotSupportedException("Mode needs finite normal values or zeros.");
        }
    }
}
