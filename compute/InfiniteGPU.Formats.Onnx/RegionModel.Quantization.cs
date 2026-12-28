using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerQuantization(NodeProto node, LinearQuantization operation, TensorSpec data,
        TensorSpec scale, ref int opset)
    {
        int channel = operation.Channel(data.Dimensions.AsSpan(), scale.Dimensions.AsSpan());
        if (channel >= 0) node.Attribute.Add(Integer("axis", channel));
        if (operation is { Quantize: true, HasZeroPoint: false, OutputType: ScalarType.Int8 })
        {
            // INT8 without a zero point requires the explicit destination introduced at opset 21.
            opset = Math.Max(opset, 21);
            node.Attribute.Add(Integer("output_dtype", (int)ScalarType.Int8));
        }
    }

    private static void LowerTrainingQuantization(GraphProto graph, NodeProto node, PortableOperation operation)
    {
        var nodes = new List<NodeProto>();
        var expression = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string data = node.Input[0], output = node.Output[0];
        if (operation is FakeQuantization fake)
        {
            // ATen rounds the reciprocal product before adding the integer zero point.
            // Moving it inside Round changes half-way cases with odd zero points.
            string low = Number(fake.Minimum - fake.ZeroPoint), high = Number(fake.Maximum - fake.ZeroPoint);
            string scaled = expression.Call("Mul", [data, Number(1f / fake.Scale)]);
            string rounded = expression.Call("Round", [scaled]);
            string bounded = expression.Call("Clip", [rounded, low, high]);
            string finite = expression.Call("Where", [expression.Call("IsNaN", [data]), low, bounded]);
            // Integer conversion also normalizes the sign of a rounded zero.
            string integer = expression.Cast(finite, (int)ScalarType.Int32);
            expression.Assign(output, "Mul", [expression.Cast(integer, (int)ScalarType.Float32), Number(fake.Scale)]);
        }
        else
        {
            // Multiplying by the mask preserves the gradient's sign at masked zeros.
            expression.Assign(output, "Mul", [data, expression.Cast(node.Input[1], (int)ScalarType.Float32)]);
        }
        graph.Node.AddRange(nodes);

        string Number(float value) => expression.Constant(new TensorProto
        {
            DataType = (int)ScalarType.Float32, FloatData = { value }
        });
    }
}
