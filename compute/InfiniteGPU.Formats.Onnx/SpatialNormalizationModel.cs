using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>One standard expansion for both original graphs and portable regions.</summary>
internal static class SpatialNormalizationModel
{
    internal static void Normalize(NodeProto node, ScalarType type, IOnnxNames names, List<NodeProto> nodes,
        long version, LpNormalization operation)
    {
        var e = new OnnxExpression(node.Domain, names, nodes);
        bool promote = type is ScalarType.BFloat16 or ScalarType.Float16;
        string x = promote ? e.Cast(node.Input[0], (int)ScalarType.Float32) : node.Input[0];
        string norm = Reduce(e, operation.Order == 1 ? "ReduceL1" : "ReduceL2", x, [operation.Axis], version);
        string zero = Scalar(0), one = Scalar(1);
        string empty = e.Call("Equal", [norm, zero]);
        string divisor = e.Call("Where", [empty, one, norm]);
        string ratio = e.Call("Div", [x, divisor]);
        // A tiny nonzero input can also underflow during norm calculation.
        if (promote)
            e.Assign(node.Output[0], "Cast", [e.Call("Where", [empty, zero, ratio])],
                OnnxExpression.Integer("to", (int)type));
        else e.Assign(node.Output[0], "Where", [empty, zero, ratio]);

        string Scalar(int value) => e.Constant(type == ScalarType.Float64
            ? new TensorProto { DataType = (int)ScalarType.Float64, DoubleData = { value } }
            : new TensorProto { DataType = (int)ScalarType.Float32, FloatData = { value } });
    }

    internal static void Center(NodeProto node, IOnnxNames names, List<NodeProto> nodes,
        long version, MeanVarianceNormalization operation)
    {
        var e = new OnnxExpression(node.Domain, names, nodes);
        // Subtract before squaring to avoid cancellation for nearly constant channels.
        string input = node.Input[0];
        long[] axes = [.. operation.Axes];
        string mean = Reduce(e, "ReduceMean", input, axes, version);
        string centered = e.Call("Sub", [input, mean]);
        string squared = e.Call("Mul", [centered, centered]);
        string variance = Reduce(e, "ReduceMean", squared, axes, version);
        string epsilon = Number(e, 1e-9f);
        string divisor = e.Call("Add", [e.Call("Sqrt", [variance]), epsilon]);
        e.Assign(node.Output[0], "Div", [centered, divisor]);
    }

    internal static void Global(NodeProto node, IOnnxNames names, List<NodeProto> nodes,
        int rank, long order)
    {
        var e = new OnnxExpression(node.Domain, names, nodes);
        string axes = e.Vector([.. Enumerable.Range(2, rank - 2).Select(i => (long)i)]);
        if (order is 1 or 2)
        {
            e.Assign(node.Output[0], order == 1 ? "ReduceL1" : "ReduceL2", [node.Input[0], axes]);
            return;
        }
        var absolute = e.Call("Abs", [node.Input[0]]);
        var powered = e.Call("Pow", [absolute, Number(e, order)]);
        var sum = e.Call("ReduceSum", [powered, axes]);
        e.Assign(node.Output[0], "Pow", [sum, Number(e, 1f / order)]);
    }

    private static string Number(OnnxExpression e, float value) =>
        e.Constant(new TensorProto { DataType = (int)ScalarType.Float32, FloatData = { value } });

    private static string Reduce(OnnxExpression e, string operation, string data, long[] axes, long version) =>
        version >= 18 ? e.Call(operation, [data, e.Vector(axes)]) :
            e.Call(operation, [data], new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints,
                Ints = { axes } });
}
