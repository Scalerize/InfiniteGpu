using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

public class PartitionNode
{
    public int Id { get; set; }
    public List<string> InputNames { get; set; } = new();
    public List<string> OutputNames { get; set; } = new();
    public long EstimatedMemoryBytes { get; set; }
    public long TransferBytes { get; internal set; }
    public List<PartitionNode> PreviousNodes { get; set; } = new();
    public List<PartitionNode> NextNodes { get; set; } = new();
    /// <summary>Source indices in executable order. Immutable weight preparation may move closer to its consumer.</summary>
    public List<int> NodeIndices { get; set; } = new();
    public int ExecutionLevel { get; set; }
    /// <summary>Inclusive and exclusive offsets in the planned topological order.</summary>
    public int StartNodeIndex { get; set; }
    public int EndNodeIndex { get; set; }
    internal OnnxGraph? Analysis { get; init; }
    internal long SerializedBytes { get; init; }
    internal List<string> WeightNames { get; } = new();
}

public class PartitionGraph
{
    public List<PartitionNode> Nodes { get; set; } = new();
    public List<PartitionNode> RootNodes { get; set; } = new();
    public List<PartitionNode> LeafNodes { get; set; } = new();
    public Dictionary<int, List<PartitionNode>> ExecutionLevels { get; set; } = new();
    public int MaxParallelism { get; set; }
    public bool IsPartitioned { get; set; }
    public long TotalModelMemoryBytes { get; set; }
    internal bool ReuseSource { get; init; }
}

public class OnnxPartitionerService
{
    private const long DefaultMemoryBytes = 3L * 1024 * 1024 * 1024;
    private readonly OnnxSizeService _size;

    public OnnxPartitionerService(OnnxParsingService parsingService, OnnxSizeService sizeService)
    {
        ArgumentNullException.ThrowIfNull(parsingService);
        _size = sizeService ?? throw new ArgumentNullException(nameof(sizeService));
    }

    public class InputPartition
    {
        public required string InputName { get; set; }
        public int DimensionIndex { get; set; }
        public required string DimensionParam { get; set; }
        public int PartitionCount { get; set; }
        public long MemoryPerPartition { get; set; }
    }

    /// <summary>Only suggest a split if the largest micro-batch including all fixed weights fits.</summary>
    public InputPartition? PartitionInput(ModelProto model, List<NamedOnnxValue> inputs, long memoryThresholdBytes = DefaultMemoryBytes)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryThresholdBytes);
        if (inputs is null || inputs.Count == 0) return null;
        var feeds = TensorLayout.ReadInputs(inputs);
        if (_size.Estimate(model, feeds) <= memoryThresholdBytes) return null;
        var first = model.Graph.Input.FirstOrDefault(x => feeds.ContainsKey(x.Name));
        if (first?.Type?.TensorType?.Shape?.Dim.Count is not > 0) return null;
        string batch = first.Type.TensorType.Shape.Dim[0].DimParam;
        if (batch.Length == 0) return null;
        int n = checked((int)feeds[first.Name].Dimensions[0]);
        if (n <= 1 || model.Graph.Input.Any(x => feeds.ContainsKey(x.Name) &&
            (x.Type.TensorType.Shape?.Dim.Count is not > 0 || x.Type.TensorType.Shape.Dim[0].DimParam != batch)))
            return null;

        int low = 2, high = Math.Min(n, MicroBatches.Maximum), count = 0;
        long estimate = 0;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            long bytes;
            try
            {
                var scaled = MicroBatches.Largest(model, feeds, middle);
                var graph = new OnnxGraph(model, scaled, new OnnxWeights(null), default);
                MicroBatches.Validate(graph, scaled.First().Value.Dimensions[0]);
                bytes = OnnxSizeService.EstimatePeak(graph);
            }
            catch (NotSupportedException) { return null; }
            if (bytes <= memoryThresholdBytes)
            {
                count = middle;
                estimate = bytes;
                high = middle - 1;
            }
            else low = middle + 1;
        }
        return count == 0 ? null : new InputPartition
        {
            InputName = first.Name, DimensionIndex = 0, DimensionParam = batch,
            PartitionCount = count, MemoryPerPartition = estimate
        };
    }

    public PartitionGraph PartitionModel(ModelProto model, List<NamedOnnxValue> inputs, long availableMemoryBytes = DefaultMemoryBytes) =>
        PartitionModel(model, inputs, availableMemoryBytes, 0);

    public PartitionGraph PartitionModel(ModelProto model, IReadOnlyList<NamedOnnxValue> inputs, long availableMemoryBytes,
        int requestedStageCount, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        return Plan(model, TensorLayout.ReadInputs(inputs), availableMemoryBytes, requestedStageCount,
            new OnnxWeights(null), model.CalculateSize(), cancellationToken);
    }

    internal PartitionGraph Plan(ModelProto model, IReadOnlyDictionary<string, TensorLayout> inputs,
        long availableMemoryBytes, int requestedStageCount, OnnxWeights weights, long sourceBytes, CancellationToken token,
        int microBatchCount = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(availableMemoryBytes);
        if (requestedStageCount is < 0 or > StagePlanner.MaxStages)
            throw new ArgumentOutOfRangeException(nameof(requestedStageCount));
        if (microBatchCount != 1) inputs = MicroBatches.Largest(model, inputs, microBatchCount);
        var graph = new OnnxGraph(model, inputs, weights, token);
        if (microBatchCount > 1) MicroBatches.Validate(graph, inputs.First().Value.Dimensions[0]);
        return new StagePlanner(graph, availableMemoryBytes, requestedStageCount, token).Plan(sourceBytes);
    }
}
