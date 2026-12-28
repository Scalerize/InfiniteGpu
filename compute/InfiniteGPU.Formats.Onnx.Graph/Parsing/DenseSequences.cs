using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Lower bounded sequences with constant consumers to individually budgeted tensors.</summary>
internal static class DenseSequences
{
    internal static bool Lower(ModelProto model, CancellationToken token)
    {
        if (!model.OpsetImport.Any(i => i.Domain == "" && i.Version >= 13) || !NeedsLowering(model.Graph))
            return false;
        var names = new GraphNames(model.Graph, token);
        return LowerRegion(model.Graph, 0, new(StringComparer.Ordinal), new(StringComparer.Ordinal), names.Fresh, token);
    }

    private static bool NeedsLowering(GraphProto graph)
    {
        foreach (var node in graph.Node)
        {
            if (Is(node, "SplitToSequence")) return true;
            foreach (var attribute in node.Attribute)
                if (attribute.G != null && NeedsLowering(attribute.G)) return true;
        }
        return false;
    }

    private static bool LowerRegion(GraphProto graph, int depth, Dictionary<string, long[]> sizes,
        Dictionary<string, TensorProto> producers, Func<string, string> fresh, CancellationToken token)
    {
        var references = new Dictionary<string, List<NodeProto>>(StringComparer.Ordinal);
        foreach (var info in graph.ValueInfo.Concat(graph.Input))
            if (info.Type?.TensorType?.Shape is { } shape)
                sizes.TryAdd(info.Name, shape.Dim.Select(d => d.DimValue).ToArray());
        var overridable = graph.Input.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var tensor in graph.Initializer)
        {
            sizes.TryAdd(tensor.Name, tensor.Dims.ToArray());
            if (!overridable.Contains(tensor.Name)) producers.TryAdd(tensor.Name, tensor);
        }
        foreach (var node in graph.Node)
        {
            token.ThrowIfCancellationRequested();
            foreach (var input in node.Input)
            {
                if (!references.TryGetValue(input, out var uses)) references.Add(input, uses = []);
                uses.Add(node);
            }
            if (InlineConstant(node) is { } literal) producers.TryAdd(node.Output[0], literal);
        }

        bool nested = false;
        var exposed = graph.Output.Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.Node)
        foreach (var attribute in node.Attribute)
        {
            if (attribute.G is not { } region) continue;
            // Do not turn a sequence that crosses a region boundary into a local tensor.
            // Only immutable scalar/vector constants reachable by lexical capture can
            // determine child positions. Inputs, including loop states, stay dynamic.
            var captures = ConditionalBranches.Captures(region, depth + 1, token);
            if (!NeedsLowering(region))
            {
                exposed.UnionWith(captures);
                continue;
            }
            var childSizes = new Dictionary<string, long[]>(StringComparer.Ordinal);
            var childConstants = new Dictionary<string, TensorProto>(StringComparer.Ordinal);
            foreach (var name in captures)
            {
                if (sizes.TryGetValue(name, out var dimensions)) childSizes[name] = dimensions;
                if (producers.TryGetValue(name, out var value)) childConstants[name] = value;
            }
            if (LowerRegion(region, depth + 1, childSizes, childConstants, fresh, token))
            {
                nested = true;
                // A former index can belong to any enclosing scope. Only
                // propagate references actually lost when lowering this body.
                var live = ConditionalBranches.Captures(region, depth + 1, token);
                captures.ExceptWith(live);
                replaced.UnionWith(captures);
                captures = live;
            }
            exposed.UnionWith(captures);
        }
        KernelTypes? types = null;
        var declarations = graph.ValueInfo.Where(v => v.Type?.SequenceType != null).ToLookup(v => v.Name);
        var erased = new HashSet<ValueInfoProto>(ReferenceEqualityComparer.Instance);
        var folded = new HashSet<NodeProto>(ReferenceEqualityComparer.Instance);
        bool changed = false;
        foreach (var split in graph.Node)
        {
            if (!Is(split, "SplitToSequence") || split.Output is not [var seq] || seq.Length == 0 ||
                exposed.Contains(seq) || !references.TryGetValue(seq, out var uses)) continue;
            token.ThrowIfCancellationRequested();
            if (!TryUnpack(split, uses, producers, sizes, out var lengths, out var positions)) continue;
            foreach (var declaration in declarations[seq])
            {
                var element = declaration.Type.SequenceType.ElemType?.TensorType;
                if (element == null || element.ElemType < 1 ||
                    (types ??= new KernelTypes(graph, null)).Resolve(split.Input[0]) != element.ElemType)
                    throw OnnxFields.Malformed();
                erased.Add(declaration);
            }
            string name = fresh("lengths");
            string? squeeze = null;
            if ((split.Input.Count == 1 || split.Input[1].Length == 0) &&
                split.Attribute.Any(a => a.Name == "keepdims" && a.I == 0))
            {
                squeeze = fresh("axis");
                var axis = split.Attribute.FirstOrDefault(a => a.Name == "axis")?.I ?? 0;
                graph.Initializer.Add(new TensorProto { Name = squeeze, DataType = 7, Dims = { 1 }, Int64Data = { axis } });
            }
            graph.Initializer.Add(new TensorProto { Name = name, DataType = 7, Dims = { lengths.Length }, Int64Data = { lengths } });
            split.OpType = "Split";
            if (split.Input.Count == 2)
            {
                if (split.Input[1].Length > 0) replaced.Add(split.Input[1]);
                split.Input.RemoveAt(1);
            }
            split.Input.Add(name);
            var keep = split.Attribute.FirstOrDefault(a => a.Name == "keepdims");
            if (keep != null) split.Attribute.Remove(keep);
            split.Output.Clear();
            var outputs = new string[lengths.Length];
            for (int i = 0; i < uses.Count; i++)
            {
                var at = uses[i];
                replaced.Add(at.Input[1]);
                int slot = positions[i];
                if (outputs[slot] == null && squeeze == null)
                {
                    outputs[slot] = at.Output[0];
                    folded.Add(at);
                }
                else
                {
                    // A second reference needs a separate graph value. Squeeze
                    // restores the rank of the implicit unit-split form.
                    at.OpType = squeeze == null ? "Identity" : "Squeeze";
                    at.Input.Clear();
                    at.Input.Add(outputs[slot] ??= fresh("piece"));
                    if (squeeze != null) at.Input.Add(squeeze);
                }
            }
            for (int i = 0; i < outputs.Length; i++) outputs[i] ??= fresh("unused");
            split.Output.Add(outputs);
            changed = true;
        }
        if (!changed && !nested) return false;
        if (erased.Count > 0)
        {
            var retained = graph.ValueInfo.Where(v => !erased.Contains(v)).ToArray();
            graph.ValueInfo.Clear();
            graph.ValueInfo.Add(retained);
        }
        PruneIndices(graph, replaced, exposed, folded, token);
        if (folded.Count == 0) return true;
        var remaining = graph.Node.Where(n => !folded.Contains(n)).ToArray();
        graph.Node.Clear();
        graph.Node.Add(remaining);
        return true;
    }

    internal static TensorProto? InlineConstant(NodeProto node) =>
        Is(node, "Constant") && node.Output.Count == 1 && node.Input.Count == 0 &&
        node.Attribute is [{ Name: "value", Type: AttributeProto.Types.AttributeType.Tensor,
            RefAttrName.Length: 0, HasI: false, HasF: false, HasS: false,
            Ints.Count: 0, Floats.Count: 0, Strings.Count: 0, Tp: null, TypeProtos.Count: 0,
            T: { } tensor, G: null, Graphs.Count: 0, Tensors.Count: 0,
            SparseTensor: null, SparseTensors.Count: 0 }] ? tensor : null;

    // A replaced helper may still be a graph output, a live operand or a
    // lexical capture in a sibling. Only remove its own inline Constant.
    internal static void PruneIndices(GraphProto graph, HashSet<string> replaced, HashSet<string> exposed,
        HashSet<NodeProto> folded, CancellationToken token)
    {
        if (replaced.Count == 0) return;
        replaced.ExceptWith(exposed);
        replaced.ExceptWith(graph.Input.Select(i => i.Name));
        replaced.ExceptWith(graph.Initializer.Select(i => i.Name));
        replaced.ExceptWith(graph.SparseInitializer.Select(i => i.Values.Name));
        var constants = new Dictionary<string, NodeProto>(StringComparer.Ordinal);
        foreach (var node in graph.Node)
        {
            if (replaced.Count == 0) return;
            token.ThrowIfCancellationRequested();
            if (folded.Contains(node)) continue;
            replaced.ExceptWith(node.Input);
            if (InlineConstant(node) is null || !replaced.Contains(node.Output[0]) ||
                !constants.TryAdd(node.Output[0], node))
                replaced.ExceptWith(node.Output);
        }
        // Keep captured names for their defining scope and preserve malformed
        // duplicate definitions for normal validation.
        replaced.IntersectWith(constants.Keys);
        if (replaced.Count == 0) return;
        foreach (var name in replaced) folded.Add(constants[name]);
        if (graph.ValueInfo.Count == 0) return;
        var kept = graph.ValueInfo.Where(v => !replaced.Contains(v.Name)).ToArray();
        graph.ValueInfo.Clear();
        graph.ValueInfo.Add(kept);
    }

    private static bool TryUnpack(NodeProto split, List<NodeProto> uses, Dictionary<string, TensorProto> values,
        Dictionary<string, long[]> sizes, out long[] lengths, out int[] positions)
    {
        lengths = [];
        positions = [];
        if (uses.Count is 0 or > 1024 || split.Input.Count is < 1 or > 2 ||
            split.Attribute.Any(a => a.Name is not ("axis" or "keepdims") || a.Type != AttributeProto.Types.AttributeType.Int) ||
            split.Attribute.Select(a => a.Name).Distinct().Count() != split.Attribute.Count) return false;
        bool explicitSizes = split.Input.Count == 2 && split.Input[1].Length > 0;
        if (split.Attribute.Any(a => a.Name == "keepdims" && a.I is not (0 or 1))) return false;
        long width = 1;
        if (explicitSizes)
        {
            if (!Read(values, split.Input[1], out var parts, out bool scalar)) return false;
            if (scalar) width = parts[0];
            else if (parts.Length > TensorLayout.MaxRank || parts.Any(p => p < 1)) return false;
            else lengths = parts;
        }
        if (lengths.Length == 0)
        {
            if (width <= 0 || !sizes.TryGetValue(split.Input[0], out var dimensions)) return false;
            long axis = split.Attribute.FirstOrDefault(a => a.Name == "axis")?.I ?? 0;
            if (axis < 0) axis += dimensions.Length;
            if (axis < 0 || axis >= dimensions.Length) return false;
            long length = dimensions[axis];
            if (length <= 0 || (length - 1) / width >= TensorLayout.MaxRank) return false;
            int count = 1 + (int)((length - 1) / width);
            lengths = Enumerable.Repeat(width, count).ToArray();
            lengths[^1] = length - width * (count - 1);
        }

        positions = new int[uses.Count];
        int next = 0;
        foreach (var at in uses)
        {
            if (!Is(at, "SequenceAt") || at.Input.Count != 2 || at.Input[0] != split.Output[0] ||
                at.Attribute.Count != 0 || at.Output is not [var output] || output.Length == 0 ||
                !Read(values, at.Input[1], out var index, out bool scalar) || !scalar) return false;
            long position = index[0] < 0 ? index[0] + lengths.Length : index[0];
            if (position < 0 || position >= lengths.Length) return false;
            positions[next++] = (int)position;
        }
        return true;
    }

    internal static bool Read(Dictionary<string, TensorProto> values, string name, out long[] numbers, out bool scalar)
    {
        numbers = [];
        scalar = false;
        if (!values.TryGetValue(name, out var value) || value.DataType is not (6 or 7) ||
            value.DataLocation == TensorProto.Types.DataLocation.External || value.ExternalData.Count > 0 ||
            DenseTensorData.Inline(value).Integers is not { Length: > 0 } data) return false;
        scalar = value.Dims.Count == 0;
        numbers = data;
        return true;
    }

    private static bool Is(NodeProto node, string operation) => node.Domain == "" && node.OpType == operation;
}
