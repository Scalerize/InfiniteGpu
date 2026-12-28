using System;
using System.Collections.Generic;
using System.Linq;
using Google.Protobuf.Collections;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

public class OnnxSizeService
{
    internal IRuntimeKernels? Target { get; }

    public OnnxSizeService() { }

    public OnnxSizeService(IRuntimeKernels target) => Target = target ?? throw new ArgumentNullException(nameof(target));

    public long CalculateModelMemorySize(ModelProto model, Dictionary<string, int[]> inputDimensions) =>
        Estimate(model, FromDimensions(inputDimensions));

    internal long Estimate(ModelProto model, IReadOnlyDictionary<string, TensorLayout> inputs)
    {
        return EstimatePeak(new OnnxGraph(model, inputs, new OnnxWeights(null), default, target: Target));
    }

    internal static long EstimatePeak(OnnxGraph analysis)
    {
        var window = new StageWindow(analysis);
        window.Measure(0, analysis.Nodes.Length);
        window.IncludeOriginalFeeds();
        return window.RequiredFor(analysis.Model.CalculateSize());
    }

    public Dictionary<string, long> BuildCompleteTensorMemoryMap(GraphProto graph, Dictionary<string, int[]> inputDimensions)
    {
        var model = new ModelProto { IrVersion = 9, Graph = graph };
        var analysis = new OnnxGraph(model, FromDimensions(inputDimensions), new OnnxWeights(null), default, target: Target);
        return analysis.Values.ToDictionary(t => t.Name, t => t.Bytes, StringComparer.Ordinal);
    }

    private static Dictionary<string, TensorLayout> FromDimensions(Dictionary<string, int[]> dimensions) =>
        dimensions.ToDictionary(pair => pair.Key,
            pair => new TensorLayout(0, Array.ConvertAll(pair.Value, static d => (long)d)), StringComparer.Ordinal);

    public long CalculateInputTensorSize(ValueInfoProto input, Dictionary<string, int[]> inputDimensions)
    {
        if (inputDimensions.TryGetValue(input.Name, out var dimensions))
        {
            var layout = new TensorLayout(input.Type.TensorType.ElemType, Array.ConvertAll(dimensions, static d => (long)d));
            TensorLayout.Bind(input, layout, new Dictionary<string, long>(StringComparer.Ordinal));
            return layout.ByteCount;
        }
        return EstimateTensorSize(input, inputDimensions);
    }

    public long CalculateTensorMemorySize(TensorProto tensor) =>
        TensorLayout.Bytes(tensor.DataType, CalculateElementCount(tensor.Dims));

    public long CalculateElementCount(RepeatedField<long> dims) => TensorLayout.Elements(dims);
    public int GetBytesPerElement(int dataType) => (int)TensorLayout.Bytes(dataType, 1);

    // Compatibility helpers for callers without a full model. They never assign a fictitious
    // value of 1 to an unresolved symbol. Planning itself binds the actual model symbols.
    public long[]? ResolveShapeDimensions(TensorShapeProto shape, Dictionary<string, int[]> inputDimensions)
    {
        if (shape is null) return null;
        var sizes = new long[shape.Dim.Count];
        for (int i = 0; i < sizes.Length; i++)
            sizes[i] = shape.Dim[i].ValueCase == Dimension.ValueOneofCase.DimValue
                ? shape.Dim[i].DimValue
                : TryResolveDynamicDimensionFromInputs(shape.Dim[i].DimParam, i, inputDimensions);
        return sizes;
    }

    public long EstimateTensorSize(ValueInfoProto valueInfo, Dictionary<string, int[]> inputDimensions)
    {
        var tensor = valueInfo.Type?.TensorType ?? throw new NotSupportedException("Only dense tensors have a fixed footprint.");
        var sizes = ResolveShapeDimensions(tensor.Shape, inputDimensions) ?? throw new ArgumentException("Cannot resolve tensor rank.");
        return TensorLayout.Bytes(tensor.ElemType, TensorLayout.Elements(sizes));
    }

    public long TryResolveDynamicDimensionFromInputs(string dimParam, int dimIndex, Dictionary<string, int[]> inputDimensions)
    {
        if (inputDimensions.TryGetValue(dimParam, out var values) && (uint)dimIndex < (uint)values.Length)
            return values[dimIndex];
        throw new ArgumentException("A symbolic dimension requires an explicit shape binding.");
    }

    public long TryResolveDynamicDimension(string dimParam, Dictionary<string, int[]> inputDimensions) =>
        TryResolveDynamicDimensionFromInputs(dimParam, 0, inputDimensions);

    public long EstimateNodeOutputSize(NodeProto node, Dictionary<string, long[]> shapeMap,
        Dictionary<string, long> memoryMap, Dictionary<string, int[]> inputDimensions)
    {
        if (node.Output.All(name => string.IsNullOrEmpty(name) || memoryMap.ContainsKey(name)))
            return CalculateNodeMemory(node, memoryMap);
        throw new NotSupportedException("Use BuildCompleteTensorMemoryMap to infer typed outputs from the original ONNX graph.");
    }

    public long CalculateNodeMemory(NodeProto node, Dictionary<string, long> tensorMemorySizes)
    {
        long total = 0;
        foreach (var output in node.Output)
            if (output.Length != 0) total = checked(total + tensorMemorySizes[output]);
        return total;
    }
}
