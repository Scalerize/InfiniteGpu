using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Desktop.Services.Training;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Desktop.Services;

public sealed partial class BackgroundWorkService
{
    private static bool IsBackwardStage(SubtaskDto subtask)
    {
        if (subtask.ExecutionSpec is not { RunMode: "training-stage" or "training-step" } stage) return false;
        bool terminal = stage.RunMode == "training-step";
        if (subtask.TaskType != TaskType.Train || stage.Partition?.IsTerminal != terminal ||
            stage.Shard is not { Count: >= 1 and <= MicroBatches.Maximum, Index: >= 0 } shard ||
            shard.Index >= shard.Count || stage.SliceInputs && (shard.Count == 1 || stage.SliceInputNames.Count == 0) ||
            terminal && (shard.Index != shard.Count - 1 || (shard.Count > 1) != (stage.SgdBatch != null)) ||
            stage.SgdBatch != null && (shard.Count == 1 || terminal != (shard.Index == shard.Count - 1)) ||
            string.IsNullOrWhiteSpace(stage.OnnxModelUrl) || !TrainingShardPlanner.IsDigest(stage.ExpectedModelSha256) ||
            terminal != (stage.CapturedSgd != null))
            throw new InvalidDataException("A backward stage requires a pinned graph and the assigned optimizer role.");
        return true;
    }

    private static (CapturedSgdDto Capture, TrainingRoundDto Round, decimal Rate) RequireGradientProgram(
        SubtaskDto subtask, bool compiler)
    {
        var spec = subtask.ExecutionSpec;
        if (subtask.TaskType != TaskType.Train ||
            spec is not { CapturedSgd: { } capture, TrainingRound: { } round, TrainConfig:
                { BatchSize: 0, GradientAccumulationSteps: 1, LearningRate: > 0 } config } ||
            round.TaskId != subtask.TaskId || round.TotalEpochs != config.Epochs ||
            round.ExpectedSamples is not > 0 || !compiler && !TrainingShardPlanner.IsDigest(round.ExpectedWorkloadSha256) ||
            string.IsNullOrWhiteSpace(spec.CheckpointUrl) || string.IsNullOrWhiteSpace(spec.OptimizerModelUrl) ||
            compiler && (spec.Partitioning is not { Enabled: true, MicroBatchCount: >= 1 and <= MicroBatches.Maximum } ||
                spec.Partitioning.MicroBatchCount > round.ExpectedSamples ||
                !string.Equals(spec.ExpectedModelSha256, capture.ProgramSha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The assignment does not describe a complete SGD program.");
        return (capture, round, config.LearningRate.Value);
    }

    private async Task<(double Seconds, long Bytes)> CompileBackwardAsync(ExecutionRequestedDto payload,
        string authToken, CancellationToken token)
    {
        var subtask = payload.Subtask;
        var (capture, round, _) = RequireGradientProgram(subtask, compiler: true);
        var bound = await BindGradientProgramAsync(subtask, capture, round, token, compiler: true).ConfigureAwait(false);
        var frozen = bound.Program.Freeze();
        var result = await SubmitCompiledStagesAsync(payload, frozen, null,
            capture.ProgramSha256, Stopwatch.GetElapsedTime(bound.Start), authToken, token,
            pinned: bound.Program.PinnedFiles, sharedTrainingInputs: bound.Program.SharedInputs).ConfigureAwait(false);
        return (result.Seconds, checked(result.Bytes + bound.Bytes));
    }

    private async Task<(CapturedSgdProgram Program, byte[] Source, long Start, long Bytes)> BindGradientProgramAsync(
        SubtaskDto subtask, CapturedSgdDto capture, TrainingRoundDto round, CancellationToken token, bool compiler = false)
    {
        var manifest = await DownloadModelAsync(capture.ManifestUrl, token).ConfigureAwait(false);
        var source = await DownloadModelAsync(subtask.ExecutionSpec!.CheckpointUrl!, token).ConfigureAwait(false);
        var portable = await DownloadModelAsync(capture.ProgramUrl, token).ConfigureAwait(false);
        long start = Stopwatch.GetTimestamp();
        PinnedOnnxPackage.Index? index = null;
        if (compiler && capture.Weights is { } weights)
        {
            if (!weights.Captured || weights.Digest != capture.ProgramSha256 ||
                !TrainingPackage.Matches(weights, subtask.ExecutionSpec.Compilation?.Package))
                throw new InvalidDataException("Training requires the assigned immutable base model.");
            using var hub = CreateGraphClient();
            index = await PinnedOnnxPackage.PrepareAsync(hub, weights, portable, token).ConfigureAwait(false);
        }
        var program = new CapturedSgdProgram(capture, round, manifest, portable, source, token, index?.Graph)
        {
            PinnedFiles = index?.Files
        };
        return (program, source, start, checked(source.LongLength + portable.LongLength + manifest.LongLength));
    }

    private static (int Samples, string Workload) IdentifyTrainingInputs(IReadOnlyList<NamedOnnxValue> inputs,
        CapturedSgdDto capture, TrainingRoundDto round, IReadOnlySet<string> shared, CancellationToken token)
    {
        var identity = TrainingTensorWriter.Write(null, capture.ManifestSha256, inputs, [], round, 0, 1, token, shared);
        if (round.ExpectedSamples != identity.TotalSamples ||
            round.ExpectedWorkloadSha256 is { } known &&
            !known.Equals(identity.WorkloadSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Training examples changed since the previous update.");
        return (identity.TotalSamples, identity.WorkloadSha256);
    }

    private async Task<TrainingCheckpoint> CommitGradientAsync(SubtaskDto subtask,
        IReadOnlyList<OnnxInferenceOutput> outputs, Func<int, CancellationToken, Task> progress,
        string authToken, CancellationToken token)
    {
        var (capture, round, rate) = RequireGradientProgram(subtask, compiler: false);
        var (program, source, _, _) = await BindGradientProgramAsync(subtask, capture, round, token).ConfigureAwait(false);
        if (subtask.ExecutionSpec!.SgdBatch is { } batch)
        {
            var spec = subtask.ExecutionSpec;
            var shard = spec.Shard!;
            if (round.ExpectedSamples != batch.Samples ||
                batch.Version != SgdMicroBatchDto.Fingerprint(batch.PlanId, round, capture.ProgramSha256,
                    spec.ExpectedModelSha256!, shard.Count))
                throw new InvalidDataException("Gradient contributions belong to a different training step.");
            var merge = new GradientContribution(batch, shard.Index, shard.Count, spec.Partition!.OutputNames, outputs);
            await merge.MergeAsync(subtask.TaskId, (url, size, ct) =>
                _artifacts.DownloadGraphAsync(url, authToken, size, ct), token).ConfigureAwait(false);
        }
        var (loss, gradients) = program.ReadOutputs(outputs);
        var training = await DownloadModelAsync(capture.TrainingUrl, token).ConfigureAwait(false);
        var optimizer = await DownloadModelAsync(subtask.ExecutionSpec!.OptimizerModelUrl!, token).ConfigureAwait(false);
        var basis = round.Index == 0 ? source :
            await DownloadModelAsync(round.BaseCheckpoint!.FileUrl, token).ConfigureAwait(false);
        program.Manifest.TrainingArtifacts!.Verify(program.Manifest, training, optimizer, basis);
        return await _onnxRuntimeService.ApplyGradientStepAsync(training, optimizer, source, basis, round,
            rate, program.ParameterSha256, loss, gradients, progress, token).ConfigureAwait(false);
    }
}
