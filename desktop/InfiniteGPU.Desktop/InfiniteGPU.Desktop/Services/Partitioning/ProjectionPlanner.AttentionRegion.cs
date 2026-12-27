using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>A group of independent attention heads. Every branch keeps the entire normalized axis.
/// Node indices refer to the dependency order, never to names supplied by an exporter.</summary>
internal sealed record AttentionRegion(int Score, int Product, int[] Path, int Heads, double Work, HeadKernel? Kernel = null);

internal sealed class AttentionRegions
{
    private readonly OnnxGraph _graph;
    private readonly int[] _consumer;

    internal AttentionRegions(OnnxGraph graph, CancellationToken token)
    {
        _graph = graph;
        _consumer = new int[graph.ValueCount];
        Array.Fill(_consumer, -1);
        for (int i = 0; i < graph.Nodes.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            // -1 for no reader, the unique consumer index, or the negated count
            // when a value has several readers (e.g. a three-way QKV unpack).
            foreach (var input in graph.Nodes[i].Inputs)
                _consumer[input.Id] = _consumer[input.Id] switch
                {
                    -1 => i,
                    >= 0 => -2,
                    var count => count - 1
                };
        }
        foreach (var output in graph.Results) _consumer[output.Id] = -2;
    }

    internal NodeProto Node(int index) => _graph.Model.Graph.Node[_graph.Nodes[index].SourceIndex];

    internal NodeProto? PrivateSource(string name, int readers = 1)
    {
        var edge = _graph[name];
        if (edge.Producer < 0 || edge.PublicOutput ||
            (readers == 1 ? _consumer[edge.Id] < 0 : _consumer[edge.Id] != -readers)) return null;
        var source = Node(edge.Producer);
        return Standard(source) ? source : null;
    }

    internal TensorProto? StoredValue(TensorEdge edge)
    {
        if (edge.Dense != null) return edge.Dense;
        if (edge.Producer < 0 || !_graph.Nodes[edge.Producer].IsWeightPreparation) return null;
        var source = Node(edge.Producer);
        if (_graph.Key(source) is not { Domain: "", Name: "Constant" }) return null;
        var tensor = source.Attribute.FirstOrDefault(a => a.Name == "value")?.T;
        return tensor is { DataLocation: TensorProto.Types.DataLocation.Default } ? tensor : null;
    }

    internal IEnumerable<AttentionRegion> Find(int minimum, CancellationToken token)
    {
        for (int i = 0; i < _graph.Nodes.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var node = Node(i);
            if (node.OpType is "Attention" or "MultiHeadAttention" &&
                HeadKernel.Describe(_graph, node) is { } kernel && kernel.Groups >= minimum)
            {
                yield return new(i, i, [], kernel.Groups, _graph.Nodes[i].Work, kernel);
                continue;
            }
            if (!Product(node)) continue;
            var score = _graph[node.Output[0]].Layout;
            var dims = score.Dimensions;
            if (dims.Length != 4 || dims[1] < minimum || dims[1] > int.MaxValue || score.ByteCount == 0 ||
                score.ElementType is not (1 or 10 or 11 or 16) ||
                !Operand(node.Input[0], dims) || !Operand(node.Input[1], dims)) continue;
            if (Follow(i, dims) is { } region) yield return region;
        }
    }

    private AttentionRegion? Follow(int start, long[] dims)
    {
        var path = new List<int>();
        bool normalized = false;
        int previous = start;
        double work = _graph.Nodes[start].Work;
        while (path.Count <= 16)
        {
            var edge = _graph[Node(previous).Output[0]];
            int index = _consumer[edge.Id];
            if (index < 0) return null; // Published scores, probabilities and backward uses stay intact.
            var node = Node(index);
            if (!Standard(node) || node.Output.Count != 1 || node.Output[0].Length == 0) return null;
            work += _graph.Nodes[index].Work;
            if (Product(node))
            {
                if (!normalized || node.Input[0] != edge.Name || node.Input[1] == edge.Name ||
                    !Operand(node.Input[1], dims)) return null;
                var shape = _graph[node.Output[0]].Layout.Dimensions;
                if (shape.Length != 4 || !shape.AsSpan(0, 3).SequenceEqual(dims.AsSpan(0, 3))) return null;
                return new(start, index, path.ToArray(), (int)dims[1], work);
            }
            if (!_graph[node.Output[0]].Layout.Dimensions.AsSpan().SequenceEqual(dims)) return null;
            if (node.OpType == "Softmax")
            {
                if (normalized || node.Input.Count != 1 ||
                    (node.Attribute.FirstOrDefault(a => a.Name == "axis")?.I ?? -1) is not (-1 or 3)) return null;
                normalized = true;
            }
            else if (node.OpType is not ("Identity" or "Cast" or "Mul" or "Div" or "Add" or "Sub" or "Where"))
                return null;
            foreach (string input in node.Input)
            {
                if (input.Length == 0) return null;
                long[] side = _graph[input].Layout.Dimensions;
                if (side.Length > 4 || side.Length >= 3 && side[^3] != 1 && side[^3] != dims[1]) return null;
            }
            path.Add(index);
            previous = index;
        }
        return null;
    }

    private bool Operand(string name, long[] score)
    {
        var shape = _graph[name].Layout.Dimensions;
        return shape.Length == 4 && (shape[1] == score[1] || shape[1] == 1) &&
            (shape[0] == score[0] || shape[0] == 1);
    }

    private bool Product(NodeProto node) =>
        node.OpType == "MatMul" && node.Input.Count == 2 && node.Output.Count == 1 &&
        node.Output[0].Length > 0 && Standard(node) &&
        _graph.Schema(node) is { Rule: PartitionRule.Projection, Effects: OperatorEffects.None };

    private bool Standard(NodeProto node) => _graph.Key(node) is { Domain: "", Version: >= 13 } &&
        node.Attribute.All(attribute => attribute.T == null && attribute.G == null &&
            attribute.Tensors.Count == 0 && attribute.Graphs.Count == 0);
}
