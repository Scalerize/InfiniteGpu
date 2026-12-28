using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class IndexedPoolGradientLayout
{
    public TensorSpec Output { get; }
    public int Channels { get; }
    public int Volume { get; }
    public int Windows { get; }
    public long Workspace { get; }
    public long Work { get; }

    public IndexedPoolLayout? Replay { get; }

    public IndexedPoolGradientLayout(IndexedPoolAdjoint op, TensorSpec gradient, TensorSpec source, TensorSpec? indices)
    {
        var pool = new IndexedPoolLayout(op.Positions, source);
        if (indices is null)
        {
            if (!op.Accepts(2)) throw new InvalidDataException("This pool adjoint needs the recorded positions.");
            Replay = pool;
            indices = pool.Output;
        }
        var extent = pool.Output.Dimensions.AsSpan();
        if (gradient.Type != ScalarType.Float32 || indices.Type != ScalarType.Int64 ||
            !gradient.Dimensions.AsSpan().SequenceEqual(extent) || !indices.Dimensions.AsSpan().SequenceEqual(extent))
            throw new InvalidDataException("The pool adjoint and its indices must match the forward output.");
        Output = source;
        Channels = pool.Channels;
        Volume = pool.Volume;
        Windows = pool.Windows;
        // Flat shape constants, two reshaped inputs, zeros and the accumulated plane.
        Workspace = (4 + source.Dimensions.Length) * sizeof(long) +
            (long)gradient.Bytes + indices.Bytes + 2L * source.Bytes;
        Work = source.Bytes / sizeof(float) + 2L * gradient.Bytes / sizeof(float);
        if (Replay != null)
        {
            // The position vector, all candidate values and the selection table
            // live in the same graph as the upstream reduction.
            Workspace += Replay.Workspace + Replay.Output.Bytes;
            Work += Replay.Work;
        }
    }
}
