using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    internal async Task TensorBrokerAsync()
    {
        await TensorTrainingOffersAsync();
        foreach (int count in new[] { 2, 4, 24 })
        {
            var group = await SeedAsync(count, tied: count != 2, tensor: true);
            await CheckTensorOffersAsync(group);
            await using var app = await HostAsync(Limits());
            var owner = group.Leases[0];
            await using var db = database.Open();
            var store = new LanguageStore(db, database.Clock);
            var sql = database.Sql;
            sql.Reset();
            var grant = await store.AuthorizeAsync(new(owner.SubtaskId, owner.LeaseId), owner.ProviderId, _ct);
            Require(sql.Statements is [var auth] && auth.Contains("ProtocolVersion") && !auth.Contains("ExecutionSpecJson"));
            sql.Reset();
            sql.CaptureNextSelect = count == 24;
            var (members, expires) = await store.ActiveAsync(grant, Limits(), _ct);
            Require(members.Length == count && members.Skip(1).All(m => m.Assignment.Prompt == null));
            Require(sql.Statements is [var cohort] && cohort.Contains("TOP(") && cohort.Contains("ORDER BY"));
            if (count == 24) await sql.InspectPlanAsync("tensor cohort", db, _ct);
            sql.Reset();
            Require(await store.ExpiryAsync(members, _ct) == expires && sql.Statements.Length == 1);
            var stale = db.Devices.Where(d => d.Id == owner.DeviceId);
            Require(await stale.ExecuteUpdateAsync(b =>
                b.SetProperty(d => d.ProtocolVersion, HardwareCapabilitiesDto.NativeDecoderProtocol), _ct) == 1);
            await ThrowsAsync<UnauthorizedAccessException>(() =>
                store.AuthorizeAsync(new(owner.SubtaskId, owner.LeaseId), owner.ProviderId, _ct));
            Require(await stale.ExecuteUpdateAsync(b =>
                b.SetProperty(d => d.ProtocolVersion, HardwareCapabilitiesDto.TensorProtocol), _ct) == 1);

            var broker = app.Services.GetRequiredService<ExecutionBroker>();
            if (count == 24)
            {
                var tickets = await Task.WhenAll(group.Leases.Select(lease => JoinAsync(broker, lease)));
                Require(tickets.Length == count);
                await broker.StopAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
                Require(await StateAsync(group) is { Open: 0, Completed: 0, Pending: 24 });
                await app.StopAsync(_ct);
                continue;
            }
            await using var session = await TicketsAsync(app, group);
            await StartAsync(session, group, race: true);
            TensorSlice.ValidateGroup(group.Job.Model.Config.Shape, group.Job.Workload,
                session.Assignments.Select(a => a.Definition.Layers).ToArray());
            var elapsed = Task.Delay(250, _ct);
            sql.Reset();
            var paths = await Task.WhenAll(Enumerable.Range(1, count - 1).Select(i =>
                ExchangeAsync(session, i, i == 2 ? Route.Direct : i == 3 ? Route.Fallback : Route.Relay, race: i == 1)));
            Require(sql.Statements.Length == 0);
            await CompleteAsync(session, group, Results(group, paths), elapsed);
            await app.StopAsync(_ct);
            Console.WriteLine($"PASS {count} tensor ranks, one block, output rows, FFN-only peers, 0 SQL on links.");
        }
        await CheckPaymentsAsync();
    }

    internal async Task TensorTrainingOffersAsync()
    {
        foreach (var (count, target) in new[] { (4, RunTarget.Personal), (4, RunTarget.Mixed),
            (4, RunTarget.Network), (24, RunTarget.Mixed) })
        {
            var group = await SeedAsync(count, tensor: true, training: true, target: target);
            await CheckTensorOffersAsync(group);
            await using var db = database.Open();
            var store = new LanguageStore(db, database.Clock);
            var lease = group.Leases[0];
            var ticket = new LanguageTicketRequest(lease.SubtaskId, lease.LeaseId);
            var sql = database.Sql;
            sql.Reset();
            var authorized = await store.AuthorizeAsync(ticket, lease.ProviderId, _ct);
            Require(sql.Statements is [var auth] && auth.Contains("ProtocolVersion") && !auth.Contains("ExecutionSpecJson"));
            sql.Reset();
            var active = await store.ActiveAsync(authorized, Limits(), _ct);
            Require(active.Members.Length == count && active.Members.All(m => m.Assignment.Job.Workload.TrainingOnly));
            Require(sql.Statements is [var cohort] && cohort.Contains("TOP(") && cohort.Contains("ORDER BY"));
            var leaseIds = group.Leases.Select(l => l.LeaseId).ToArray();
            var before = await DispatchQueries.Group(db, leaseIds).ToArrayAsync(_ct);
            Require(before.Length == count);
            foreach (var item in before)
            {
                var member = active.Members[item.ShardIndex];
                var now = database.Clock.GetUtcNow().UtcDateTime;
                bool owner = item.ShardIndex == 0;
                var result = new WorkerResult(item.ShardIndex, 1, 1000, 10, 0, 0, 2, null,
                    owner ? 2 : null, owner ? 1 : null, owner ? new string('b', 64) : null,
                    owner ? new AdapterCheckpoint(member.Assignment.Definition).Length : 0, 0);
                var ready = new WorkerReady(16384, 0, 1, 16384, 1, 0, owner ? 1 : 0);
                var report = RunReports.Create(member, ready, result, now);
                Require(CompletionPolicy.TrySerialize(report, item.Lease, ClusterProtocol.ReportBytes, out var json,
                    out var files) && files.Length == (owner ? 1 : 0));
                Require(CompletionPolicy.Validate(item, item.Lease.SubtaskId, report.Metrics, json, now) != null);
                // Changing the file owner in the submitted result cannot redefine the lease.
                var wrong = member with { Assignment = member.Assignment with { Index = owner ? 1 : 0 } };
                var invalid = RunReports.Create(wrong, ready, result with
                {
                    Index = wrong.Assignment.Index, AdapterBytes = 1, AdapterSha256 = new string('b', 64)
                }, now);
                Require(CompletionPolicy.TrySerialize(invalid, item.Lease, ClusterProtocol.ReportBytes, out json, out _));
                Require(CompletionPolicy.Validate(item, item.Lease.SubtaskId, report.Metrics, json, now) == null);
            }
            Require(await db.Devices.Where(d => d.Id == lease.DeviceId).ExecuteUpdateAsync(b =>
                b.SetProperty(d => d.ProtocolVersion, HardwareCapabilitiesDto.TensorProtocol), _ct) == 1);
            await ThrowsAsync<UnauthorizedAccessException>(() => store.AuthorizeAsync(ticket, lease.ProviderId, _ct));
            await ThrowsAsync<UnauthorizedAccessException>(() => store.ActiveAsync(authorized, Limits(), _ct));
            var after = await DispatchQueries.Group(db, leaseIds).ToArrayAsync(_ct);
            Require(after.Length == count - 1);
            Console.WriteLine($"PASS {target}: {count} v5 training leases, v4 downgrade excludes authorization, cohort and payment.");
        }
    }

    private async Task CheckTensorOffersAsync(Group group)
    {
        await using var db = database.Open();
        await db.Database.CreateExecutionStrategy().ExecuteAsync(() => CheckOffersAsync(db, group));
    }

    private async Task CheckOffersAsync(AppDbContext db, Group group)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(_ct);
        var now = database.Clock.GetUtcNow().UtcDateTime;
        var ids = group.Leases.Select(l => l.DeviceId).ToArray();
        var task = group.Job.TaskId;
        var sql = database.Sql;
        Require(await db.ExecutionLeases.Where(l => l.Subtask.TaskId == task)
            .ExecuteUpdateAsync(b => b.SetProperty(l => l.ReleasedAtUtc, now), _ct) == ids.Length);
        Require(await db.Subtasks.Where(s => s.TaskId == task)
            .ExecuteUpdateAsync(b => b.SetProperty(s => s.Status, SubtaskStatus.Pending)
                .SetProperty(s => s.AssignedProviderId, (string?)null).SetProperty(s => s.DeviceId, (Guid?)null), _ct) == ids.Length);
        var profile = new WorkerOffers.Request(WorkerOffers.Engine.Language, group.Owner, group.Target,
            null, LanguageStageDto.CacheRoot(group.Job.Model.Repository, group.Job.Model.Commit));
        foreach (int size in new[] { 1, ids.Length })
        {
            sql.Reset();
            var offers = await WorkerOffers.ReadAsync(db, now.AddMinutes(-5), [], profile, _ct, ids[..size]).ToArrayAsync(_ct);
            Require(offers.Length == size && offers.All(o => o.LanguageProfile().SupportsTensorSlices));
            Require(sql.Statements is [var read] && read.Contains("Dispatch.Offers") && read.Contains("ProtocolVersion"));
            sql.Reset();
            var admitted = await Pairs(ids[..size]);
            Require(admitted.Length == size && admitted.All(c => c.ProtocolVersion >= HardwareCapabilitiesDto.TensorProtocol));
            Require(sql.Statements is [var candidates] && candidates.Contains("TOP(") && candidates.Contains("ORDER BY"));
        }
        int downgraded = group.Job.Workload.Training ? HardwareCapabilitiesDto.TensorProtocol :
            HardwareCapabilitiesDto.NativeDecoderProtocol;
        Require(await db.Devices.Where(d => d.Id == ids[0]).ExecuteUpdateAsync(b =>
            b.SetProperty(d => d.ProtocolVersion, downgraded), _ct) == 1);
        sql.Reset();
        var filtered = await Pairs(ids);
        Require(filtered.Length == ids.Length - 1 && filtered.All(c => c.DeviceId != ids[0]));
        var devices = await WorkerOffers.ReadAsync(db, now.AddMinutes(-5), [], profile, _ct, ids).ToArrayAsync(_ct);
        Require(sql.Statements.Length == 2 && devices.Length == ids.Length);
        var shape = group.Job.Model.Config.Shape;
        var profiles = devices.Select(d => d.LanguageProfile().ToOffer("", shape.Layers)).ToArray();
        int minimum = DecoderPlacement.MinimumProtocol(shape, group.Job.Workload, group.Job.TensorParallel);
        var resumed = devices.Where(d => d.ProtocolVersion >= minimum).Select(d => d.Id).ToHashSet();
        Require(minimum == downgraded + 1 && resumed.SetEquals(filtered.Select(c => c.DeviceId)));
        Require(DecoderPlacement.Online(shape, group.Job.Workload, profiles, group.Job.TensorParallel) == filtered.Length);
        Require(Fit(profiles, ids.Length).Placement == null);
        if (group.Job.Workload.Training)
        {
            Require(devices.Count(d => d.LanguageProfile().SupportsTensorTraining) == ids.Length - 1);
            Require(await db.Devices.Where(d => d.Id == ids[0]).ExecuteUpdateAsync(b =>
                b.SetProperty(d => d.ProtocolVersion, HardwareCapabilitiesDto.TensorTrainingProtocol), _ct) == 1);
            int expectedOwn = group.Target switch
            {
                RunTarget.Personal => ids.Length,
                RunTarget.Mixed => ids.Length / 2,
                _ => 0
            };
            sql.Reset();
            var matches = await WorkerOffers.ReadAsync(db, now.AddMinutes(-5), [], profile, _ct, ids).ToArrayAsync(_ct);
            var pairs = await Pairs(ids);
            Require(sql.Statements.Length == 2 && matches.Length == ids.Length);
            Require(matches.Select(o => o.Id).ToHashSet().SetEquals(pairs.Select(p => p.DeviceId)) &&
                matches.Count(o => o.Owner == group.Owner) == expectedOwn);
            var selected = matches.Select(o => o.LanguageProfile().ToOffer("", 1)).ToArray();
            Require(DecoderPlacement.Online(shape, group.Job.Workload, selected, group.Job.TensorParallel) == ids.Length);
            var attempt = Fit(selected, selected.Length);
            Require(attempt.Placement?.Stages.Count == selected.Length &&
                attempt.Placement.Stages.All(s => s.Layers.Slice != null));
            if (group.Target == RunTarget.Mixed)
            {
                foreach (var other in new[] { RunTarget.Personal, RunTarget.Network })
                {
                    var subset = await WorkerOffers.ReadAsync(db, now.AddMinutes(-5), [],
                        profile with { Target = other }, _ct, ids).ToArrayAsync(_ct);
                    Require(subset.Length == expectedOwn && subset.All(o => (o.Owner == group.Owner) == (other == RunTarget.Personal)));
                }
            }
        }
        await transaction.RollbackAsync(_ct);
        Console.WriteLine($"PASS tensor SQL, 1..{ids.Length} PCs, 1 SELECT per offer/candidate page, downgrade excluded.");

        Task<Candidate[]> Pairs(Guid[] page) => DispatchQueries.Candidates(db, page, group.Leases[0].SubtaskId,
            "", now.AddSeconds(1), 32, 256, 24, null, false, null).ToArrayAsync(_ct).AsTask();

        PlacementAttempt Fit(WorkerOffer[] offers, int requested) =>
            DecoderPlacement.Fit(group.Job.Model, group.Job.Workload, offers, requested,
                new(24, 16), false, Limits(), null, _ct);
    }
}
