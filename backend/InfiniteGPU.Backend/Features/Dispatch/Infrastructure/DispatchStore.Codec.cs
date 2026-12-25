using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record CodecStage(Guid Plan, int Items, string? Spec, NextStage Next);

    private static readonly Func<AppDbContext, Guid, Guid, CancellationToken, Task<CodecStage?>> Codec =
        EF.CompileAsyncQuery((AppDbContext context, Guid task, Guid previous, CancellationToken ct) =>
            context.ExecutionStages.TagWith("Dispatch.OutputCodec").AsNoTracking()
                .Where(s => s.Index == 1 && s.ExecutionPlan.TaskId == task &&
                    s.ExecutionPlan.Status == ExecutionPlanStatus.Running &&
                    s.ExecutionPlan.Stages.Any(p => p.Index == 0 && p.Id == previous && !p.IsTerminal))
                .Select(s => new CodecStage(s.ExecutionPlanId, s.ExecutionPlan.MicroBatchCount,
                    s.ExecutionPlan.MediaDecoderJson, new NextStage(s.Id, s.ModelBlobUri, s.EstimatedPeakMemoryBytes,
                        s.ModelSizeBytes, s.IsTerminal, false))).SingleOrDefault());

    // CompleteGroupAsync owns the parent lock. Every accepted matrix belongs to one input and
    // starts one independent downstream chain. The codec never receives the original prompt.
    private async Task ReleaseCodecAsync(LeaseSnapshot leader, string receipt, CancellationToken ct)
    {
        if (!leader.Metered || leader.StageId is not Guid previous ||
            await Codec(db, leader.TaskId, previous, ct) is not { Spec: { } json } step ||
            JsonSerializer.Deserialize<OutputCodec>(json, Json) is not { Stages.Length: >= 2 } codec ||
            codec.Specification.Pipeline.Pipeline != "text-to-audio" || codec.Stages[1].First != 1 ||
            step.Next.Terminal != (codec.Stages.Length == 2))
            throw new InvalidDataException("Missing audio codec stage.");
        using var document = JsonDocument.Parse(receipt);
        var outputs = document.RootElement.GetProperty("outputs");
        if (outputs.GetArrayLength() != step.Items + 1) throw new InvalidDataException("Incomplete audio batch.");
        var schedule = codec.Specification;
        var source = leader with { GroupId = step.Plan, Spec = JsonSerializer.Serialize(schedule, Json) };
        for (int i = 0; i < step.Items; i++)
        {
            var partition = new PipelinePartition(codec.Stages, 1, Artifact(outputs[i + 1]));
            AddPipelineJob(source, step.Next, schedule.Preferred(1), new(schedule.Pipeline, [], partition), i, step.Items);
        }
        Expect(await db.ExecutionPlans.Where(p => p.TaskId == leader.TaskId && p.Id == step.Plan &&
                p.Status == ExecutionPlanStatus.Running && p.MediaDecoderJson != null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.MediaDecoderJson, (string?)null), ct));
        if (!step.Next.Terminal) return;
        await db.SaveChangesAsync(ct);
        var links = from item in db.TaskItems
                    join worker in db.Subtasks on new { item.TaskId, Index = item.Position }
                        equals new { worker.TaskId, Index = worker.ShardIndex }
                    where item.TaskId == leader.TaskId && item.ResultSubtaskId == null && worker.Pipeline &&
                        worker.BatchGroupId == step.Plan && worker.ExecutionStageId == step.Next.Id
                    select new { Item = item, Worker = worker.Id };
        Expect(await links.ExecuteUpdateAsync(s => s.SetProperty(link => link.Item.ResultSubtaskId, link => link.Worker), ct),
            step.Items);
    }
}
