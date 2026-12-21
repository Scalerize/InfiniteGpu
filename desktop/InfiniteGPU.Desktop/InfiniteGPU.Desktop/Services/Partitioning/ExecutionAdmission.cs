using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>One immutable graph per worker. Revalidate when any shape-relevant feed changes.</summary>
internal sealed class ExecutionAdmission
{
    private readonly ModelProto _model;
    private readonly int _size;
    private readonly long _memoryBytes;
    private readonly int _tensorBytes;
    private readonly HashSet<string> _required;
    private byte[]? _lastShapes;

    internal ExecutionAdmission(byte[] model, long memoryBytes, int tensorBytes, CancellationToken token)
    {
        if (memoryBytes <= 0 || tensorBytes <= 0 || model.LongLength * 2 > memoryBytes) throw BudgetExceeded();
        _size = model.Length;
        _memoryBytes = memoryBytes;
        _tensorBytes = tensorBytes;
        _model = new OnnxEnvelope(true, false, token).Read(model);
        CheckGraph(_model.Graph, token);
        _required = _model.Graph.Input.Select(input => input.Name).ToHashSet(StringComparer.Ordinal);
        _required.ExceptWith(_model.Graph.Initializer.Select(tensor => tensor.Name));
        _required.ExceptWith(_model.Graph.SparseInitializer.Select(sparse => sparse.Values.Name));
    }

    internal long Verify(IReadOnlyList<NamedOnnxValue> inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var feeds = TensorLayout.ReadInputs(inputs);
        if (!_required.SetEquals(feeds.Keys))
            throw new InvalidDataException("A graph input has no corresponding tensor.");
        long total = 0;
        foreach (var feed in feeds.Values)
            if ((total = checked(total + feed.ByteCount)) > _tensorBytes) throw BudgetExceeded();
        byte[] signature = Fingerprint(feeds);
        if (_lastShapes != null && signature.AsSpan().SequenceEqual(_lastShapes)) return Peak;
        var graph = new OnnxGraph(_model, feeds, new OnnxWeights(null), token);
        foreach (var edge in graph.Values)
        {
            if (edge.Bytes > _memoryBytes) throw BudgetExceeded();
        }
        total = 0;
        foreach (var output in graph.Results)
            if ((total = checked(total + output.Bytes)) > _tensorBytes) throw BudgetExceeded();
        var window = new StageWindow(graph);
        window.Measure(0, graph.Nodes.Length);
        window.IncludeOriginalFeeds();
        long peak = window.RequiredFor(_size);
        if (peak > _memoryBytes) throw BudgetExceeded();
        Peak = peak;
        _lastShapes = signature;
        return peak;
    }

    private long Peak { get; set; }
    private static InsufficientMemoryException BudgetExceeded() => new("ONNX tensors exceed this stage's local memory budget.");

    private static byte[] Fingerprint(Dictionary<string, TensorLayout> feeds)
    {
        // Retain a fingerprint, never an input array or a KV cache. Dynamic shape feeds
        // can change the required memory without changing their own type or dimensions.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<int> header = stackalloc int[5];
        foreach (var (name, value) in feeds)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(name);
            header[0] = utf8.Length;
            header[1] = value.ElementType;
            header[2] = value.Dimensions.Length;
            header[3] = value.Integers?.Length ?? -1;
            header[4] = value.Reals?.Length ?? -1;
            hash.AppendData(MemoryMarshal.AsBytes(header));
            hash.AppendData(utf8);
            hash.AppendData(MemoryMarshal.AsBytes(value.Dimensions.AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(value.Integers.AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(value.Reals.AsSpan()));
        }
        return hash.GetHashAndReset();
    }

    private void CheckGraph(GraphProto graph, CancellationToken token)
    {
        if (graph.Output.Count == 0) throw OnnxFields.Malformed();
        foreach (var value in graph.Input) CheckValue(value);
        foreach (var value in graph.Output) CheckValue(value);
        foreach (var value in graph.ValueInfo) CheckValue(value);
        foreach (var initializer in graph.Initializer)
        {
            CheckName(initializer.Name);
            CheckWeight(initializer);
        }
        foreach (var sparse in graph.SparseInitializer) CheckSparse(sparse);
        foreach (var node in graph.Node)
        {
            token.ThrowIfCancellationRequested();
            CheckOperator(node);
            foreach (var name in node.Input) if (name.Length != 0) CheckName(name);
            foreach (var name in node.Output) if (name.Length != 0) CheckName(name);
            HashSet<string>? names = node.Attribute.Count > 1 ? new(StringComparer.Ordinal) : null;
            foreach (var attr in node.Attribute)
            {
                if (string.IsNullOrEmpty(attr.Name) || attr.Name.Contains('\0') || names?.Add(attr.Name) == false ||
                    attr.RefAttrName.Length > 0) throw OnnxFields.Malformed();
                if (attr.G != null)
                {
                    if (node.OpType != "If") throw Unsupported();
                    CheckGraph(attr.G, token);
                }
                if (attr.Graphs.Count != 0 || attr.SparseTensor != null || attr.SparseTensors.Count != 0)
                    throw Unsupported();
                if (attr.T != null) CheckWeight(attr.T);
                foreach (var tensor in attr.Tensors) CheckWeight(tensor);
            }
        }
    }

    internal static void CheckOperator(NodeProto node)
    {
        if (node.Output.Count == 0 || node.OpType is { Length: 0 or > 128 }) throw Unsupported();
        foreach (var c in node.OpType)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') throw Unsupported();
        if (node.Domain is "" or "ai.onnx")
        {
            if (node.OpType is "Loop" or "Scan" or "IfThenElse" or "Optional" or "StringConcat" or
                "StringNormalizer" or "StringSplit" or "RegexFullMatch" or "ConcatFromSequence" or
                "SplitToSequence" || node.OpType.StartsWith("Sequence", StringComparison.Ordinal))
                throw Unsupported();
            return;
        }
        // Only enumerated numeric kernels, never an extension, opaque invocation or external I/O.
        if (node.Domain == "com.microsoft" && node.OpType is
            "Attention" or "MultiHeadAttention" or "GroupQueryAttention" or "EmbedLayerNormalization" or
            "Gelu" or "BiasGelu" or "FastGelu" or "BiasSoftmax" or "LayerNormalization" or
            "SkipLayerNormalization" or "SkipSimplifiedLayerNormalization" or "SimplifiedLayerNormalization" or
            "RotaryEmbedding" or "DynamicQuantizeMatMul" or "MatMulIntegerToFloat" or "MatMulNBits" or
            "FusedMatMul" or "FusedConv" or "FusedGemm" or "QAttention" or "QLinearAdd" or
            "QLinearMul" or "QLinearAveragePool" or "QLinearGlobalAveragePool" or "QLinearSoftmax")
            return;
        throw Unsupported();
    }

    private static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('\0') || Encoding.UTF8.GetByteCount(name) > OnnxEnvelope.MaxNameBytes)
            throw OnnxFields.Malformed();
    }

    private void CheckValue(ValueInfoProto value)
    {
        CheckName(value.Name);
        var tensor = value.Type?.TensorType ?? throw Unsupported();
        if (tensor.Shape == null) return;
        long product = 1;
        foreach (var dim in tensor.Shape.Dim)
        {
            if (dim.ValueCase != TensorShapeProto.Types.Dimension.ValueOneofCase.DimValue) continue;
            if (dim.DimValue is < 0 or > int.MaxValue) throw OnnxFields.Malformed();
            product = checked(product * Math.Max(1L, dim.DimValue));
        }
        if (TensorLayout.Bytes(tensor.ElemType, product) > _memoryBytes) throw BudgetExceeded();
    }

    private void CheckWeight(TensorProto tensor)
    {
        if (OnnxWeights.Inline(tensor).ByteCount > _memoryBytes) throw BudgetExceeded();
    }

    private void CheckSparse(SparseTensorProto sparse)
    {
        if (sparse.Values == null || sparse.Indices == null) throw OnnxFields.Malformed();
        CheckName(sparse.Values.Name);
        var values = OnnxWeights.Inline(sparse.Values);
        var indices = OnnxWeights.Inline(sparse.Indices);
        var dense = new TensorLayout(values.ElementType, sparse.Dims.ToArray());
        if (values.Dimensions is not [long count] || indices.ElementType != 7 ||
            indices.Dimensions.Length is < 1 or > 2 || indices.Dimensions[0] != count ||
            indices.Dimensions.Length == 2 && indices.Dimensions[1] != dense.Dimensions.Length ||
            count > TensorLayout.Elements(dense.Dimensions)) throw OnnxFields.Malformed();
        if (dense.ByteCount > _memoryBytes) throw BudgetExceeded();
    }

    private static NotSupportedException Unsupported() => new("This operator or declaration is unsupported on shared inference workers.");
}
