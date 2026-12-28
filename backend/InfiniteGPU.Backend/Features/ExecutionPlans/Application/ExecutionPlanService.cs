using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Dispatch;
using Microsoft.Extensions.Options;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.ExecutionPlans.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Shared.Services;

public sealed record PlanReceipt(Guid Id, ExecutionPlanStatus Status, int StageCount);

public interface IExecutionPlanService
{
    Task<PlanReceipt> SubmitAsync(string providerUserId, ExecutionPlanSubmissionDto submission, CancellationToken ct);
    Task<int> ReleaseReadySuccessorsAsync(Guid completedSubtaskId, CancellationToken ct);
}

/// <summary>Dispatch locks the parent and commits the stage result and its successors together.</summary>
public sealed partial class ExecutionPlanService(AppDbContext db, TimeProvider? time = null,
    IOptions<InferenceOptions>? limits = null, IOptions<DispatchOptions>? dispatch = null) : IExecutionPlanService
{
    private readonly PlanStore _store = new(db, time ?? TimeProvider.System, dispatch?.Value ?? new DispatchOptions());

    public Task<PlanReceipt> SubmitAsync(string providerUserId, ExecutionPlanSubmissionDto submission, CancellationToken ct)
    {
        ExecutionPlanValidator.Validate(submission, limits?.Value);
        return _store.SubmitAsync(providerUserId, submission, ct);
    }

    public async Task<int> ReleaseReadySuccessorsAsync(Guid completedSubtaskId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null)
            throw new InvalidOperationException("Successors must be created within the settlement transaction.");
        var plan = await _store.GetContextAsync(completedSubtaskId, ct)
            ?? throw new InvalidOperationException("No matching acknowledged compiler.");
        if (plan.Status == ExecutionPlanStatus.Completed) return 0;
        var stages = await _store.GetVerticesAsync(plan.PlanId, ct);
        var original = PlanGraph.ReadParameters(plan.Parameters);
        var roots = stages.Where(s => s.Parents.Length == 0).ToArray();
        // Width is derived from immutable plan metadata so restarts cannot skip or duplicate a batch.
        int width = OnnxCompilationDto.BatchWindow(plan.Batches, roots.Length);
        bool inputOnly = plan.Training != null && stages.Length == 1 && plan.Batches > 1;
        if (plan.StageId == null)
        {
            if (plan.Status != ExecutionPlanStatus.Ready) return 0;
            await _store.TransitionAsync(plan, ExecutionPlanStatus.Running, ct);
            // If each PC owns a complete copy of the program, its only stage
            // is also the terminal. Defer the last instance to the same barrier.
            int initial = inputOnly ? Math.Min(width, plan.Batches - 1) : width;
            for (int batch = 0; batch < initial; batch++)
                foreach (var root in roots)
                    _store.Add(Build(plan, stages, root, plan.Examples > 1 ? plan.Batch : batch, original, []));
            return initial * roots.Length;
        }

        if (plan.Status != ExecutionPlanStatus.Running) throw new InvalidOperationException("Plan is not running.");
        var completed = stages.Single(s => s.Id == plan.StageId);
        if (completed.Terminal)
        {
            bool contribution = plan.Training != null && plan.Batch != plan.Batches - 1;
            if (contribution) ReadContribution(plan.TaskId, completedSubtaskId, plan.Result);
            if (plan.Batch + width < (inputOnly ? plan.Batches - 1 : plan.Batches))
            {
                foreach (var root in roots) _store.Add(Build(plan, stages, root, plan.Batch + width, original, []));
                return roots.Length;
            }
            if (contribution) return await TryScheduleCommitAsync(plan, stages, original, ct);
            if (await _store.IsFinalAsync(plan, completed.Id, ct))
            {
                await _store.TransitionAsync(plan, ExecutionPlanStatus.Completed, ct);
                if (plan.Training?.Advance(plan, completedSubtaskId,
                    (time ?? TimeProvider.System).GetUtcNow().UtcDateTime) is { } next)
                {
                    _store.Add(next);
                    return 1;
                }
            }
            return 0;
        }

        var children = stages.Where(s => s.Parents.Contains(completed.Index)).ToArray();
        var affected = children.SelectMany(s => s.Parents.Append(s.Index)).Distinct().Select(i => stages[i].Id).ToArray();
        var attempts = await _store.GetAttemptsAsync(plan, affected, ct);
        var artifacts = new Dictionary<Guid, BatchArtifact[]>();
        int added = 0;
        // Reject incomplete/forged intermediary artifacts even if the remaining branch is still running.
        artifacts[completed.Id] = ReadArtifacts(plan, completed, attempts[completed.Id]);
        foreach (var stage in children)
        {
            if (attempts.ContainsKey(stage.Id) ||
                stage.Parents.Any(i => !attempts.TryGetValue(stages[i].Id, out var a) || a.Status != SubtaskStatus.Completed))
                continue;
            if (stage.Terminal && plan.Training != null && plan.Batches > 1 && plan.Batch == plan.Batches - 1)
            {
                added += await TryScheduleCommitAsync(plan, stages, original, ct);
                continue;
            }
            foreach (int i in stage.Parents)
            {
                var parent = stages[i];
                if (!artifacts.ContainsKey(parent.Id))
                    artifacts.Add(parent.Id, ReadArtifacts(plan, parent, attempts[parent.Id]));
            }
            _store.Add(Build(plan, stages, stage, plan.Batch, original, artifacts));
            added++;
        }
        return added;
    }

    private sealed record StageResult(BatchArtifact[] Outputs);

    private static BatchArtifact[] ReadArtifacts(PlanContext plan, PlanVertex stage, StageAttempt attempt)
    {
        var outputs = JsonSerializer.Deserialize<StageResult>(attempt.Result ?? "{}", PlanGraph.Json)?.Outputs;
        if (outputs == null || outputs.Length != stage.Outputs.Length ||
            !stage.Outputs.ToHashSet(StringComparer.Ordinal).SetEquals(outputs.Select(a => a.TensorName)) ||
            outputs.Any(a => a.Format != "igt" || a.PayloadType != InferencePayloadType.Binary ||
                !PlanGraph.IsDigest(a.Sha256) || !ArtifactReference.IsFor(a.FileUrl, plan.TaskId, attempt.Id,
                    TaskUploadFileType.Output, a.TensorName, "igt")))
            throw new InvalidOperationException("Invalid intermediate tensor reference or checksum.");
        return outputs;
    }

    private static Subtask Build(PlanContext plan, PlanVertex[] stages, PlanVertex stage, int batch,
        CreateTaskCommand.InferenceParameters original, Dictionary<Guid, BatchArtifact[]> artifacts,
        SgdContributionDto[]? prior = null)
    {
        var inputs = stage.Inputs.ToHashSet(StringComparer.Ordinal);
        var upstream = stage.Parents.SelectMany(p => artifacts[stages[p].Id])
            .Where(a => inputs.Contains(a.TensorName)).ToDictionary(a => a.TensorName, StringComparer.Ordinal);
        var bindings = new List<object>(inputs.Count);
        var slice = new List<string>();
        var originals = original.Bindings.ToDictionary(x => x.TensorName, StringComparer.Ordinal);
        bool repeats = IterationProgram.Repeats(stages);
        var program = repeats && stage.Index > 1 ? stages[1] : stage;
        if (program.Uri != stage.Uri || program.Digest != stage.Digest || program.Size != stage.Size ||
            program.Peak != stage.Peak || program.Inputs.Length != stage.Inputs.Length ||
            !program.Outputs.SequenceEqual(stage.Outputs, StringComparer.Ordinal))
            throw new InvalidOperationException("The stored iteration program has changed.");
        for (int port = 0; port < stage.Inputs.Length; ++port)
        {
            string input = stage.Inputs[port];
            string tensorName = program.Inputs[port];
            if (upstream.TryGetValue(input, out var a))
                bindings.Add(new { tensorName, a.FileUrl, a.PayloadType, a.Sha256, fileFormat = "igt" });
            else
            {
                if (input != tensorName) throw new InvalidOperationException("Missing prior iteration state.");
                bindings.Add(originals[input]);
                if (plan.ShouldSlice(input)) slice.Add(input);
            }
        }
        bool contribution = stage.Terminal && plan.Training != null && batch != plan.Batches - 1;
        var outputs = contribution ? new[] { new CreateTaskCommand.InferenceParameters.OutputBinding(
            SgdMicroBatchDto.Output, InferencePayloadType.Binary, "igt") } : stage.Terminal ? original.Outputs :
            stage.Outputs.Select(name => new CreateTaskCommand.InferenceParameters.OutputBinding(
                name, InferencePayloadType.Binary, "igt")).ToArray();
        var partition = new SubtaskDto.PartitionDto
        {
            PartitionKey = $"{plan.PlanId:N}:{stage.Index}:{batch}", TopologyLevel = stage.Level,
            IsTerminal = stage.Terminal && !contribution, OutputNames = stage.Outputs,
            InputPartitionKeys = stage.Parents.Select(p => $"{plan.PlanId:N}:{p}:{batch}").ToArray()
        };
        var training = stage.Terminal && !contribution ? plan.Training : null;
        var group = stage.Terminal && plan.Training is { } owner && plan.Batches > 1
            ? BatchContract(plan, owner, stage, batch, prior) : null;
        var mode = plan.Training == null ? "inference" : training != null ? "training-step" : "training-stage";
        var kernelProfile = KernelProfileDto.WithWork(plan.Compilation.KernelProfile,
            plan.Training == null ? plan.Compilation.StageWork?[stage.Index] : null);
        // A plan acknowledged before V5 has no source profile. Require local
        // accelerator validation on every newly issued stage and replica.
        if (KernelProfileDto.ReservesAccelerator(plan.Gpu, plan.Npu, plan.VideoReservation))
            kernelProfile ??= KernelRuntimeDto.Current.Profile;
        long ram = OnnxMemory.Committed(Math.Max(checked(stage.Size * 2), stage.Peak), plan.Gpu || plan.Npu);
        if (training != null) ram = Math.Max(plan.Ram, ram);
        // A contribution is written once. The commit owner receives one at a
        // time and retains an FP64 accumulator, independent of the batch count.
        if (group != null) ram = checked(ram + (contribution ? 1L : 3L) * group.MaxBytes);
        return new Subtask
        {
            TaskId = plan.TaskId, ExecutionStageId = stage.Id, BatchGroupId = plan.PlanId,
            ShardIndex = batch, ShardCount = Math.Max(plan.Examples, plan.Batches),
            Params = JsonSerializer.Serialize(new { inference = new { bindings, outputs } }, PlanGraph.Json),
            OnnxModelBlobUri = stage.Uri,
            ExecutionSpecJson = JsonSerializer.Serialize(new
            {
                compilation = plan.Package == null ? null : new OnnxCompilationDto(stage.Size, 1, plan.Package, stage.Size),
                runMode = mode, onnxModelUrl = stage.Uri, expectedModelSha256 = stage.Digest, partition,

                kernelProfile,
                tensorParallel = plan.TensorParallel,
                iterationReuse = repeats,
                capturedSgd = training?.CapturedSgd, trainingRound = training?.TrainingRound,
                sgdBatch = group,
                trainConfig = training?.TrainConfig, checkpointUrl = training?.CheckpointUrl,
                optimizerModelUrl = training?.OptimizerModelUrl,
                shard = new { index = batch, count = Math.Max(plan.Examples, plan.Batches),
                    fraction = 1m / Math.Max(plan.Examples, plan.Batches) },
                sliceInputs = slice.Count != 0, sliceInputNames = slice
            }, PlanGraph.Json),
            RequiredRamBytes = ram,
            // GPU workloads resize their estimate to the compiled fragment. A
            // standalone VRAM reservation remains a placement floor on every PC.
            RequiredVideoMemoryBytes = plan.Gpu ? stage.Peak : plan.VideoReservation,
            RequiredDiskBytes = checked(StageCapacityDto.RequiredDisk(stage.Size) + (training == null ? 0 : plan.Disk)),
            RequiredComputeTops = plan.Tops, RequiredNetworkMbps = plan.Mbps,
            RequiresGpu = plan.Gpu, RequiresNpu = plan.Npu, ResourceSafetyFactor = plan.Safety
        };
    }
}
