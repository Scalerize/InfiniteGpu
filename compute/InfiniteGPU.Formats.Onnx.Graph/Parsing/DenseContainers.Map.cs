using InfiniteGPU.Compute.Operators;
using global::Onnx;
using static InfiniteGPU.Formats.Onnx.OnnxExpression;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class DenseContainers
{
    private void Concat(NodeProto node, string output, Sequence sequence)
    {
        long axis = Number(node, "axis", long.MinValue);
        long insert = Number(node, "new_axis", 0);
        if (sequence.Values.Count == 0 || insert is not (0 or 1) ||
            axis is < -TensorLayout.MaxRank or >= TensorLayout.MaxRank) throw OnnxFields.Malformed();
        Charge(sequence.Values.Count);
        string[] values = sequence.Values.Items.ToArray();
        if (insert == 1)
        {
            string? parameter = null;
            if (opset >= 13)
            {
                parameter = names.Fresh("axis");
                if (_axes.Count >= OnnxEnvelope.MaxNodes - graph.Initializer.Count) throw OnnxEnvelope.Limits();
                _axes.Add(new TensorProto { Name = parameter, DataType = 7, Dims = { 1 }, Int64Data = { axis } });
            }
            for (int i = 0; i < values.Length; ++i)
            {
                values[i] = parameter != null
                    ? Program.Call("Unsqueeze", [values[i], parameter])
                    : Program.Call("Unsqueeze", [values[i]], new AttributeProto
                    {
                        Name = "axes", Type = Field.Ints, Ints = { axis }
                    });
            }
        }
        Program.Assign(output, "Concat", values, Integer("axis", axis));
        _dense.Add(output, sequence.Type);
    }

    private void Map(NodeProto node, string output, Sequence first)
    {
        // Only pure tensor expressions are copied. Captures, subgraphs, constants and random
        // or stateful operations are deliberately excluded from this bounded rewrite.
        if (first.Type != 1 || first.Values.Count == 0 || node.Input.Count is < 1 or > 2 ||
            node.Attribute is not [{ Name: "body", Type: Field.Graph, G: { } body } attribute] ||
            !attribute.Equals(new AttributeProto { Type = Field.Graph, Name = "body", G = body }) ||
            body.Input.Count != node.Input.Count || body.Node is not [var op] ||
            body.Initializer.Count != 0 || body.SparseInitializer.Count != 0 || body.ValueInfo.Count != 0 ||
            body.Output is not [var result] || result.Name.Length == 0 || result.Type?.TensorType?.ElemType != 1 ||
            op.Domain.Length != 0 || op.Attribute.Count != 0 || op.Output is not [string destination] ||
            result.Name != destination || op.Input.Count != node.Input.Count ||
            body.Input.Any(p => p.Name.Length == 0 || p.Name == destination || p.Type?.TensorType?.ElemType != 1) ||
            !op.Input.SequenceEqual(body.Input.Select(i => i.Name)) ||
            op.Input.Distinct(StringComparer.Ordinal).Count() != op.Input.Count ||
            (op.Input.Count == 1 ? op.OpType is not ("Identity" or "Abs" or "Neg" or "Relu")
                : op.OpType is not ("Add" or "Sub" or "Mul" or "Div"))) throw Unsupported();

        var values = first.Values;
        Charge(values.Count);
        Sequence? second = null;
        if (node.Input.Count == 2)
        {
            if (_sequences.TryGetValue(node.Input[1], out second))
            {
                if (second.Type != 1 || second.Values.Count != values.Count) throw OnnxFields.Malformed();
            }
            else if (TypeOf(node.Input[1]) != 1) throw OnnxFields.Malformed();
        }
        var mapped = new string[values.Count];
        for (int i = 0; i < mapped.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            string x = values.At(i);
            mapped[i] = Program.Call(op.OpType, second != null ? [x, second.Values.At(i)]
                : node.Input.Count == 2 ? [x, node.Input[1]] : [x]);
            _dense.Add(mapped[i], 1);
        }
        _sequences.Add(output, new(1, new TensorSequence<string>([.. mapped])));
    }
}
