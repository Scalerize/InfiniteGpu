using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class ColumnLayout
{
    public TensorSpec Output { get; }
    public TensorSpec Image { get; }
    public TensorSpec Patches { get; }
    public long Rows { get; }
    public long Columns { get; }
    public bool Batched => Image.Dimensions.Length == 4;
    public long Batch => Batched ? Image.Dimensions[0] : 1;
    public long Channels => Image.Dimensions[^3];
    public long PaddedHeight { get; }
    public long PaddedWidth { get; }
    public long Workspace { get; }
    public long Work => (Workspace + Output.Bytes) / sizeof(float) + Patches.Bytes / sizeof(float);

    public ColumnLayout(ImageColumns operation, TensorSpec input)
    {
        var dims = input.Dimensions;
        if (input.Type != ScalarType.Float32 ||
            (operation.Fold ? dims.Length is not (2 or 3) : dims.Length is not (3 or 4)))
            throw new InvalidDataException("Wrong image or patch rank.");
        if (operation.Fold)
        {
            if (dims[^2] % operation.Area != 0) throw new InvalidDataException("Patch area does not divide the channels.");
            long channels = dims[^2] / operation.Area;
            Image = new(ScalarType.Float32, dims.Length == 3
                ? [dims[0], channels, operation.Height, operation.Width] : [channels, operation.Height, operation.Width]);
        }
        else Image = input;

        checked
        {
            long height = Image.Dimensions[^2], width = Image.Dimensions[^1];
            PaddedHeight = height + operation.Rows.Before + operation.Rows.After;
            PaddedWidth = width + operation.Columns.Before + operation.Columns.After;
            if (PaddedHeight > int.MaxValue || PaddedWidth > int.MaxValue)
                throw new InvalidDataException("Padded image exceeds the backend limit.");
            (Rows, Columns) = operation.Grid(height, width);
            long depth = Channels * operation.Area;
            long count = Rows * Columns;
            Patches = new(ScalarType.Float32, Batched ? [Batch, depth, count] : [depth, count]);
            if (operation.Fold && !Patches.Matches(input))
                throw new InvalidDataException("Column grid does not match the output image.");
            Output = operation.Fold ? Image : Patches;
            if (operation.Fold)
            {
                // Two int64[2] inputs supply image and kernel sizes. ORT's native
                // Col2Im takes NCL input, so unbatched calls need both reshapes.
                Workspace = 4L * sizeof(long) + (Batched ? 0L : (long)input.Bytes + Output.Bytes + 6L * sizeof(long));
                return;
            }

            if (count + operation.Area > 262144)
                throw new NotSupportedException("Patch offsets exceed the 2 MiB constant limit.");
            var padded = new TensorSpec(ScalarType.Float32, [Batch, Channels, PaddedHeight, PaddedWidth]);
            bool pad = height != PaddedHeight || width != PaddedWidth;
            // Pad (optional), reshape, gather and final reshape. The two one-dimensional
            // offset tables broadcast to the index matrix without replicating batches.
            Workspace = (pad ? (long)padded.Bytes + 2L * dims.Length * sizeof(long) : 0L) +
                padded.Bytes + (long)Patches.Bytes +
                (3 + Patches.Dimensions.Length + operation.Area + count + operation.Area * count) * sizeof(long);
        }
    }
}
