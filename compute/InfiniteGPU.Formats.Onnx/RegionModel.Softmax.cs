using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerMaskedSoftmax(GraphProto graph, NodeProto node, MaskedNormalization op)
    {
        string first = node.Input[0], mask = node.Input[^1], scalar = node.Name + "_scalar";
        graph.Initializer.Add(new TensorProto
        {
            Name = scalar, DataType = (int)ScalarType.Float32,
            FloatData = { op.Safe || op.Gradient ? 0f : float.NegativeInfinity }
        });
        if (!op.Safe && !op.Gradient)
        {
            string values = Emit("Where", [mask, scalar, first]);
            node.OpType = "Softmax";
            node.Input.Clear();
            node.Input.Add(values);
            node.Attribute.Add(Integer("axis", op.Axis));
            return;
        }

        string axis = node.Name + "_axis";
        graph.Initializer.Add(new TensorProto
        {
            Name = axis, DataType = (int)ScalarType.Int64, Dims = { 1 }, Int64Data = { op.Axis }
        });
        string result;
        if (op.Safe)
        {
            string negative = Emit("IsInf", [first], Integer("detect_positive", 0));
            string numeric = Emit("Cast", [negative], Integer("to", (int)ScalarType.Float32));
            string all = Emit("ReduceMin", [numeric, axis]);
            mask = Emit("Cast", [all], Integer("to", (int)ScalarType.Bool));
            result = Emit("Softmax", [first], Integer("axis", op.Axis));
        }
        else
        {
            string output = node.Input[1];
            string product = Emit("Mul", [first, output]);
            string active = Emit("Where", [mask, scalar, product]);
            string sum = Emit("ReduceSum", [active, axis]);
            string diff = Emit("Sub", [first, sum]);
            result = Emit("Mul", [output, diff]);
        }
        node.OpType = "Where";
        node.Input.Clear();
        node.Input.AddRange([mask, scalar, result]);

        string Emit(string operation, string[] arguments, params AttributeProto[] attributes)
        {
            string id = $"{node.Name}_mask_{graph.Node.Count}";
            graph.Node.Add(new NodeProto
            {
                Name = id, OpType = operation, Input = { arguments }, Output = { id }, Attribute = { attributes }
            });
            return id;
        }
    }

    private static void LowerSoftmaxGradient(GraphProto graph, NodeProto node, AxisOperation op)
    {
        string g = node.Input[0], y = node.Input[1], axis = node.Name + "_dim";
        graph.Initializer.Add(new TensorProto
        {
            Name = axis, DataType = (int)ScalarType.Int64, Dims = { 1 }, Int64Data = { op.Axis }
        });
        bool log = op.Kind == OperationKind.LogSoftmaxGradient;
        var term = log ? Add("Exp", y) : Add("Mul", g, y);
        var sum = Add("ReduceSum", log ? g : term, axis);
        var factor = log ? Add("Mul", term, sum) : Add("Sub", g, sum);
        node.OpType = log ? "Sub" : "Mul";
        node.Input.Clear();
        node.Input.Add(log ? g : y);
        node.Input.Add(factor);

        string Add(string type, params string[] operands)
        {
            string name = node.Name + "_grad_" + type;
            graph.Node.Add(new NodeProto { Name = name, OpType = type, Input = { operands }, Output = { name } });
            return name;
        }
    }
}
