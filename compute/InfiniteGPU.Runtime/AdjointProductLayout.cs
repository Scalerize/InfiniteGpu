using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Geometry shared by the type checker, cost model and ONNX lowering.
/// Charges every transposition and expanded grouped window before execution.</summary>
public sealed class AdjointProductLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }
    public Convolution? WeightWindow { get; }
    public TransposedConvolution? InputWindow { get; }
    public bool Crop { get; }
    public long[] WeightShape { get; } = [];

    public AdjointProductLayout(PortableOperation op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs.Any(x => x.Type != ScalarType.Float32 ||
            x.Dimensions.Length is < 2 or > 8 || x.VariableAxis != null))
        {
            // A temporal bias is the only vector operand.
            if (op is not (TemporalConvolution or ConvolutionGradient { Temporal: true }) ||
                !op.Accepts(inputs.Length) || inputs[^1].Type != ScalarType.Float32 ||
                inputs[^1].Dimensions.Length != 1 || inputs.Any(x => x.VariableAxis != null) ||
                inputs[..^1].Any(x => x.Type != ScalarType.Float32 || x.Dimensions.Length != 3)) throw Invalid();
        }
        checked
        {
            if (op is ProductGradient matrix)
            {
                var dy = inputs[0].Dimensions.AsSpan();
                var x = inputs[1].Dimensions.AsSpan();
                var w = inputs[2].Dimensions.AsSpan();
                if (dy.Length != x.Length || !dy[..^1].SequenceEqual(x[..^1]) ||
                    (matrix.Linear ? w.Length != 2 || w[0] != dy[^1] || w[1] != x[^1] :
                        !w[..^2].SequenceEqual(x[..^2]) || w[^2] != x[^1] || w[^1] != dy[^1])) throw Invalid();
                Output = matrix.Projection == 2 ? new(ScalarType.Float32, [w[0]]) : inputs[matrix.Projection + 1];
                Workspace = matrix.Projection switch
                {
                    0 when matrix.Linear => 0,
                    0 => inputs[2].Bytes,
                    1 when matrix.Linear => 2L * inputs[0].Bytes + inputs[1].Bytes + 4 * sizeof(long),
                    1 => inputs[1].Bytes,
                    _ => (dy.Length - 1) * sizeof(long)
                };
                Work = (inputs[0].Bytes / 4L) * (matrix.Projection == 2 ? 1 : 2 * x[^1]);
                return;
            }

            var gradient = op as ConvolutionGradient;
            bool temporal = gradient?.Temporal ?? true;
            var conv = gradient?.Window ?? (op as TemporalConvolution)?.Window ?? throw Invalid();
            int offset = gradient == null ? 0 : 1;
            var image = inputs[offset];
            var kernel = inputs[offset + 1];
            var a = image.Dimensions;
            var b = kernel.Dimensions;
            if (temporal && (a.Length != 3 || b.Length != 3)) throw Invalid();
            long[] input = temporal ? [a[1], a[2], a[0]] : [..a];
            long[] filter = temporal ? [b[2], b[1], b[0]] : [..b];
            long[] response = conv.OutputShape(input, filter);
            var expected = new TensorSpec(ScalarType.Float32, temporal
                ? [response[2], response[0], response[1]] : response);
            WeightShape = filter;
            if (temporal && !inputs[^1].Dimensions.AsSpan().SequenceEqual([filter[0]])) throw Invalid();
            if (gradient != null && !inputs[0].Matches(expected)) throw Invalid();
            Work = (expected.Bytes / 4L) * (2 * (kernel.Bytes / 4L / filter[0]) + (gradient == null ? 1 : 0));
            if (gradient == null)
            {
                Output = expected;
                Workspace = (long)image.Bytes + kernel.Bytes + expected.Bytes;
                return;
            }
            if (gradient.Projection == 2)
            {
                Output = new(ScalarType.Float32, [filter[0]]);
                Workspace = (response.Length - 1) * sizeof(long);
                Work = expected.Bytes / 4L;
                return;
            }
            var axes = conv.Axes;
            var stride = axes.Select(axis => axis.Stride).ToArray();
            var dilation = axes.Select(axis => axis.Dilation).ToArray();
            var pads = axes.Select(axis => axis.Before).ToArray();
            if (gradient.Projection == 0)
            {
                long[] remainder = new long[axes.Length];
                for (int d = 0; d < axes.Length; ++d)
                    remainder[d] = input[d + 2] + 2 * pads[d] - dilation[d] * (filter[d + 2] - 1)
                        - (response[d + 2] - 1) * stride[d] - 1;
                InputWindow = new(axes.Length, conv.Groups, false, stride, pads, dilation, remainder);
                if (!InputWindow.OutputShape(response, filter).AsSpan().SequenceEqual(input)) throw Invalid();
                Output = image;
                Workspace = temporal ? (long)image.Bytes + kernel.Bytes + expected.Bytes : 0;
                return;
            }

            // dW = convolution of transposed X with transposed dY, with the
            // spatial stride and dilation exchanged. Within-group channels are
            // the batch dimension and groups remain separate input blocks.
            WeightWindow = new(axes.Length, conv.Groups, false, dilation, pads, stride);
            long[] source = [filter[1], input[0] * conv.Groups, ..input.AsSpan(2)];
            long[] units = [response[1], response[0], ..response.AsSpan(2)];
            long[] full = WeightWindow.OutputShape(source, units);
            var untrimmed = new TensorSpec(ScalarType.Float32, full);
            Crop = !full.AsSpan(2).SequenceEqual(filter.AsSpan(2));
            if (Crop)
                for (int d = 2; d < filter.Length; ++d)
                    if (full[d] < filter[d]) throw Invalid();
            Work = (untrimmed.Bytes / 4L) * (2 * (expected.Bytes / 4L / filter[0]));
            Workspace = (long)image.Bytes + expected.Bytes + untrimmed.Bytes
                + (conv.Groups == 1 ? 0 : 2L * image.Bytes + (2 * input.Length + 1) * sizeof(long))
                + (Crop ? kernel.Bytes + 3L * axes.Length * sizeof(long) : 0);
            Output = kernel;
        }
    }

    private static InvalidDataException Invalid() => new("Incompatible convolution or matrix derivative.");
}
