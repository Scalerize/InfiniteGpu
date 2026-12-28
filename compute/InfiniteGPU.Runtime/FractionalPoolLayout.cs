using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class FractionalPoolLayout
{
    private const int TableLimit = 65536;
    public TensorSpec Output { get; }
    public FractionalPooling Operation { get; }
    public int Channels { get; }
    public int Volume { get; }
    public int Windows { get; }
    public int Width { get; }
    public long Workspace { get; }
    public long Work { get; }

    public static void CheckSource(FractionalPooling operation, TensorSpec input)
    {
        int rank = operation.SpatialRank;
        var shape = input.Dimensions.AsSpan();
        if (shape.Length - rank is not (1 or 2) || input.Type != ScalarType.Float32) throw Invalid();
        for (int d = 0; d < rank; ++d)
        {
            long length = shape[shape.Length - rank + d];
            // ATen permits the final interval on 2D. In 3D it requires one spare cell.
            if (length > TableLimit || operation.OutputSize[d] + operation.Kernel[d] - 1 >
                length - (rank == 3 ? 1 : 0)) throw Invalid();
        }
    }

    public FractionalPoolLayout(FractionalPooling operation, TensorSpec input, TensorSpec samples, bool paired)
    {
        CheckSource(operation, input);
        int rank = operation.SpatialRank;
        var shape = input.Dimensions.AsSpan();
        if (samples.Type != ScalarType.Float32 || paired && operation.Indices) throw Invalid();
        long batch = shape.Length == rank + 2 ? shape[0] : 1;
        long planes = shape[shape.Length - rank - 1];
        if (!samples.Dimensions.AsSpan().SequenceEqual([batch, planes, rank])) throw Invalid();
        Operation = operation;
        Channels = checked((int)(batch * planes));
        Volume = input.Bytes / sizeof(float) / Channels;
        Windows = 1;
        Width = 1;
        for (int d = 0; d < rank; ++d)
        {
            long positions = operation.OutputSize[d];
            long kernel = operation.Kernel[d];
            if (Windows > TableLimit / positions || Width > TableLimit / kernel) throw Invalid();
            Windows *= (int)positions;
            Width *= (int)kernel;
        }
        Output = new(operation.Indices ? ScalarType.Int64 : ScalarType.Float32,
            [.. shape[..^rank], .. operation.OutputSize]);
        long rows = (long)Channels * Windows;
        long cells = rows * Width;
        if (cells > int.MaxValue / sizeof(long)) throw Invalid();
        // Float grid, scale, interval origins, strides, the gathered values,
        // two argmax reductions and all coordinate views before selection.
        Workspace = (long)input.Bytes + samples.Bytes + 512 + 8L * Width +
            rank * (80 * rows + 32L * Windows + 24L * Channels) + 32 * cells + 80 * rows;
        Work = rank * 16 * rows + 14 * cells + 8 * rows;
    }

    private static InvalidDataException Invalid() =>
        new("Fractional max pooling requires bounded positive windows and one offset per axis and plane.");
}
