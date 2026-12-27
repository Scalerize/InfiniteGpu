using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Inline a flat If arm when its condition follows from the model's own
/// fixed input declarations and literals. Never specialize a model to a sample feed.
/// Typical expansions use Size(input) to select a 2D or 3D algorithm.</summary>
internal static class StaticBranches
{
    internal static bool Lower(ModelProto model, CancellationToken token)
    {
        var graph = model.Graph;
        if (!graph.Node.Any(n => n.OpType == "If")) return false;
        var known = new Dictionary<string, TensorLayout>(StringComparer.Ordinal);
        foreach (var port in graph.Input)
        {
            if (port.Type?.TensorType is not { Shape.Dim: { } dims } tensor ||
                dims.Count > TensorLayout.MaxRank || dims.Any(d => d.ValueCase !=
                    TensorShapeProto.Types.Dimension.ValueOneofCase.DimValue || d.DimValue is < 0 or > int.MaxValue))
                continue;
            // Dimensions only. A graph input may override an initializer.
            known.TryAdd(port.Name, new(tensor.ElemType, dims.Select(d => d.DimValue).ToArray()));
        }
        GraphNames? names = null;
        HashSet<string>? exposed = null;
        List<NodeProto>? lowered = null;
        for (int i = 0; i < graph.Node.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            var node = graph.Node[i];
            if (node.Domain is "" or "ai.onnx" && node.OpType == "If" && node.Input.Count == 1 &&
                known.TryGetValue(node.Input[0], out var condition) && condition.ElementType == 9 &&
                condition.Integers is [0 or 1] && Select(node, condition.Integers[0] == 1) is { } arm)
            {
                names ??= new GraphNames(graph, token);
                lowered ??= new List<NodeProto>(graph.Node.Take(i));
                Inline(node, arm, lowered, names, token);
                (exposed ??= new HashSet<string>(StringComparer.Ordinal)).UnionWith(node.Output);
                continue;
            }
            if (exposed != null && node.Domain is "" or "ai.onnx" && node.OpType == "Range")
            {
                // Inlining an untyped arm can expose a one-element vector whose
                // consumer requires a scalar. Squeeze removes only singleton axes.
                for (int j = 0; j < node.Input.Count; ++j)
                {
                    if (!exposed.Contains(node.Input[j])) continue;
                    string scalar = names!.NewNode("scalar");
                    lowered!.Add(new NodeProto
                    {
                        OpType = "Squeeze", Input = { node.Input[j] }, Output = { scalar }
                    });
                    node.Input[j] = scalar;
                }
            }
            lowered?.Add(node);
            if (Evaluate(node, known) is { } value && !known.TryAdd(node.Output[0], value))
                throw OnnxFields.Malformed();
        }
        if (lowered == null) return false;
        graph.Node.Clear();
        graph.Node.Add(lowered);
        return true;
    }

    private static TensorLayout? Evaluate(NodeProto node, Dictionary<string, TensorLayout> known)
    {
        if (node.Domain is not ("" or "ai.onnx") || node.Output.Count != 1 || node.Output[0].Length == 0) return null;
        // Only scalar guards. No extension calls, floating point or unbounded arithmetic.
        int arity = node.OpType switch
        {
            "Constant" => 0, "Size" or "Not" => 1,
            "Equal" or "Greater" or "Less" or "GreaterOrEqual" or "LessOrEqual" or "And" or "Or" or "Xor" => 2,
            _ => -1
        };
        if (arity != node.Input.Count) return null;
        var inputs = new TensorLayout?[arity];
        for (int j = 0; j < arity; ++j)
        {
            if (!known.TryGetValue(node.Input[j], out var operand) ||
                node.OpType != "Size" && operand.Integers is not [_]) return null;
            inputs[j] = operand;
        }
        if (node.OpType == "Constant" && !node.Attribute.Any(a => a.Name == "value_int" ||
            a.Name == "value_ints" && a.Ints.Count == 1 || a.Name == "value" && a.T?.DataType is 6 or 7 or 9))
            return null;
        var value = ShapeInference.Output(node, inputs, 0, null);
        return value.Integers is [_] ? value : null;
    }

    private static GraphProto? Select(NodeProto node, bool condition)
    {
        if (node.Attribute.Count != 2 || node.Output.Count == 0) return null;
        GraphProto? chosen = null;
        foreach (var attr in node.Attribute)
        {
            if (attr is not { Type: AttributeProto.Types.AttributeType.Graph, G: { } body } ||
                attr.Name is not ("then_branch" or "else_branch") ||
                body.Input.Count != 0 || body.Output.Count != node.Output.Count || body.Node.Count == 0)
                return null;
            if ((attr.Name == "then_branch") != condition) continue;
            if (chosen != null || body.Initializer.Count != 0 || body.SparseInitializer.Count != 0 ||
                body.ValueInfo.Count != 0 || body.Output.Any(o => o.Type != null) ||
                body.Node.Any(n => n.Attribute.Any(a => a.G != null || a.Graphs.Count != 0)))
                return null;
            chosen = body;
        }
        return chosen;
    }

    private static void Inline(NodeProto owner, GraphProto arm, List<NodeProto> result, GraphNames names,
        CancellationToken token)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int j = 0; j < arm.Output.Count; ++j)
            if (arm.Output[j].Name.Length == 0 || owner.Output[j].Length == 0 ||
                !map.TryAdd(arm.Output[j].Name, owner.Output[j])) throw OnnxFields.Malformed();
        var outputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var inner in arm.Node)
            foreach (var name in inner.Output)
            {
                if (name.Length == 0) continue;
                if (!outputs.Add(name)) throw OnnxFields.Malformed();
                if (!map.ContainsKey(name)) map.Add(name, names.Fresh("branch"));
            }
        if (outputs.Count != map.Count) throw OnnxFields.Malformed();
        foreach (var inner in arm.Node)
        {
            token.ThrowIfCancellationRequested();
            for (int j = 0; j < inner.Input.Count; ++j)
                if (map.TryGetValue(inner.Input[j], out var reference)) inner.Input[j] = reference;
            for (int j = 0; j < inner.Output.Count; ++j)
                if (inner.Output[j].Length != 0) inner.Output[j] = map[inner.Output[j]];
            result.Add(inner);
        }
    }
}
