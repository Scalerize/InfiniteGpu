using System.Collections.Generic;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Append a standard ONNX expression with fresh lexical names and no hidden allocations at execution.</summary>
internal readonly struct OnnxExpression(string domain, GraphNames names, List<NodeProto> nodes)
{
    internal string Call(string operation, string[] arguments, params AttributeProto[] attributes)
    {
        string result = names.NewNode("value");
        Assign(result, operation, arguments, attributes);
        return result;
    }

    internal void Assign(string name, string operation, string[] arguments, params AttributeProto[] attributes) =>
        nodes.Add(new NodeProto
        {
            Domain = domain, OpType = operation, Input = { arguments }, Output = { name }, Attribute = { attributes }
        });

    internal string Cast(string name, int type) => Call("Cast", [name], Integer("to", type));
    internal string Constant(TensorProto value) => Call("Constant", [], Value(value));
    internal string Long(long scalar) => Constant(new TensorProto { DataType = 7, Int64Data = { scalar } });
    internal string Concat(params string[] values) => Call("Concat", values, Integer("axis", 0));

    // Shape with start/end was introduced in opset 15. Preserve a rank-one
    // extent so that callers can directly concatenate it into a shape vector.
    internal string Extent(string input, int i) => Call("Shape", [input], Integer("start", i),
        Integer("end", i == -1 ? long.MaxValue : i + 1));
    internal string Vector(params long[] elements) => Constant(new TensorProto
        { DataType = 7, Dims = { elements.Length }, Int64Data = { elements } });

    internal static AttributeProto Value(TensorProto tensor) =>
        new() { Name = "value", Type = AttributeProto.Types.AttributeType.Tensor, T = tensor };

    internal static AttributeProto Integer(string name, long value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };
}
