using System;
using System.Collections.Generic;
using System.Threading;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>IR 3 records each constant twice. It is not a feed the caller can replace.
/// Convert this convention before cutting stages, preserving the original operator versions.</summary>
internal static class LegacyInitializers
{
    internal static void Normalize(ModelProto model, CancellationToken token)
    {
        if (model.IrVersion != 3 || model.Functions.Count != 0) throw OnnxFields.Malformed();
        Visit(model.Graph, token);
        model.IrVersion = 4;
    }

    private static void Visit(GraphProto graph, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (graph.SparseInitializer.Count != 0) throw OnnxFields.Malformed();
        if (graph.Initializer.Count != 0)
        {
            var inputs = new Dictionary<string, ValueInfoProto>(graph.Input.Count, StringComparer.Ordinal);
            foreach (var value in graph.Input)
                if (value.Name.Length == 0 || !inputs.TryAdd(value.Name, value)) throw OnnxFields.Malformed();
            var symbols = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var weight in graph.Initializer)
            {
                if (!inputs.Remove(weight.Name, out var port) || weight.ExternalData.Count != 0 ||
                    weight.DataLocation != TensorProto.Types.DataLocation.Default) throw OnnxFields.Malformed();
                TensorLayout.Bind(port, new TensorLayout(weight.DataType, [.. weight.Dims]), symbols);
            }
            // Compact the ordered list in linear time, keeping positional subgraph arguments in order.
            int count = 0;
            for (int i = 0; i < graph.Input.Count; ++i)
            {
                var value = graph.Input[i];
                if (inputs.ContainsKey(value.Name)) graph.Input[count++] = value;
            }
            while (graph.Input.Count > count) graph.Input.RemoveAt(graph.Input.Count - 1);
        }
        foreach (var node in graph.Node)
            foreach (var item in node.Attribute)
            {
                if (item.G != null) Visit(item.G, token);
                foreach (var nested in item.Graphs) Visit(nested, token);
            }
    }
}
