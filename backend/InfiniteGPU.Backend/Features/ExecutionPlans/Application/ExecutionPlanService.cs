using InfiniteGPU.Backend.Features.Inference.Application;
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
public sealed class ExecutionPlanService(AppDbContext db, TimeProvider? time = null,
    IOptions<InferenceOptions>? limits = null) : IExecutionPlanService
{
    private readonly PlanStore _store = new(db, time ?? TimeProvider.System);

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
        int width = Math.Min(plan.Batches, Math.Clamp(32 / roots.Length, 1, 8));
        if (plan.StageId == null)
        {
            if (plan.Status != ExecutionPlanStatus.Ready) return 0;
            await _store.TransitionAsync(plan, ExecutionPlanStatus.Running, ct);
            for (int batch = 0; batch < width; batch++)
                foreach (var root in roots)
                    _store.Add(Build(plan, stages, root, plan.Examples > 1 ? plan.Batch : batch, original, []));
            return width * roots.Length;
        }

        if (plan.Status != ExecutionPlanStatus.Running) throw new InvalidOperationException("Plan is not running.");
        var completed = stages.Single(s => s.Id == plan.StageId);
        if (completed.Terminal)
        {
            if (plan.Batch + width < plan.Batches)
            {
                foreach (var root in roots) _store.Add(Build(plan, stages, root, plan.Batch + width, original, []));
                return roots.Length;
            }
            if (await _store.IsFinalAsync(plan, completed.Id, ct))
                await _store.TransitionAsync(plan, ExecutionPlanStatus.Completed, ct);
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
        CreateTaskCommand.InferenceParameters original, Dictionary<Guid, BatchArtifact[]> artifacts)
    {
        var inputs = stage.Inputs.ToHashSet(StringComparer.Ordinal);
        var upstream = stage.Parents.SelectMany(p => artifacts[stages[p].Id])
            .Where(a => inputs.Contains(a.TensorName)).ToDictionary(a => a.TensorName, StringComparer.Ordinal);
        var bindings = new List<object>(inputs.Count);
        var slice = new List<string>();
        var originals = original.Bindings.ToDictionary(x => x.TensorName, StringComparer.Ordinal);
        foreach (string input in stage.Inputs)
        {
            if (upstream.TryGetValue(input, out var a))
                bindings.Add(new { a.TensorName, a.FileUrl, a.PayloadType, a.Sha256, fileFormat = "igt" });
            else
            {
                bindings.Add(originals[input]);
                if (plan.Batches > 1) slice.Add(input);
            }
        }
        var outputs = stage.Terminal ? original.Outputs :
            stage.Outputs.Select(name => new CreateTaskCommand.InferenceParameters.OutputBinding(
                name, InferencePayloadType.Binary, "igt")).ToArray();
        var partition = new SubtaskDto.PartitionDto
        {
            PartitionKey = $"{plan.PlanId:N}:{stage.Index}:{batch}", TopologyLevel = stage.Level,
            IsTerminal = stage.Terminal, OutputNames = stage.Outputs,
            InputPartitionKeys = stage.Parents.Select(p => $"{plan.PlanId:N}:{p}:{batch}").ToArray()
        };
        return new Subtask
        {
            TaskId = plan.TaskId, ExecutionStageId = stage.Id, BatchGroupId = plan.PlanId,
            ShardIndex = batch, ShardCount = Math.Max(plan.Examples, plan.Batches),
            Params = JsonSerializer.Serialize(new { inference = new { bindings, outputs } }, PlanGraph.Json),
            OnnxModelBlobUri = stage.Uri,
            ExecutionSpecJson = JsonSerializer.Serialize(new
            {
                compilation = plan.Package == null ? null : new OnnxCompilationDto(stage.Size, 1, plan.Package, stage.Size),
                runMode = "inference", onnxModelUrl = stage.Uri, expectedModelSha256 = stage.Digest, partition,
                shard = new { index = batch, count = Math.Max(plan.Examples, plan.Batches),
                    fraction = 1m / Math.Max(plan.Examples, plan.Batches) },
                sliceInputs = slice.Count != 0, sliceInputNames = slice
            }, PlanGraph.Json),
            RequiredRamBytes = OnnxMemory.Committed(Math.Max(checked(stage.Size * 2), stage.Peak), plan.Gpu || plan.Npu),
            RequiredVideoMemoryBytes = plan.Gpu ? stage.Peak : 0,
            RequiredDiskBytes = StageCapacityDto.RequiredDisk(stage.Size),
            RequiredComputeTops = plan.Tops, RequiredNetworkMbps = plan.Mbps,
            RequiresGpu = plan.Gpu, RequiresNpu = plan.Npu, ResourceSafetyFactor = plan.Safety
        };
    }
}
