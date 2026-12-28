using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // Negative Pad extents can compile but yield incorrect coordinates on DirectML.
    // Use the same explicit crop for centered ONNX padding and ordinary tensor padding.
    internal static void LowerCropping(GraphProto graph, NodeProto original, TensorPadding padding,
        ReadOnlySpan<long> dimensions, long opset, IOnnxNames names)
    {
        if (padding.Mode != BorderMode.Constant || original.Input.Count < 1 || original.Output.Count != 1)
            throw new InvalidDataException("Expected a single constant-border tensor.");
        _ = padding.OutputShape(dimensions);
        int rank = dimensions.Length;
        string input = original.Input[0], output = original.Output[0];
        if (padding.Crops)
        {
            long[] starts = new long[rank], ends = new long[rank];
            for (int i = 0; i < rank; ++i)
            {
                starts[i] = Math.Max(0, -padding.Pads[i]);
                ends[i] = dimensions[i] + Math.Min(0, padding.Pads[rank + i]);
            }
            string cropped = padding.Extends ? names.NewNode("crop") : output;
            var slice = new NodeProto { OpType = "Slice", Domain = original.Domain, Input = { input }, Output = { cropped } };
            if (opset < 10)
            {
                slice.Attribute.Add(Vector("starts", starts));
                slice.Attribute.Add(Vector("ends", ends));
            }
            else
            {
                slice.Input.Add(Parameter(starts));
                slice.Input.Add(Parameter(ends));
            }
            graph.Node.Add(slice);
            if (!padding.Extends) return;
            input = cropped;
        }
        var result = new NodeProto { Domain = original.Domain, OpType = padding.Extends ? "Pad" : "Identity",
            Input = { input }, Output = { output } };
        if (padding.Extends)
        {
            var pads = padding.Pads.Select(n => Math.Max(0, n)).ToArray();
            if (opset < 11)
            {
                result.Attribute.Add(Vector("pads", pads));
                result.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeProto.Types.AttributeType.Float,
                    F = padding.Value });
            }
            else
            {
                result.Input.Add(Parameter(pads));
                if (padding.Value != 0 || float.IsNegative(padding.Value))
                {
                    var value = new TensorProto { Name = names.NewNode("border"), DataType = (int)ScalarType.Float32,
                        FloatData = { padding.Value } };
                    graph.Initializer.Add(value);
                    result.Input.Add(value.Name);
                }
            }
        }
        graph.Node.Add(result);

        string Parameter(long[] values)
        {
            var tensor = new TensorProto { Name = names.NewNode("bound"), DataType = (int)ScalarType.Int64,
                Dims = { values.Length }, Int64Data = { values } };
            graph.Initializer.Add(tensor);
            return tensor.Name;
        }
    }
}
