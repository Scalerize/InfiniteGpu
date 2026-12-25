using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

public sealed record CompiledOnnxStage(
    int Index,
    byte[] ModelBytes,
    IReadOnlyList<string> InputNames,
    IReadOnlyList<string> OutputNames,
    IReadOnlyList<int> PredecessorIndices,
    long EstimatedMemoryBytes,
    bool IsTerminal)
{
    /// <summary>Activation bytes received from earlier stages, counted once per tensor.</summary>
    public long TransferBytes { get; init; }
    public IReadOnlyList<string> FinalOutputNames => IsTerminal ? OutputNames : Array.Empty<string>();
}

public sealed class OnnxModelCompilerService(OnnxParsingService parsingService, OnnxPartitionerService partitioner)
{
    public IReadOnlyList<CompiledOnnxStage> Compile(
        byte[] modelBytes, IReadOnlyList<NamedOnnxValue> inputs, long targetStageMemoryBytes) =>
        Compile(modelBytes, inputs, targetStageMemoryBytes, 0);

    public IReadOnlyList<CompiledOnnxStage> Compile(
        byte[] modelBytes, IReadOnlyList<NamedOnnxValue> inputs, long targetStageMemoryBytes,
        int requestedStageCount, CancellationToken cancellationToken = default, int microBatchCount = 1)
    {
        var stages = new List<CompiledOnnxStage>();
        long totalBytes = 0;
        foreach (var stage in CompileStages(modelBytes, inputs, targetStageMemoryBytes, requestedStageCount, cancellationToken, microBatchCount))
        {
            totalBytes += stage.ModelBytes.LongLength;
            if (totalBytes > Array.MaxLength)
                throw new NotSupportedException("Use CompileStages to stream large ONNX partitions.");
            stages.Add(stage);
        }
        return stages;
    }

    /// <summary>Consume in order and release each stage after upload. Zero stages means automatic placement.</summary>
    public IEnumerable<CompiledOnnxStage> CompileStages(
        byte[] modelBytes, IReadOnlyList<NamedOnnxValue> inputs, long targetStageMemoryBytes,
        int requestedStageCount = 0, CancellationToken cancellationToken = default, int microBatchCount = 1,
        IReadOnlyList<StageCapacityDto>? capacities = null) =>
        CompilePackageStages(modelBytes, inputs, targetStageMemoryBytes, null, requestedStageCount, cancellationToken,
            microBatchCount, capacities);

    /// <summary>
    /// The caller explicitly supplies seekable weight streams by relative package name and retains ownership.
    /// They must remain unchanged and exclusively available for the duration of enumeration.
    /// </summary>
    public IEnumerable<CompiledOnnxStage> CompilePackageStages(
        byte[] modelBytes, IReadOnlyList<NamedOnnxValue> inputs, long targetStageMemoryBytes,
        IReadOnlyDictionary<string, Stream>? streams, int requestedStageCount = 0,
        CancellationToken cancellationToken = default, int microBatchCount = 1,
        IReadOnlyList<StageCapacityDto>? capacities = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budget = new StageBudget(targetStageMemoryBytes, capacities);
        var model = parsingService.ReadForCompilation(modelBytes, streams != null, cancellationToken);
        var plan = partitioner.Plan(model, TensorLayout.ReadInputs(inputs), budget,
            requestedStageCount, new OnnxWeights(streams), modelBytes.LongLength, cancellationToken, microBatchCount);

        foreach (var part in plan.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes = plan.ReuseSource
                ? modelBytes
                : parsingService.Serialize(OnnxParsingService.CreateView(part, cancellationToken));
            if ((!plan.ReuseSource && bytes.LongLength != part.SerializedBytes) ||
                budget.Eligible(part.EstimatedMemoryBytes, bytes.LongLength) == 0)
                throw new InvalidOperationException("Compiled stage disagrees with its admission plan.");
            yield return new CompiledOnnxStage(part.Id, bytes, part.InputNames, part.OutputNames,
                part.PreviousNodes.Select(n => n.Id).ToArray(), part.EstimatedMemoryBytes, part.NextNodes.Count == 0)
                { TransferBytes = part.TransferBytes };
        }
    }
}
