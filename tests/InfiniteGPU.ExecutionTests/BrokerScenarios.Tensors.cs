using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    internal async Task TensorBrokerAsync()
    {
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
        var profile = new WorkerOffers.Request(WorkerOffers.Engine.Language, group.Leases[0].ProviderId, RunTarget.Mixed,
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
        Require(await db.Devices.Where(d => d.Id == ids[0]).ExecuteUpdateAsync(b =>
            b.SetProperty(d => d.ProtocolVersion, HardwareCapabilitiesDto.NativeDecoderProtocol), _ct) == 1);
        var filtered = await Pairs(ids);
        Require(filtered.Length == ids.Length - 1 && filtered.All(c => c.DeviceId != ids[0]));
        await transaction.RollbackAsync(_ct);
        Console.WriteLine($"PASS tensor SQL, 1..{ids.Length} PCs, 1 SELECT per offer/candidate page, downgrade excluded.");

        Task<Candidate[]> Pairs(Guid[] page) => DispatchQueries.Candidates(db, page, group.Leases[0].SubtaskId,
            "", now.AddSeconds(1), 32, 256, 24, null, false, null).ToArrayAsync(_ct).AsTask();
    }
}
