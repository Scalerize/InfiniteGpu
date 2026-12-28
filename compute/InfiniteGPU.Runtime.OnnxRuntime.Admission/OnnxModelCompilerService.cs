using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

public sealed record CompiledOnnxStage(
    int Index,
    byte[] ModelBytes,
    IReadOnlyList<string> InputNames,
    IReadOnlyList<string> OutputNames,
    IReadOnlyList<int> PredecessorIndices,
    long EstimatedMemoryBytes,
    bool IsTerminal)
{
    public GraphWorkloadDto? Work { get; init; }
    /// <summary>Activation bytes received from earlier stages, counted once per tensor.</summary>
    public long TransferBytes { get; init; }
    internal long MaterializedBytes { get; init; }
    internal int? ProgramIndex { get; init; }
    internal int MicroBatchCount { get; init; } = 1;
    internal string[]? SliceInputNames { get; init; }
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
        IReadOnlyList<StageCapacityDto>? capacities = null) =>
        CompileSource(modelBytes, inputs, targetStageMemoryBytes, streams, requestedStageCount,
            cancellationToken, microBatchCount, capacities, null);

    internal IEnumerable<CompiledOnnxStage> CompileSource(
        byte[] modelBytes, IReadOnlyList<NamedOnnxValue> inputs, long targetStageMemoryBytes,
        IReadOnlyDictionary<string, Stream>? streams, int requestedStageCount,
        CancellationToken cancellationToken, int microBatchCount,
        IReadOnlyList<StageCapacityDto>? capacities, OnnxCompilationDto? compilation,
        IReadOnlyDictionary<string, long>? pinned = null, bool tensorParallel = false, bool canReplicateInputs = false,
        CapturedSgdDto? gradients = null, bool allowIterationReuse = false, StageLimits? limits = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budget = new StageBudget(targetStageMemoryBytes, capacities, compilation, limits)
        {
            Gradients = gradients,
            AllowIterationReuse = allowIterationReuse && gradients == null && !tensorParallel
        };
        var model = parsingService.ReadForCompilation(modelBytes, streams != null || pinned != null, cancellationToken,
            out bool normalized);
        var plan = partitioner.Plan(model, ImageDecoderPlan.ReadInputs(model, inputs, cancellationToken), budget,
            requestedStageCount, new OnnxWeights(streams, pinned), normalized ? 0 : modelBytes.LongLength,
            cancellationToken, microBatchCount,
            tensorParallel, canReplicateInputs);

        int repetitions = compilation is { CanChooseBatches: true } ? plan.MicroBatchCount : 1;
        if (pinned != null && (compilation?.Package == null ||
            plan.Nodes.Sum(p => p.SerializedBytes) > compilation.MaxTransferBytes / repetitions))
            throw new InvalidDataException("ONNX transfers exceed the package limit.");
        byte[]? body = null;
        GraphWorkloadDto? bodyWork = null;
        foreach (var part in plan.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes = part.ProgramIndex switch
            {
                null => plan.ReuseSource ? modelBytes : parsingService.Serialize(OnnxParsingService.CreateView(part, cancellationToken)),
                1 when body != null => body,
                _ => throw new InvalidOperationException("Missing iteration program.")
            };
            var work = gradients != null ? null : part.ProgramIndex == 1 ? bodyWork : GraphArithmetic.Describe(part);
            if (part.Id == 1 && plan.Nodes.Count > 2 && plan.Nodes[2].ProgramIndex == 1)
            {
                body = bytes;
                bodyWork = work;
            }
            long size = pinned == null ? bytes.LongLength : part.SerializedBytes;
            if ((!plan.ReuseSource && size != part.SerializedBytes) ||
                budget.Eligible(part.EstimatedMemoryBytes, size, terminal: part.NextNodes.Count == 0) == 0)
                throw new InvalidOperationException("Compiled stage disagrees with its admission plan.");
            yield return new CompiledOnnxStage(part.Id, bytes, part.InputNames, part.OutputNames,
                part.PreviousNodes.Select(n => n.Id).ToArray(), part.EstimatedMemoryBytes, part.NextNodes.Count == 0)
            {
                TransferBytes = part.TransferBytes, MaterializedBytes = size,
                Work = work,
                ProgramIndex = part.ProgramIndex,
                MicroBatchCount = plan.MicroBatchCount, SliceInputNames = plan.SliceInputNames
            };
        }
    }
}
