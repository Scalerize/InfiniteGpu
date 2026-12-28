using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using Field = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Convert one retired node in place in the emitted program, keeping the
/// original model, its imports and all other nodes at their declared versions.</summary>
internal static class HistoricalOperators
{
    internal static bool Candidate(NodeProto node) => node.Domain is "" or "ai.onnx" &&
        node.OpType is "Scatter" or "Upsample" or "GroupNormalization";

    internal static bool Expand(NodeProto node, ILibrarySchemas schemas, IReadOnlyDictionary<string, long> versions,
        KernelTypes scope, GraphNames names, List<NodeProto> nodes, List<TensorProto> parameters)
    {
        if (!versions.TryGetValue(node.Domain, out long version) ||
            schemas.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, version)) is not { } schema ||
            !OnnxOperations.HasHistoricalConversion(schema)) return false;
        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        if (node.Input.Count != schema.Inputs.Length || node.Input.Any(string.IsNullOrEmpty) ||
            node.Output.Count != 1 || string.IsNullOrEmpty(node.Output[0]) || node.Input.Contains(node.Output[0]) ||
            node.Attribute.Any(a => a.RefAttrName.Length != 0 || !schema.Attributes.Any(rule => rule.Name == a.Name)))
            throw Invalid();

        switch (node.OpType)
        {
            case "Scatter":
                if (version < 11 || node.Attribute.Any(a => a.Type != Field.Int)) throw Invalid();
                var scatter = node.Clone();
                scatter.OpType = "ScatterElements";
                nodes.Add(scatter);
                break;
            case "Upsample":
                if (version < 10 || node.Attribute.Any(a => a.Type != Field.String || a.S.Length > 7 ||
                    a.S.ToStringUtf8() is not ("nearest" or "linear"))) throw Invalid();
                var resize = node.Clone();
                resize.OpType = "Resize";
                if (version >= 11)
                {
                    string roi = "";
                    if (version < 13)
                    {
                        if (scope.FixedDimensions(node.Input[0]) is not { Length: >= 1 and <= 8 } dimensions)
                            throw Invalid();
                        roi = names.Fresh("roi");
                        parameters.Add(new TensorProto
                        {
                            Name = roi, DataType = 1, Dims = { 2 * dimensions.Length },
                            FloatData = { new float[dimensions.Length], Enumerable.Repeat(1f, dimensions.Length) }
                        });
                    }
                    resize.Input.Insert(1, roi);
                    resize.Attribute.Add(String("coordinate_transformation_mode", "asymmetric"));
                    if (resize.Attribute.All(a => a.Name != "mode" || a.S.ToStringUtf8() == "nearest"))
                        resize.Attribute.Add(String("nearest_mode", "floor"));
                }
                nodes.Add(resize);
                break;
            case "GroupNormalization":
                Normalize(node, scope, names, nodes, parameters);
                break;
            default:
                throw Invalid();
        }
        if (nodes.Count > OnnxEnvelope.MaxNodes) throw OnnxEnvelope.Limits();
        if (node.OpType != "Upsample") scope.Inherit(node.Output[0], node.Input[0]);
        return true;
    }

    private static void Normalize(NodeProto node, KernelTypes types, GraphNames names,
        List<NodeProto> nodes, List<TensorProto> parameters)
    {
        // Revision 18 uses one affine parameter per group.
        // Folding the channels inside each group into the spatial dimension gives
        // exactly the reduction axes and scale/bias semantics of InstanceNormalization.
        var groups = node.Attribute.Single(a => a.Name == "num_groups");
        var epsilon = node.Attribute.SingleOrDefault(a => a.Name == "epsilon");
        if (groups.Type != Field.Int || groups.I <= 0 ||
            epsilon != null && (epsilon.Type != Field.Float || !float.IsFinite(epsilon.F) || epsilon.F < 0) ||
            node.Input.Any(name => types.Resolve(name) != (int)ScalarType.Float32) ||
            types.FixedDimensions(node.Input[0]) is not { Length: >= 3 and <= 8 } shape ||
            shape.Any(d => d <= 0) || shape[1] % groups.I != 0 ||
            types.FixedDimensions(node.Input[1]) is not [var scales] || scales != groups.I ||
            types.FixedDimensions(node.Input[2]) is not [var offsets] || offsets != groups.I) throw Invalid();
        string grouped = names.Fresh("grouped"), normalized = names.Fresh("normalized");
        string Parameter(long[] dimensions)
        {
            var name = names.Fresh("dimensions");
            parameters.Add(new TensorProto
                { Name = name, DataType = 7, Dims = { dimensions.Length }, Int64Data = { dimensions } });
            return name;
        }

        nodes.Add(new NodeProto
        {
            Domain = node.Domain, OpType = "Reshape", Name = names.NewNode("reshape"),
            Input = { node.Input[0], Parameter([shape[0], groups.I, -1]) }, Output = { grouped }
        });
        var norm = new NodeProto
        {
            Domain = node.Domain, OpType = "InstanceNormalization", Name = names.NewNode("normalize"),
            Input = { grouped, node.Input[1], node.Input[2] }, Output = { normalized }
        };
        if (epsilon != null) norm.Attribute.Add(epsilon.Clone());
        nodes.Add(norm);
        nodes.Add(new NodeProto
        {
            Domain = node.Domain, OpType = "Reshape", Name = names.NewNode("restore"),
            Input = { normalized, Parameter(shape) }, Output = { node.Output[0] }
        });
    }

    private static AttributeProto String(string name, string value) =>
        new() { Name = name, Type = Field.String, S = ByteString.CopyFromUtf8(value) };
    private static InvalidDataException Invalid() => new("Unsupported retired ONNX operator contract.");
}
