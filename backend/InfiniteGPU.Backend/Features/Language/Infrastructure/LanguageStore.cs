using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.Extensions.Options;
using System.Linq.Expressions;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using ExecutionLease = InfiniteGPU.Backend.Data.Entities.ExecutionLease;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;
using JobEntity = InfiniteGPU.Backend.Data.Entities.Task;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

public sealed class LanguageStore(AppDbContext db, TimeProvider time, IOptions<RateCard>? pricing = null, RunContext? scope = null,
    ITrainingPrices? trainingPrices = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };

    // Historical rows predate the reader marker. Reconstruct the requirement
    // from immutable source descriptors, without opening a repository.
    internal static bool LegacyReaderAccepts(string spec)
    {
        if (spec.Contains(LanguageSpec.ReaderKey, StringComparison.Ordinal))
            return !spec.Contains(LanguageSpec.Zip64Marker, StringComparison.Ordinal);
        if (!spec.Contains(LanguageSpec.ArchiveSuffix, StringComparison.Ordinal)) return true;
        try
        {
            return JsonSerializer.Deserialize<LanguageSpec>(spec, Json)?.Job?.Model is { RequiresZip64Reader: false };
        }
        catch (JsonException) { return false; }
    }

    internal bool Mixed => scope?.Mixed == true;
    internal bool Personal => scope?.Personal == true;

    private static readonly Func<AppDbContext, Guid, string, Guid?, CancellationToken, Task<SavedTask?>> Existing =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, string owner, Guid? key, CancellationToken ct) =>
            d.Tasks.Where(t => t.Id == job && t.UserId == owner && (key == null || t.BillingKeyId == key))
                .Select(t => new SavedTask(t.UserId, t.Id, t.Name, t.Type,
                t.OnnxModelBlobUri, t.Status, t.CreatedAt, t.Subtasks.Count(),
                t.Subtasks.Where(s => s.Cooperative && s.ShardIndex == 0).Select(s => s.ExecutionSpecJson).FirstOrDefault() ?? "",
                t.Subtasks.Where(s => s.Cooperative && s.ShardIndex == 0).Select(s => s.Params).FirstOrDefault() ?? "",
                t.SubmissionSha256, t.Personal, t.Mixed, t.EstimatedCost))
                .SingleOrDefault());

    internal sealed record Reservation(Guid Job, string Owner, int Index, int Count, WorkerLease Lease, DateTime Expires,
        int ProtocolVersion)
    {
        // The room already holds the pinned model. Check the current device even
        // if its connection and lease survived a capability change.
        internal bool Matches(ReservedMember member) =>
            Lease == member.Lease && Owner == member.Owner && Job == member.Assignment.Job.TaskId &&
            (ProtocolVersion >= DecoderPlacement.Zip64Protocol || !member.Assignment.Job.Model.RequiresZip64Reader);
    }
    private sealed record Slot(MemberRow Member, DateTime Expires, TaskType Type, bool ApiCompletion, double? NetworkMbps,
        int ProtocolVersion);

    private static readonly Expression<Func<ExecutionLease, bool>> Current =
        l => l.ReleasedAtUtc == null && l.Subtask.Cooperative && l.Subtask.BatchGroupId == l.Subtask.TaskId &&
            l.Subtask.Task.Status == TaskState.InProgress && l.Subtask.Task.User.IsActive &&
            (l.Subtask.Task.Mixed || l.Subtask.Task.Personal == (l.Subtask.Task.UserId == l.ProviderUserId)) &&
            (l.Subtask.Status == SubtaskStatus.Executing || l.Subtask.Status == SubtaskStatus.Assigned) &&
            l.Subtask.AssignedProviderId == l.ProviderUserId && l.Subtask.DeviceId == l.DeviceId &&
            l.Device.IsConnected && l.Device.ProviderUserId == l.ProviderUserId && l.Device.Provider.IsActive &&
            l.Device.ProtocolVersion >= HardwareCapabilitiesDto.NativeDecoderProtocol && l.Device.SupportsLanguage &&
            (l.Device.ProtocolVersion < HardwareCapabilitiesDto.ProfileProtocol || l.Subtask.Task.Type != TaskType.Train ||
                l.Device.HardwareCapabilitiesJson != null && l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Lora)) &&
            (l.Device.ProtocolVersion >= (l.Subtask.Task.Type == TaskType.Train
                ? HardwareCapabilitiesDto.TensorTrainingProtocol : HardwareCapabilitiesDto.TensorProtocol) ||
                l.Subtask.OnnxModelBlobUri == null ||
                !l.Subtask.OnnxModelBlobUri.Contains(LanguageStageDto.TensorMarker)) &&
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
                        l.Device.LastConnectionId), l.ExpiresAtUtc, l.Device.ProtocolVersion)));

    private static readonly Func<AppDbContext, Guid, DateTime, int, IAsyncEnumerable<Slot>> Cohort =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, DateTime now, int take) =>
            d.ExecutionLeases.Where(Current)
                .Where(l => l.Subtask.TaskId == job && l.ExpiresAtUtc > now)
                .OrderBy(l => l.Subtask.ShardIndex).Take(take)
                .Select(l => new Slot(new MemberRow(l.Subtask.TaskId, l.Subtask.Task.UserId,
                    l.Subtask.ShardIndex, l.Subtask.ShardCount, l.Subtask.ExecutionSpecJson,
                    l.Subtask.ShardIndex == 0 ? l.Subtask.Params : "", l.SubtaskId, l.Id, l.DeviceId, l.ProviderUserId,
                    l.Device.LastConnectionId!, l.Device.TotalRamBytes, l.AcquiredAtUtc), l.ExpiresAtUtc, l.Subtask.Task.Type,
                    l.Subtask.Task.Type == TaskType.Inference && l.Subtask.Task.SubmissionSha256 != null,
                    l.Device.NetworkMbps, l.Device.ProtocolVersion)));

    private const int MaxAdapterRanks = 256;
    private static readonly Func<AppDbContext, Guid, string, Guid?, bool, IAsyncEnumerable<AdapterRow>> Checkpoints =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, string owner, Guid? key, bool exactKey) =>
            d.Subtasks.TagWith("Language.Checkpoints")
                .Where(s => s.TaskId == job && s.Task.UserId == owner &&
                    (!exactKey && key == null || s.Task.BillingKeyId == key) && s.ReplacedById == null &&
                    (!exactKey || s.BatchGroupId == job && s.ResultsJson != null) &&
                    s.Task.Status == TaskState.Completed &&
                    s.Task.Type == TaskType.Train && s.Cooperative && s.Status == SubtaskStatus.Completed)
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.Id).Take(MaxAdapterRanks + 1)
                .Select(s => new AdapterRow(s.ShardIndex, s.ShardCount, s.Id, s.ExecutionSpecJson, s.ResultsJson,
                    s.ExecutionLeases.Where(l => l.ReleasedAtUtc != null && l.DeviceId == s.DeviceId && l.ProviderUserId == s.AssignedProviderId)
                        .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc).ThenByDescending(l => l.Id)
                        .Select(l => (Guid?)l.Id).FirstOrDefault())));

    internal async Task<WorkerProfile[]> CandidatesAsync(string owner, string prefix, int count, int ageMinutes,
        CancellationToken ct, decimal? hourly = null, RunTarget? target = null, bool training = false)
    {
        var since = time.GetUtcNow().UtcDateTime.AddMinutes(-ageMinutes);
        var selection = new WorkerOffers.Request(WorkerOffers.Engine.Language, owner, target ?? scope?.Target ?? RunTarget.Network,
            scope?.Quote?.ConservativeHourly ?? hourly, prefix);
        var candidates = new List<WorkerProfile>();
        await foreach (var item in WorkerOffers.ReadAsync(db, since, [], selection, ct))
            if (!training || item.LoraTraining)
                candidates.Add(item.LanguageProfile() with { MinimumHourly = item.Owner == owner ? 0m : item.MinimumHourly });
        return WorkerProfile.Window(candidates.OrderByDescending(c => c.Cached != null)
            .ThenByDescending(c => c.Link ?? 0).ThenBy(c => c.Latency ?? 10000)
            .ThenByDescending(c => Math.Min(c.MemoryLimit, c.Ram)).ThenBy(c => c.Id), count);
    }
    internal Task<SavedTask?> FindAsync(Guid job, string owner, CancellationToken ct) => Existing(db, job, owner, scope?.KeyId, ct);
    internal Task<AdapterRow[]> CheckpointsAsync(Guid job, string owner, CancellationToken ct) =>
        CheckpointsAsync(db, job, owner, scope?.KeyId, false, ct);

    internal static async Task<AdapterRow[]> CheckpointsAsync(AppDbContext database, Guid job, string owner,
        Guid? key, bool exactKey, CancellationToken ct)
    {
        var ranks = await Checkpoints(database, job, owner, key, exactKey).ToArrayAsync(ct);
        return ranks.Length <= MaxAdapterRanks ? ranks : throw new InvalidDataException("Too many adapter ranks.");
    }

    // Authorize the lease only. Opening a room and redeeming a ticket also
    // require the worker to support the pinned model.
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
                !row.Matches(members[index]))
                throw new UnauthorizedAccessException();
            if (row.Expires < expiry) expiry = row.Expires;
            index++;
        }
        if (index != members.Length || expiry <= time.GetUtcNow().UtcDateTime) throw new UnauthorizedAccessException();
        return expiry;
    }

    // A lease can expire or a device can reconnect before the room observes the socket close.
    internal async Task<int> MissingMemberAsync(ReservedMember[] members, CancellationToken ct)
    {
        var ids = members.Select(m => m.Lease.LeaseId).ToArray();
        var missing = Enumerable.Range(0, members.Length).ToHashSet();
        await foreach (var row in Reservations(db, ids, Guid.Empty, null, time.GetUtcNow().UtcDateTime).WithCancellation(ct))
        {
            if ((uint)row.Index < members.Length && row.Matches(members[row.Index]))
                missing.Remove(row.Index);
        }
        return missing.Count == 1 ? missing.Single() : -1;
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
        var deadlines = settings.AdditionalTransferSeconds > 0 && entries[0].Type == TaskType.Inference
            ? new DecoderDeadlines(settings) : null;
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
            spec.Job.ValidatePurpose();
            if (entries[i].ProtocolVersion < DecoderPlacement.Zip64Protocol &&
                (canonical.Model.RequiresZip64Reader || spec.Job.Model.RequiresZip64Reader))
                throw new UnauthorizedAccessException();
            var range = canonical.Layers[i];
            if (canonical.Model is not { Config: not null } || canonical.Workload == null ||
                spec.Job.Workload.TrainingOnly != canonical.Workload.TrainingOnly ||
                spec.Job.Workload.PhaseWeights != canonical.Workload.PhaseWeights ||
                spec.Job.Workload.SliceWeightRows != canonical.Workload.SliceWeightRows ||
                canonical.FrameLimit <= 0 || canonical.FrameLimit > settings.FrameBytes || canonical.Workload.ChunkTokens <= 0 ||
                canonical.Resume != spec.ResumeFromTaskId.HasValue || i > 0 && result[0].ResumeFromTaskId != spec.ResumeFromTaskId ||
                (canonical.Epochs > 0) != (entries[i].Type == TaskType.Train) ||
                stage.Model != canonical.Model.Repository || stage.Revision != canonical.Model.Commit ||
                stage.Index != i || stage.Count != entries.Length || stage.FirstLayer != cursor ||
                !spec.Job.Layers.AsSpan().SequenceEqual(canonical.Layers) ||
                stage.LayerCount != range.Count || range.Start != cursor || range.Count <= 0 ||
                stage.TotalLayers != canonical.Model.Config.NumHiddenLayers || stage.AdapterRank != canonical.Workload.AdapterRank)
                throw new InvalidDataException("Incompatible language stage.");
            if (range.Slice == null || i == entries.Length - 1) cursor = checked(cursor + range.Count);
            var source = i == 0 ? JsonSerializer.Deserialize<LanguageParameters>(row.Parameters, Json) : null;
            if (deadlines != null)
            {
                var shape = canonical.Model.Config.Shape;
                var reads = PipelinePlanner.ColdReads(shape, canonical.Workload, range, stage.DiskBytes);
                int passes = shape.Latent?.Loop is { } loop && loop.Overlap(range) > 0 ? loop.Cycles : 1;
                deadlines.Include(reads, entries[i].NetworkMbps, passes);
            }
            result[i] = new(row.Owner, new WorkerLease(row.Subtask, row.LeaseId, row.Device, row.Provider, row.Connection),
                new WorkerAssignment(canonical, i, row.Subtask, source?.Prompt, settings.StartupSeconds,
                    settings.WorkSeconds, settings.IdleSeconds, source?.Stop)
                {
                    StorageLimitBytes = canonical.Workload.PhaseWeights ? stage.DiskBytes : null
                }, row.Ram, row.Acquired, spec.ResumeFromTaskId,
                    source, entries[i].ApiCompletion);
        }
        var expiry = entries.Min(e => e.Expires);
        if (cursor != canonical!.Model.Config.NumHiddenLayers || (uint)authorized.Index >= result.Length ||
            !authorized.Matches(result[authorized.Index]) ||
            expiry <= time.GetUtcNow().UtcDateTime) throw new UnauthorizedAccessException();
        if (deadlines != null)
        {
            // Releasing a completed sequence does not read any weights.
            long calls = canonical.Workload.PhaseWeights ? canonical.MaximumGenerationCalls() - canonical.DecoderSequences : 0;
            for (int i = 0; i < result.Length; i++)
                result[i] = result[i] with { Assignment = deadlines.Apply(result[i].Assignment, calls) };
        }
        return (result, expiry);
    }

    internal async Task<JobEntity> InsertAsync(string user, LanguageTaskRequest command, PreparedJob prepared,
        CancellationToken ct, string? submissionSha256 = null, PipelineDecoder? pipeline = null)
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
        var source = new LanguageParameters(command.Prompt, command.DatasetUrl, command.DatasetSha256, command.Stop);
        // A preview may have selected repeated weight downloads. Recheck the live cohort
        // inside the grant transaction before committing to that fallback.
        var placement = prepared.Deferred;
        if (job.Workload.PhaseWeights && placement is { Original: not null })
            placement = placement with { Queued = true };
        foreach (var stage in prepared.Plan.Stages)
        {
            var member = LanguageStages.Create(job, stage, prepared.Preferred[stage.Index], now,
                command.ResumeFromTaskId, placement, stage.Index == 0 ? source : null);
            member.Task = task;
            task.Subtasks.Add(member);
        }
        var rates = pricing?.Value ?? new RateCard();
        var price = command.Type switch
        {
            TaskType.Train when command.MaxTrainingSteps is { } limit =>
                (trainingPrices ?? throw new AdmissionException(503, "Training prices unavailable."))
                    .Accept(user, command.TaskId, "language", limit, task.RequiredRamBytes, command.QuoteId, command.MaxCostUsd),
            TaskType.Train => rates.Compute(Math.Max(1, job.Epochs), task.RequiredRamBytes, 0, false, false, true),
            _ => prepared.Plan.Inference(rates, job.MaxNewTokens, pipeline)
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
