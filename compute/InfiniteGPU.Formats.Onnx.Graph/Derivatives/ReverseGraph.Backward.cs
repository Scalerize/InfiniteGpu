using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Training;

internal abstract partial class ReverseGraph
{
    private void Mark(NodeProto node)
    {
        if (node.Output.Count == 0 || node.Output[0].Length == 0) throw Invalid();
        string output = node.Output[0];
        if (node.OpType == "Constant" && node.Attribute.SingleOrDefault(a => a.Name == "value")?.T is { } tensor)
        {
            _ranks[output] = tensor.Dims.Count;
            _fixed[output] = tensor.Dims.ToArray();
            return;
        }
        if (node.OpType is "Shape" or "Size" or "ConstantOfShape" or "Equal" or "Greater" or "Less") return;
        if (node.OpType is "MatMul" or "Reshape" && node.Input.Count != 2) throw Invalid();
        if (node.Input.Count == 0) return;
        TrackSpatialShape(node);
        if (node.Input.Any(_active.Contains))
            foreach (string name in node.Output)
                if (name.Length != 0) _active.Add(name);
        int rank = node.OpType switch
        {
            "ReduceMean" or "ReduceSum" => Integer(node, "keepdims", 1) != 0
                ? Rank(node.Input[0]) : ReducedRank(node),
            "SoftmaxCrossEntropyLoss" => 0,
            "Flatten" or "Gemm" => 2,
            "Reshape" => _fixed.TryGetValue(node.Input[1], out var shape) && shape.Length == 1
                ? checked((int)shape[0]) : -1,
            "MatMul" => node.Input.All(_ranks.ContainsKey)
                ? new MatMulRanks(Rank(node.Input[0]), Rank(node.Input[1])).Output : -1,
            "Add" or "Mul" or "Sub" or "Pow" or "Div" or "Sum" or "Mean" =>
                node.Input.All(_ranks.ContainsKey) ? node.Input.Max(Rank) : -1,
            "Squeeze" or "Unsqueeze" => -1,
            _ => _ranks.GetValueOrDefault(node.Input[0], -1)
        };
        if (rank > 64) throw Unsupported();
        if (rank >= 0) _ranks[output] = rank;
    }

    private int ReducedRank(NodeProto node)
    {
        if (node.Input.Count > 1 && node.Input[1].Length > 0) return -1;
        var axes = node.Attribute.SingleOrDefault(a => a.Name == "axes");
        return axes == null ? 0 : Rank(node.Input[0]) - axes.Ints.Count;
    }

    private void Backward(NodeProto node, string dy)
    {
        if (node.Input.Count == 0) throw Invalid();
        string x = node.Input[0], y = node.Output[0];
        void Send(int index, string gradient, bool broadcast = false)
        {
            string target = node.Input[index];
            if (!_active.Contains(target)) return;
            if (broadcast) gradient = Unbroadcast(gradient, target, Rank(y));
            _gradients[target] = _gradients.TryGetValue(target, out var previous)
                ? Emit("Add", previous, gradient) : gradient;
        }

        string Mul(string a, string b) => Emit("Mul", a, b);
        string Scale(string value, float factor) => factor == 1 ? value : Mul(value, Number(factor));
        string Div(string a, string b) => Emit("Div", a, b);
        string Neg(string a) => Emit("Neg", a);
        string Sub(string a, string b) => Emit("Sub", a, b);
        string Square(string a) => Mul(a, a);
        string Gradient(ActivationGradient operation, string source) =>
            ActivationGradientModel.Lower(operation, dy, source, (name, args) => Emit(name, args), Number);
        string b = node.Input.Count > 1 ? node.Input[1] : "";

        switch (node.OpType)
        {
            case "Identity": Send(0, dy); break;
            case "Neg": Send(0, Neg(dy)); break;
            case "Add":
            case "Sum":
            case "Mean":
                string part = node.OpType == "Mean" ? Scale(dy, 1f / node.Input.Count) : dy;
                for (int i = 0; i < node.Input.Count; i++) Send(i, part, true);
                break;
            case "Sub":
                Send(0, dy, true);
                Send(1, Neg(dy), true);
                break;
            case "Mul":
                Send(0, Mul(dy, b), true);
                Send(1, Mul(dy, x), true);
                break;
            case "Div":
                Send(0, Div(dy, b), true);
                Send(1, Neg(Div(Mul(dy, y), b)), true);
                break;
            case "Pow":
                if (_active.Contains(x)) Send(0, Mul(dy, Mul(b, Emit("Pow", x, Sub(b, Number(1))))), true);
                if (_active.Contains(b)) Send(1, Mul(Mul(dy, y), Emit("Log", x)), true);
                break;
            case "Relu": Send(0, Emit("Where", Emit("Greater", x, Number(0)), dy, Number(0))); break;
            case "LeakyRelu" or "Elu" or "Mish" or "Gelu":
                ActivationGradient operation = OnnxOperations.Normalize(node, _opset, Rank(x)) switch
                {
                    Gelu gelu => new(gelu.Approximate ? OperationKind.TanhGeluGradient : OperationKind.GeluGradient),
                    ActivationOperation { Kind: OperationKind.LeakyRelu } leaky =>
                        new(OperationKind.LeakyReluGradient, leaky.Alpha),
                    ActivationOperation { Kind: OperationKind.Elu } elu => new(OperationKind.EluGradient, elu.Alpha),
                    ActivationOperation { Kind: OperationKind.Mish } => new(OperationKind.MishGradient),
                    _ => throw Unsupported()
                };
                Send(0, Gradient(operation, x));
                break;
            case "Tanh": Send(0, Gradient(new(OperationKind.TanhGradient), y)); break;
            case "Sigmoid": Send(0, Gradient(new(OperationKind.SigmoidGradient), y)); break;
            case "Softplus": Send(0, Mul(dy, Emit("Sigmoid", x))); break;
            case "Softsign": Send(0, Div(dy, Square(Emit("Add", Emit("Abs", x), Number(1))))); break;
            case "Sin": Send(0, Mul(dy, Emit("Cos", x))); break;
            case "Cos": Send(0, Neg(Mul(dy, Emit("Sin", x)))); break;
            case "Tan": Send(0, Mul(dy, Emit("Add", Number(1), Square(y)))); break;
            case "Sinh": Send(0, Mul(dy, Emit("Cosh", x))); break;
            case "Cosh": Send(0, Mul(dy, Emit("Sinh", x))); break;
            case "Erf": Send(0, Scale(Mul(dy, Emit("Exp", Neg(Square(x)))), 2f / MathF.Sqrt(MathF.PI))); break;
            case "Abs": Send(0, Mul(dy, Emit("Sign", x))); break;
            case "Exp": Send(0, Mul(dy, y)); break;
            case "Log": Send(0, Div(dy, x)); break;
            case "Sqrt": Send(0, Div(Scale(dy, 0.5f), y)); break;
            case "Reciprocal": Send(0, Neg(Mul(dy, Square(y)))); break;
            case "Flatten":
            case "Reshape":
            case "Squeeze":
            case "Unsqueeze":
                Send(0, Reshape(dy, Shape(x)));
                break;
            case "Transpose":
                var inverse = InversePermutation(node, Rank(x));
                Send(0, Emit("Transpose", [dy], Ints("perm", inverse)));
                break;
            case "ReduceMean":
            case "ReduceSum":
                Send(0, Reduction(node, dy));
                break;
            case "Conv":
                ConvolutionBackward(node, dy, Send);
                break;
            case "MatMul":
                ProductBackward(x, b, dy, Send);
                break;
            case "Gemm":
                bool ta = Integer(node, "transA") != 0, tb = Integer(node, "transB") != 0;
                float scale = node.Attribute.SingleOrDefault(a => a.Name == "alpha")?.F ?? 1;
                if (_active.Contains(x))
                {
                    string dx = Emit("MatMul", dy, tb ? b : Transpose(b, 2));
                    Send(0, Scale(ta ? Transpose(dx, 2) : dx, scale));
                }
                if (_active.Contains(b))
                {
                    string db = Emit("MatMul", ta ? x : Transpose(x, 2), dy);
                    Send(1, Scale(tb ? Transpose(db, 2) : db, scale));
                }
                if (node.Input.Count == 3 && _active.Contains(node.Input[2]))
                    Send(2, Scale(dy, node.Attribute.SingleOrDefault(a => a.Name == "beta")?.F ?? 1), true);
                break;
            case "Softmax":
            case "LogSoftmax":
                string axis = Integers(Integer(node, "axis", -1));
                bool log = node.OpType == "LogSoftmax";
                string dot = Emit("ReduceSum", [log ? dy : Mul(y, dy), axis], Int("keepdims", 1));
                Send(0, log ? Sub(dy, Mul(Emit("Exp", y), dot)) : Mul(y, Sub(dy, dot)));
                break;
            case "SoftmaxCrossEntropyLoss":
                if (Rank(x) != 2 || _active.Contains(b) || !TrainingMeanLoss.Accepts(node.Domain, node.OpType,
                    node.Input.Count, node.Attribute.Select(a => (a.Name, a.I, a.S.Memory)))) throw Unsupported();
                string depth = Emit("Gather", Shape(x), Integers(1));
                string values = Constant(new TensorProto { DataType = (int)ScalarType.Float32, Dims = { 2 }, FloatData = { 0, 1 } });
                string labels = Emit("OneHot", b, depth, values);
                string probabilities = Emit("Softmax", [x], Int("axis", 1));
                Send(0, Mul(Div(dy, Float(Emit("Size", b))), Sub(probabilities, labels)));
                break;
            default: throw Unsupported();
        }
    }

    private static long[] InversePermutation(NodeProto node, int rank)
    {
        var perm = node.Attribute.SingleOrDefault(a => a.Name == "perm")?.Ints.ToArray() ??
            Enumerable.Range(0, rank).Reverse().Select(i => (long)i).ToArray();
        if (perm.Length != rank || perm.Distinct().Count() != rank || perm.Any(i => i < 0 || i >= rank))
            throw Invalid();
        long[] result = new long[rank];
        for (int i = 0; i < rank; i++) result[perm[i]] = i;
        return result;
    }
}
