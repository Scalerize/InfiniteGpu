using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckAutomaticRegionsAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token, RateCard live, RegionBlobHeaders fixture, ITaskUploadUrlService urls, string other)
    {
        var card = new RateCard { GpuMultiplier = 2m, NpuMultiplier = 3m };
        var ceiling = card.Compute(1, GiB, 0, false, true).Maximum;
        var hardware = Hardware(execution: "gpu", tops: .1) with
        {
            GpuName = "GPU", GpuEstimatedTops = 8, NpuName = "NPU", NpuVerified = true, NpuEstimatedTops = 50
        };
        var limits = new RegionQuoteRequest(3, 384, 300, new string('a', 64));
        foreach (var (path, target) in new[] { ("/api/tasks/", RunTarget.Network), ("/api/personal/tasks/", RunTarget.Personal),
                     ("/api/mixed/tasks/", RunTarget.Mixed) })
        {
            var unit = target == RunTarget.Personal ? 0m : ceiling;
            var owner = target == RunTarget.Personal ? Requester : Provider;
            await SetBalanceAsync(db, 3 * unit);
            using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
            Require(offer.IsSuccessStatusCode);
            var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
            Require(quote.ReuseSources && quote.RegionReuseVersion == RegionSourceDigests.Version &&
                quote.Target == target && quote.MaximumUsd == FrozenPrice.Usd(3 * unit) &&
                quote.UnitPriceUsd == FrozenPrice.Usd(unit));
            var sources = new RegionSourceDigests(new string('e', 64), [new string('a', 64)]);
            var hint = new RegionWorkload(1024, 4096, 2, true)
            {
                Phase = "inference", InputSha256 = new string('b', 64), Sources = sources
            };
            var first = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), hint);
            foreach (var invalid in new RegionWorkload?[] { null, hint with { Operations = 0 }, hint with { TensorBytes = 0 },
                hint with { Arithmetic = new(-1, 0, 0, 0, 0) },
                hint with { Arithmetic = new(0, -1, 0, 0, 0) },
                hint with { Arithmetic = new(0, 0, -1, 0, 0) },
                hint with { Arithmetic = new(0, 0, 0, -1, 0) },
                hint with { Arithmetic = new(0, 0, 0, 0, -1) },
                hint with { Arithmetic = new(512, 512, 0, 0, 1) },
                hint with { Operations = long.MaxValue, Arithmetic = new(long.MaxValue, 0, 0, 0, 1) },
                hint with { Arithmetic = new(long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue) },
                hint with { Steps = 4097 }, hint with { Sources = null }, hint with { InputSha256 = null },
                hint with { Phase = null },
                hint with { Sources = sources with { Inputs = [] } }, hint with { Sources = sources with { Graph = "unknown" } },
                hint with { Sources = sources with { Inputs = [new string('g', 64)] } },
                hint with { Reuse = new(Guid.NewGuid(), true, [0]) },
                hint with { Phase = "forward" }, hint with { Phase = "backward" },
                hint with { Phase = null, InputSha256 = null } })
            {
                using var bad = await HostRequestAsync(http, path + "region", token, first with { Workload = invalid });
                Require(bad.StatusCode == HttpStatusCode.UnprocessableEntity);
            }
            Require(await RegionStore.Find(db, Requester, target, Guid.Parse(quote.QuoteId), _ct) is
                { Sequence: 0, LastTaskId: null, ReservedUsd: 0, ClosedAtUtc: null } &&
                (await FinancialStateAsync(db)).Reserved == 0);
            Console.WriteLine($"PASS region {target} rejects negative, inconsistent and overflowing FP32 work before reservation.");
            using var empty = await HostRequestAsync(http, path + "region", token, first);
            Require(empty.StatusCode == HttpStatusCode.Conflict && (await FinancialStateAsync(db)).Reserved == 0);
            var dual = await ConnectAsync(db, "automatic-dual", owner, hardware);
            var quantized = await ConnectAsync(db, "automatic-int8", owner, hardware with
            {
                ExecutionProvider = "npu", NpuEstimatedTops = null, CpuEstimatedTops = .01,
                NetworkLatencyMs = 30,
                Engines = Present(hardware.Engines) with { GpuVerified = false, Limits = new(16 * GiB, 0, 128 * GiB, null) },
                GpuName = null, GpuEstimatedTops = null, TotalVideoMemoryBytes = 0, AvailableVideoMemoryBytes = 0
            });
            LiveWorkers.Register(dual);
            LiveWorkers.Register(quantized);
            WorkerConnection? recovery = null;
            var previous = live.GlobalMultiplier;
            try
            {
                // A price change after the quote must not affect any region in this session.
                live.GlobalMultiplier = 8m;
                await CheckAutomaticOffersAsync(target, dual.Id, card);
                using var bad = await HostRequestAsync(http, path + "region", token, ForceRegionDevice(first, "requiresGpu"));
                Require(bad.StatusCode == HttpStatusCode.BadRequest);
                var previousTask = first.Task.TaskId;
                Guid? winningSubtask = null;
                Guid? previousInput = null;
                var outputDigest = RegionSourceDigests.FromSha256(RegionSourceDigests.ScopeFor(Guid.Parse(quote.QuoteId)),
                    Convert.FromHexString(new string('b', 64)));
                foreach (var (sequence, ops, engine) in new[] { (1, 1024L, "cpu"), (2, 5_000_000_000L, "gpu"),
                             (3, 1_000_000_000_000L, "npu") })
                {
                    bool outputReuse = target == RunTarget.Network && sequence == 2;
                    var requested = outputReuse ? sources with { Inputs = [outputDigest] } : sources;
                    var submission = first with
                    {
                        Sequence = sequence, Task = sequence == 1 ? first.Task : NewRegion(),
                        Workload = hint with { Operations = ops, Sources = requested,
                            Reuse = outputReuse ? new(previousTask, true, []) { Outputs = [new(0, "y")] } :
                                sequence == 2 ? new(previousTask, true, [0]) : null }
                    };
                    if (sequence == 2)
                        await CheckRegionSourceRefusalsAsync(db, http, path, token, other, fixture, submission, target,
                            winningSubtask);
                    if (sequence == 3)
                    {
                        using var chain = await HostRequestAsync(http, path + "region", token, submission with
                        {
                            Workload = hint with { Operations = ops, Reuse = new(previousTask, true, [0]) }
                        });
                        Require(chain.StatusCode == HttpStatusCode.PreconditionFailed);
                        if (target == RunTarget.Network)
                        {
                            using var outputChain = await HostRequestAsync(http, path + "region", token, submission with
                            {
                                Workload = hint with { Operations = ops, Sources = sources with { Inputs = [outputDigest] },
                                    Reuse = new(previousTask, false, []) { Outputs = [new(0, "y")] } }
                            });
                            Require(outputChain.StatusCode == HttpStatusCode.PreconditionFailed);
                        }
                    }
                    using var response = await HostRequestAsync(http, path + "region", token, submission);
                    Require(response.StatusCode == HttpStatusCode.Created, $"{target} auto {engine} returned {response.StatusCode}");
                    if (sequence == 3 && previousInput is { } prior)
                    {
                        await ThrowsAsync<UnauthorizedAccessException>(() => urls.GenerateReadUrlAsync(Requester,
                            previousTask, prior, TaskUploadFileType.Input, "x", "npy", _ct));
                        await ThrowsAsync<UnauthorizedAccessException>(() => urls.GenerateReadUrlAsync(owner,
                            previousTask, prior, TaskUploadFileType.Input, "x", "npy", _ct));
                        Console.WriteLine($"PASS region {target} no mapped read after the consuming task left the session head.");
                    }
                    var gpu = engine == "gpu";
                    var npu = engine == "npu";
                    var price = card.Compute(1, GiB, gpu ? GiB : 0, gpu, npu);
                    var maximum = target == RunTarget.Personal ? 0m : price.Maximum;
                    var receipt = await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
                    Require(receipt.GetProperty("estimatedCost").GetDecimal() == maximum && maximum <= unit);
                    Require((await FinancialStateAsync(db)).Reserved == maximum + (3 - sequence) * unit);
                    using var changed = await HostRequestAsync(http, path + "region", token,
                        submission with { Workload = submission.Workload! with { Operations = ops + 1 } });
                    Require(changed.StatusCode == HttpStatusCode.Conflict);
                    using var altered = await HostRequestAsync(http, path + "region", token, submission with
                    {
                        Workload = submission.Workload! with { Sources = sources with { Graph = new string('c', 64) } }
                    });
                    Require(altered.StatusCode == HttpStatusCode.Conflict);
                    var work = submission.Task.InitialSubtaskId!.Value;
                    Require(await service.AcceptSubtaskAsync(work, owner, quantized.Id, _ct) == null,
                        $"A slower INT8-only worker claimed the {target} {engine} region.");
                    var grant = Present(await service.AcceptSubtaskAsync(work, owner, dual.Id, _ct));
                    if (sequence == 2)
                    {
                        previousInput = work;
                        await CheckRegionSourceReadsAsync(urls, fixture, submission, first.Task, owner, winningSubtask);
                        using var repeat = await HostRequestAsync(http, path + "region", token, submission);
                        Require(repeat.StatusCode == HttpStatusCode.Created);
                        Console.WriteLine($"PASS region {target} direct predecessor, version, expiry, deletion, ownership and read-only access.");
                    }
                    previousTask = submission.Task.TaskId;
                    var assignment = SubtaskMapping.CreateDto(grant.Subtask);
                    var reuse = assignment.ExecutionSpec?.RegionReuse;
                    var sessionId = Guid.Parse(quote.QuoteId);
                    Require(reuse is { GraphBytes: 64, InputBytes: 32 } && reuse.ExpiresAtUtc == quote.ExpiresAtUtc &&
                        reuse.SourceSubtaskId == work && reuse.Scope != sessionId &&
                        reuse.Scope == RegionSourceDigests.ScopeFor(sessionId) &&
                        reuse.Sources.Graph == requested.Graph && reuse.Sources.Inputs.SequenceEqual(requested.Inputs));
                    if (outputReuse)
                    {
                        Require(reuse!.PreviousOutputs is { Outputs: [{ Input: 0, Output: "y" }] } output &&
                            output.TaskId == first.Task.TaskId && winningSubtask != first.Task.InitialSubtaskId);
                        Console.WriteLine("PASS region output, different provider, winning attempt, ETag, expiry, ownership, replay and read-only access.");
                    }
                    else Require(reuse!.PreviousOutputs == null);
                    Require(SubtaskMapping.CreateDto(grant.Subtask, isRequestorView: true).ExecutionSpec?.RegionReuse == null);
                    Require(assignment.ResourceRequirements.RequiresGpu == gpu && assignment.ResourceRequirements.RequiresNpu == npu &&
                        assignment.ExecutionSpec?.KernelProfile?.CpuOnly == (engine == "cpu") &&
                        (assignment.ResourceRequirements.VideoMemoryBytes > 0) == gpu);
                    var lease = Lease(grant);
                    Advance(2);
                    var original = work;
                    if (target == RunTarget.Network && sequence == 1)
                    {
                        var stale = lease;
                        var replacement = Present(await service.FailSubtaskAsync(stale, _ct));
                        work = replacement.Subtask.Id;
                        Require(replacement.WasReassigned && work != original);
                        var oldFile = ArtifactReference.Create(submission.Task.TaskId, original, TaskUploadFileType.Output, "y", "npy");
                        var oldOutputs = new[] { TensorFileResult.Create("y", oldFile, new string('b', 64), "Binary", "npy") };
                        Require(await service.CompleteSubtaskAsync(stale, Result(stale, 1, engine, .01, oldOutputs), _ct) == null);
                        recovery = await ConnectAsync(db, "automatic-recovery", Other, hardware);
                        LiveWorkers.Register(recovery);
                        var next = Present(await service.AcceptSubtaskAsync(work, Other, recovery.Id, _ct));
                        var retry = SubtaskMapping.CreateDto(next.Subtask);
                        Require(retry.ExecutionSpec?.RegionReuse?.SourceSubtaskId == original &&
                            retry.ExecutionSpec.RegionReuse.Scope == reuse!.Scope &&
                            retry.ExecutionSpec.OnnxModelUrl == submission.Task.ModelUrl);
                        lease = Lease(next);
                        Advance(2);
                        Require(await service.CompleteSubtaskAsync(lease, Result(lease, 1, engine, .01, oldOutputs), _ct) == null);
                        Require((await FinancialStateAsync(db)).Reserved == maximum + (3 - sequence) * unit);
                    }
                    var file = ArtifactReference.Create(submission.Task.TaskId, work, TaskUploadFileType.Output, "y", "npy");
                    var outputs = new[] { TensorFileResult.Create("y", file, new string('b', 64), "Binary", "npy") };
                    var wrong = Result(lease, 1, engine == "cpu" ? "gpu" : "cpu", .01, outputs);
                    Require(await service.CompleteSubtaskAsync(lease, wrong, _ct) == null);
                    var done = Result(lease, 1, engine, .01, outputs);
                    Require(Present(await service.CompleteSubtaskAsync(lease, done, _ct)).TaskCompleted);
                    if (original != work)
                    {
                        winningSubtask = work;
                        Require(Present(await service.CompleteSubtaskAsync(lease, done, _ct)).Replay);
                        var prefix = $"/api/tasks/{submission.Task.TaskId:D}/";
                        using var history = await HostRequestAsync(http, prefix + "topology", token);
                        using var receiptResponse = await HostRequestAsync(http, prefix + "receipt", token);
                        Require(history.IsSuccessStatusCode && receiptResponse.IsSuccessStatusCode);
                        var topology = Present(await history.Content.ReadFromJsonAsync<TaskTopologyDto>(RegionJson, _ct));
                        var proof = Present(await receiptResponse.Content.ReadFromJsonAsync<TaskReceiptDto>(RegionJson, _ct));
                        Require(topology.TaskId == submission.Task.TaskId && !topology.Synthetic &&
                            topology.Nodes is [{ Attempt: 1, Status: SubtaskStatus.Failed, Phase: "inference" } failed,
                                { Attempt: 2, Status: SubtaskStatus.Completed, Phase: "inference", ReplacedBy: null } winner] &&
                            failed.SubtaskId == original && failed.ReplacedBy == work && winner.SubtaskId == work &&
                            failed.ChargedUsd == FrozenPrice.Usd(0m) && winner.ChargedUsd == proof.ChargedUsd &&
                            proof.Lines is [var line] && line.SubtaskId == work);
                        LiveWorkers.Remove(recovery!);
                        recovery = null;
                        Console.WriteLine("PASS region replacement, original sources, stale lease and output rejected, final receipt paid once.");
                    }
                    var settled = await SettlementForRun(db, Requester, submission.Task.TaskId, _ct);
                    Require(settled.Maximum == maximum && settled.Charge == settled.Debited && settled.Debited <= maximum &&
                        settled.Debits == (target == RunTarget.Personal ? 0 : 1) && settled.Credits == settled.Debits);
                    Require((await FinancialStateAsync(db)).Reserved == (3 - sequence) * unit);
                    Console.WriteLine($"PASS region {target} automatic {engine}, concrete frozen profile, bounded debit.");
                }
                Console.WriteLine($"PASS region {target} authorized reuse scope, measured bytes, immutable replay and fresh physical files.");
            }
            finally
            {
                live.GlobalMultiplier = previous;
                LiveWorkers.Remove(dual);
                LiveWorkers.Remove(quantized);
                if (recovery != null) LiveWorkers.Remove(recovery);
            }
        }
        await CheckAutomaticLimitsAsync(db, card);
        await CheckFamilyPlacementAsync(db, card);
        await CheckBusyRegionAsync(db, service, http, token, limits, card);
    }

    private async Task CheckOfflineOwnerAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token, RegionQuoteRequest limits)
    {
        foreach (var (path, target) in new[] { ("/api/tasks/", RunTarget.Network), ("/api/personal/tasks/", RunTarget.Personal),
                     ("/api/mixed/tasks/", RunTarget.Mixed) })
        {
            // Personal deliberately depletes the balance. Isolate the next route's
            // availability check from the API's early zero-balance rejection.
            await SetBalanceAsync(db, 100m);
            string phase = limits.TrainingPhases ? "forward" : "inference";
            string name = $"offline-owner-{phase}-{target}";
            string providerName = $"offline-provider-{phase}-{target}";
            var profile = Hardware() with { LogicalRegionPhases = limits.TrainingPhases };
            var hardware = profile with { PersonalOnly = true };
            var owner = await ConnectAsync(db, name, Requester, hardware);
            var remote = await ConnectAsync(db, providerName, Provider, profile);
            WorkerConnection? back = null;
            LiveWorkers.Register(owner);
            try
            {
                using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
                Require(offer.IsSuccessStatusCode);
                var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                var id = Guid.Parse(quote.QuoteId);
                var hint = RegionHint(32) with { Phase = phase };
                var submission = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), hint);

                // Leave the stale owner connection in the process registry. A disconnected
                // SQL row and a remote without a live transport must both be excluded.
                Require(await database.Registry(db).DisconnectAsync(owner, _ct));
                using var offline = await HostRequestAsync(http, path + "region", token, submission);
                Require(offline.StatusCode == HttpStatusCode.Conflict, $"{target} offline returned {offline.StatusCode}");
                Require((await FinancialStateAsync(db)).Reserved == 0);
                Require(await RegionStore.Find(db, Requester, target, id, _ct) is
                    { Sequence: 0, LastTaskId: null, ReservedUsd: 0, ClosedAtUtc: null });
                LiveWorkers.Register(remote);
                if (target == RunTarget.Personal)
                {
                    using var denied = await HostRequestAsync(http, path + "region", token, submission);
                    Require(denied.StatusCode == HttpStatusCode.Conflict && (await FinancialStateAsync(db)).Reserved == 0);
                    back = await ConnectAsync(db, name, Requester, hardware);
                    Require(back.Id == owner.Id && back.ConnectionId != owner.ConnectionId);
                    LiveWorkers.Register(back);
                }

                // A compatible worker is now live. The identical physical request must
                // be refused at the shorter quote's exact deadline, before any reservation.
                using var brief = await HostRequestAsync(http, path + "region-quote", token, limits with { DurationSeconds = 1 });
                Require(brief.IsSuccessStatusCode);
                var expired = Present(await brief.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                Advance(1);
                Require(database.Clock.GetUtcNow() == expired.ExpiresAtUtc);
                using var late = await HostRequestAsync(http, path + "region", token,
                    submission with { QuoteId = expired.QuoteId });
                Require(late.StatusCode == HttpStatusCode.Conflict);
                Require(await RegionStore.Find(db, Requester, target, Guid.Parse(expired.QuoteId), _ct) is
                    { Sequence: 0, LastTaskId: null, RemainingOperations: 2, RemainingBytes: 256, ReservedUsd: 0 });
                await SetBalanceAsync(db, target == RunTarget.Personal ? 0m : SmallestUsd);
                if (target != RunTarget.Personal)
                {
                    using var unfunded = await HostRequestAsync(http, path + "region", token, submission);
                    Require(unfunded.StatusCode == HttpStatusCode.PaymentRequired);
                    Require(await RegionStore.Find(db, Requester, target, id, _ct) is
                        { Sequence: 0, LastTaskId: null, RemainingOperations: 2, RemainingBytes: 256, ReservedUsd: 0 });
                    await SetBalanceAsync(db, 100m);
                }
                var before = await FinancialStateAsync(db);
                Require(before.Reserved == 0);
                using var created = await HostRequestAsync(http, path + "region", token, submission);
                Require(created.StatusCode == HttpStatusCode.Created);
                var pending = Present(await RegionStore.Find(db, Requester, target, id, _ct));
                Require(pending.Sequence == 1 && pending.LastTaskId == submission.Task.TaskId &&
                    (pending.ReservedUsd > 0) == (target != RunTarget.Personal));
                var job = submission.Task.InitialSubtaskId!.Value;
                var worker = back ?? remote;
                var wrong = back == null ? owner : remote;
                Require(await service.AcceptSubtaskAsync(job, wrong.ProviderId, wrong.Id, _ct) == null);
                var grant = Present(await service.AcceptSubtaskAsync(job, worker.ProviderId, worker.Id, _ct));
                var retry = await RecoverOnnxLeaseAsync(db, service, grant, worker, back == null ? providerName : name,
                    back == null ? profile : hardware);
                var lease = Lease(retry);
                Require(lease.SubtaskId != job);
                var spec = Present(SubtaskMapping.CreateDto(retry.Subtask).ExecutionSpec);
                Require(spec.RegionReuse?.SourceSubtaskId == job &&
                    (!limits.TrainingPhases || spec.RegionPhase == phase));
                var resumed = Present(await RegionStore.Find(db, Requester, target, id, _ct));
                Require(resumed is { Sequence: 1, RemainingOperations: 1, RemainingBytes: 128 } &&
                    resumed.LastTaskId == pending.LastTaskId && resumed.ReservedUsd == pending.ReservedUsd);
                Require(await service.CancelTaskAsync(submission.Task.TaskId, Requester, _ct));
                Require(await service.UpdateProgressAsync(lease, 25, _ct) == null);
                Require(await RegionStore.Find(db, Requester, target, id, _ct) is
                    { Sequence: 1, ReservedUsd: 0, ClosedAtUtc: not null });
                using var next = await HostRequestAsync(http, path + "region", token,
                    submission with { Sequence = 2, Task = NewRegion() });
                Require(next.StatusCode == HttpStatusCode.Conflict && (await FinancialStateAsync(db)).Reserved == 0);
                Require((await FinancialStateAsync(db)).Balance == before.Balance);
                Console.WriteLine($"PASS region {target} {phase} offline owner, exact expiry, profile loss, retry, cancelled without charge.");
            }
            finally
            {
                if (back != null) LiveWorkers.Remove(back);
                LiveWorkers.Remove(owner);
                LiveWorkers.Remove(remote);
            }
            if (limits.TrainingPhases)
                await CheckBackwardRecoveryAsync(db, service, http, token, limits, target, path);
        }
    }

    private async Task CheckAutomaticOffersAsync(RunTarget target, Guid expected, RateCard rates)
    {
        var trace = new SqlTrace { CaptureSelectTag = "Dispatch.Offers" };
        await using var db = database.Open(trace);
        var request = new RunContext { Target = target };
        var job = Jobs();
        var hint = RegionHint(1_000_000_000_000) with { TensorBytes = 4096, Steps = 2, Float32Only = false };
        var cpu = await RegionPlacement.SelectAsync(db, request, job, new(), rates, GiB, 128, hint, _limits, _ct);
        Require(cpu.Device == expected && !cpu.Npu && !cpu.Gpu && cpu.Profile.CpuOnly);
        Require(trace.Statements is [var sql] && sql.Contains("TOP(") && sql.Contains("[LastConnectionId]") &&
            sql.Contains("[IsConnected]") && !sql.Contains("[Params]") && !sql.Contains("[ExecutionSpecJson]"));
        await trace.InspectPlanAsync($"Region {target} offers", db, _ct);
    }

    private async Task CheckAutomaticLimitsAsync(AppDbContext db, RateCard card)
    {
        var network = new RunContext { Target = RunTarget.Network };
        var mixed = new RunContext { Target = RunTarget.Mixed };
        var personal = new RunContext { Target = RunTarget.Personal };
        var job = Jobs();
        var hint = RegionHint(1_000_000_000_000) with { TensorBytes = 4096 };
        Task<RegionPlacement> SelectAsync(RunContext run) =>
            RegionPlacement.SelectAsync(db, run, job, new(), card, GiB, 128, hint, _limits, _ct);
        var fast = Hardware(tops: 1) with { NetworkLatencyMs = 0 };
        var decoder = await ConnectAsync(db, "auto-decoder-only", Provider, DecoderOnly());
        var expensive = await ConnectAsync(db, "auto-hourly", Provider, fast with { MinimumGrossHourly = 100 });
        var privatePc = await ConnectAsync(db, "auto-private", Other, fast with { PersonalOnly = true });
        var owner = await ConnectAsync(db, "auto-owned", Requester, fast with { PersonalOnly = true });
        var unified = Hardware(protocol: 6, available: 2 * GiB, execution: "gpu", tops: .1) with
        {
            DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows,
            GpuName = "Unified", GpuEstimatedTops = 30,
            Engines = new(WorkerEngineProfileDto.Revision)
                { OnnxInference = true, GpuVerified = true, AcceleratorsAllowed = true, UnifiedMemory = true,
                    Limits = new(16 * GiB, 8 * GiB, 128 * GiB, null) }
        };
        var shared = await ConnectAsync(db, "auto-unified", Provider, unified);
        WorkerConnection? refreshed = null;
        try
        {
            foreach (var pc in new[] { decoder, expensive, privatePc, owner }) LiveWorkers.Register(pc);
            await ThrowsAsync<AdmissionException>(() => SelectAsync(network));
            Require((await SelectAsync(personal)).Device == owner.Id && (await SelectAsync(mixed)).Device == owner.Id);
            LiveWorkers.Register(shared);
            var cpu = await SelectAsync(network);
            Require(cpu.Device == shared.Id && !cpu.Gpu && !cpu.Npu);
            job.RequiredRamBytes = 2 * GiB;
            await ThrowsAsync<AdmissionException>(() => SelectAsync(network));
            job.RequiredRamBytes = GiB;
            job.RequiredNetworkMbps = 1_000;
            await ThrowsAsync<AdmissionException>(() => SelectAsync(network));
            job.RequiredNetworkMbps = 0;
            // The same SQL ID with a different connection must not inherit the live calibration.
            refreshed = await ConnectAsync(db, "auto-unified", Provider, unified with { AvailableRamBytes = 4 * GiB });
            await ThrowsAsync<AdmissionException>(() => SelectAsync(network));
            LiveWorkers.Register(refreshed);
            Require((await SelectAsync(network)).Gpu);
            Require(await database.Registry(db).DisconnectAsync(refreshed, _ct));
            await ThrowsAsync<AdmissionException>(() => SelectAsync(network));
            Console.WriteLine("PASS automatic admission, privacy, destination, hourly floor, memory, bandwidth and stale connection.");
        }
        finally
        {
            if (refreshed != null) LiveWorkers.Remove(refreshed);
            foreach (var pc in new[] { decoder, expensive, privatePc, owner, shared }) LiveWorkers.Remove(pc);
        }
    }

    private async Task CheckBusyRegionAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token, RegionQuoteRequest limits, RateCard card)
    {
        await SetBalanceAsync(db, 1m);
        const string path = "/api/tasks/";
        var pc = await ConnectAsync(db, "automatic-busy", Provider, Hardware());
        var active = await OneAsync(db);
        _ = await AcceptAsync(service, active, pc);
        LiveWorkers.Register(pc);
        try
        {
            using var offer = await HostRequestAsync(http, path + "region-quote", token, limits with { MaxCalls = 1 });
            var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
            var submission = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), RegionHint(1_000_000_000_000));
            using var created = await HostRequestAsync(http, path + "region", token, submission);
            Require(created.StatusCode == HttpStatusCode.Created &&
                (await FinancialStateAsync(db)).Reserved == card.Compute(1, GiB, 0, false, false).Maximum);
            var work = submission.Task.InitialSubtaskId!.Value;
            Require(await service.AcceptSubtaskAsync(work, Provider, pc.Id, _ct) == null);
            Require(await service.CancelTaskAsync(active.TaskId, Requester, _ct));
            var grant = Present(await service.AcceptSubtaskAsync(work, Provider, pc.Id, _ct));
            Require(!grant.Subtask.RequiresNpu && !grant.Subtask.RequiresGpu && grant.Subtask.PreferredDeviceId == pc.Id);
            Require(await service.CancelTaskAsync(submission.Task.TaskId, Requester, _ct));
            Require((await FinancialStateAsync(db)).Reserved == 0);
            Console.WriteLine("PASS automatic CPU queue while busy, no early slot or accelerator hold, cancellation.");
        }
        finally { LiveWorkers.Remove(pc); }
    }
}
