using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.Extensions.Options;
using System.Linq.Expressions;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using ExecutionLease = InfiniteGPU.Backend.Data.Entities.ExecutionLease;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;
using JobEntity = InfiniteGPU.Backend.Data.Entities.Task;
using Subtask = InfiniteGPU.Backend.Data.Entities.Subtask;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

public sealed class LanguageStore(AppDbContext db, TimeProvider time, IOptions<RateCard>? pricing = null, RunContext? scope = null,
    ITrainingPrices? trainingPrices = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };

    internal bool Personal => scope?.Personal == true;

    private static readonly Func<AppDbContext, string, string, int, DateTime, bool, IAsyncEnumerable<WorkerProfile>> Offers =
        EF.CompileAsyncQuery((AppDbContext d, string owner, string cachePrefix, int take, DateTime since, bool personal) =>
            d.Devices.Where(v => v.ProtocolVersion >= 2 && v.IsConnected && v.LastConnectionId != null &&
                    v.CapabilitiesMeasuredAtUtc >= since &&
                    (personal ? v.ProviderUserId == owner : !v.PersonalOnly && v.ProviderUserId != owner) &&
                    v.Provider.IsActive && v.SupportsLanguage &&
                    v.LanguageMemoryBytes > 0 && v.LanguageCacheBytes > 0 &&
                    !v.Subtasks.Any(s => s.Status == SubtaskStatus.Executing || s.Status == SubtaskStatus.Assigned))
                .OrderByDescending(v => v.CachedModels.Any(m => m.ModelUrl.StartsWith(cachePrefix)))
                .ThenByDescending(v => v.NetworkMbps ?? 0).ThenBy(v => v.NetworkLatencyMs ?? 10000)
                .ThenByDescending(v => v.AvailableRamBytes).ThenBy(v => v.Id).Take(take)
                .Select(v => new WorkerProfile(v.Id, v.AvailableRamBytes, v.AvailableDiskBytes,
                    v.LanguageMemoryBytes, v.LanguageCacheBytes, v.MemoryBandwidthGBps, v.NetworkMbps,
                    v.NetworkLatencyMs, v.CachedModels.Where(m => m.ModelUrl.StartsWith(cachePrefix))
                        .OrderByDescending(m => m.LastAccessedAtUtc).ThenBy(m => m.ModelUrl)
                        .Select(m => m.ModelUrl).FirstOrDefault())));

    private static readonly Func<AppDbContext, Guid, string, CancellationToken, Task<SavedTask?>> Existing =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, string owner, CancellationToken ct) =>
            d.Tasks.Where(t => t.Id == job && t.UserId == owner).Select(t => new SavedTask(t.UserId, t.Id, t.Name, t.Type,
                t.OnnxModelBlobUri, t.Status, t.CreatedAt, t.Subtasks.Count(),
                t.Subtasks.Where(s => s.Cooperative && s.ShardIndex == 0).Select(s => s.ExecutionSpecJson).FirstOrDefault() ?? "",
                t.Subtasks.Where(s => s.Cooperative && s.ShardIndex == 0).Select(s => s.Params).FirstOrDefault() ?? "",
                t.SubmissionSha256, t.Personal))
                .SingleOrDefault());

    internal sealed record Reservation(Guid Job, string Owner, int Index, int Count, WorkerLease Lease, DateTime Expires);
    private sealed record Slot(MemberRow Member, DateTime Expires, TaskType Type, bool ApiCompletion);

    private static readonly Expression<Func<ExecutionLease, bool>> Current =
        l => l.ReleasedAtUtc == null && l.Subtask.Cooperative && l.Subtask.BatchGroupId == l.Subtask.TaskId &&
            l.Subtask.Task.Status == TaskState.InProgress && l.Subtask.Task.User.IsActive &&
            l.Subtask.Task.Personal == (l.Subtask.Task.UserId == l.ProviderUserId) &&
            (l.Subtask.Status == SubtaskStatus.Executing || l.Subtask.Status == SubtaskStatus.Assigned) &&
            l.Subtask.AssignedProviderId == l.ProviderUserId && l.Subtask.DeviceId == l.DeviceId &&
            l.Device.IsConnected && l.Device.ProviderUserId == l.ProviderUserId && l.Device.Provider.IsActive &&
            l.Device.ProtocolVersion >= 2 && l.Device.SupportsLanguage &&
            l.Device.LastConnectionId != null && l.Device.LastConnectionId != "";

    // Both authorization and liveness are narrow reads. Never fetch the prompt or plan per arriving worker.
    private static readonly Func<AppDbContext, Guid[], Guid, string?, DateTime, IAsyncEnumerable<Reservation>> Reservations =
        EF.CompileAsyncQuery((AppDbContext d, Guid[] leases, Guid sub, string? user, DateTime now) =>
            d.ExecutionLeases.Where(Current)
                .Where(l => leases.Contains(l.Id) && l.ExpiresAtUtc > now &&
                    (user == null || l.ProviderUserId == user && l.SubtaskId == sub))
                .OrderBy(l => l.Subtask.ShardIndex)
                .Select(l => new Reservation(l.Subtask.TaskId, l.Subtask.Task.UserId, l.Subtask.ShardIndex,
                    l.Subtask.ShardCount, new WorkerLease(l.SubtaskId, l.Id, l.DeviceId, l.ProviderUserId,
                        l.Device.LastConnectionId), l.ExpiresAtUtc)));

    private static readonly Func<AppDbContext, Guid, DateTime, int, IAsyncEnumerable<Slot>> Cohort =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, DateTime now, int take) =>
            d.ExecutionLeases.Where(Current)
                .Where(l => l.Subtask.TaskId == job && l.ExpiresAtUtc > now)
                .OrderBy(l => l.Subtask.ShardIndex).Take(take)
                .Select(l => new Slot(new MemberRow(l.Subtask.TaskId, l.Subtask.Task.UserId,
                    l.Subtask.ShardIndex, l.Subtask.ShardCount, l.Subtask.ExecutionSpecJson,
                    l.Subtask.ShardIndex == 0 ? l.Subtask.Params : "", l.SubtaskId, l.Id, l.DeviceId, l.ProviderUserId,
                    l.Device.LastConnectionId!, l.Device.TotalRamBytes, l.AcquiredAtUtc), l.ExpiresAtUtc, l.Subtask.Task.Type,
                    l.Subtask.Task.Type == TaskType.Inference && l.Subtask.Task.SubmissionSha256 != null)));

    private static readonly Func<AppDbContext, Guid, string, IAsyncEnumerable<AdapterRow>> Checkpoints =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, string owner) =>
            d.Subtasks.Where(s => s.TaskId == job && s.Task.UserId == owner && s.Task.Status == TaskState.Completed &&
                    s.Task.Type == TaskType.Train && s.Cooperative && s.Status == SubtaskStatus.Completed)
                .OrderBy(s => s.ShardIndex).Select(s => new AdapterRow(s.ShardIndex, s.ShardCount, s.Id, s.ExecutionSpecJson, s.ResultsJson,
                    s.ExecutionLeases.Where(l => l.ReleasedAtUtc != null && l.DeviceId == s.DeviceId && l.ProviderUserId == s.AssignedProviderId)
                        .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc).ThenByDescending(l => l.Id)
                        .Select(l => (Guid?)l.Id).FirstOrDefault())));

    internal async Task<WorkerProfile[]> CandidatesAsync(string owner, string prefix, int count, int ageMinutes,
        CancellationToken ct)
    {
        var online = LiveWorkers.Identifiers();
        if (online.Count == 0) return [];
        var since = time.GetUtcNow().UtcDateTime.AddMinutes(-ageMinutes);
        // A crash cannot leave disconnected devices eligible, even if an old SQL flag survived the process.
        var candidates = await Offers(db, owner, prefix, Math.Min(512, count * 2), since, Personal).ToArrayAsync(ct);
        return candidates.Where(x => online.Contains(x.Id)).Take(count).ToArray();
    }
    internal Task<SavedTask?> FindAsync(Guid job, string owner, CancellationToken ct) => Existing(db, job, owner, ct);
    internal Task<AdapterRow[]> CheckpointsAsync(Guid job, string owner, CancellationToken ct) =>
        Checkpoints(db, job, owner).ToArrayAsync(ct).AsTask();

    internal async Task<Reservation> AuthorizeAsync(LanguageTicketRequest request, string provider, CancellationToken ct)
    {
        var permission = await Reservations(db, [request.LeaseId], request.SubtaskId, provider,
            time.GetUtcNow().UtcDateTime).SingleOrDefaultAsync(ct);
        if (permission == null || permission.Lease.ProviderId != provider || permission.Lease.SubtaskId != request.SubtaskId ||
            permission.Index < 0 || permission.Index >= permission.Count || permission.Expires <= time.GetUtcNow().UtcDateTime)
            throw new UnauthorizedAccessException();
        return permission;
    }

    internal async Task<DateTime> ExpiryAsync(ReservedMember[] members, CancellationToken ct)
    {
        var ids = Array.ConvertAll(members, m => m.Lease.LeaseId);
        var expiry = DateTime.MaxValue;
        var index = 0;
        await foreach (var row in Reservations(db, ids, Guid.Empty, null, time.GetUtcNow().UtcDateTime).WithCancellation(ct))
        {
            if (index >= members.Length || row.Index != index || row.Count != members.Length ||
                row.Lease != members[index].Lease || row.Owner != members[index].Owner ||
                row.Job != members[index].Assignment.Job.TaskId)
                throw new UnauthorizedAccessException();
            if (row.Expires < expiry) expiry = row.Expires;
            index++;
        }
        if (index != members.Length || expiry <= time.GetUtcNow().UtcDateTime) throw new UnauthorizedAccessException();
        return expiry;
    }

    // Leader loss should not strand live followers until the next expiry scan. Only a member of
    // this exact reservation, including its original connection, can revoke the failed cohort.
    internal async Task<WorkerLease?> LiveFollowerAsync(ReservedMember[] members, CancellationToken ct)
    {
        if (members.Length < 2) return null;
        var ids = members.Skip(1).Select(m => m.Lease.LeaseId).ToArray();
        await foreach (var row in Reservations(db, ids, Guid.Empty, null, time.GetUtcNow().UtcDateTime).WithCancellation(ct))
        {
            if (row.Index <= 0 || row.Index >= members.Length || row.Count != members.Length) continue;
            var member = members[row.Index];
            if (row.Lease == member.Lease && row.Owner == member.Owner && row.Job == member.Assignment.Job.TaskId &&
                row.Expires > time.GetUtcNow().UtcDateTime) return row.Lease;
        }
        return null;
    }

    internal async Task<(ReservedMember[] Members, DateTime Expires)> ActiveAsync(Reservation authorized,
        LanguageOptions settings, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var entries = await Cohort(db, authorized.Job, now, settings.MaxWorkers + 1).ToArrayAsync(ct);
        if (entries.Length < 1 || entries.Length > settings.MaxWorkers || entries.Length != authorized.Count ||
            entries.DistinctBy(e => e.Member.Device).Count() != entries.Length)
            throw new UnauthorizedAccessException();
        var result = new ReservedMember[entries.Length];
        ClusterJob? canonical = null;
        var cursor = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            var row = entries[i].Member;
            var spec = JsonSerializer.Deserialize<LanguageSpec>(row.Spec, Json);
            if (spec is not { RunMode: "language-stage", Language: { } stage, Job.Layers: not null } ||
                row.Index != i || row.Count != entries.Length || row.Owner != authorized.Owner ||
                row.Ram <= 0 || row.Acquired > now || string.IsNullOrEmpty(row.Connection) ||
                spec.Job.TaskId != row.JobId || spec.Job.Layers.Length != entries.Length)
                throw new UnauthorizedAccessException();
            canonical ??= spec.Job;
            var range = canonical.Layers[i];
            if (canonical.Model is not { Config: not null } || canonical.Workload == null ||
                canonical.FrameLimit <= 0 || canonical.FrameLimit > settings.FrameBytes || canonical.Workload.ChunkTokens <= 0 ||
                canonical.Resume != spec.ResumeFromTaskId.HasValue || i > 0 && result[0].ResumeFromTaskId != spec.ResumeFromTaskId ||
                (canonical.Epochs > 0) != (entries[i].Type == TaskType.Train) ||
                stage.Model != canonical.Model.Repository || stage.Revision != canonical.Model.Commit ||
                stage.Index != i || stage.Count != entries.Length || stage.FirstLayer != cursor ||
                stage.LayerCount != range.Count || range.Start != cursor || range.Count <= 0 ||
                stage.TotalLayers != canonical.Model.Config.NumHiddenLayers || stage.AdapterRank != canonical.Workload.AdapterRank)
                throw new InvalidDataException("Incompatible language stage.");
            cursor = checked(cursor + range.Count);
            var source = i == 0 ? JsonSerializer.Deserialize<LanguageParameters>(row.Parameters, Json) : null;
            result[i] = new(row.Owner, new WorkerLease(row.Subtask, row.LeaseId, row.Device, row.Provider, row.Connection),
                new WorkerAssignment(canonical, i, row.Subtask, source?.Prompt, settings.StartupSeconds,
                    settings.WorkSeconds, settings.IdleSeconds, source?.Stop), row.Ram, row.Acquired, spec.ResumeFromTaskId,
                    source, entries[i].ApiCompletion);
        }
        var expiry = entries.Min(e => e.Expires);
        if (cursor != canonical!.Model.Config.NumHiddenLayers || result[authorized.Index].Lease != authorized.Lease ||
            expiry <= time.GetUtcNow().UtcDateTime) throw new UnauthorizedAccessException();
        return (result, expiry);
    }

    internal async Task<JobEntity> InsertAsync(string user, LanguageTaskRequest command, PreparedJob prepared,
        CancellationToken ct, string? submissionSha256 = null)
    {
        var job = prepared.Job;
        var now = time.GetUtcNow().UtcDateTime;
        var task = new JobEntity
        {
            Id = command.TaskId, UserId = user, Name = command.Name?.Trim() ?? command.Model, Type = command.Type,
            SubmissionSha256 = submissionSha256,
            CreatedAt = now, Status = TaskState.Pending, OnnxModelBlobUri = $"https://huggingface.co/{job.Model.Repository}/tree/{job.Model.Commit}",
            RequiredRamBytes = prepared.Plan.Stages.Sum(s => s.PeakBytes), RequiredDiskBytes = prepared.Plan.Stages.Sum(s => s.DiskBytes)
        };
        foreach (var stage in prepared.Plan.Stages)
        {
            int index = stage.Index;
            var partition = new SubtaskDto.PartitionDto
            {
                PartitionKey = $"{task.Id:N}:{index}", TopologyLevel = index,
                IsTerminal = command.Type == TaskType.Train || index == 0,
                OutputNames = command.Type == TaskType.Train ? ["adapter"] : index == 0 ? [job.JsonLines ? "texts" : "text"] : []
            };
            var spec = new LanguageSpec("language-stage", stage, job,
                new { index, count = stage.Count, fraction = (decimal)stage.LayerCount / stage.TotalLayers },
                partition, command.ResumeFromTaskId);
            task.Subtasks.Add(new Subtask
            {
                Task = task, TaskId = task.Id, BatchGroupId = task.Id, Cooperative = true, CreatedAt = now,
                ShardIndex = index, ShardCount = stage.Count, RequiredRamBytes = stage.PeakBytes,
                RequiredDiskBytes = stage.DiskBytes, ResourceSafetyFactor = 0.8m,
                PreferredDeviceId = prepared.Preferred[index],
                OnnxModelBlobUri = LanguageStageDto.CacheKey(stage.Model, stage.Revision, stage.FirstLayer, stage.LayerCount),
                Params = JsonSerializer.Serialize(index == 0
                    ? new LanguageParameters(command.Prompt, command.DatasetUrl, command.DatasetSha256, command.Stop)
                    : new LanguageParameters(null), Json),
                ExecutionSpecJson = JsonSerializer.Serialize(spec, Json)
            });
        }
        var rates = pricing?.Value ?? new RateCard();
        var price = command.Type switch
        {
            TaskType.Train when command.MaxTrainingSteps is { } limit =>
                (trainingPrices ?? throw new AdmissionException(503, "Training prices unavailable."))
                    .Accept(user, command.TaskId, "language", limit, task.RequiredRamBytes, command.QuoteId, command.MaxCostUsd),
            TaskType.Train => rates.Compute(Math.Max(1, job.Epochs), task.RequiredRamBytes, 0, false, false, true),
            _ => rates.Tokens(checked(job.Workload.ContextTokens * job.SequenceCount),
                checked(job.MaxNewTokens * job.SequenceCount), task.RequiredRamBytes)
        };
        var leader = task.Subtasks.Single(s => s.ShardIndex == 0).Id;
        if (job.SequenceCount > 1)
            task.Items = Enumerable.Range(0, job.SequenceCount)
                .Select(i => new Data.Entities.TaskItem { TaskId = task.Id, Position = i, ResultSubtaskId = leader }).ToList();
        try
        {
            await RunAdmission.SaveAsync(db, task, price, scope, ct);
        }
        catch (AdmissionException e) when (e.Status == 402 && scope?.KeyId == null && scope?.Ceiling == null)
        {
            throw new Application.InsufficientFundsException();
        }
        return task;
    }
}
