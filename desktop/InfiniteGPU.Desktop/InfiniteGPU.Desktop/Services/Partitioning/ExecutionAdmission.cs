using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Google.Protobuf;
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
    private TensorLayout[]? _outputLimits;

    internal ExecutionAdmission(byte[] model, long memoryBytes, int tensorBytes, CancellationToken token)
    {
        if (memoryBytes <= 0 || tensorBytes <= 0 || model.LongLength * 2 > memoryBytes) throw BudgetExceeded();
        _memoryBytes = memoryBytes;
        _tensorBytes = tensorBytes;
        var envelope = new OnnxEnvelope(true, false, token);
        var parsed = envelope.Read(model);
        CheckGraph(parsed.Graph, token);
        RequiresExtendedCpu = GraphRequirements.Inspect(parsed)?.CpuOnly == true;
        _model = PortableKernels.Lower(parsed, token, RequiresExtendedCpu);
        Images = ImageDecoderPlan.Create(_model, token);
        bool changed = envelope.Normalized || !ReferenceEquals(_model, parsed);
        _size = changed ? _model.CalculateSize() : model.Length;
        if ((long)_size * 2 > memoryBytes) throw BudgetExceeded();
        Executable = changed ? _model.ToByteArray() : model;
        _required = _model.Graph.Input.Select(input => input.Name).ToHashSet(StringComparer.Ordinal);
        _required.ExceptWith(_model.Graph.Initializer.Select(tensor => tensor.Name));
        _required.ExceptWith(_model.Graph.SparseInitializer.Select(sparse => sparse.Values.Name));
    }

    internal byte[] Executable { get; }
    internal bool RequiresExtendedCpu { get; }
    internal ImageDecoderPlan? Images { get; }

    internal long Verify(IReadOnlyList<NamedOnnxValue> inputs, CancellationToken token,
        IReadOnlySet<string>? undecodable = null)
    {
        token.ThrowIfCancellationRequested();
        var feeds = TensorLayout.ReadInputs(inputs);
        if (!_required.SetEquals(feeds.Keys))
            throw new InvalidDataException("A graph input has no corresponding tensor.");
        long total = 0;
        foreach (var feed in feeds.Values)
            if ((total = checked(total + feed.ByteCount)) > _tensorBytes) throw BudgetExceeded();
        // A stream's length alone cannot identify its decoded shape. Check the
        // complete header on every run, even when reusing an existing session.
        Images?.Describe(inputs, feeds, undecodable);
        byte[] signature = Fingerprint(feeds);
        if (_lastShapes != null && signature.AsSpan().SequenceEqual(_lastShapes)) return Peak;
        var graph = new OnnxGraph(_model, feeds, new OnnxWeights(null), token, originalModel: _model);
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
        _outputLimits = Array.ConvertAll(graph.Results, static edge => edge.Layout);
        Peak = peak;
        _lastShapes = signature;
        return peak;
    }

    /// <summary>Check the promised result before it can become another worker's feed.
    /// Keep the admitted interval independent of the model's declared output size.</summary>
    internal void VerifyOutputs(IReadOnlyList<OnnxInferenceOutput> outputs)
    {
        if (_outputLimits == null || outputs.Count != _outputLimits.Length) throw InvalidResult();
        for (int i = 0; i < outputs.Count; ++i)
        {
            var output = outputs[i];
            var port = _model.Graph.Output[i];
            var limit = _outputLimits[i];
            if (port.Name != output.Name || output.Dimensions is not { } actual ||
                actual.Length != limit.Dimensions.Length) throw InvalidResult();
            var dimensions = port.Type.TensorType.Shape?.Dim;
            for (int axis = 0; axis < actual.Length; ++axis)
            {
                if (actual[axis] < limit.LowerDimensions[axis] || actual[axis] > limit.Dimensions[axis])
                    throw InvalidResult();
                if (limit.IsVariable(axis) && dimensions?[axis] is
                    { ValueCase: TensorShapeProto.Types.Dimension.ValueOneofCase.DimValue } fixedSize &&
                    actual[axis] != fixedSize.DimValue) throw InvalidResult();
            }
        }
    }

    private static InvalidDataException InvalidResult() => new("An ONNX result does not match the admitted dimensions.");

    private long Peak { get; set; }
    private static InsufficientMemoryException BudgetExceeded() => new("ONNX tensors exceed this stage's local memory budget.");

    private static byte[] Fingerprint(Dictionary<string, TensorLayout> feeds)
    {
        // Retain a fingerprint, never an input array or a KV cache. Dynamic shape feeds
        // can change the required memory without changing their own type or dimensions.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<int> header = stackalloc int[8];
        Span<double> region = stackalloc double[3];
        foreach (var (name, value) in feeds)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(name);
            header[0] = utf8.Length;
            header[1] = value.ElementType;
            header[2] = value.Dimensions.Length;
            header[3] = value.Integers?.Length ?? -1;
            header[4] = value.Reals?.Length ?? -1;
            header[5] = (value.UniformByteVector ? 1 : 0) | (value.Regions != null ? 2 : 0);
            header[6] = value.EncodedImage?.Width ?? -1;
            header[7] = value.EncodedImage?.Height ?? -1;
            hash.AppendData(MemoryMarshal.AsBytes(header));
            hash.AppendData(utf8);
            hash.AppendData(MemoryMarshal.AsBytes(value.Dimensions.AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(value.Integers.AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(value.Reals.AsSpan()));
            if (value.Regions is { } bounds)
            {
                region[0] = bounds.Width;
                region[1] = bounds.Height;
                region[2] = bounds.Magnitude;
                hash.AppendData(MemoryMarshal.AsBytes(region));
            }
        }
        return hash.GetHashAndReset();
    }

    private void CheckGraph(GraphProto graph, CancellationToken token, bool nested = false)
    {
        if (graph.Output.Count == 0) throw OnnxFields.Malformed();
        foreach (var value in graph.Input) CheckValue(value, nested);
        foreach (var value in graph.Output) CheckValue(value, nested);
        foreach (var value in graph.ValueInfo) CheckValue(value, nested);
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
            if (nested && ImageDecoderPlan.Matches(node)) throw ImageDecoderPlan.Unsupported();
            foreach (var name in node.Input) if (name.Length != 0) CheckName(name);
            foreach (var name in node.Output) if (name.Length != 0) CheckName(name);
            HashSet<string>? names = node.Attribute.Count > 1 ? new(StringComparer.Ordinal) : null;
            foreach (var attr in node.Attribute)
            {
                if (string.IsNullOrEmpty(attr.Name) || attr.Name.Contains('\0') || names?.Add(attr.Name) == false ||
                    attr.RefAttrName.Length > 0) throw OnnxFields.Malformed();
                if (attr.G != null)
                {
                    if (node.OpType is not ("If" or "Loop" or "Scan")) throw Unsupported();
                    CheckGraph(attr.G, token, nested: true);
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
            if (node.OpType is "Loop" or "Scan" && !BoundedIteration.HasBody(node)) throw Unsupported();
            if (node.OpType is "IfThenElse" or "Optional" or "StringConcat" or
                "StringNormalizer" or "StringSplit" or "RegexFullMatch" or "ConcatFromSequence" or
                "SplitToSequence" || node.OpType.StartsWith("Sequence", StringComparison.Ordinal))
                throw Unsupported();
            return;
        }
        // Only enumerated numeric kernels, never an extension, opaque invocation or external I/O.
        if (node.Domain == "ai.onnx.ml" && ShapeInference.EstimatorNames.Contains(node.OpType)) return;
        if (PortableOptimizers.Supports(node.OpType, node.Domain)) return;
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

    private void CheckValue(ValueInfoProto value, bool nested)
    {
        CheckName(value.Name);
        // Expanded ONNX functions may leave lexical ports untyped. The nested
        // planner must derive these from the parent and from the actual operators.
        if (nested && value.Type == null) return;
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
        CheckName(sparse.Values.Name);
        if (SparseTensorData.Measure(sparse).Bytes > _memoryBytes) throw BudgetExceeded();
    }

    private static NotSupportedException Unsupported() => new("This operator or declaration is unsupported on shared inference workers.");
}
