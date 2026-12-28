using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class UnpoolLayout
{
    private readonly MaxUnpooling _op;
    private readonly int _channels;
    private readonly int _perPlane;
    private readonly int _volume;
    public TensorSpec Output { get; }
    public int Rows => _op.GlobalIndices ? 1 : _channels;
    public int Entries => _op.GlobalIndices ? _channels * _perPlane : _perPlane;
    public int Columns => _op.GlobalIndices ? _channels * _volume : _volume;
    public long Workspace { get; }
    public long Work { get; }
    public int OccupancyBytes => (_channels * _volume + 7) / 8;

    public UnpoolLayout(MaxUnpooling op, TensorSpec input, TensorSpec indices)
    {
        _op = op;
        var shape = input.Dimensions.AsSpan();
        int offset = shape.Length - op.SpatialRank;
        if (input.Type != ScalarType.Float32 || indices.Type != ScalarType.Int64 ||
            !shape.SequenceEqual(indices.Dimensions.AsSpan()) || offset is not (1 or 2) ||
            op.GlobalIndices && offset != 2)
            throw new InvalidDataException("Mismatched unpooling ranks, samples or indices.");
        long[] target = shape.ToArray();
        if (op.Windows is { } windows)
        {
            for (int d = 0; d < op.SpatialRank; ++d)
            {
                var axis = windows.Axes[d];
                target[offset + d] = checked((shape[offset + d] - 1) * axis.Stride + axis.Kernel
                    - axis.Before - axis.After);
            }
        }
        else op.OutputSize.AsSpan().CopyTo(target.AsSpan(offset));
        Output = new(ScalarType.Float32, target);
        _channels = checked((int)(shape[0] * (offset == 2 ? shape[1] : 1)));
        _perPlane = input.Bytes / sizeof(float) / _channels;
        _volume = Output.Bytes / sizeof(float) / _channels;
        if (_perPlane > _volume) throw new NotSupportedException("Unpooling would repeat an output coordinate.");
        Workspace = (4 + shape.Length) * sizeof(long) + (long)input.Bytes + indices.Bytes + 2L * Output.Bytes;
        Work = Output.Bytes / sizeof(float) + 2L * input.Bytes / sizeof(float);
    }

    // Internal indices have no input buffer to validate. Only a disjoint forward
    // pooling operation with exactly the target extent proves uniqueness and range.
    internal bool AcceptsGenerated(IndexedPooling positions, TensorSpec source)
    {
        if (_op.GlobalIndices || !positions.Indices || positions.SpatialRank != _op.SpatialRank ||
            !source.Matches(Output)) return false;
        if (positions.Windows is { } windows)
            return windows.Axes.All(axis => axis.Stride > (axis.Kernel - 1) * axis.Dilation);
        for (int i = 1; i <= positions.SpatialRank; ++i)
            if (source.Dimensions[^i] % positions.OutputSize[^i] != 0) return false;
        return true;
    }

    internal void Validate(ReadOnlySpan<byte> raw, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (raw.Length != _channels * _perPlane * sizeof(long))
            throw new InvalidDataException("Missing unpooling indices.");
        var coordinates = MemoryMarshal.Cast<byte, long>(raw);
        var visited = new byte[OccupancyBytes];
        for (int i = 0; i < coordinates.Length; ++i)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            int begin = i / _perPlane * _volume;
            long item = coordinates[i];
            if (_op.GlobalIndices)
            {
                if (item < begin || item >= begin + _volume)
                    throw new InvalidDataException("Unpooling index crosses a channel.");
            }
            else
            {
                if ((ulong)item >= (ulong)_volume)
                    throw new InvalidDataException("Unpooling index outside the output.");
                item += begin;
            }
            int cell = (int)item, octet = cell >> 3;
            byte mask = (byte)(1 << (cell & 7));
            if ((visited[octet] & mask) != 0)
                throw new InvalidDataException("Multiple unpooling samples target the same output.");
            visited[octet] |= mask;
        }
    }
}
