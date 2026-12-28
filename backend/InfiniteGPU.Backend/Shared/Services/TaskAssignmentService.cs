using System.Diagnostics;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Shared.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Shared.Services;

/// <summary>Orchestrates reservations and their terminal transitions. No hub or network calls inside transactions.</summary>
public sealed partial class TaskAssignmentService(
    DispatchStore store,
    DispatchWakeup wakeup,
    IExecutionPlanService executionPlans,
    IDistributedTrainingService training,
    IOptions<DispatchOptions> options,
    ILogger<TaskAssignmentService> logger,
    IProviderArtifactVerifier artifacts,
    IHubContext<TaskHub, ITaskHubClient>? hub = null,
    CompletionFeed? completions = null,
    ExecutionBroker? broker = null)
{
    private readonly DispatchOptions _limits = options.Value;

    public void SignalWork() => wakeup.Signal();

    internal async Task<IReadOnlyList<Assignment>> ReserveConnectedAsync(CancellationToken ct)
    {
        if (LiveWorkers.Count == 0) return [];
        // Check the owner's queue first even on small networks. A public backlog can
        // fill the candidate limit before either of the owner's PCs is considered.
        var owned = await store.PersonalWorkersAsync(ct);
        if (owned.Length != 0)
        {
            var personal = await ReserveBatchAsync(owned, ct, personalOnly: true);
            if (personal.Count > 0) return personal;
        }
        return await ReserveBatchAsync(LiveWorkers.Next(_limits.CandidateWindow), ct, scan: wakeup);
    }

    internal async Task<IReadOnlyList<Assignment>> ReserveBatchAsync(Guid[] devices, CancellationToken ct,
        bool personalOnly = false, DispatchWakeup? scan = null)
    {
        if (devices.Length == 0) return [];
        var grants = await store.AtomicAsync(
            token => store.ReserveAsync(devices, "", Guid.Empty, _limits.BatchSize, token,
                personalOnly: personalOnly, scan: scan), ct);
        if (grants?.Count > 0) Reserved(logger, grants.Count);
        return grants ?? [];
    }

    public Task<Assignment?> ClaimNextSubtaskAsync(string providerUserId, Guid deviceId, CancellationToken ct) =>
        ReserveOneAsync(Guid.Empty, providerUserId, deviceId, ct);

    public Task<Assignment?> AcceptSubtaskAsync(Guid subtaskId, string providerUserId, Guid deviceId,
        CancellationToken ct) =>
        subtaskId == Guid.Empty ? Task.FromResult<Assignment?>(null)
            : ReserveOneAsync(subtaskId, providerUserId, deviceId, ct);

    private async Task<Assignment?> ReserveOneAsync(Guid jobId, string providerId, Guid deviceId, CancellationToken ct)
    {
        if (deviceId == Guid.Empty || string.IsNullOrWhiteSpace(providerId)) return null;
        var grants = await store.AtomicAsync(
            token => store.ReserveAsync([deviceId], providerId, jobId, 1, token), ct);
        if (grants?.Count == 1) Reserved(logger, 1);
        return grants?.SingleOrDefault();
    }

    public Task<ProgressUpdate?> UpdateProgressAsync(WorkerLease lease, int progress, CancellationToken ct) =>
        store.AtomicAsync(token => store.RenewAsync(lease, progress, null, token), ct);

    public Task<ProgressUpdate?> UpdateEnvironmentAsync(
        WorkerLease lease, ExecutionEnvironmentUpdate environment, CancellationToken ct) =>
        store.AtomicAsync(token => store.RenewAsync(lease, null, environment, token), ct);

    public async Task<Completion?> CompleteSubtaskAsync(WorkerLease lease, SubmitResultDto submission, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        Started(logger, "Complete", lease.SubtaskId);
        if (!CompletionPolicy.TrySerialize(submission, lease, _limits.MaxResultBytes, out var json, out var files))
        {
            Ended(logger, "Complete", lease.SubtaskId, "Rejected", 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return null;
        }

        Completion? completion;
        try
        {
            if (files.Length != 0)
            {
                // Do no storage I/O under SQL locks. Validate ownership before probing blobs and
                // recheck the lease inside the transaction in case a retry or cancellation won.
                var work = await store.GetLeaseAsync(lease, ct);
                if (work is null || work.Cooperative) return null;
                if (work.Status != SubtaskStatus.Completed)
                {
                    if (CompletionPolicy.Validate(work, lease.SubtaskId, submission.Metrics, json, store.Now) is null)
                        return null;
                    if (work.ActivationOfferJson is { } offered)
                        files = ActivationOffer.Read(offered).AwaitingStorage(files);
                    if (work.RegionMaxOutputBytes is long limit)
                    {
                        if (!CompletionPolicy.BindRegionSizes(json, files) ||
                            !await artifacts.VerifyBoundedAsync(work.RequestorId, lease.LeaseId, files, limit, ct))
                            return null;
                    }
                    else if (files.Length != 0 && !await artifacts.VerifyAsync(work.RequestorId, lease.LeaseId, files, ct))
                        return null;
                }
            }
            completion = await store.AtomicAsync(async token =>
            {
                var work = await store.GetLeaseAsync(lease, token);
                if (work is null || work.Cooperative) return null;
                if (work.RegionMaxOutputBytes.HasValue && files.Length == 0) return null;
                var stored = work.StageId.HasValue && work.Type == TaskType.Inference && !work.Pipeline
                    ? ResultVocabulary.Bind(json, work.Spec) : json;
                if (work.Status == SubtaskStatus.Completed && work.Released.HasValue &&
                    string.Equals(work.PreviousResult, stored, StringComparison.Ordinal))
                    return await store.ReceiptAsync(lease.SubtaskId, true, token);

                // Output-reference chains deliberately do not extend retention in Publish.
                // A priced phase still needs every output from this attempt verified.
                var phase = work.TrainingRegion != null;
                if (phase && (work.RegionExpiresAtUtc is not { } expires ||
                    !RegionSources.VerifiedPhase(files, work.TaskId, lease.SubtaskId, expires))) return null;
                var receipt = CompletionPolicy.Validate(work, lease.SubtaskId, submission.Metrics, json,
                    store.Now, phaseOutputsVerified: phase);
                if (receipt == null) return null;
                if (work.RegionMaxOutputBytes.HasValue)
                    receipt = receipt with { RegionSpec = RegionSources.Publish(work.Spec, json, files) };
                if (work.ActivationOfferJson is { } offered)
                    receipt = ActivationOffer.Read(offered).PublishedResult();
                else if (!ReferenceEquals(stored, json))
                    receipt = receipt with { Json = stored };
                if (!await store.StartCompletionAsync(lease, work, receipt, token)) return null;

                if (work.Pipeline && work.StageId.HasValue)
                    await store.ReleasePipelineAsync(work, receipt, token);
                else if (receipt.Compiler || work.StageId.HasValue)
                    await executionPlans.ReleaseReadySuccessorsAsync(lease.SubtaskId, token);
                if (work.Type == TaskType.Train && work.GroupId.HasValue && !work.StageId.HasValue && !receipt.Compiler)
                    await training.CreateAggregatorIfReadyAsync(lease.SubtaskId, token);

                return await store.FinishCompletionAsync(lease.SubtaskId, work.TaskId, token, work.Pipeline ? work.GroupId : null);
            }, ct, retryConflict: true);
        }
        catch (GroupSettlementRefusedException)
        {
            // A refund can invalidate a previously funded reservation. The transaction rolled
            // back every credit. Retire this lease without executing the task a second time.
            Ended(logger, "Complete", lease.SubtaskId, "Refused", 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await FailAsync(lease, true, timeout.Token);
            return null;
        }
        catch (Exception ex)
        {
            Ended(logger, "Complete", lease.SubtaskId,
                ex is OperationCanceledException ? "Cancelled" : "RolledBack", 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }

        if (completion is not null)
        {
            wakeup.Signal();
        }
        Ended(logger, "Complete", lease.SubtaskId,
            completion is null ? "Rejected" : completion.Replay ? "Replayed" : "Committed",
            completion is { Replay: false } ? 1 : 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return completion;
    }

    /// <summary>Only the authenticated language broker invokes this after all participants cross its barrier.</summary>
    internal async Task<bool> CompleteGroupAsync(
        IReadOnlyList<(WorkerLease Lease, SubmitResultDto Result)> participants, CancellationToken ct)
    {
        if (participants.Count < 1 || participants.Count > _limits.BatchSize) return false;
        var started = Stopwatch.GetTimestamp();
        var first = participants[0].Lease.SubtaskId;
        var outcome = "Rejected";
        var settled = 0;
        Started(logger, "CompleteGroup", first);
        try
        {
            var submissions = new Dictionary<Guid, GroupSubmission>(participants.Count);
            var devices = new HashSet<Guid>();
            foreach (var (lease, result) in participants)
            {
                if (string.IsNullOrWhiteSpace(lease.ConnectionId) || !devices.Add(lease.DeviceId) ||
                    !CompletionPolicy.TrySerialize(result, lease, _limits.MaxResultBytes, out var json, out _) ||
                    !submissions.TryAdd(lease.LeaseId, new GroupSubmission(lease, result, json))) return false;
            }

            var completed = await store.AtomicAsync(token => store.CompleteGroupAsync(submissions, token), ct, retryConflict: true);
            if (completed is null) return false;
            settled = completed.Count;
            outcome = settled == 0 ? "Replayed" : "Committed";
            if (settled == 0) return true;
            if (completed[0].TaskCompleted) completions?.EndAttempt(completed[0].Subtask.TaskId, terminal: true);
            wakeup.Signal();
            if (hub is not null)
            {
                try
                {
                    var outputs = submissions.Values.ToDictionary(p => p.Lease.SubtaskId, p => p.Result.Outputs);
                    await DispatchEvents.GroupCompletedAsync(hub.Clients, completed, outputs)
                        .WaitAsync(TimeSpan.FromSeconds(_limits.SweepSeconds), ct);
                }
                catch (Exception ex)
                {
                    // Persistence is already committed. A disconnected observer can reload its task.
                    logger.LogWarning(new EventId(7104, "GroupNotificationFailed"),
                        "Could not notify the owner of job {JobId} after commit, reason {ExceptionType}", first, ex.GetType().Name);
                }
            }
            return true;
        }
        catch (GroupSettlementRefusedException)
        {
            outcome = "Refused";
            // The payment transaction was rolled back. Retire only this exact live
            // cohort, even if its socket closed while the transaction was running.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await FailAsync(participants[0].Lease, true, timeout.Token);
            return false;
        }
        catch (Exception ex)
        {
            outcome = ex is OperationCanceledException ? "Cancelled" : "RolledBack";
            throw;
        }
        finally
        {
            Ended(logger, "CompleteGroup", first, outcome, settled, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    public Task<Failure?> FailSubtaskAsync(WorkerLease lease, CancellationToken ct) => FailAsync(lease, false, ct);

    internal Task<Failure?> FailRoomAsync(WorkerLease reservation, bool sessionFault, CancellationToken ct) =>
        FailAsync(reservation, false, ct, sessionFault, room: true);

    private async Task<Failure?> FailAsync(WorkerLease lease, bool settlementRefused, CancellationToken ct,
        bool sessionFault = false, bool room = false)
    {
        if (!lease.IsValid) return null;
        var started = Stopwatch.GetTimestamp();
        Started(logger, "Fail", lease.SubtaskId);
        // Worker exceptions can contain signed URLs, paths and customer input. Publish a stable reason.
        var reason = sessionFault ? "Distributed session stopped without an identified worker failure" :
            settlementRefused ? "Could not settle this calculation" : "The worker could not finish this calculation";
        var failure = await store.AtomicAsync(
            token => store.FailAsync(lease, reason, token, StopAfterOutput, settlementRefused, sessionFault, room), ct);
        if (failure is not null)
        {
            if (failure.Subtask.Cooperative)
                completions?.EndAttempt(failure.Subtask.TaskId, failure.TaskFailed, failed: true);
            wakeup.Signal();
        }
        Ended(logger, "Fail", lease.SubtaskId, failure is null ? "Rejected" : "Committed",
            failure is null ? 0 : 1, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return failure;
    }

    public Task<bool> CancelTaskAsync(Guid taskId, string requestorUserId, CancellationToken ct) =>
        CancelAsync(taskId, requestorUserId, null, ct);

    // The last HTTP reader vanished before any output. This cleanup is bound to the exact
    // original request and must still release its leases if the account was just disabled.
    internal Task<bool> AbandonCompletionAsync(Guid taskId, string owner, string digest, CancellationToken ct) =>
        digest is { Length: 64 } ? CancelAsync(taskId, owner, digest, ct) : Task.FromResult(false);

    private async Task<bool> CancelAsync(Guid taskId, string requestorUserId, string? abandonedDigest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requestorUserId) || taskId == Guid.Empty) return false;
        var started = Stopwatch.GetTimestamp();
        Started(logger, "Cancel", taskId);
        var reason = abandonedDigest == null ? "Cancelled by requester" : "Completion abandoned before output";
        var cancelled = await store.AtomicAsync(token => store.StopTasksAsync([taskId], requestorUserId,
            reason, store.Now, token, abandonedDigest), ct);
        if (cancelled is not null)
        {
            completions?.EndAttempt(taskId, terminal: true, failed: true);
            wakeup.Signal();
            if (broker != null) await broker.AbortTaskAsync(taskId, requestorUserId);
        }
        Ended(logger, "Cancel", taskId, cancelled is null ? "Rejected" : "Committed",
            cancelled is null ? 0 : 1, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return cancelled is not null;
    }

    public async Task<IReadOnlyList<Failure>> RecoverExpiredAsync(CancellationToken ct)
    {
        var expired = await store.FindExpiredAsync(ct);
        if (expired.Count == 0) return [];
        var result = await store.AtomicAsync(token => store.RecoverAsync(expired, token, StopAfterOutput), ct);
        if (result?.Count > 0)
        {
            Recovered(logger, result.Count, result.Count(x => x.WasReassigned));
            if (completions != null)
                foreach (var item in result.Where(x => x.Subtask.Cooperative).DistinctBy(x => x.Subtask.TaskId))
                    completions.EndAttempt(item.Subtask.TaskId, item.TaskFailed, failed: true);
            wakeup.Signal();
        }
        return result ?? [];
    }

    private bool StopAfterOutput(Guid taskId) => completions?.StopAfterOutput(taskId) == true;

    [LoggerMessage(7100, LogLevel.Debug, "Reserved {Count} jobs for available workers")]
    private static partial void Reserved(ILogger logger, int count);

    [LoggerMessage(7101, LogLevel.Information, "Starting {Operation} for job {JobId}")]
    private static partial void Started(ILogger logger, string operation, Guid jobId);

    [LoggerMessage(7102, LogLevel.Information, "{Operation} on {JobId} ended with {Outcome}, {Count} transitions in {ElapsedMs} ms")]
    private static partial void Ended(ILogger logger, string operation, Guid jobId, string outcome, int count, double elapsedMs);

    [LoggerMessage(7103, LogLevel.Warning, "Recovered {Count} expired jobs, {Requeued} queued for another worker")]
    private static partial void Recovered(ILogger logger, int count, int requeued);
}
