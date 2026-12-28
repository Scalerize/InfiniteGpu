using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal sealed class DeformableLayout
{
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal DeformableLayout(DeformableConvolution op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs.Any(x => x.Type != ScalarType.Float32)) throw Invalid();
        var image = inputs[0].Dimensions;
        var filter = inputs[1].Dimensions;
        var shape = op.Filter.OutputShape(image.AsSpan(), filter.AsSpan());
        Output = new(ScalarType.Float32, shape);
        if (image[1] % op.OffsetGroups != 0 ||
            op.Filter.HasBias && !inputs[3].Dimensions.AsSpan().SequenceEqual([shape[1]])) throw Invalid();
        checked
        {
            long taps = filter[2] * filter[3];
            long planes = op.OffsetGroups * taps;
            bool Plane(TensorSpec tensor, long count) => tensor.Dimensions.AsSpan().SequenceEqual(
                [shape[0], count, shape[2], shape[3]]);
            if (!Plane(inputs[2], 2 * planes) || op.Modulated && !Plane(inputs[^1], planes)) throw Invalid();

            // Consecutive integer sample centers and half-pixel shifts must remain distinct in FP32.
            for (int d = 0; d < 2; ++d)
            {
                var axis = op.Filter.Axes[d];
                if (axis.Before >= 1 << 23 || image[d + 2] >= 1 << 23 ||
                    (shape[d + 2] - 1) * axis.Stride + (filter[d + 2] - 1) * axis.Dilation >= 1 << 23)
                    throw new NotSupportedException("Sampling grid exceeds FP32 coordinate precision.");
            }
            var sampled = new TensorSpec(ScalarType.Float32, [image[0], image[1] * taps, shape[2], shape[3]]);
            long offsetBytes = inputs[2].Bytes;
            // Each coordinate, normalization, clipping and packing temporary fits the offset tensor.
            // Charge the gathered patches and the final packed convolution input separately.
            Workspace = inputs[0].Bytes + (long)inputs[1].Bytes + 16 * offsetBytes +
                (op.Modulated ? 3L : 2L) * sampled.Bytes + (op.Modulated ? inputs[^1].Bytes : 0) +
                8L * sizeof(long) * (taps + shape[2] + shape[3]) + 1024;
            Work = 12 * (offsetBytes / sizeof(float)) + (op.Modulated ? 9L : 8L) * (sampled.Bytes / sizeof(float)) +
                (Output.Bytes / sizeof(float)) * (2 * filter[1] * taps + (op.Filter.HasBias ? 1 : 0));
        }
    }

    private static InvalidDataException Invalid() => new("Invalid deformation, filter or mask shape.");
}
