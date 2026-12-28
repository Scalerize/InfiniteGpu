using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerShift(GraphProto graph, NodeProto node, BitTransform bit)
    {
        var direction = new AttributeProto
        {
            Name = "direction",
            Type = AttributeProto.Types.AttributeType.String,
            S = ByteString.CopyFromUtf8(bit.ShiftRight ? "RIGHT" : "LEFT")
        };
        if (!bit.Arithmetic)
        {
            node.Attribute.Add(direction);
            graph.Node.Add(node);
            return;
        }

        // ONNX opset 18 only shifts unsigned integers. For a negative signed input,
        // complement both sides of the unsigned right shift to extend the sign bit.
        List<NodeProto> nodes = [];
        var expr = new OnnxExpression("", new RegionNames(node.Name), nodes);
        string data = node.Input[0];
        string? negative = null;
        if (bit.ShiftRight)
        {
            negative = expr.Call("Less", [data, expr.Long(0)]);
            data = expr.Call("Where", [negative, expr.Call("BitwiseNot", [data]), data]);
        }
        var x = expr.Cast(data, (int)ScalarType.UInt64);
        var y = expr.Cast(node.Input[1], (int)ScalarType.UInt64);
        var shifted = expr.Call("BitShift", [x, y], direction);
        if (negative == null)
            expr.Assign(node.Output[0], "Cast", [shifted], Integer("to", (int)ScalarType.Int64));
        else
        {
            var signed = expr.Cast(shifted, (int)ScalarType.Int64);
            expr.Assign(node.Output[0], "Where", [negative, expr.Call("BitwiseNot", [signed]), signed]);
        }
        graph.Node.AddRange(nodes);
    }
}
