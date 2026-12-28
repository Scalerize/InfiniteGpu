using InfiniteGPU.Compute.Operators;
using global::Onnx;
using static InfiniteGPU.Formats.Onnx.OnnxExpression;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class DenseContainers
{
    private static long Number(NodeProto node, string key, long fallback)
    {
        if (node.Attribute.FirstOrDefault(a => a.Name == key) is not { } value) return fallback;
        if (!value.HasI || !value.Equals(Integer(key, value.I))) throw OnnxFields.Malformed();
        return value.I;
    }

    private void Expand(NodeProto node)
    {
        var schema = LibrarySchemas.Standard.Onnx(OperatorKey.Onnx("", node.OpType, opset));
        if (schema == null || !OnnxOperations.IsStructural(schema)) throw Unsupported();
        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        if (node.Output is not [string output] || output.Length == 0 ||
            node.Attribute.Any(a => a.RefAttrName.Length > 0 || !schema.Attributes.Any(rule => rule.Name == a.Name)))
            throw OnnxFields.Malformed();
        if (node.OpType is "Optional" or "OptionalHasElement" or "OptionalGetElement")
        {
            ExpandOptional(node, output);
            return;
        }

        if (node.OpType == "SequenceEmpty")
        {
            int type = CheckType(checked((int)Number(node, "dtype", 1)));
            _sequences.Add(output, new(type, new([])));
            return;
        }
        if (node.OpType == "SequenceConstruct")
        {
            if (node.Input.Count is < 1 or > TensorSequence<string>.Limit) throw Unsupported();
            Charge(node.Input.Count);
            int type = TypeOf(node.Input[0]);
            if (node.Input.Any(key => TypeOf(key) != type)) throw OnnxFields.Malformed();
            _sequences.Add(output, new(type, new([.. node.Input])));
            return;
        }

        if (!_sequences.TryGetValue(node.Input[0], out var sequence)) throw Unsupported();
        var values = sequence.Values;
        switch (node.OpType)
        {
            case "SequenceInsert":
                if (TypeOf(node.Input[1]) != sequence.Type) throw OnnxFields.Malformed();
                Charge(values.Count + 1);
                _sequences.Add(output, new(sequence.Type, values.Insert(node.Input[1], Position(node, 2))));
                break;
            case "SequenceErase":
                Charge(values.Count);
                _sequences.Add(output, new(sequence.Type, values.Erase(Position(node, 1) ?? -1)));
                break;
            case "SequenceAt":
                Copy(output, values.At(Position(node, 1) ?? throw OnnxFields.Malformed()));
                break;
            case "SequenceLength":
                Program.Assign(output, "Constant", [], Value(new TensorProto { DataType = 7, Int64Data = { values.Count } }));
                _dense.Add(output, 7);
                break;
            case "ConcatFromSequence":
                Concat(node, output, sequence);
                break;
            case "SequenceMap":
                Map(node, output, sequence);
                break;
            default:
                throw Unsupported();
        }
    }

    private void Copy(string output, string value)
    {
        _dense.Add(output, TypeOf(value));
        Program.Assign(output, "Identity", [value]);
    }

    private void ExpandOptional(NodeProto node, string output)
    {
        string? value = node.Input.Count == 1 && node.Input[0].Length > 0 ? node.Input[0] : null;
        if (node.OpType == "Optional")
        {
            int type;
            if (value != null && node.Attribute.Count == 0) type = TypeOf(value);
            else if (value == null &&
                node.Attribute is [{ Name: "type", Type: Field.TypeProto, Tp.TensorType: { } tensor } attr] &&
                attr.Equals(new AttributeProto { Name = "type", Type = Field.TypeProto, Tp = attr.Tp }))
                type = CheckType(tensor.ElemType);
            else throw OnnxFields.Malformed();
            _optional.Add(output, new(type, value));
            return;
        }

        if (value != null && _optional.TryGetValue(value, out var option)) value = option.Element;
        else
        {
            if (opset < 18) throw Unsupported();
            if (value != null) _ = TypeOf(value);
        }

        if (node.OpType == "OptionalGetElement")
        {
            Copy(output, value ?? throw new InvalidDataException("A missing optional has no tensor value."));
            return;
        }
        Program.Assign(output, "Constant", [], Value(new TensorProto
        {
            DataType = 9, Int32Data = { value == null ? 0 : 1 }
        }));
        _dense.Add(output, 9);
    }
}
