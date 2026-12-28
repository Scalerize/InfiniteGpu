using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Upgrade a complete early domain, without changing its source or reinterpreting a sibling operator.</summary>
internal static class EarlyOpsets
{
    internal static ModelProto Canonical(ModelProto source, CancellationToken token)
    {
        if (source.OpsetImport is not [{ Domain: "" or "ai.onnx", Version: >= 1 and < OnnxOperations.MinimumOpset } import]
            || source.Functions.Count != 0 || source.TrainingInfo.Count != 0)
            return source;

        var graph = source.Graph;
        var types = new KernelTypes(graph, null);
        var names = new GraphNames(graph, token);
        var nodes = new List<NodeProto>(graph.Node.Count);
        var constants = new List<TensorProto>();
        Dictionary<string, TensorProto>? immutable = null;
        var schemas = LibrarySchemas.Standard;
        foreach (var node in graph.Node)
        {
            token.ThrowIfCancellationRequested();
            if (node.Domain != import.Domain || node.Attribute.Any(a => a.G != null || a.Graphs.Count != 0))
                return source;
            var key = OperatorKey.Onnx(node.Domain, node.OpType, import.Version);
            if (schemas.Onnx(key) is not { Deprecated: false, WritesState: false } schema ||
                schemas.Onnx(key with { Version = OnnxOperations.MinimumOpset }) is not { Deprecated: false } target)
                return source;
            if (ReferenceEquals(schema, target))
            {
                nodes.Add(node);
                continue;
            }

            // Do not jump the model-wide opset if even one changed node is ambiguous.
            string shape = node.OpType is "Reshape" or "Tile" ? names.Fresh("shape") : "";
            int rank = -1;
            TensorProto? repeats = null, axis = null;
            if (node.OpType is "Tile" or "Upsample" && node.Input.Count > 0)
                rank = types.Shape(node.Input[0])?.Dim.Count ?? types.FixedDimensions(node.Input[0])?.Length ?? -1;
            if (node.OpType == "Tile" && node.Input.Count == 3)
            {
                if (immutable == null)
                {
                    immutable = new(StringComparer.Ordinal);
                    foreach (var item in graph.Initializer)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!immutable.TryAdd(item.Name, item)) throw new InvalidDataException("Duplicate initializer.");
                    }
                    foreach (var input in graph.Input) immutable.Remove(input.Name);
                }
                immutable.TryGetValue(node.Input[1], out repeats);
                immutable.TryGetValue(node.Input[2], out axis);
            }
            if (OnnxOperations.Lift(node, schema, shape, rank, repeats, axis) is not { } converted ||
                converted.EqualOperands && node.Input.Skip(1).Any(name => !types.SameShape(node.Input[0], name)))
                throw new NotSupportedException($"Unsupported early ONNX signature for {node.OpType}.");
            if (converted.Shape != null) constants.Add(converted.Shape);
            nodes.Add(converted.Node);
        }

        var result = OnnxGraph.CreateHeader(source);
        result.OpsetImport[0] = import.Clone();
        result.OpsetImport[0].Version = OnnxOperations.MinimumOpset;
        result.Graph = new GraphProto
        {
            Name = graph.Name, DocString = graph.DocString,
            Input = { graph.Input }, Output = { graph.Output }, ValueInfo = { graph.ValueInfo },
            Initializer = { graph.Initializer, constants }, SparseInitializer = { graph.SparseInitializer },
            Node = { nodes }
        };
        return result;
    }
}
