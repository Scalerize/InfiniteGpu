using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Collapse repeated circular shifts before charging for the two slices per axis.</summary>
public sealed class RollLayout
{
    public ImmutableArray<(int Axis, long Length, long Shift)> Moves { get; }
    public bool Flatten { get; }
    public long Workspace { get; }
    public long Work { get; }

    public RollLayout(TensorRoll operation, TensorSpec input)
    {
        var shape = input.Dimensions;
        int rank = operation.Axes.IsEmpty ? 1 : shape.Length;
        if (input.Type != ScalarType.Float32) throw new InvalidDataException("Circular shifts require Float32.");
        Span<long> shifts = stackalloc long[rank];
        shifts.Clear();
        long Length(int axis) => operation.Axes.IsEmpty ? input.Bytes / sizeof(float) : shape[axis];
        for (int i = 0; i < operation.Shifts.Length; ++i)
        {
            long axis = operation.Axes.IsEmpty ? 0 : operation.Axes[i];
            if (axis < 0) axis += rank;
            if ((ulong)axis >= (uint)rank) throw new InvalidDataException("Shift axis outside input rank.");
            int j = (int)axis;
            long length = Length(j);
            shifts[j] = (shifts[j] + operation.Shifts[i] % length + length) % length;
        }
        var moves = ImmutableArray.CreateBuilder<(int, long, long)>();
        for (int i = 0; i < rank; ++i)
            if (shifts[i] != 0) moves.Add((i, Length(i), shifts[i]));
        Moves = moves.ToImmutable();
        Flatten = !Moves.IsEmpty && operation.Axes.IsEmpty && shape.Length != 1;
        long temporaries = Math.Max(0, 2 * Moves.Length - 1) + (Flatten ? 2 : 0);
        Workspace = temporaries * input.Bytes +
            (4 * Moves.Length + (Flatten ? shape.Length + 1 : 0)) * sizeof(long);
        Work = (temporaries + 1) * (input.Bytes / sizeof(float));
    }
}
