using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using global::Onnx;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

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
            var graph = new OnnxGraph(model, feeds, new OnnxWeights(null), default, target: _size.Target);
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
        int microBatchCount = 1, bool tensorParallel = false, bool canReplicateInputs = false) =>
        GraphPlanner.Plan(model, inputs, budget, requestedStageCount, weights, sourceBytes, token,
            microBatchCount, tensorParallel, canReplicateInputs, _size.Target);
}
