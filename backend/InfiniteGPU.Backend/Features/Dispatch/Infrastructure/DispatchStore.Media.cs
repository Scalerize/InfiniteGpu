using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Domain;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record EncoderResult(int Shard, Guid Id, Guid? Lease, string? Result);

    private static readonly Func<AppDbContext, Guid, Guid, CancellationToken, Task<string?>> DecoderPlan =
        EF.CompileAsyncQuery((AppDbContext context, Guid task, Guid plan, CancellationToken ct) =>
            context.ExecutionPlans.TagWith("Dispatch.MediaDecoder").AsNoTracking()
                .Where(p => p.Id == plan && p.TaskId == task && p.Status == ExecutionPlanStatus.Running)
                .Select(p => p.MediaDecoderJson).SingleOrDefault());

    // A single, ordered read of the accepted producer leases. Do not fetch prompts, model
    // descriptions or previous-layer results once per window.
    private static readonly Func<AppDbContext, Guid, Guid, Guid, int, IAsyncEnumerable<EncoderResult>> Projections =
        EF.CompileAsyncQuery((AppDbContext context, Guid task, Guid plan, Guid stage, int take) =>
            context.Subtasks.TagWith("Dispatch.MediaProjections").AsNoTracking()
                .Where(s => s.TaskId == task && s.BatchGroupId == plan && s.ExecutionStageId == stage &&
                    s.Pipeline && s.Status == SubtaskStatus.Completed)
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.Id).Take(take)
                .Select(s => new EncoderResult(s.ShardIndex, s.Id, s.ExecutionLeases
                    .Where(l => l.ReleasedAtUtc != null && l.ReleasedAtUtc == s.CompletedAt &&
                        l.DeviceId == s.DeviceId && l.ProviderUserId == s.AssignedProviderId)
                    .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.Id)
                    .Select(l => (Guid?)l.Id).FirstOrDefault(), s.ResultsJson)));

    // StartCompletionAsync owns the task lock. Only the last window in the entire batch can
    // create the decoder group. A retry of that group reuses the already committed activations.
    private async Task ReleaseDecoderAsync(LeaseSnapshot work, Guid terminal, PipelinePartition partition,
        CancellationToken ct)
    {
        if (await DispatchQueries.HasIncomplete(db, work.TaskId, ct)) return;
        var plan = work.GroupId!.Value;
        var json = await DecoderPlan(db, work.TaskId, plan, ct);
        if (json == null || JsonSerializer.Deserialize<TerminalDecoder>(json, Json) is not { } decoder ||
            decoder.Plan.Job.TaskId != work.TaskId || decoder.Plan.Job.SequenceCount != decoder.Prompts.Length ||
            decoder.Plan.Layout?.Boundary != partition.Stages[^1].First || partition.Index != partition.Stages.Length - 2)
            throw new InvalidDataException("Missing terminal decoder.");
        var schedule = decoder.Plan;
        int count = decoder.Prompts.Length;
        int windows = partition.MaxWindows;
        int maximum = checked(count * windows);
        if (count < 1 || windows < 1 || maximum != work.ShardCount)
            throw new InvalidDataException("Invalid media batch dimensions.");
        var textOnly = schedule.TextOnly;
        if (textOnly != null && (textOnly.Length != count || schedule.Layout?.SupportsTextOnly != true))
            throw new InvalidDataException("Invalid image selection.");
        var files = new List<ProjectedFile>?[count];
        long bytes = 0;
        var outputs = Projections(db, work.TaskId, plan, work.StageId!.Value, checked(maximum + 1));
        await foreach (var row in outputs.WithCancellation(ct))
        {
            if ((uint)row.Shard >= (uint)maximum || !row.Lease.HasValue || row.Result == null)
                throw new InvalidDataException("Missing encoder output.");
            int item = Math.DivRem(row.Shard, windows, out int index);
            if (textOnly?[item] == true) throw new InvalidDataException("Unexpected image projection.");
            var sequence = files[item] ??= [];
            var file = Artifact(row.Result);
            if (index != sequence.Count || !ArtifactReference.IsFor(file.FileUrl, work.TaskId, row.Id,
                    TaskUploadFileType.Output, "activation", "igpa") || file.Bytes <= 0 ||
                file.Sha256 is not { Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid encoder output or window order.");
            bytes = checked(bytes + file.Bytes);
            sequence.Add(new(row.Id, row.Lease.Value, file.Bytes, file.Sha256));
        }
        if (bytes <= 0 || bytes > schedule.Job.Workload.LeaderMediaFileBytes)
            throw new InvalidDataException("The projected inputs differ from the admitted batch.");
        var rows = new ProjectedInput[count];
        for (int i = 0; i < count; i++)
        {
            var prompt = decoder.Prompts[i];
            if (textOnly?[i] == true ? string.IsNullOrWhiteSpace(prompt) : files[i] is not { Count: > 0 })
                throw new InvalidDataException("Missing input for the admitted batch.");
            rows[i] = new(prompt, files[i]?.ToArray() ?? []);
        }
        var group = LanguageStages.Projected(schedule, terminal, rows, bytes, Now);
        db.Subtasks.AddRange(group);
        await db.SaveChangesAsync(ct);
        var leader = group[0].Id;
        Expect(await db.TaskItems.Where(i => i.TaskId == work.TaskId && i.ResultSubtaskId == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(i => i.ResultSubtaskId, leader), ct), count);
    }
}
