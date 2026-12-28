using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx.Training;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Differentiate formal symbols first and substitute the actual evaluation point last.
/// Two independent names may receive the same tensor without merging their partial derivatives.</summary>
internal sealed class GradientProgram(int opset, GraphNames names, CancellationToken token)
    : ReverseGraph(new GraphProto(), opset, names, token)
{
    // Both the expression and any intermediate chosen as a boundary must have a
    // deterministic shape that follows from the actual local sources.
    internal static long[] ShapeOf(NodeProto node, IReadOnlyDictionary<string, long[]> known)
    {
        if (node.OpType is not ("Identity" or "Neg" or "Add" or "Sub" or "Mul" or "Div" or "Pow" or
            "Sum" or "Mean" or "Relu" or "LeakyRelu" or "Elu" or "Mish" or "Gelu" or "Tanh" or
            "Sigmoid" or "Softplus" or "Sin" or "Cos" or "Tan" or "Sinh" or "Cosh" or "Erf" or
            "Abs" or "Exp" or "Log" or "Sqrt" or "Reciprocal" or "Transpose" or "Flatten" or
            "ReduceMean" or "ReduceSum" or "Conv" or "MatMul" or "Gemm" or "Softmax" or "LogSoftmax"))
            throw Unsupported();
        const int fp32 = (int)ScalarType.Float32;
        var inputs = new TensorLayout?[node.Input.Count];
        for (int i = 0; i < inputs.Length; ++i)
            inputs[i] = known.TryGetValue(node.Input[i], out var shape) ? new TensorLayout(fp32, shape) : throw Invalid();
        var output = ShapeInference.Output(node, inputs, 0, null);
        if (output.ElementType != fp32 || output.HasVariableSize || output.Dimensions.Length > 32 ||
            output.Dimensions.Any(d => d < 1)) throw Unsupported();
        _ = output.ByteCount;
        return output.Dimensions;
    }

    internal void Build(NodeProto call, string[] arguments, long[][] shapes, string loss,
        IEnumerable<NodeProto> source, List<NodeProto> destination, List<TensorProto> parameters)
    {
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        bool original = true;
        for (int i = 0; i < arguments.Length; ++i)
        {
            string formal = _names.Fresh("independent");
            renamed.Add(arguments[i], formal);
            actual.Add(formal, call.Input[i]);
            original &= arguments[i] == call.Input[i];
            _ranks.Add(formal, shapes[i].Length);
            _fixed.Add(formal, shapes[i]);
            if (shapes[i].Length is >= 3 and <= 5) _spatial.Add(formal, shapes[i]);
            if (i < call.Output.Count) _active.Add(formal);
        }

        // Restrict the forward pass to a closed, deterministic FP32 expression. In
        // particular the dtype of the adjoint seed cannot come from an annotation.
        foreach (var node in source)
        {
            _token.ThrowIfCancellationRequested();
            var copy = new NodeProto { OpType = node.OpType, Attribute = { node.Attribute } };
            foreach (string input in node.Input)
                copy.Input.Add(renamed.TryGetValue(input, out var port) ? port : throw Invalid());
            string value = original ? node.Output[0] : _names.NewNode("forward");
            if (!renamed.TryAdd(node.Output[0], value)) throw Invalid();
            copy.Output.Add(value);
            // These inputs have fixed shapes. Propagate them through the expression so
            // reverse broadcasting never needs a data-dependent list of reduction axes.
            var dimensions = ShapeOf(copy, _fixed);
            _fixed.Add(value, dimensions);
            if (dimensions.Length is >= 3 and <= 5) _spatial.Add(value, dimensions);
            Append(copy);
        }

        int forward = _graph.Node.Count;
        Differentiate(renamed[loss], requireScalar: true);
        for (int i = 0; i < call.Output.Count; ++i)
        {
            if (!_gradients.TryGetValue(renamed[arguments[i]], out string? gradient)) throw Invalid();
            Append(new NodeProto { OpType = "Identity", Input = { gradient }, Output = { call.Output[i] } });
        }

        // Preserve the earlier graph in place. Retain only the reevaluated values
        // and adjoints that the requested outputs actually consume.
        var live = call.Output.ToHashSet(StringComparer.Ordinal);
        int start = original ? forward : 0;
        var keep = new Stack<NodeProto>();
        for (int i = _graph.Node.Count - 1; i >= start; --i)
        {
            _token.ThrowIfCancellationRequested();
            var step = _graph.Node[i];
            if (!live.Contains(step.Output[0])) continue;
            for (int arg = 0; arg < step.Input.Count; ++arg)
            {
                string input = step.Input[arg];
                if (actual.TryGetValue(input, out var port)) step.Input[arg] = port;
                else live.Add(input);
            }
            keep.Push(step);
        }
        destination.AddRange(keep);
        parameters.AddRange(_graph.Initializer.Where(value => live.Contains(value.Name)));
    }
}
