using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class AverageGradientLayout
{
    public AveragePoolAdjoint Operation { get; }
    public TensorSpec Source { get; }
    public TensorSpec Slope { get; }
    public int Volume { get; }
    public int Divisors { get; }
    public long Work { get; }
    public long Workspace { get; }

    public AverageGradientLayout(AveragePoolAdjoint op, TensorSpec slope, TensorSpec source)
    {
        var shape = source.Dimensions.AsSpan();
        var gradient = slope.Dimensions.AsSpan();
        if (shape.Length != op.SpatialRank + 2 || shape.Length != gradient.Length ||
            source.Type != ScalarType.Float32 || slope.Type != ScalarType.Float32 ||
            !shape[..2].SequenceEqual(gradient[..2]))
            throw new InvalidDataException("Invalid pooling derivative shapes or types.");
        Source = source;
        Slope = slope;
        Operation = op;
        int planes = checked((int)(shape[0] * shape[1]));
        if (op.Windows is not { } pool)
        {
            if (slope.Bytes / sizeof(float) != planes)
                throw new NotSupportedException("Adaptive pooling derivatives require one output cell per channel.");
            Volume = source.Bytes / sizeof(float) / planes;
            Divisors = 1;
            Work = planes + source.Bytes / sizeof(float);
            Workspace = (long)slope.Bytes + shape.Length * sizeof(long) + sizeof(float);
            return;
        }
        if (!gradient.SequenceEqual(pool.OutputShape(shape)))
            throw new InvalidDataException("The cotangent does not match the pooling result.");
        Volume = checked((int)pool.Axes.Aggregate(1L, (n, axis) => n * axis.Kernel));
        Divisors = op.ExcludePadding ? slope.Bytes / sizeof(float) / planes : 1;
        long constants = ((long)Volume + Divisors) * sizeof(float);
        if (constants > 2L << 20) throw new InvalidDataException("Pooling derivative constants exceed the region limit.");
        Work = slope.Bytes / sizeof(float) * (2L * Volume + 1) + source.Bytes / sizeof(float);
        Workspace = constants + 2L * slope.Bytes + source.Bytes + 2L * shape.Length * sizeof(long);
    }

    public int Divisor(int position)
    {
        if ((uint)position >= Divisors) throw new ArgumentOutOfRangeException(nameof(position));
        if (!Operation.ExcludePadding) return Volume;
        int count = 1;
        for (int i = Operation.SpatialRank - 1; i >= 0; --i)
        {
            var axis = Operation.Windows!.Axes[i];
            int width = (int)Slope.Dimensions[2 + i];
            long first = (position % width) * axis.Stride - axis.Before;
            long last = Math.Min(first + axis.Kernel, Source.Dimensions[2 + i]);
            count = checked(count * (int)(last - Math.Max(first, 0)));
            position /= width;
        }
        if (count < 1) throw new InvalidDataException("A pooling window must contain a source cell.");
        return count;
    }
}
