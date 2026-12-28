using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Generated values must never shadow a lexical capture in any branch or loop.</summary>
internal sealed class GraphNames : IOnnxNames
{
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
    private int _ordinal;
    private int _nodes;

    internal GraphNames(GraphProto graph, CancellationToken token) => Reserve(graph, token, 0);

    private void Reserve(GraphProto graph, CancellationToken token, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (depth > 8 || graph.Node.Count > OnnxEnvelope.MaxNodes - _nodes) throw OnnxEnvelope.Limits();
        _nodes += graph.Node.Count;
        _reserved.UnionWith(graph.Input.Concat(graph.Output).Concat(graph.ValueInfo).Select(v => v.Name));
        _reserved.UnionWith(graph.Initializer.Select(t => t.Name));
        _reserved.UnionWith(graph.SparseInitializer.Select(t => t.Values.Name));
        foreach (var node in graph.Node)
        {
            _reserved.UnionWith(node.Input);
            _reserved.UnionWith(node.Output);
            foreach (var attribute in node.Attribute)
                if (attribute.G != null) Reserve(attribute.G, token, depth + 1);
        }
    }

    internal bool TryReserve(string name) => _reserved.Add(name);

    internal string Fresh(string purpose)
    {
        string value;
        do value = $"__ig_{purpose}_{_ordinal++}"; while (!_reserved.Add(value));
        return value;
    }

    internal string NewCast() => NewNode("precision");

    public string NewNode(string purpose)
    {
        if (++_nodes > OnnxEnvelope.MaxNodes) throw OnnxEnvelope.Limits();
        return Fresh(purpose);
    }
}
