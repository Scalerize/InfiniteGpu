using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>A finite dictionary can be evaluated once during import. A table covers every
/// declared integer key and the unknown-key case. Only the original numeric operands and
/// a bounded selection program cross a partition or a provider boundary.</summary>
internal sealed partial class CategoricalGraph
{
    private const int MaximumKeys = 128;
    private const int MaximumText = 256;
    private const int MaximumParts = 16;
    private const int MaximumStages = 64;
    private const int MaximumCharacters = 256 * 1024;

    private sealed record Table(string Input, long[] Dimensions, long[] Keys, string[][] Rows, bool Parts)
    {
        internal string[] Unknown => Rows[^1];
        internal long[] Shape => Parts ? [.. Dimensions, Unknown.Length] : Dimensions;
    }

    private readonly Dictionary<string, Table> _text = new(StringComparer.Ordinal);
    private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);
    private readonly List<NodeProto> _nodes = [];
    private readonly List<TensorProto> _axes = [];
    private readonly OnnxExpression _builder;
    private readonly KernelTypes _types;
    private readonly GraphNames _names;
    private readonly ILibrarySchemas _schemas;
    private readonly Dictionary<string, long> _versions;
    private readonly CancellationToken _token;
    private int _remaining = MaximumCharacters;

    private CategoricalGraph(GraphProto graph, ILibrarySchemas schemas, Dictionary<string, long> versions,
        GraphNames names, CancellationToken token)
    {
        _schemas = schemas;
        _versions = versions;
        _names = names;
        _token = token;
        _builder = new("", names, _nodes);
        _types = new(graph, null);
    }

    internal static GraphProto Lower(GraphProto graph, ILibrarySchemas schemas, Dictionary<string, long> versions,
        GraphNames names, CancellationToken token)
    {
        if (versions.GetValueOrDefault("") is < 13 or > 26 ||
            versions.GetValueOrDefault(OnnxOperations.EstimatorDomain) is < 1 or > 5 ||
            !graph.Node.Any(n => n.Domain == OnnxOperations.EstimatorDomain && n.OpType is "LabelEncoder" or "CategoryMapper"))
            return graph;
        var adapter = new CategoricalGraph(graph, schemas, versions, names, token);
        return adapter.Rewrite(graph) ?? graph;
    }

    private GraphProto? Rewrite(GraphProto graph)
    {
        if (graph.Node.Any(n => n.Attribute.Any(a => a.G != null || a.Graphs.Count != 0))) return null;
        _claimed.UnionWith(graph.Input.Select(p => p.Name));
        _claimed.UnionWith(graph.Initializer.Select(t => t.Name));
        _claimed.UnionWith(graph.SparseInitializer.Select(t => t.Values.Name));
        int available = MaximumStages;
        foreach (var node in graph.Node)
        {
            _token.ThrowIfCancellationRequested();
            foreach (string output in node.Output)
                if (output.Length != 0 && !_claimed.Add(output)) throw OnnxFields.Malformed();
            bool usesText = node.Input.Any(_text.ContainsKey);
            bool start = node is { Domain: OnnxOperations.EstimatorDomain, OpType: "CategoryMapper" or "LabelEncoder",
                Input.Count: 1 } && _types.Resolve(node.Input[0]) == 7 &&
                (node.OpType != "LabelEncoder" || _versions[node.Domain] == 1);
            if (!usesText && !start)
            {
                _nodes.Add(node);
                continue;
            }

            if (--available < 0 || node.Input.Any(string.IsNullOrEmpty) || node.Output.Any(string.IsNullOrEmpty) ||
                !_versions.TryGetValue(node.Domain, out long version) ||
                _schemas.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, version)) is not { } schema ||
                !OnnxOperations.IsComposition(schema)) return null;
            schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
            if (node.Attribute.Any(a => a.RefAttrName.Length != 0 || !schema.Attributes.Any(rule => rule.Name == a.Name)) ||
                node.Attribute.Select(a => a.Name).Distinct(StringComparer.Ordinal).Count() != node.Attribute.Count ||
                node.Input.Count != (node.OpType == "StringConcat" ? 2 : 1) ||
                node.Output.Count != (node.OpType == "StringSplit" ? 2 : 1)) throw OnnxFields.Malformed();

            if (usesText)
            {
                if (node.Input.Any(x => !_text.ContainsKey(x))) return null;
                _read.UnionWith(node.Input);
                Transform(node, _text[node.Input[0]]);
            }
            else
            {
                var shape = _types.FixedDimensions(node.Input[0]);
                if (shape is not ([> 0] or [> 0, > 0])) return null;
                var (keys, labels) = Dictionary(node);
                var other = StringAttribute(node, "default_string", "_Unused");
                if (Attribute(node, "default_int64") != null) throw OnnxFields.Malformed();
                Keep(node.Output[0], new(node.Input[0], shape, keys, [.. labels.Append(other).Select(s => new[] { s })], false));
            }
        }
        if (_text.Count == 0 || graph.Output.Any(o => _text.ContainsKey(o.Name)) || _text.Count != _read.Count) return null;
        if (_nodes.Count > OnnxEnvelope.MaxNodes) throw OnnxEnvelope.Limits();
        return new()
        {
            Name = graph.Name, DocString = graph.DocString,
            Input = { graph.Input }, Output = { graph.Output },
            ValueInfo = { graph.ValueInfo.Where(v => !_text.ContainsKey(v.Name)) },
            Initializer = { graph.Initializer, _axes }, SparseInitializer = { graph.SparseInitializer }, Node = { _nodes }
        };
    }

    private void Keep(string name, Table value)
    {
        var annotation = _types.Resolve(name);
        if (annotation is not (0 or 8) ||
            _types.FixedDimensions(name) is { } shape && !shape.SequenceEqual(value.Shape)) throw OnnxFields.Malformed();
        foreach (var row in value.Rows)
        {
            if (row.Length != value.Unknown.Length || row.Length is 0 or > MaximumParts) throw Unsupported();
            foreach (string text in row)
                if (text.Length > MaximumText || (_remaining -= text.Length + 1) < 0) throw OnnxEnvelope.Limits();
        }
        _text.Add(name, value);
    }

    private static NotSupportedException Unsupported() => new("Unsupported finite text transform.");
}
