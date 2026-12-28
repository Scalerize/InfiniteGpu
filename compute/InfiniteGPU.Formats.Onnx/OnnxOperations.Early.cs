using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using Onnx;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    // Native execution starts at opset 7. Earlier signatures are converted only
    // when the original contract and every changed attribute have a known meaning.
    internal static bool Earlier(LibrarySchema schema) =>
        schema is { Domain: "", Since: > 0 and < MinimumOpset, Deprecated: false } &&
        schema.Name is (
        "Abs" or "Add" or "And" or "AveragePool" or "BatchNormalization" or "Cast" or "Ceil" or "Clip" or
        "Concat" or "Div" or "Dropout" or "Elu" or "Equal" or "Exp" or "Floor" or "Gemm" or "GlobalLpPool" or
        "Greater" or "GRU" or "HardSigmoid" or "InstanceNormalization" or "LeakyRelu" or "Less" or "Log" or
        "LpPool" or "LSTM" or "Max" or "Mean" or "Min" or "Mul" or "Neg" or "Or" or "Pad" or "Pow" or "PRelu" or
        "Reciprocal" or "Relu" or "Reshape" or "RNN" or "Selu" or "Sigmoid" or "Sqrt" or "Sub" or "Sum" or
        "Split" or "Tanh" or "Tile" or "Upsample" or "Xor") &&
        !ReferenceEquals(schema, LibrarySchemas.Standard.Onnx(new("", schema.Name, MinimumOpset)));

    internal sealed record LiftedNode(NodeProto Node, bool EqualOperands, TensorProto? Shape);

    internal static LiftedNode? Lift(NodeProto node, LibrarySchema schema, string shapeName,
        int inputRank, TensorProto? repeats, TensorProto? axis)
    {
        if (!Earlier(schema) || node.OpType != schema.Name || node.Domain is not ("" or "ai.onnx") ||
            node.Input.Count == 0 || node.Output.Count == 0 || node.Input[0].Length == 0 ||
            node.Attribute.Count > schema.Attributes.Length || node.Attribute.Any(a => a.RefAttrName.Length != 0 ||
                !schema.Attributes.Any(p => p.Name == a.Name && p.Type == AttributeName(a.Type))))
            return null;
        try { schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name)); }
        catch (InvalidDataException) { return null; }

        bool exact = false;
        TensorProto? shape = null;
        var normalized = node.Clone();
        var attributes = normalized.Attribute;
        if (Find("consumed_inputs") is { } consumption)
        {
            if (consumption.Ints.Count != node.Input.Count || consumption.Ints.Any(i => i != 0)) return null;
            attributes.Remove(consumption);
        }
        switch (schema.Name)
        {
            case "Add" or "And" or "Div" or "Equal" or "Greater" or "Less" or "Mul" or "Or" or
                "Pow" or "Sub" or "Xor" or "PRelu":
                if (!Take("broadcast", 0) || Find("axis") != null) return null;
                exact = true;
                break;
            case "Max" or "Min" or "Mean" or "Sum":
                exact = true;
                break;
            case "Gemm":
                // This revision requires the caller to opt into broadcasting C.
                if (!Take("broadcast", 1, required: true)) return null;
                break;
            case "BatchNormalization":
                if (node.Output.Count != 1 || !Take("is_test", 1, required: true) || !Take("spatial", 1))
                    return null;
                break;
            case "Dropout":
                if (node.Output.Count != 1 || !Take("is_test", 1, required: true)) return null;
                break;
            case "Cast":
                if (Find("to") is not { HasS: true } target) return null;
                long type = target.S.ToStringUtf8() switch { "FLOAT" => 1, "INT64" => 7, "BOOL" => 9, _ => 0 };
                if (type == 0) return null;
                attributes.Remove(target);
                AddInteger("to", type);
                break;
            case "Split":
                if (normalized.Input.Count == 2)
                {
                    if (normalized.Input[1].Length > 0) return null;
                    normalized.Input.RemoveAt(1);
                }
                break;
            case "Upsample":
                if (inputRank != 4 || Find("height_scale") is not { HasF: true } height ||
                    Find("width_scale") is not { HasF: true } width ||
                    !float.IsFinite(height.F) || height.F < 1 || !float.IsFinite(width.F) || width.F < 1 ||
                    (Find("mode") is { } mode && (!mode.HasS || mode.S.ToStringUtf8() != "nearest"))) return null;
                attributes.Remove(height);
                attributes.Remove(width);
                attributes.Add(new AttributeProto { Name = "scales", Type = AttributeKind.Floats,
                    Floats = { 1, 1, height.F, width.F } });
                break;
            case "Tile":
                // Revision 1 uses two scalars, revision 6 requires one full-rank repeat vector.
                if (inputRank is < 1 or > 32 || node.Input.Count != 3 ||
                    ScalarExtent(repeats, node.Input[1]) is not (>= 1 and <= int.MaxValue and var count) ||
                    ScalarExtent(axis, node.Input[2]) is not { } dimension ||
                    dimension < 0 || dimension >= inputRank) return null;
                shape = new TensorProto { Name = shapeName, DataType = (int)ScalarType.Int64,
                    Dims = { inputRank }, Int64Data = { Enumerable.Repeat(1L, inputRank) } };
                shape.Int64Data[(int)dimension] = count;
                normalized.Input.RemoveAt(2);
                normalized.Input[1] = shapeName;
                break;
            case "Reshape":
                if (Find("shape") is not { Ints.Count: >= 1 and <= 32 } extent ||
                    extent.Ints.Any(d => d < -1) || extent.Ints.Count(d => d == -1) > 1) return null;
                attributes.Remove(extent);
                shape = new TensorProto { Name = shapeName, DataType = (int)ScalarType.Int64,
                    Dims = { extent.Ints.Count }, Int64Data = { extent.Ints } };
                normalized.Input.Add(shapeName);
                break;
            case "Concat":
                if (Find("axis") == null) AddInteger("axis", 1);
                break;
            case "Pad":
                if (Find("paddings") is not { Ints.Count: >= 2 and <= 64 } padding ||
                    (padding.Ints.Count & 1) != 0) return null;
                padding.Name = "pads";
                break;
            case "LpPool" or "GlobalLpPool":
                if (Find("p") is { } power)
                {
                    if (!power.HasF || power.F is < 1 or > 8 || MathF.Truncate(power.F) != power.F) return null;
                    attributes.Remove(power);
                    AddInteger("p", (long)power.F);
                }
                break;
            case "Selu":
                // Both defaults changed slightly in revision 6.
                if (Find("alpha") == null) AddFloat("alpha", 1.6732f);
                if (Find("gamma") == null) AddFloat("gamma", 1.0507f);
                break;
            case "RNN" or "GRU" or "LSTM":
                if (!Take("output_sequence", node.Output[0].Length == 0 ? 0 : 1, required: node.Output[0].Length != 0))
                    return null;
                if (Find("direction") == null)
                    attributes.Add(new AttributeProto { Name = "direction", Type = AttributeKind.String,
                        S = ByteString.CopyFromUtf8("forward") });
                break;
        }
        return new(normalized, exact, shape);

        static string AttributeName(AttributeKind type) => type switch
        {
            AttributeKind.Float => "FLOAT", AttributeKind.Int => "INT", AttributeKind.String => "STRING",
            AttributeKind.Floats => "FLOATS", AttributeKind.Ints => "INTS", AttributeKind.Strings => "STRINGS",
            _ => ""
        };
        AttributeProto? Find(string key) => attributes.FirstOrDefault(a => a.Name == key);
        void AddInteger(string key, long v) =>
            attributes.Add(new AttributeProto { Name = key, Type = AttributeKind.Int, I = v });
        void AddFloat(string key, float v) =>
            attributes.Add(new AttributeProto { Name = key, Type = AttributeKind.Float, F = v });
        bool Take(string key, long expected, bool required = false)
        {
            if (Find(key) is not { } item) return !required;
            if (!item.HasI || item.I != expected) return false;
            attributes.Remove(item);
            return true;
        }
    }

    private static long? ScalarExtent(TensorProto? tensor, string name)
    {
        if (tensor?.Name != name || name.Length == 0) return null;
        if (tensor.DataType == (int)ScalarType.Int64 &&
            IndexVector(tensor, 1, scalar: tensor.Dims.Count == 0) is [var scalar]) return scalar;

        // Some exporters followed the float type variable of the original schema.
        if (tensor.DataType != (int)ScalarType.Float32 ||
            ResizeFloats(tensor, 1, scalar: tensor.Dims.Count == 0) is not [var value] ||
            !float.IsFinite(value) || value < 0 || value > (double)int.MaxValue || MathF.Truncate(value) != value)
            return null;
        return (long)value;
    }
}
