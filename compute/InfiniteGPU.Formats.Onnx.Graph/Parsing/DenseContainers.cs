using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Bind finite, internal sequences and optional values before scheduling dense operations.
/// Only immutable positions are folded. A list or an optional value may never become a public data port.</summary>
internal sealed partial class DenseContainers(GraphProto graph, long opset, GraphNames names, CancellationToken token)
{
    private sealed record Sequence(int Type, TensorSequence<string> Values);
    private sealed record Optional(int Type, string? Element);

    private readonly Dictionary<string, int> _dense = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Sequence> _sequences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Optional> _optional = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TensorProto> _constants = new(StringComparer.Ordinal);
    private readonly HashSet<string> _indices = new(StringComparer.Ordinal);
    private readonly List<NodeProto> _nodes = [];
    private readonly List<TensorProto> _axes = [];
    private int _slots;
    private OnnxExpression Program => new("", names, _nodes);

    internal static bool Lower(ModelProto model, CancellationToken token)
    {
        if (!model.Graph.Node.Any(Candidate)) return false;
        var imports = model.OpsetImport.Where(o => o.Domain is "" or "ai.onnx").ToArray();
        if (imports is not [{ Domain: "", Version: >= 11 and <= 26 }]) throw Unsupported();
        new DenseContainers(model.Graph, imports[0].Version, new GraphNames(model.Graph, token), token).Rewrite();
        return true;
    }

    private static bool Candidate(NodeProto node) => node.Domain.Length == 0 &&
        (node.OpType.StartsWith("Sequence", StringComparison.Ordinal) ||
         node.OpType is "Optional" or "OptionalHasElement" or "OptionalGetElement" or "ConcatFromSequence");

    private static NotSupportedException Unsupported() =>
        new("The container must have a fixed topology and dense tensor boundaries.");

    private void Rewrite()
    {
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var visible = graph.Output.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var input in graph.Input)
        {
            if (!assigned.Add(input.Name)) throw OnnxFields.Malformed();
            _dense.Add(input.Name, input.Type?.TensorType?.ElemType ?? 0);
        }
        foreach (var value in graph.Initializer)
        {
            if (!assigned.Add(value.Name)) throw Unsupported(); // A default can be overridden at run time.
            _constants.Add(value.Name, value);
            _dense.Add(value.Name, value.DataType);
        }
        foreach (var value in graph.SparseInitializer)
            if (!assigned.Add(value.Values.Name)) throw OnnxFields.Malformed();

        foreach (var node in graph.Node)
        {
            token.ThrowIfCancellationRequested();
            foreach (var output in node.Output)
                if (output.Length > 0 && !assigned.Add(output)) throw OnnxFields.Malformed();
            if (Candidate(node))
            {
                Expand(node);
                continue;
            }

            foreach (string input in node.Input)
                if (Container(input)) throw Unsupported();
            foreach (var attribute in node.Attribute)
                if (attribute.G is { } child) visible.UnionWith(ConditionalBranches.Captures(child, 1, token));
            if (DenseSequences.InlineConstant(node) is { } literal)
            {
                _constants.Add(node.Output[0], literal);
                _dense.Add(node.Output[0], literal.DataType);
            }
            _nodes.Add(node);
        }

        if (visible.Any(Container)) throw Unsupported();
        graph.Node.Clear();
        graph.Node.Add(_nodes);
        graph.Initializer.Add(_axes);
        var folded = new HashSet<NodeProto>(ReferenceEqualityComparer.Instance);
        DenseSequences.PruneIndices(graph, _indices, visible, folded, token);
        if (folded.Count > 0)
        {
            graph.Node.Clear();
            graph.Node.Add(_nodes.Where(n => !folded.Contains(n)));
        }
        if (graph.ValueInfo.Count != 0)
        {
            foreach (var info in graph.ValueInfo)
                if (Container(info.Name)) VerifyDeclaration(info);
            var retained = graph.ValueInfo.Where(v => !Container(v.Name)).ToArray();
            graph.ValueInfo.Clear();
            graph.ValueInfo.Add(retained);
        }
    }

    private bool Container(string name) => _sequences.ContainsKey(name) || _optional.ContainsKey(name);

    private void VerifyDeclaration(ValueInfoProto value)
    {
        if (_sequences.TryGetValue(value.Name, out var sequence))
        {
            if (value.Type?.SequenceType?.ElemType?.TensorType?.ElemType != sequence.Type)
                throw OnnxFields.Malformed();
        }
        else if (value.Type?.OptionalType?.ElemType?.TensorType?.ElemType != _optional[value.Name].Type)
            throw OnnxFields.Malformed();
    }

    private void Charge(int count)
    {
        if (count < 0 || count > OnnxEnvelope.MaxNodes - _slots) throw OnnxEnvelope.Limits();
        _slots += count;
    }

    private int TypeOf(string value) => _dense.TryGetValue(value, out int type) ? CheckType(type) : throw Unsupported();

    private static int CheckType(int type) => type is 1 or 7 or 9 ? type : throw Unsupported();

    private long? Position(NodeProto node, int slot)
    {
        if (slot >= node.Input.Count || node.Input[slot].Length == 0) return null;
        string key = node.Input[slot];
        if (!DenseSequences.Read(_constants, key, out var index, out bool scalar) || !scalar || index.Length != 1)
            throw Unsupported();
        _indices.Add(key);
        return index[0];
    }
}
