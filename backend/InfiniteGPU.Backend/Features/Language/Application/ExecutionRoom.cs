using System.Diagnostics;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.Backend.Features.Language.Application;

/// <summary>Coordinates liveness and settlement. Model execution, tokenization and gradients stay on providers.</summary>
internal sealed class ExecutionRoom
{
    private readonly LanguageOptions _limits;
    private readonly IServiceScopeFactory _services;
    private readonly Func<ReservedMember[], CancellationToken, Task<DateTime>> _checkLeases;
    private readonly IHubContext<TaskHub, ITaskHubClient> _hub;
    private readonly RelayQuota _quota;
    private readonly ILogger _log;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stop;
    private readonly PeerLink[] _links;
    private readonly CodebookTransfers? _codes;
    private readonly TaskCompletionSource<WorkerReady>[] _ready;
    private readonly TaskCompletionSource<WorkerResult>[] _reports;
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _relayReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource[] _closed;
    private readonly int[] _taken;
    private readonly int _relayFrameBytes;
    private readonly AdapterRow[] _checkpoints;
    private readonly DateTime _firstExpiry;
    private readonly Lock _abortGate = new();
    private readonly CompletionFeed? _completions;
    private string _prefix = "";
    private Task? _aborted;
    private int _failedIndex = -1;
    private int _awaitingControl;
    private long _remaining;
    private long _beginTimestamp;
    private long _maximumCalls;
    private long _progressStamp;
    private double _progressCredit = 32;
    private int _lastProgress;
    private long _lastPublish;
    private Task? _notification;
    private volatile bool _committed;

    public ReservedMember[] Members { get; }
    public Guid JobId => Members[0].Assignment.Job.TaskId;
    private WorkerAssignment Schedule => Members[0].Assignment;
    internal int LinkSeconds => Schedule.LinkSeconds;
    internal int ControlSeconds => _limits.ConnectSeconds + Schedule.StartupSeconds + Schedule.WorkSeconds;
    internal int AdditionalTransferSeconds => Math.Max(0, Schedule.StartupSeconds - _limits.StartupSeconds +
        Schedule.WorkSeconds - _limits.WorkSeconds);
    public DateTime ExpiresUtc { get; }
    public CancellationToken Lifetime { get; }

    internal ExecutionRoom(ReservedMember[] members, AdapterRow[] checkpoints, DateTime firstExpiry,
        LanguageOptions limits, RelayQuota quota, IServiceScopeFactory services,
        Func<ReservedMember[], CancellationToken, Task<DateTime>> checkLeases, TimeProvider clock,
        IHubContext<TaskHub, ITaskHubClient> hub, ILogger log, CancellationToken stop, CompletionFeed? completions)
    {
        Members = members;
        _checkpoints = checkpoints;
        _firstExpiry = firstExpiry;
        _awaitingControl = members.Length;
        _limits = limits;
        _services = services;
        _checkLeases = checkLeases;
        _completions = completions;
        _hub = hub;
        _quota = quota;
        _clock = clock;
        _log = log;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Lifetime = _stop.Token;
        _remaining = limits.MaxRelayMiB * 1048576L;
        var job = members[0].Assignment.Job;
        if (job.Model.Config.Hybrid?.Feedback != null) _codes = new(job);
        // The planner reserves 2 KiB for the operation and segment headers around one FP32 chunk.
        // Do not allocate a model-wide frame on a link assigned a much smaller chunk.
        _relayFrameBytes = (int)Math.Min(job.FrameLimit, job.MaximumFrameBytes());
        _links = members.Select(_ => new PeerLink()).ToArray();
        _ready = members.Select(_ => new TaskCompletionSource<WorkerReady>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        _reports = members.Select(_ => new TaskCompletionSource<WorkerResult>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        _closed = members.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        _taken = new int[members.Length];
        ExpiresUtc = clock.GetUtcNow().UtcDateTime.AddSeconds(limits.ConnectSeconds);
    }

    internal Task AbortAsync()
    {
        lock (_abortGate) return _aborted ??= _stop.CancelAsync();
    }

    internal bool CanJoin(int index) =>
        !Lifetime.IsCancellationRequested && !_committed && (uint)index < _taken.Length &&
        Volatile.Read(ref _taken[index]) == 0 && _clock.GetUtcNow().UtcDateTime < ExpiresUtc;

    internal bool TryReserveSocket(int index, int? link)
    {
        if (link is not { } target) return CanJoin(index) && Interlocked.CompareExchange(ref _taken[index], 1, 0) == 0;
        return !Lifetime.IsCancellationRequested && !_committed && target > 0 && target < Members.Length &&
            (index == 0 || index == target) && _started.Task.IsCompletedSuccessfully &&
            !_reports[index].Task.IsCompleted && _links[target].TryReserve(index == 0);
    }

    internal async Task RunAsync()
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        var watcher = WatchAsync(watch.Token);
        try
        {
            _completions?.Started(JobId, Members[0].Owner, Members[0].Lease.LeaseId);
            var untilConnected = ExpiresUtc - _clock.GetUtcNow().UtcDateTime;
            if (untilConnected <= TimeSpan.Zero) throw new TimeoutException();
            try { await _connected.Task.WaitAsync(untilConnected, _clock, Lifetime); }
            catch (TimeoutException)
            {
                var missing = Enumerable.Range(0, Members.Length).Where(i => Volatile.Read(ref _taken[i]) == 0).ToArray();
                if (missing.Length == 1) RecordDisconnect(missing[0]);
                throw;
            }
            _stop.CancelAfter(TimeSpan.FromSeconds(Schedule.StartupSeconds));
            var readyTasks = _ready.Select(r => r.Task).ToArray();
            var ready = await Task.WhenAll(readyTasks).WaitAsync(Lifetime);
            var job = Members[0].Assignment.Job;
            if (ready.Any(w => w.InitialVersion != ready[0].InitialVersion) ||
                ready.Skip(1).Any(w => w.TotalSteps != 0) || job.Epochs > 0 && ready[0].TotalSteps % job.Epochs != 0)
                throw new InvalidDataException("Workers did not restore the same version.");
            await _checkLeases(Members, Lifetime);
            _stop.CancelAfter(TimeSpan.FromSeconds(Schedule.WorkSeconds));
            _beginTimestamp = Stopwatch.GetTimestamp();
            _maximumCalls = CallLimit(job, ready[0].TotalSteps);
            _started.TrySetResult();
            var links = _links[1..];
            // A link is redeemed only after all weights have loaded. Its timeout starts here, not at
            // ticket issuance. The broker still enforces a deadline if neither side opens its socket.
            await Task.WhenAll(links.Select(l => l.Connected))
                .WaitAsync(TimeSpan.FromSeconds(_limits.IdleSeconds), _clock, Lifetime);
            // All ICE negotiations run concurrently. No activation enters the relay until
            // the minimum traffic for the actual indirect routes fits the task allowance.
            var direct = await Task.WhenAll(links.Select(l => l.Negotiated)).WaitAsync(Lifetime);
            using (var routes = _services.CreateScope())
                routes.ServiceProvider.GetRequiredService<RecentRoutes>().Observe(Members, direct);
            if (!RelayTraffic.Minimum(job, ready[0]).Fits(direct, _remaining))
                throw new IOException("The required input exceeds this job's relay allocation.");
            _relayReady.TrySetResult();
            var reports = await Task.WhenAll(_reports.Select(r => r.Task)).WaitAsync(Lifetime);
            await Task.WhenAll(links.Select(l => l.Closed)).WaitAsync(TimeSpan.FromSeconds(2), Lifetime);
            ValidateGroup(job, ready[0].TotalSteps, _lastProgress, reports, Array.ConvertAll(links,
                l => l.Receipt ?? throw new InvalidDataException("Incomplete peer exchange.")));
            // Settlement checks all reservations in SQL and releases them. Stop the observer first so
            // that a successful commit cannot be mistaken for an unrelated revocation.
            await watch.CancelAsync();
            await watcher;
            Lifetime.ThrowIfCancellationRequested();
            // Build all receipts at exactly one timestamp for idempotent retries.
            var now = _clock.GetUtcNow().UtcDateTime;
            var participants = Members.Select((member, i) => (member.Lease,
                RunReports.Create(member, ready[i], reports[i], now, i == 0 ? _codes?.Receipts : null))).ToArray();
            await using var scope = _services.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();
            if (!await dispatcher.CompleteGroupAsync(participants, Lifetime))
                throw new InvalidOperationException("The reservation expired or could not be settled.");
            _committed = true;
            if (_codes == null) _completions?.EndAttempt(JobId, terminal: true);
            _accepted.TrySetResult();
            scope.ServiceProvider.GetRequiredService<RecentRoutes>().Remember(Members, reports[0].Paths);
            _log.LogInformation("Model task {TaskId} committed on {Workers} workers, {Direct} direct links, {Bytes} relay bytes",
                JobId, Members.Length, reports[0].DirectLinks, _limits.MaxRelayMiB * 1048576L - _remaining);
            await Task.WhenAll(_closed.Select(x => x.Task)).WaitAsync(TimeSpan.FromSeconds(10), Lifetime);
        }
        catch (Exception e)
        {
            if (!_committed)
            {
                _log.LogWarning("Model task {TaskId} aborted before settlement ({Reason})", JobId, e.GetType().Name);
                await AbortAsync();
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await using var scope = _services.CreateAsyncScope();
                    var dispatcher = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();
                    var failed = Volatile.Read(ref _failedIndex);
                    if (failed < 0)
                        failed = await scope.ServiceProvider.GetRequiredService<LanguageStore>()
                            .MissingMemberAsync(Members, timeout.Token);
                    // An unidentified room fault is recorded separately from a worker incident.
                    var reservation = failed >= 0 ? Members[failed].Lease : Members[0].Lease;
                    await dispatcher.FailRoomAsync(reservation, sessionFault: failed < 0, timeout.Token);
                }
                catch (Exception recovery)
                {
                    _log.LogWarning("Reservation recovery deferred to expiry for {TaskId} ({Reason})", JobId, recovery.GetType().Name);
                }
            }
        }
        finally
        {
            await AbortAsync();
            await watcher;
            _stop.Dispose();
        }
    }

    private async Task SaveCodesAsync(ReservedMember member, IMessageChannel channel, CodebookTransfers pending,
        CancellationToken ct)
    {
        var file = pending.Next(member.Lease.SubtaskId);
        await using var scope = _services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<TaskArtifactStorage>();
        var grant = await storage.UploadAsync(file, member.Owner, member.Lease.LeaseId, ct);
        await channel.SendJsonAsync(MessageKind.Upload, new UploadTarget(grant.Uri.AbsoluteUri, file.ToString()), ct);
        var receipt = (await channel.ReceiveAsync(ClusterProtocol.ReportBytes, ct)).Read<CodebookReceipt>(MessageKind.Codes);
        pending.Record(receipt);
        await storage.ConfirmAsync(file, member.Owner, member.Lease.LeaseId, receipt.Bytes, ct);
        await channel.SendAsync(MessageKind.CodesAccepted, default, ct);
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        var next = _firstExpiry;
        var poll = TimeSpan.FromSeconds(Math.Min(_limits.IdleSeconds, 30));
        try
        {
            while (true)
            {
                var due = next - _clock.GetUtcNow().UtcDateTime;
                if (due > TimeSpan.Zero) await Task.Delay(due < poll ? due : poll, _clock, ct);
                ct.ThrowIfCancellationRequested();
                next = await _checkLeases(Members, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.LogWarning("Model task {TaskId} lost its reservation ({Reason})", JobId, ex.GetType().Name);
            await AbortAsync();
        }
    }

    private void RecordDisconnect(int index)
    {
        if (!Lifetime.IsCancellationRequested && !_committed)
            Interlocked.CompareExchange(ref _failedIndex, index, -1);
    }

    internal async Task AttachAsync(int index, int? target, IMessageChannel channel, CancellationToken requestAborted)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, Lifetime);
        var ct = lifetime.Token;
        try
        {
            if (target is { } worker)
            {
                // Disposing one half of a completed duplex relay aborts its HTTP request. The room
                // outlives that transport until every control connection acknowledges completion.
                await _links[worker].AttachAsync(index == 0,
                    new ParticipantChannel(channel, () => RecordDisconnect(index)), JobId, worker, _limits.IdleSeconds,
                    _maximumCalls, FrameAllowance, Charge, _relayReady.Task, Lifetime);
                return;
            }
            if (_clock.GetUtcNow().UtcDateTime >= ExpiresUtc) throw new TimeoutException();
            if (Interlocked.Decrement(ref _awaitingControl) == 0) _connected.TrySetResult();
            try { await ControlAsync(index, channel, ct); }
            finally { _closed[index].TrySetResult(); }
        }
        catch (Exception ex)
        {
            if (!Lifetime.IsCancellationRequested && !_committed)
            {
                if (!target.HasValue) RecordDisconnect(index);
                _log.LogWarning("Model worker {Index} disconnected from {TaskId} on {Path} ({Reason}, {Site})",
                    index, JobId, target.HasValue ? "link" : "control", ex.GetType().Name, ex.TargetSite?.Name);
                await AbortAsync();
            }
        }
    }

    private async Task ControlAsync(int index, IMessageChannel channel, CancellationToken ct)
    {
        var member = Members[index];
        var assignment = member.Assignment;
        // Early arrivals can fetch weights while slower machines start their native process. The
        // local timer must also allow for that skew before the server starts its shared countdown.
        if (!_connected.Task.IsCompletedSuccessfully)
        {
            var skew = Math.Clamp((int)Math.Ceiling((ExpiresUtc - _clock.GetUtcNow().UtcDateTime).TotalSeconds),
                0, _limits.ConnectSeconds);
            if (assignment.StartupSeconds + skew > 86400) await _connected.Task.WaitAsync(ct);
            else assignment = assignment with { StartupSeconds = assignment.StartupSeconds + skew };
        }
        await channel.SendAsync(MessageKind.Assignment, ControlPayload.Encode(assignment), ct);
        if (index == 0 && assignment.Job.Workload.LeaderMediaFileBytes > 0)
        {
            await using var scope = _services.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<TaskArtifactStorage>();
            var media = ProjectedMedia.Validate(member);
            for (int i = 0; i < media.Items.Length; i++)
            {
                (await channel.ReceiveAsync(0, ct)).Ensure(MessageKind.GetMedia);
                var prompt = ProjectedMedia.Sign(member, media.Layout, media.Items[i], storage);
                await channel.SendAsync(MessageKind.Media, ControlPayload.Encode(prompt), ct);
            }
        }
        if (index == 0 && member.Assignment.Job.DatasetBytes > 0)
        {
            (await channel.ReceiveAsync(0, ct)).Ensure(MessageKind.GetDataset);
            if (!ArtifactReference.TryParse(member.Source?.DatasetUrl, out var file) || file.TaskId != JobId ||
                file.FileType != TaskUploadFileType.Input || member.Source?.DatasetSha256 is not { Length: 64 } digest)
                throw new InvalidDataException("Dataset reference missing.");
            await using var scope = _services.CreateAsyncScope();
            var read = await scope.ServiceProvider.GetRequiredService<ITaskUploadUrlService>()
                .GenerateReadUrlAsync(member.Lease.ProviderId, JobId, file.SubtaskId, file.FileType,
                    file.InputName, file.FileExtension, ct);
            await channel.SendJsonAsync(MessageKind.Dataset, new DatasetSource(read.AbsoluteUri, digest), ct);
        }
        int restored = 0;
        if (member.Assignment.Job.Resume)
        {
            (await channel.ReceiveAsync(0, ct)).Ensure(MessageKind.GetCheckpoint);
            await using var scope = _services.CreateAsyncScope();
            var sources = scope.ServiceProvider.GetRequiredService<AdapterStorage>().Resolve(member, _checkpoints);
            restored = sources.Version;
            await channel.SendJsonAsync(MessageKind.Checkpoint, sources, ct);
        }
        var ready = (await channel.ReceiveAsync(2048, ct)).Read<WorkerReady>(MessageKind.Ready);
        RunReports.CheckReady(member, ready);
        if (ready.InitialVersion != restored) throw new InvalidDataException("Unexpected checkpoint version.");
        _ready[index].TrySetResult(ready);
        await _started.Task.WaitAsync(ct);
        await channel.SendAsync(MessageKind.Begin, default, ct);
        bool adapter = TensorTraining.OwnsCheckpoint(member.Assignment.Definition);
        bool uploaded = false;
        while (true)
        {
            var message = await channel.ReceiveAsync(ClusterProtocol.ReportBytes, ct);
            if (message.Kind == MessageKind.Progress && index == 0 && !uploaded)
            {
                var progress = message.Read<ClusterProgress>(MessageKind.Progress);
                await ProgressAsync(progress, ready, ct);
                continue;
            }
            if (message.Kind == MessageKind.SaveAdapter && message.Body.Length == 0 && adapter && !uploaded)
            {
                await using var scope = _services.CreateAsyncScope();
                var grant = await scope.ServiceProvider.GetRequiredService<ITaskUploadUrlService>()
                    .GenerateUploadUrlAsync(member.Lease.ProviderId, JobId, member.Lease.SubtaskId,
                        TaskUploadFileType.Output, "adapter", "safetensors", ct);
                await channel.SendJsonAsync(MessageKind.Upload, new UploadTarget(grant.UploadUri, grant.BlobUri), ct);
                uploaded = true;
                continue;
            }

            if (message.Kind == MessageKind.SaveCodes && message.Body.Length == 0 &&
                index == 0 && _codes != null && !uploaded)
            {
                await SaveCodesAsync(member, channel, _codes, ct);
                continue;
            }

            var result = message.Read<WorkerResult>(MessageKind.Completed);
            if (index == 0 ? _links.Skip(1).Any(l => !l.Established) : !_links[index].Established)
                throw new InvalidDataException("Missing peer.");
            if (uploaded != adapter) throw new InvalidDataException("Missing adapter upload.");
            var work = (await _ready[0].Task).TotalSteps;
            RunReports.Check(member, ready, result, work, Stopwatch.GetElapsedTime(_beginTimestamp).TotalSeconds);
            if (index == 0) _codes?.Check(result);
            if (index == 0 && result.Text != null && !member.Assignment.Job.JsonLines &&
                (!result.Text.StartsWith(_prefix, StringComparison.Ordinal) ||
                    member.Assignment.Stop?.Any(s => result.Text.Contains(s, StringComparison.Ordinal)) == true))
                throw new InvalidDataException("Worker changed a published prefix.");
            if (uploaded)
            {
                await using var scope = _services.CreateAsyncScope();
                var key = new ArtifactAddress(JobId, member.Lease.SubtaskId, TaskUploadFileType.Output, "adapter", "safetensors");
                await scope.ServiceProvider.GetRequiredService<TaskArtifactStorage>()
                    .ConfirmAsync(key, member.Owner, member.Lease.LeaseId, result.AdapterBytes, ct);
            }
            _reports[index].TrySetResult(result);
            await _accepted.Task.WaitAsync(ct);
            await channel.SendAsync(MessageKind.Accepted, default, ct);
            return;
        }
    }

    private static long CallLimit(ClusterJob job, int work) => job.Epochs > 0
        ? job.TensorParallel ? job.MaximumTrainingCalls(job.Layers[1].Slice!, work)
            : checked(2L * work * (job.SequencesPerStep + 1))
        : job.MaximumPeerCalls();

    private static long Chunks(long positions, int chunk) => 1 + (positions - 1) / chunk;

    internal static void ValidateGroup(ClusterJob job, int work, int progress,
        WorkerResult[] reports, PeerLink.Traffic[] links)
    {
        if (reports.Length != job.Layers.Length || reports.Length != links.Length + 1)
            throw new InvalidDataException("Incomplete execution group.");
        var leader = reports[0];
        // A standalone audio decoder still runs its codebook projection separately for
        // every generated frame. With peers their calls already exclude this local step.
        if (reports.Length == 1 && job.Model.Config.Hybrid?.Feedback != null && job.Epochs == 0)
        {
            if (leader.Usage?.GeneratedTokens is not { } frames || frames.Length != job.DecoderSequences ||
                frames.Any(n => n < 1 || n > job.MaxNewTokens))
                throw new InvalidDataException("Missing audio frame counts.");
            leader = leader with { Calls = checked(leader.Calls - frames.Sum()) };
        }
        var loop = job.Model.Config.Latent?.Loop;
        // A release occurs once per sequence. Each chunk crosses an unsplit
        // stage once, while a split loop revisits its physical owners.
        int visits = loop?.Visits(job.Layers[reports.Length > 1 ? 1 : 0]) ?? 1;
        int calls = reports.Length > 1 ? reports[1].Calls : leader.Calls;
        if (visits > 1) calls = (calls - job.DecoderSequences) / visits + job.DecoderSequences;
        int ExtraCalls(int index) => checked(((loop?.Visits(job.Layers[index]) ?? 1) - 1) * (calls - job.DecoderSequences));
        if (leader.Index != 0 || leader.TokenCount <= 0 || work < 1 || progress < 1 || progress > work ||
            reports.Any(r => r.Version != leader.Version || r.TokenCount != leader.TokenCount) ||
            leader.DirectLinks != links.Count(l => l.Direct) || leader.Paths != null && leader.Paths.Length != links.Length ||
            calls < 1 || calls > CallLimit(job, work))
            throw new InvalidDataException("The workers did not agree on the result.");
        var logicalLeader = loop == null ? leader : leader with { Calls = checked(leader.Calls - ExtraCalls(0)) };
        TensorCalls tensor = default;
        long packedFrames = 0;
        if (job.TensorParallel && job.Workload.Training)
            packedFrames = TensorTraining.MeasureFrames(job, work, progress, leader);
        else if (job.TensorParallel)
            tensor = CheckTensorCalls(job, work, progress, leader);
        else CheckCalls(job, work, progress, logicalLeader, calls);

        long sent = 0, received = 0;
        for (int i = 0; i < links.Length; i++)
        {
            var link = links[i];
            var peer = reports[i + 1];
            long expected = job.Layers[i + 1].Slice is { } rank
                ? packedFrames > 0 ? TensorTraining.Calls(job.Model.Config.Shape, job.Workload, rank, packedFrames, work)
                    : tensor.For(rank)
                : checked(calls + ExtraCalls(i + 1));
            if (peer.Index != i + 1 || peer.Calls != expected || peer.Paths != null ||
                peer.DirectLinks != (link.Direct ? 1 : 0) || peer.InitialLoss != null || peer.Loss != null ||
                leader.Paths != null && (uint)leader.Paths[i].Exchanges > peer.Calls)
                throw new InvalidDataException("Incompatible peer report.");
            if (!link.Direct && (link.Exchanges != peer.Calls || peer.SentBytes != link.ToLeader || peer.ReceivedBytes != link.ToWorker))
                throw new InvalidDataException("Relay traffic does not match the peer report.");
            CheckTransfer(job, work, logicalLeader, peer, link, calls, tensor.Generated);
            // The leader snapshots totals before disposing the pipeline. Followers include its final Finish frame.
            sent = checked(sent + peer.ReceivedBytes - (link.Direct ? PeerLink.DirectHeader : PeerLink.SocketHeader));
            received = checked(received + peer.SentBytes);
        }
        if (leader.SentBytes != sent || leader.ReceivedBytes != received)
            throw new InvalidDataException("Inconsistent aggregate transfer counts.");
    }

    private static TensorCalls CheckTensorCalls(ClusterJob job, int work, int progress, WorkerResult leader)
    {
        if (leader.Usage is not { PromptTokensBySequence: not null } usage)
            throw new InvalidDataException("A tensor group requires per-sequence counters.");
        var physical = GenerationWork.Measure(job, usage);
        var calls = TensorCalls.Measure(job, usage, physical.Calls, physical.Generated);
        if (work != job.MaximumOutputSteps() || physical.Generated < job.DecoderSequences || physical.Generated > work ||
            (job.JsonLines ? progress != work : progress != physical.Generated) ||
            leader.TokenCount != physical.Positions || leader.Calls != calls.Leader)
            throw new InvalidDataException("Incomplete tensor reductions.");
        return calls;
    }

    private static void CheckTransfer(ClusterJob job, int work, WorkerResult leader, WorkerResult peer, PeerLink.Traffic link,
        int logicalCalls, long generated)
    {
        // No activation data is retained. The model fixes the number of hidden-state elements per
        // position even if a particular BF16 packet needs the full FP32 representation.
        bool last = peer.Index == job.Layers.Length - 1;
        long positions = peer.TokenCount;
        var config = job.Model.Config;
        long states = checked(positions * config.StateWidth);
        long inputs = checked(states + job.SourcePositions() * config.HiddenSize);
        long outputs = last ? checked((long)(leader.Calls - logicalCalls) * config.HiddenSize) : states;
        // A projected rotary grid sends an exact time, row and column for every position.
        // This payload is independent of BF16 compression and is never echoed by a follower.
        int addresses = job.TensorParallel ? 0 :
            DecoderPayload.AddressesPerRow(config.Delta?.Streams?.Lexical, job.Layers[peer.Index]);
        long sideBytes = checked(positions * (job.Workload.PositionBytes(config.Shape) + (long)addresses * sizeof(int)));
        long packedBytes = 0;
        if (job.TensorParallel && job.Workload.Training)
        {
            var rank = job.Layers[peer.Index].Slice!;
            inputs = outputs = TensorTraining.WireElements(config.Shape, job.Workload, rank, positions, work);
            packedBytes = TensorTraining.PackedBytes(config.Shape, rank, positions, (long)work * job.SequencesPerStep);
            sideBytes = 0;
        }
        else if (job.TensorParallel)
        {
            var rank = job.Layers[peer.Index].Slice!;
            inputs = outputs = config.StateSpace is { } state
                ? checked(positions * (config.HiddenSize + (long)state.Projected) * config.NumHiddenLayers)
                : checked(positions * config.HiddenSize * TensorCalls.RowsPerPosition(config, rank));
            if (rank.Heads > 0) inputs = checked(inputs + job.SourcePositions() * config.HiddenSize);
            if (rank.TokenCount > 0) inputs = checked(inputs + generated * config.HiddenSize);
            sideBytes = checked((rank.Heads == 0 ? 0 : sideBytes * TensorCalls.ExecutedLayers(config)) +
                positions * TensorSlice.RouteBytes(config.Shape));
            if (rank.Heads > 0 && TensorSelection.For(config.Shape) is { } selection)
            {
                if (leader.Usage is not { PromptTokensBySequence: { } prompts } usage)
                    throw new InvalidDataException("Missing lengths for indexed attention.");
                for (int i = 0; i < prompts.Length; ++i)
                    sideBytes = checked(sideBytes + selection.GenerationBytes(config.Shape, job.Workload,
                        prompts[i], usage.GeneratedTokens[i]));
            }
        }
        long returned = 0;
        if (!job.TensorParallel && config.Latent is { } latent)
        {
            var layers = job.Layers[peer.Index];
            long repeated = checked(states * ((latent.Loop?.Visits(layers) ?? 1) - 1));
            inputs = checked(inputs + repeated);
            outputs = checked(outputs + repeated);
            if (latent.Index is { } index && (latent.Shared(layers.Start) || !last && latent.Shared(layers.End)))
            {
                if (leader.Usage is not { PromptTokensBySequence: { } prompts } usage)
                    throw new InvalidDataException("Missing lengths for shared attention.");
                long ranked = prompts.Select((n, i) => Math.Max(0, (long)n + usage.GeneratedTokens[i] - 1 - index.Budget)).Sum();
                long bytes = checked(ranked * index.Budget * sizeof(int));
                if (latent.Shared(layers.Start)) sideBytes = checked(sideBytes + bytes);
                if (!last && latent.Shared(layers.End)) returned = bytes;
            }
        }
        if (job.Epochs > 0 && !job.TensorParallel)
        {
            // A projection on the last stage receives target IDs. Other stages exchange both
            // forward activations and backward gradients. Only packed forwards add segment lengths.
            if (last && !job.Workload.ReturnToEmbedding) sideBytes = checked(sideBytes + positions * sizeof(int));
            else inputs = checked(inputs + (last ? positions * config.HiddenSize : states));
            outputs = inputs;
            packedBytes = Math.Min(positions, (long)work * job.SequencesPerStep) * sizeof(int);
        }
        var finish = link.Direct ? PeerLink.DirectHeader : PeerLink.SocketHeader;
        Check(peer.ReceivedBytes - link.SetupToWorker - finish, PeerLink.RequestBytes, inputs, sideBytes, packedBytes);
        Check(peer.SentBytes - link.SetupToLeader, PeerLink.ReplyBytes, outputs, returned, 0);

        void Check(long bytes, int header, long elements, long extra, long optional)
        {
            long calls = peer.Calls;
            long fixedBytes = checked(calls * header + extra);
            long low = checked(fixedBytes + elements * job.Workload.WeightBytes);
            long high = Math.Min(calls * job.FrameLimit, checked(fixedBytes + elements * sizeof(float) + optional));
            if (link.Direct)
            {
                const int payload = PeerLink.DirectPacket - PeerLink.DirectHeader;
                low += PeerLink.DirectHeader * Math.Max(calls, Chunks(low, payload));
                high += PeerLink.DirectHeader * (calls + (high - calls) / payload);
            }
            else
            {
                low += PeerLink.SocketHeader * calls;
                high += PeerLink.SocketHeader * calls;
            }
            if (bytes < low || bytes > high) throw new InvalidDataException("Unexpected stage transfer volume.");
        }
    }

    private static void CheckCalls(ClusterJob job, int work, int progress, WorkerResult leader, int calls)
    {
        var projected = job.Workload.ReturnToEmbedding && job.Layers.Length > 1;
        var positions = leader.TokenCount;
        if (job.Epochs > 0)
        {
            // Forward and backward (or loss) for each packed frame, then prepare and commit per step.
            long frames = (calls - 2L * work) / 2;
            if (progress != work || (calls & 1) != 0 || frames < work || frames > (long)work * job.SequencesPerStep ||
                positions < frames || positions > frames * job.Workload.ChunkTokens ||
                leader.Calls != calls + (projected ? frames : 0))
                throw new InvalidDataException("Inconsistent optimizer step counts.");
            return;
        }

        // A frequency switch may require one additional release and prefill per sequence.
        // EOS may finish a sequence before its requested token limit.
        int sequences = job.DecoderSequences;
        if (sequences < 1 || work != job.MaximumOutputSteps() || job.JsonLines && progress != work)
            throw new InvalidDataException("Incomplete prompt batch.");
        if (leader.Usage is { PromptTokensBySequence: not null } receipt)
        {
            var physical = GenerationWork.Measure(job, receipt);
            if (physical.Generated < sequences || physical.Generated > work ||
                !job.JsonLines && physical.Generated != progress || physical.Positions != positions ||
                physical.Calls != calls || leader.Calls != calls + (projected ? physical.Generated + job.Source().ExtraProjections : 0))
                throw new InvalidDataException("Unexpected calls after a sequence ended.");
            return;
        }
        if (job.SourceWindows > 0)
            throw new InvalidDataException("Missing encoder window usage.");
        long largestPrompt = job.Workload.ContextTokens - job.MaxNewTokens + 1L;
        long minimum = Math.Max(job.JsonLines ? sequences : progress, positions + (long)sequences - sequences * largestPrompt);
        long maximum = Math.Min(positions, work);
        if (leader.Usage is { } usage)
        {
            long generated = usage.GeneratedTokens.Sum();
            if (generated < minimum || generated > maximum || !job.JsonLines && generated != progress ||
                usage.PromptTokens + generated - sequences != positions)
                throw new InvalidDataException("Inconsistent generated token count.");
            minimum = maximum = generated;
        }
        if (projected)
        {
            long projections = (long)leader.Calls - calls;
            if (projections < minimum || projections > maximum)
                throw new InvalidDataException("Inconsistent output projection count.");
            minimum = maximum = projections;
        }
        else if (leader.Calls != calls) throw new InvalidDataException("Inconsistent decoder call counts.");
        if (largestPrompt < 1 || minimum > maximum ||
            calls < minimum + Math.Max(sequences, Chunks(positions - minimum + sequences, job.Workload.ChunkTokens)) ||
            calls > maximum + Math.Min(sequences * Chunks(largestPrompt, job.Workload.ChunkTokens),
                sequences + (positions - maximum) / job.Workload.ChunkTokens))
            throw new InvalidDataException("Inconsistent sequence counts.");
    }

    private int FrameAllowance()
    {
        long bytes = Volatile.Read(ref _remaining) - PeerLink.SocketHeader;
        if (bytes < 0) throw new IOException("Model job exceeded its relay allocation.");
        return (int)Math.Min(bytes, _relayFrameBytes);
    }

    private void Charge(int bytes)
    {
        long available;
        do
        {
            available = Volatile.Read(ref _remaining);
            if (bytes < PeerLink.SocketHeader || bytes > available)
                throw new IOException("Model job exceeded its relay allocation.");
        } while (Interlocked.CompareExchange(ref _remaining, available - bytes, available) != available);
        _quota.Charge(bytes);
    }

    private async Task ProgressAsync(ClusterProgress report, WorkerReady ready, CancellationToken ct)
    {
        int total = ready.TotalSteps;
        var job = Members[0].Assignment.Job;
        bool training = job.Epochs > 0;
        // The native leader publishes at most four times a second plus its final event. Allow
        // delivery bursts from buffered WAN links, while bounding work from a flooding sender.
        var stamp = Stopwatch.GetTimestamp();
        _progressCredit = Math.Min(32, _progressCredit + Stopwatch.GetElapsedTime(_progressStamp, stamp).TotalSeconds * 8);
        _progressStamp = stamp;
        if (_progressCredit < 1) throw new InvalidDataException("Worker sent too many progress updates.");
        _progressCredit--;
        if (report.Total != total || report.Completed <= _lastProgress || report.Completed > total ||
            report.Version != checked(ready.InitialVersion + (training ? report.Completed : 0)) ||
            (training ? report.Phase != "training" || report.Text != null ||
                !RunReports.ValidLoss(report.Loss) || !RunReports.ValidLoss(report.GradientNorm) :
                report.Phase != "inference" || report.Text?.Length > 16384 || (job.JsonLines || _codes != null) && report.Text != null ||
                report.Loss.HasValue || report.GradientNorm.HasValue))
            throw new InvalidDataException("Invalid progress report.");
        _lastProgress = report.Completed;
        if (report.Text is { } text)
        {
            if (!text.StartsWith(_prefix, StringComparison.Ordinal) ||
                Members[0].Assignment.Stop?.Any(s => text.Contains(s, StringComparison.Ordinal)) == true)
                throw new InvalidDataException("Worker changed a published prefix.");
            _prefix = text;
            _completions?.Report(JobId, Members[0].Owner, Members[0].Lease.LeaseId, text);
        }
        if (_notification is { IsCompleted: false } ||
            report.Completed != total && _lastPublish != 0 && Stopwatch.GetElapsedTime(_lastPublish).TotalMilliseconds < 250)
            return;
        _lastPublish = Stopwatch.GetTimestamp();
        var member = Members[0];
        var percent = (int)Math.Clamp(10 + 85L * report.Completed / total, 10, 95);
        var payload = new SubtaskProgressUpdateDto
        {
            Subtask = new SubtaskDto { Id = member.Lease.SubtaskId, TaskId = JobId, Progress = percent,
                Status = SubtaskStatus.Executing, TaskType = member.Assignment.Job.Epochs > 0 ? TaskType.Train : TaskType.Inference },
            LastHeartbeatAtUtc = _clock.GetUtcNow().UtcDateTime, Progress = percent,
            // The completion API publishes uncommitted text only through its authenticated SSE feed.
            Language = new LanguageProgressDto(report.Phase, report.Completed, total, report.Version, report.Loss,
                report.GradientNorm, member.ApiCompletion ? null : report.Text)
        };
        try
        {
            _notification = _hub.Clients.Group(TaskHub.UserGroupName(member.Owner)).OnProgressUpdate(payload);
            await _notification.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Observers can reconnect without interrupting training. At most one send may remain pending.
            if (_notification is { } send) _ = ObserveAsync(send);
            _log.LogDebug("Model progress notification for {TaskId} delayed ({Reason})", JobId, ex.GetType().Name);
        }
    }

    private static async Task ObserveAsync(Task send) => await send.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
}
