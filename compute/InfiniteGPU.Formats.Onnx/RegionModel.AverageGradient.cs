using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerAverageGradient(GraphProto graph, NodeProto node, AverageGradientLayout layout,
        CancellationToken cancellation)
    {
        var source = layout.Source.Dimensions;
        var slope = layout.Slope.Dimensions;
        string shape = Emit("Shape", "shape", node.Input[1]);
        var divisors = new TensorProto
        {
            Name = node.Name + "_counts", DataType = (int)ScalarType.Float32
        };
        if (layout.Divisors > 1) divisors.Dims.AddRange(slope.Skip(2));
        for (int i = 0; i < layout.Divisors; ++i)
        {
            if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            divisors.FloatData.Add(layout.Divisor(i));
        }
        graph.Initializer.Add(divisors);
        string updates = Emit("Div", "updates", node.Input[0], divisors.Name);
        node.Input.Clear();
        if (layout.Operation.Windows is not { } pool)
        {
            node.OpType = "Expand";
            node.Input.AddRange([updates, shape]);
            return;
        }

        // Make one independent single-channel batch item per original N,C pair.
        // The unit stencil is shared by the whole batch, even when C is large.
        var matrix = new TensorProto
        {
            Name = node.Name + "_planes", DataType = (int)ScalarType.Int64, Dims = { slope.Length },
            Int64Data = { source[0] * source[1], 1 }
        };
        matrix.Int64Data.AddRange(slope.Skip(2));
        graph.Initializer.Add(matrix);
        var filter = new TensorProto
        {
            Name = node.Name + "_kernel", DataType = (int)ScalarType.Float32, Dims = { 1, 1 }
        };
        filter.Dims.AddRange(pool.Axes.Select(a => a.Kernel));
        for (int i = 0; i < layout.Volume; ++i)
        {
            if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            filter.FloatData.Add(1f);
        }
        graph.Initializer.Add(filter);
        string planes = Emit("Reshape", "flat", updates, matrix.Name);
        string sum = Emit("ConvTranspose", "sum", planes, filter.Name);
        var attributes = graph.Node[^1].Attribute;
        attributes.Add(Vector("kernel_shape", pool.Axes.Select(a => a.Kernel)));
        attributes.Add(Vector("strides", pool.Axes.Select(a => a.Stride)));
        attributes.Add(Vector("pads", pool.Axes.Select(a => a.Before).Concat(pool.Axes.Select(a => a.After))));
        attributes.Add(Vector("output_padding", pool.Axes.Select((a, i) =>
            source[i + 2] + a.Before + a.After - a.Kernel - (slope[i + 2] - 1) * a.Stride)));
        node.OpType = "Reshape";
        node.Input.AddRange([sum, shape]);

        string Emit(string operation, string suffix, params string[] operands)
        {
            string value = node.Name + "_" + suffix;
            graph.Node.Add(new NodeProto
                { OpType = operation, Name = value, Input = { operands }, Output = { value } });
            return value;
        }
    }
}
