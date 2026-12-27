using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using InfiniteGPU.Contracts.Models;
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
    internal int? ProgramIndex { get; init; }
    internal long SerializedBytes { get; init; }
    internal List<string> WeightNames { get; } = new();
}

public class PartitionGraph
{
    internal int MicroBatchCount { get; set; } = 1;
    internal string[]? SliceInputNames { get; set; }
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
    public InputPartition? PartitionInput(ModelProto model, List<NamedOnnxValue> inputs, long memoryThresholdBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(model);
        memoryThresholdBytes = new StageBudget(memoryThresholdBytes).Ceiling;
        if (inputs is null || inputs.Count == 0) return null;
        var feeds = ImageDecoderPlan.ReadInputs(model, inputs, default);
        if (_size.Estimate(model, feeds) <= memoryThresholdBytes) return null;
        MicroBatches.InputSet batch;
        try
        {
            var graph = new OnnxGraph(model, feeds, new OnnxWeights(null), default);
            batch = MicroBatches.Inspect(graph, feeds, canReplicate: false);
        }
        catch (NotSupportedException) { return null; }

        int low = 2, high = (int)Math.Min(batch.Samples, MicroBatches.Maximum), count = 0;
        long estimate = 0;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            long bytes;
            try
            {
                var (graph, _) = batch.Partition(middle, default);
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
            InputName = model.Graph.Input.First(i => feeds.ContainsKey(i.Name)).Name, DimensionIndex = 0, DimensionParam = batch.Symbol,
            PartitionCount = count, MemoryPerPartition = estimate
        };
    }

    public PartitionGraph PartitionModel(ModelProto model, List<NamedOnnxValue> inputs, long availableMemoryBytes = 0) =>
        PartitionModel(model, inputs, availableMemoryBytes, 0);

    public PartitionGraph PartitionModel(ModelProto model, IReadOnlyList<NamedOnnxValue> inputs, long availableMemoryBytes,
        int requestedStageCount, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        return Plan(model, ImageDecoderPlan.ReadInputs(model, inputs, cancellationToken), new StageBudget(availableMemoryBytes), requestedStageCount,
            new OnnxWeights(null), model.CalculateSize(), cancellationToken);
    }

    internal PartitionGraph Plan(ModelProto model, IReadOnlyDictionary<string, TensorLayout> inputs,
        StageBudget budget, int requestedStageCount, OnnxWeights weights, long sourceBytes, CancellationToken token,
        int microBatchCount = 1, bool tensorParallel = false, bool canReplicateInputs = false)
    {
        if (requestedStageCount is < 0 or > StagePlanner.MaxStages)
            throw new ArgumentOutOfRangeException(nameof(requestedStageCount));
        OnnxGraph graph;
        try { graph = new OnnxGraph(model, inputs, weights, token); }
        catch (ArgumentException error) when (microBatchCount > 1)
        {
            // A fixed slice can match the partial layout by coincidence while
            // violating the full batch's symbolic shape. Never emit that plan.
            throw new NotSupportedException("The graph does not preserve the full batch shape.", error);
        }
        MicroBatches.InputSet? batch = null;
        if (microBatchCount != 1)
        {
            batch = MicroBatches.Inspect(graph, inputs, canReplicateInputs, budget.Gradients, token);
            if (budget.Gradients != null && budget.MaxGradientContributionBytes is { } maximum &&
                SgdMicroBatchDto.WireBytes(graph.Results.Sum(edge => edge.Layout.ByteCount)) > maximum)
                throw new NotSupportedException("The aggregated gradients exceed the transfer limit for one micro-batch.");
            (graph, inputs) = batch.Partition(microBatchCount, token);
        }
        var plan = Fit(graph, inputs, budget, requestedStageCount, sourceBytes, token, microBatchCount, tensorParallel);
        if (requestedStageCount == 0 && !tensorParallel && microBatchCount == 1 && budget.MaxAutoMicroBatches > 1)
            plan = new AutomaticBatches(graph, inputs, budget, token, canReplicateInputs).Select(plan, sourceBytes);
        else if (plan != null)
        {
            plan.MicroBatchCount = microBatchCount;
            plan.SliceInputNames = batch?.SliceInputNames;
        }
        return plan ?? throw new StagePlanner(graph, budget, requestedStageCount, token).NoPlan();
    }

    internal static PartitionGraph? Fit(OnnxGraph graph, IReadOnlyDictionary<string, TensorLayout> inputs,
        StageBudget budget, int requestedStageCount, long sourceBytes, CancellationToken token, int microBatchCount,
        bool tensorParallel)
    {
        if (tensorParallel)
            return new ProjectionPlanner(graph, budget, requestedStageCount == 0 ? 2 : requestedStageCount, token)
                .PlanTensorBranches(inputs, microBatchCount);
        var portable = ProjectionPlanner.PortableAttention(graph, inputs, budget, microBatchCount, token);
        var planner = new StagePlanner(portable, budget, requestedStageCount, token);
        var layers = planner.TryPlan(sourceBytes);
        int terminal = portable.Results[0].Producer;
        if (budget.AllowIterationReuse && (layers == null || terminal >= 0 &&
            portable.Nodes[terminal].Work >= portable.TotalWork / 2) &&
            planner.TryIterationGroups(inputs, microBatchCount) is { } intervals)
            return intervals;
        if (layers != null && (requestedStageCount != 0 || budget.Count == 1 ||
            layers.Nodes.Count == 1 && !budget.CompareWholeAndBranches))
            return layers;
        var projections = new ProjectionPlanner(graph, budget, requestedStageCount, token);
        return layers == null
            ? projections.TryPlan(inputs, microBatchCount)
            : projections.Optimize(layers, inputs, microBatchCount);
    }
}
