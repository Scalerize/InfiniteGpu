using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    // A supported output shape alone cannot prove row independence. Bind a
    // second rule for operators with fixed data roles, keyed like OperatorShapes.
    private delegate void CheckRows(RowPorts ports);
    private static readonly OperatorRegistry<CheckRows> RowRules = new(RowRegistrations());

    private static IEnumerable<(OperatorKey, CheckRows)> RowRegistrations()
    {
        const string ort = "com.microsoft";
        foreach (var name in new[] { "QuantizeLinear", "DequantizeLinear" })
            yield return (new("", name, 10), QuantizationRows);
        yield return (new("", "QLinearMatMul", 10), QuantizedProductRows);
        yield return (new("", "QLinearConv", 10), QuantizedImageRows);
        yield return (new("", "ConvInteger", 10), IntegerImageRows);
        yield return (new("", "RMSNormalization", 23), NormalizationRows);
        yield return (new("", "GroupNormalization", 18), GroupRows);
        foreach (var name in new[] { "Gelu", "BiasGelu", "FastGelu" })
            yield return (new(ort, name, 1), ActivationRows);
        foreach (var name in new[] { "SkipLayerNormalization", "SkipSimplifiedLayerNormalization" })
            yield return (new(ort, name, 1), NormalizationRows);
        foreach (var name in new[] { "FusedMatMul", "FusedGemm", "MatMulNBits", "MatMulIntegerToFloat" })
            yield return (new(ort, name, 1), MatrixRows);
        foreach (var name in new[] { "QLinearAdd", "QLinearMul" })
            yield return (new(ort, name, 1), QuantizedBinaryRows);
        foreach (var name in new[] { "QLinearAveragePool", "QLinearGlobalAveragePool" })
            yield return (new(ort, name, 1), QuantizedImageRows);
        yield return (new(ort, "QLinearSoftmax", 1), QuantizedSoftmaxRows);
        yield return (new(ort, "FusedConv", 1), ConvolutionRows);
        yield return (new(ort, "EmbedLayerNormalization", 1), EmbeddingRows);
    }

    private static CheckRows? RowKernel(OperatorKey key, bool microsoft, bool training)
    {
        if (key.Domain == "com.microsoft")
        {
            if (key.Version != 1 || !microsoft) throw Unsupported();
            if (key.Name == "MultiHeadAttention") return null;
            if (training) throw Unsupported();
        }
        else if (key.Domain.Length != 0) throw Unsupported();
        else if (training) return null;
        var check = RowRules.Find(key);
        if (check == null) return key.Domain.Length == 0 ? null : throw Unsupported();
        return check;
    }

    private static Flow VerifyRows(CheckRows verify, OnnxGraph graph, Flow[] flow,
        OperatorKey key, NodeProto op, TensorEdge result)
    {
        // Keep custom shape functions and redefined effects out of the fast path.
        // OnnxGraph has already called these bindings, including physical packed
        // weight validation and spatial geometry for the exact feed dimensions.
        bool subByteQuantization = key is { Domain: "", Version: 25, Name: "QuantizeLinear" or "DequantizeLinear" };
        if (key.Version > 24 && !subByteQuantization || graph.Shapes.Bind(key) != OperatorShapes.Standard.Bind(key) ||
            graph.Schemas.Resolve(key) != OperatorSchemas.Standard.Resolve(key)) throw Unsupported();
        var ports = new RowPorts(graph, flow, key, op, result);
        bool outputs = op.OpType switch
        {
            "EmbedLayerNormalization" => op.Output.Count == 2,
            "SkipLayerNormalization" or "SkipSimplifiedLayerNormalization" =>
                op.Output.Count == 1 || op.Output is [_, "", "", _],
            _ => op.Output.Count == 1
        };
        if (!outputs || !ports.Has(0) || ports.State(0) != new Flow(Kind.Data, 0) ||
            ports.Dims(0).Length < 2) throw Unsupported();
        verify(ports);
        return new(Kind.Data, 0);
    }

    private readonly record struct RowPorts(OnnxGraph Graph, Flow[] States, OperatorKey Key,
        NodeProto Node, TensorEdge Output)
    {
        internal void Arity(int minimum, int maximum)
        {
            if (Node.Input.Count < minimum || Node.Input.Count > maximum) throw Unsupported();
        }
        internal bool Has(int i) => (uint)i < Node.Input.Count && Node.Input[i].Length > 0;
        internal Flow State(int i) => States[Graph[Node.Input[i]].Id];
        internal long[] Dims(int i) => Has(i) ? Graph[Node.Input[i]].Layout.Dimensions : throw Unsupported();
        internal long Attr(string name, long fallback = 0) =>
            Node.Attribute.FirstOrDefault(a => a.Name == name)?.I ?? fallback;
        internal void SharedFrom(int first)
        {
            for (int i = first; i < Node.Input.Count; i++)
                if (Has(i) && State(i) != default) throw Unsupported();
        }
        internal void Vector(int i, long width)
        {
            if (Dims(i) is not [var extent] || extent != width || State(i) != default) throw Unsupported();
        }
        internal void SameRows(int i)
        {
            if (!Dims(i).AsSpan().SequenceEqual(Dims(0)) || State(i) != State(0)) throw Unsupported();
        }
        internal void Scalar(int i)
        {
            if (Dims(i) is not ([] or [1]) || State(i) != default) throw Unsupported();
        }
    }
}
