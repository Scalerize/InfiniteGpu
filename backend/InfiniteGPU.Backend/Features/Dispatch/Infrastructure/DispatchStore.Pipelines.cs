using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record NextStage(Guid Id, string Model, long Memory, long Download, bool Terminal, bool Decoder);
    private sealed record CompletedPassage(int Shard, string? Result);

    private static readonly Func<AppDbContext, Guid, int, CancellationToken, Task<NextStage?>> PipelineSuccessor =
        EF.CompileAsyncQuery((AppDbContext context, Guid plan, int index, CancellationToken ct) =>
            context.ExecutionStages.TagWith("Dispatch.PipelineSuccessor").AsNoTracking()
                .Where(stage => stage.ExecutionPlanId == plan && stage.Index == index)
                .Select(stage => new NextStage(stage.Id, stage.ModelBlobUri, stage.EstimatedPeakMemoryBytes,
                    stage.ModelSizeBytes, stage.IsTerminal, stage.IsTerminal && stage.ExecutionPlan.MediaDecoderJson != null)).FirstOrDefault());

    private static readonly Func<AppDbContext, Guid, Guid, int, int, CancellationToken, Task<int>> CompletedPassageCount =
        EF.CompileAsyncQuery((AppDbContext context, Guid stage, Guid plan, int first, int end, CancellationToken ct) =>
            context.Subtasks.TagWith("Dispatch.PassageCount").Count(s => s.ExecutionStageId == stage && s.BatchGroupId == plan &&
                s.ShardIndex >= first && s.ShardIndex < end && s.Status == SubtaskStatus.Completed));

    private static readonly Func<AppDbContext, Guid, Guid, int, int, IAsyncEnumerable<CompletedPassage>> PassageResults =
        EF.CompileAsyncQuery((AppDbContext context, Guid stage, Guid plan, int first, int end) =>
            context.Subtasks.TagWith("Dispatch.PassageResults").AsNoTracking()
                .Where(s => s.ExecutionStageId == stage && s.BatchGroupId == plan &&
                    s.ShardIndex >= first && s.ShardIndex < end && s.Status == SubtaskStatus.Completed)
                .OrderBy(s => s.ShardIndex).Select(s => new CompletedPassage(s.ShardIndex, s.ResultsJson)));

    // StartCompletionAsync holds the task lock. Only the last completion releases a join, including on retries.
    internal async Task ReleasePipelineAsync(LeaseSnapshot work, AcceptedResult receipt, CancellationToken ct,
        bool direct = false, PipelineActivation[]? joined = null)
    {
        // The producer has now committed the exact manifest used for the early reservations.
        // Release all parked windows at once, including a receiver that has since been replaced.
        if (work.ActivationOfferJson != null)
        {
            await AdmitReceiversAsync(work.TaskId, work.Lease.SubtaskId,
                ActivationOffer.Read(work.ActivationOfferJson).Join, ct);
            return;
        }
        Guid? source = direct ? work.Lease.SubtaskId : null;
        var parameters = JsonSerializer.Deserialize<PipelineParameters>(work.Parameters, Json)
            ?? throw new InvalidDataException("Missing pipeline parameters.");
        if (parameters.Partition is not { } partition) return;
        // A scope authorizes only this one interval. A later expert negotiates its own pair.
        if (parameters.GuidanceSeat != null) parameters = parameters with { GuidanceSeat = null };
        var plan = work.GroupId!.Value;
        int nextIndex = partition.Index + 1;
        if (nextIndex == partition.Stages.Length && parameters.Passage == null) return;
        int shard = work.ShardIndex, count = work.ShardCount;

        // A single SQL lookup is shared by every branch, regardless of the number of input windows.
        var preferred = JsonSerializer.Deserialize<PipelineSpec>(work.Spec, Json)?.Preferred(nextIndex);
        var successor = await PipelineSuccessor(db, plan, nextIndex, ct)
            ?? throw new InvalidDataException("Missing pipeline stage.");
        if (successor.Decoder)
        {
            if (!direct) await ReleaseDecoderAsync(work, successor.Id, partition, ct);
            return;
        }
        if (partition is { Index: 0, MaxWindows: > 1 })
        {
            using var document = JsonDocument.Parse(receipt.Json);
            var outputs = document.RootElement.GetProperty("outputs");
            int parts = outputs.GetArrayLength();
            if (parts < 1 || parts > partition.MaxWindows || successor.Terminal)
                throw new InvalidDataException("Unexpected window partition.");
            int first = checked(shard * partition.MaxWindows);
            for (int i = 0; i < parts; i++)
            {
                var branch = partition with
                {
                    Index = nextIndex, Input = Artifact(outputs[i]), Window = new(shard, count, i, parts)
                };
                AddPipelineJob(work, successor, preferred, parameters with { Partition = branch },
                    first + i, checked(count * partition.MaxWindows), source);
            }
            return;
        }

        PipelineParameters next;
        if (partition.Window is { } window && successor.Terminal)
        {
            int first = checked(window.Item * partition.MaxWindows);
            var ordered = joined ?? (window.Count == 1 ? [Artifact(receipt.Json)] :
                await CompletedPartsAsync(work, first, window.Count, ct, direct ? Artifact(receipt.Json) : null));
            if (ordered == null) return;
            next = parameters with
            {
                Partition = partition with
                {
                    Index = nextIndex, Window = null, Input = ordered.Length == 1 ? ordered[0] : null,
                    Join = ordered.Length > 1 ? ordered : null
                }
            };
            shard = window.Item;
            count = window.Items;
        }
        else if (nextIndex < partition.Stages.Length)
        {
            next = parameters with { Partition = partition with { Index = nextIndex, Input = Artifact(receipt.Json) } };
        }
        else if (parameters.Passage is { } passage)
        {
            var parts = await CompletedPartsAsync(work, passage.First, passage.Count, ct);
            if (parts == null) return;
            next = new PipelineParameters(parameters.Pipeline, [], Assembly: parts);
            shard = passage.Item;
            count = passage.Items;
        }
        else return;

        var job = AddPipelineJob(work, successor, preferred, next, shard, count, source);
        if (successor.Terminal)
            Expect(await db.TaskItems.Where(i => i.TaskId == work.TaskId && i.Position == shard && i.ResultSubtaskId == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(i => i.ResultSubtaskId, job.Id), ct));
    }

    private async Task<PipelineActivation[]?> CompletedPartsAsync(LeaseSnapshot work, int first, int count,
        CancellationToken ct, PipelineActivation? offered = null)
    {
        var stage = work.StageId!.Value;
        var plan = work.GroupId!.Value;
        int end = checked(first + count);
        if (await CompletedPassageCount(db, stage, plan, first, end, ct) != count - (offered == null ? 0 : 1))
            return null;
        var parts = new PipelineActivation[count];
        int i = 0;
        await foreach (var row in PassageResults(db, stage, plan, first, end).WithCancellation(ct))
        {
            if (offered != null && first + i == work.ShardIndex) parts[i++] = offered;
            if (row.Shard != first + i || row.Result == null) throw new InvalidDataException("Invalid window sequence.");
            parts[i++] = Artifact(row.Result);
        }
        if (offered != null && first + i == work.ShardIndex) parts[i++] = offered;
        if (i != count) throw new InvalidDataException("Missing input window.");
        return parts;
    }

    private static string StageSpecification(string original, PipelineParameters next)
    {
        bool direct = next.Partition is { } p && p.Stages[p.Index].Guidance is { Required: true };
        if (direct == original.StartsWith(PipelineSpec.GuidancePrefix, StringComparison.Ordinal)) return original;
        var spec = JsonSerializer.Deserialize<PipelineSpec>(original, Json)
            ?? throw new InvalidDataException("A guidance pair requires an immutable pipeline.");
        return JsonSerializer.Serialize(spec with { GuidanceRequired = direct }, Json);
    }

    private Subtask AddPipelineJob(LeaseSnapshot work, NextStage successor, Guid? preferred, PipelineParameters next,
        int shard, int count, Guid? source = null)
    {
        var limits = next.Pipeline.Limits ?? new PipelineRuntimeLimits();
        var job = new Subtask
        {
            TaskId = work.TaskId, CreatedAt = Now, Pipeline = true, BatchGroupId = work.GroupId, PendingActivationId = source,
            ExecutionStageId = successor.Id, ShardIndex = shard, ShardCount = count,
            PriorAttempts = source.HasValue ? Math.Max(0, work.Attempts - 1) : 0,
            OnnxModelBlobUri = successor.Model, RequiredRamBytes = successor.Memory,
            RequiredDiskBytes = checked(successor.Download + PipelineSchedule.ScratchDisk(limits)),
            PreferredDeviceId = preferred, ResourceSafetyFactor = PipelineSchedule.Safety,
            ExecutionSpecJson = StageSpecification(work.Spec, next), Params = JsonSerializer.Serialize(next, Json)
        };
        db.Subtasks.Add(job);
        return job;
    }

    private static PipelineActivation Artifact(string result)
    {
        using var document = JsonDocument.Parse(result);
        return Artifact(document.RootElement.GetProperty("outputs")[0]);
    }

    private static PipelineActivation Artifact(JsonElement output) =>
        new(output.GetProperty("fileUrl").GetString()!, output.GetProperty("sha256").GetString()!,
            output.GetProperty("bytes").GetInt64());
}
