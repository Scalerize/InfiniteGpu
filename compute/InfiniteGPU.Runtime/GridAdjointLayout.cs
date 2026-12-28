using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Footprint of the flattened gather, weighted reduction and scatter graphs.</summary>
public readonly record struct GridAdjointLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public GridAdjointLayout(GridAdjoint op, IReadOnlyList<TensorSpec> inputs)
    {
        if (!op.Accepts(inputs.Count) || inputs.Any(x => x.Type != ScalarType.Float32))
            throw new InvalidDataException("Expected dense FP32 sampling gradients.");
        var derivative = inputs[0];
        long elements = derivative.Bytes / sizeof(float);
        if (op.Affine is AffineGrid transform)
        {
            long dimensions = transform.Size.Length - 2;
            Output = new(ScalarType.Float32, [transform.Size[0], dimensions, dimensions + 1]);
            var expected = new TensorSpec(ScalarType.Float32, AffineGrid.Dimensions(
                Output.Dimensions.AsSpan(), transform.Size.AsSpan()));
            if (!derivative.Matches(expected)) throw new InvalidDataException("Wrong affine-grid seed dimensions.");
            long positions = elements / dimensions / transform.Size[0];
            // Range, scale and offset vectors; broadcast columns and their concatenation;
            // reshaped and transposed gradient and the shape/scale literals.
            Workspace = checked(2L * derivative.Bytes + 1024 + (6 * dimensions + 4) * positions * sizeof(float));
            Work = checked((dimensions + 1) * 2 * elements + dimensions * positions * 5);
            return;
        }
        GridSampling sampler = op.Sampler!;
        var image = inputs[1];
        var grid = inputs[2];
        if (!derivative.Matches(new(ScalarType.Float32, sampler.Resolve(
            image.Dimensions.AsSpan(), grid.Dimensions.AsSpan()))))
            throw new InvalidDataException("Wrong sampling seed dimensions.");
        if (image.Dimensions.AsSpan()[2..].ContainsAnyExceptInRange(1L, 1L << 22))
            throw new NotSupportedException("Pixel coordinates exceed the exact FP32 indexing profile.");
        Output = op.Coordinates ? grid : image;
        long taps = sampler.Taps;
        long points = elements / image.Dimensions[1];
        if (op.Coordinates && taps == 1)
        {
            Workspace = sizeof(long) * sampler.Rank;
            Work = grid.Bytes / sizeof(float);
            return;
        }
        // Per axis: normalized pixels, slopes, clipped integer indices and masks.
        // Per tap: index combination, products, masks, and either a weighted
        // gather or expanded int64 scatter index and a new accumulated image.
        Workspace = checked(4096 + 36L * grid.Bytes + 2L * (derivative.Bytes + (long)image.Bytes) +
            taps * (32 * points * sizeof(float) + 4L * derivative.Bytes + (op.Coordinates ? 0 : image.Bytes)));
        Work = checked(24L * grid.Bytes / sizeof(float) +
            taps * (28 * points + 4 * elements + (op.Coordinates ? 0 : image.Bytes / sizeof(float))));
    }
}
