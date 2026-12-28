using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    // Empty placeholders preserve port identity (notably initial states without a bias).
    // For a multi-result node this returns its first live projection. The others can be
    // selected on the same descriptor, and a single kernel produces all adjacent projections.
    private static RecurrentLayer? RecurrentCall(NodeProto node, OperationKind kind, long opset, int rank)
    {
        bool lstm = kind == OperationKind.LSTM;
        if (rank != 3 || node.Input.Count < 3 || node.Input.Count > (lstm ? 8 : 6) ||
            node.Input.Take(3).Any(string.IsNullOrEmpty) || node.Output.Count < 1 ||
            node.Output.Count > (lstm ? 3 : 2) ||
            !Accepts(node, "hidden_size", "direction", "layout", "linear_before_reset", "input_forget", "activations", "clip"))
            return null;

        var outputs = node.Output.Where(n => n.Length != 0).ToArray();
        if (outputs.Length == 0 || outputs.Distinct(StringComparer.Ordinal).Count() != outputs.Length) return null;
        long hidden = Integer(node, "hidden_size", 0);
        long layout = Integer(node, "layout", 0);
        long linear = Integer(node, "linear_before_reset", 0);
        long coupled = Integer(node, "input_forget", 0);
        if (hidden < 1 || hidden > int.MaxValue / (2 * RecurrentLayer.GateCount(kind)) ||
            layout is not (0 or 1) || linear is not (0 or 1) || coupled is not (0 or 1) ||
            opset < 14 && node.Attribute.Any(a => a.Name == "layout") ||
            !lstm && node.Attribute.Any(a => a.Name == "input_forget") ||
            kind != OperationKind.GRU && node.Attribute.Any(a => a.Name == "linear_before_reset")) return null;

        RecurrentDirection? direction = node.Attribute.FirstOrDefault(a => a.Name == "direction")?.S.ToStringUtf8() switch
        {
            null or "forward" => RecurrentDirection.Forward,
            "reverse" => RecurrentDirection.Reverse,
            "bidirectional" => RecurrentDirection.Bidirectional,
            _ => null
        };
        float? clip = node.Attribute.FirstOrDefault(a => a.Name == "clip")?.F;
        if (!direction.HasValue || clip is <= 0) return null;
        bool relu = false;
        if (node.Attribute.FirstOrDefault(a => a.Name == "activations") is { } listed)
        {
            int directions = direction == RecurrentDirection.Bidirectional ? 2 : 1;
            var names = listed.Strings.Select(b => b.ToStringUtf8()).ToArray();
            relu = kind == OperationKind.RNN && names is ["Relu", ..];
            string[] gates = kind switch
            {
                OperationKind.GRU => ["Sigmoid", "Tanh"],
                OperationKind.LSTM => ["Sigmoid", "Tanh", "Tanh"],
                _ => [relu ? "Relu" : "Tanh"]
            };
            if (names.Length != gates.Length * directions ||
                names.Where((name, i) => name != gates[i % gates.Length]).Any()) return null;
        }
        var ports = new RecurrentPorts(Has(3), Has(4), Has(5), Has(6), Has(7));
        return new(kind, (int)hidden, ports, direction.Value, layout == 1,
            (RecurrentOutput)node.Output.IndexOf(outputs[0]), relu: relu, linearBeforeReset: linear == 1,
            coupleInputForget: coupled == 1, clip: clip);

        bool Has(int index) => node.Input.Count > index && node.Input[index].Length != 0;
    }
}
