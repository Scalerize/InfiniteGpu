using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Shared.Services;

public static class ExecutionPlanValidator
{
    public static void Validate(ExecutionPlanSubmissionDto submission, InferenceOptions? limits = null)
    {
        ArgumentNullException.ThrowIfNull(submission);
        if (submission.TaskId == Guid.Empty || submission.CompilerSubtaskId == Guid.Empty)
            throw new ArgumentException("Task and compiler IDs are required.");
        if (!PlanGraph.IsDigest(submission.SourceModelSha256)) throw new ArgumentException("Invalid source SHA-256.");
        limits ??= new InferenceOptions();
        if (submission.Stages is not { Count: >= 1 } || submission.Stages.Count > limits.MaxStages ||
            submission.MicroBatchCount < 1 || submission.MicroBatchCount > limits.MaxMicroBatches ||
            (long)submission.Stages.Count * submission.MicroBatchCount > limits.MaxStageRuns)
            throw new ArgumentException("Partition count exceeds the execution limit.");

        if (submission.SliceInputNames is { } names)
        {
            ValidateNames(names);
            if (names.Count == 0 || submission.MicroBatchCount == 1)
                throw new ArgumentException("A slice selector requires named inputs and multiple microbatches.");
        }

        Span<bool> present = stackalloc bool[submission.Stages.Count];
        Span<bool> hasChild = stackalloc bool[submission.Stages.Count];
        present.Clear();
        hasChild.Clear();
        foreach (var stage in submission.Stages)
        {
            if (stage == null || (uint)stage.Index >= present.Length || present[stage.Index] ||
                stage.ModelSizeBytes is < 1 or > int.MaxValue || !PlanGraph.IsDigest(stage.ModelSha256) ||
                stage.ModelBlobUri is not { Length: > 0 and <= 2048 } ||
                stage.EstimatedPeakMemoryBytes is < 0 or > 1L << 50)
                throw new ArgumentException("Stage indices and artifacts must be valid.");
            present[stage.Index] = true;
            if (stage.PredecessorIndices is not { Count: < 256 } parents || parents.Distinct().Count() != parents.Count)
                throw new ArgumentException("Invalid or repeated dependency.");
            foreach (int i in parents)
            {
                if ((uint)i >= stage.Index) throw new ArgumentException("Stages must be in topological order.");
                hasChild[i] = true;
            }
            ValidateNames(stage.InputNames);
            ValidateNames(stage.OutputNames);
            if (!stage.IsTerminal && !TensorFileResult.FitsActivations(stage.OutputNames))
                throw new ArgumentException("Intermediate tensor references exceed the result message limit.");
        }
        foreach (var stage in submission.Stages)
        {
            if (stage.IsTerminal != (stage.Index == present.Length - 1) || stage.IsTerminal == hasChild[stage.Index])
                throw new ArgumentException("A single terminal stage must collect every branch.");
        }
    }

    private static void ValidateNames(IReadOnlyList<string>? names)
    {
        if (names is not { Count: <= StagePorts.MaximumCount } || names.Any(n => !ArtifactReference.ValidName(n)) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Count)
            throw new ArgumentException("Invalid or duplicate tensor name.");
    }
}
