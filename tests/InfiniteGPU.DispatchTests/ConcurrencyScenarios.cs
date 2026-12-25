using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // Interleave a second connection after selection and before the first reservation write,
    // with no sleeps or changes to the production transaction boundary.
    private sealed class BeforeReservationWrite(Func<Task> intervene) : DbCommandInterceptor
    {
        internal bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Ran && eventData.CommandSource == CommandSource.ExecuteUpdate)
            {
                Ran = true;
                await intervene();
            }
            return result;
        }
    }

    private async Task ReservationSnapshotsAsync()
    {
        await using var updates = database.Open();
        var registry = database.Registry(updates);
        var hardware = Hardware(language: true);
        var left = await ConnectAsync(updates, "measurement-left", hardware: hardware);
        var right = await ConnectAsync(updates, "measurement-right", hardware: hardware);
        Guid[] devices = [left.Id, right.Id];
        var group = Language(2);
        updates.Tasks.Add(group);
        await SaveAsync(updates);

        async Task ConflictAsync(Func<Task> intervene)
        {
            var guard = new BeforeReservationWrite(intervene);
            var options = new DbContextOptionsBuilder<AppDbContext>(database.DbOptions).AddInterceptors(guard);
            await using var picking = new AppDbContext(options.Options);
            Require((await database.Service(picking).ReserveBatchAsync(devices, _ct)).Count == 0 && guard.Ran);
            foreach (var job in group.Subtasks)
                Require(await TestQueries.State(updates, job.Id, _ct) is
                    { Parent: TaskState.Pending, Status: SubtaskStatus.Pending, Leases: 0, Activities: 0 });
        }

        // The clock is intentionally unchanged. Even a capacity drop in the exact tick of join
        // must retire the old profile, and neither member of the group can receive a lease.
        await ConflictAsync(async () => Require(await registry.UpdateCapacityAsync(left,
            new AvailableCapacityDto(GiB, GiB, 32 * GiB, 80, 16, 23), _ct)));
        Require((await database.Service(updates).ReserveBatchAsync(devices, _ct)).Count == 0);
        Advance(1);
        left = await ConnectAsync(updates, "measurement-left", hardware: hardware);
        right = await ConnectAsync(updates, "measurement-right", hardware: hardware);

        // The set of connection IDs has not changed. Its mapping to hardware has.
        await ConflictAsync(async () =>
        {
            Require(await updates.Devices.Where(d => devices.Contains(d.Id)).ExecuteUpdateAsync(setters =>
                setters.SetProperty(d => d.LastConnectionId, d => d.Id == left.Id ? right.ConnectionId : left.ConnectionId),
                _ct) == 2);
        });
        database.Sql.Reset();
        var service = database.Service(updates);
        var reserved = await service.ReserveBatchAsync(devices, _ct);
        Require(reserved.Count == 2 && database.Sql.Statements.Length == 8);
        database.Sql.Reset();
        database.Sql.CaptureNextSelect = true;
        Require(await DispatchQueries.ReservedSessions(updates, 8, _ct) == 1);
        Require(database.Sql.Statements.Length == 1 && database.Sql.Statements[0].Contains("TOP("));
        await database.Sql.InspectPlanAsync("reserved language sessions", updates, _ct);
        Require(reserved.All(p => p.ConnectionId == (p.Subtask.DeviceId == left.Id ? right.ConnectionId : left.ConnectionId)));
        Require(await service.CancelTaskAsync(group.Id, Requester, _ct));
        Console.WriteLine("OK capacity loss in one clock tick and exchanged connections roll back the entire group, retry 8 SQL.");
    }

    private async Task ConcurrencyAsync()
    {
        await using var a = database.Open();
        await using var b = database.Open();
        var left = database.Service(a);
        var right = database.Service(b);
        var x = await ConnectAsync(a, "race-x");
        var y = await ConnectAsync(b, "race-y", Other);

        var job = await OneAsync(a);
        var attempts = await Task.WhenAll(left.AcceptSubtaskAsync(job.Id, x.ProviderId, x.Id, _ct),
            right.AcceptSubtaskAsync(job.Id, y.ProviderId, y.Id, _ct));
        var winner = attempts.OfType<Assignment>().Single();
        var lease = Lease(winner);
        Advance(10);
        var receipt = Result(lease);
        var completions = await Task.WhenAll(left.CompleteSubtaskAsync(lease, receipt, _ct),
            right.CompleteSubtaskAsync(lease, receipt, _ct));
        Require(completions.Count(c => c is { Replay: false }) == 1);
        Require(completions.Count(c => c is { Replay: true }) == 1);
        Require((await TestQueries.State(a, job.Id, _ct)) is { LiveLeases: 0, Leases: 1, Earnings: 1, Debits: 1 });

        var siblings = Jobs(2);
        a.Tasks.Add(siblings);
        await SaveAsync(a);
        var singleDevice = await Task.WhenAll(
            left.AcceptSubtaskAsync(siblings.Subtasks.First().Id, x.ProviderId, x.Id, _ct),
            right.AcceptSubtaskAsync(siblings.Subtasks.Last().Id, x.ProviderId, x.Id, _ct));
        var one = singleDevice.OfType<Assignment>().Single();
        var other = siblings.Subtasks.Single(s => s.Id != one.Subtask.Id);
        var two = await AcceptAsync(right, other, y);
        Advance(10);
        var both = await Task.WhenAll(left.CompleteSubtaskAsync(Lease(one), Result(Lease(one)), _ct),
            right.CompleteSubtaskAsync(two, Result(two), _ct));
        Require(both.Count(c => c is { TaskCompleted: true }) == 1);
        Require(both.Count(c => c is { TaskCompleted: false }) == 1);
        Require(await TestQueries.Count(a, siblings.Id, SubtaskStatus.Completed, _ct) == 2);

        var low = await OneAsync(a, EmptyWallet);
        Require(await a.Users.Where(u => u.Id == EmptyWallet)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.Balance, 0.001m), _ct) == 1);
        var unpaid = await AcceptAsync(left, low, x);
        var before = await TestQueries.Balance(a, x.ProviderId, _ct);
        Advance(10);
        Require(await left.CompleteSubtaskAsync(unpaid, Result(unpaid), _ct) is null);
        Require(await TestQueries.Balance(a, EmptyWallet, _ct) == 0.001m);
        Require(await TestQueries.Balance(a, x.ProviderId, _ct) == before);
        Require((await TestQueries.State(a, low.Id, _ct)) is { LiveLeases: 1, Earnings: 0, Debits: 0 });
        Require(await left.CancelTaskAsync(low.TaskId, EmptyWallet, _ct));
        Console.WriteLine("OK concurrent claims and duplicate results, sibling completion serialization and overdraft rollback.");
    }

    private async Task RecoveryAsync()
    {
        await using var db = database.Open();
        var service = database.Service(db);
        var registry = database.Registry(db);
        var worker = await ConnectAsync(db, "reconnecting");
        var job = await OneAsync(db);
        var lease = await AcceptAsync(service, job, worker);
        await AddPendingDecoderAsync(job.TaskId);
        Require(await registry.DisconnectAsync(worker, _ct));
        Require(await service.UpdateProgressAsync(lease, 10, _ct) is null);
        Advance(1);
        var reconnected = await ConnectAsync(db, "reconnecting");
        var resumed = lease with { ConnectionId = reconnected.ConnectionId };
        Require(await service.UpdateProgressAsync(lease, 30, _ct) is null);
        Require(await service.UpdateProgressAsync(resumed, 50, _ct) is not null);
        Require(!await registry.DisconnectAsync(worker, _ct));
        Advance(2 * _limits.SweepSeconds + 1);
        Require((await service.RecoverExpiredAsync(_ct)).Count == 0);
        Require(await registry.DisconnectAsync(reconnected, _ct));
        Advance(2 * _limits.SweepSeconds + 1);

        // A brand new service and context must recover leases without process-local connection history.
        await using var restartDb = database.Open();
        var restarted = database.Service(restartDb);
        database.Sql.Reset();
        var recovered = await restarted.RecoverExpiredAsync(_ct);
        var commands = database.Sql.Statements.Length;
        Require(recovered.Count == 1 && recovered.Single().WasReassigned);
        var state = await TestQueries.State(db, job.Id, _ct);
        Require(state is { LiveLeases: 0, Status: SubtaskStatus.Pending, Provider: null, Device: null, Retry: true });
        var next = await ConnectAsync(db, "replacement");
        var retry = await AcceptAsync(service, job, next);
        Require(retry.LeaseId != lease.LeaseId);
        Require(await service.FailSubtaskAsync(resumed, _ct) is null);
        Require(await service.CompleteSubtaskAsync(resumed, Result(resumed), _ct) is null);
        Advance(_limits.LeaseSeconds);
        Require(await service.UpdateProgressAsync(retry, 75, _ct) is null);
        Require(await service.CompleteSubtaskAsync(retry, Result(retry), _ct) is null);
        Require((await restarted.RecoverExpiredAsync(_ct)).Count == 1);
        Require(await service.AcceptSubtaskAsync(job.Id, Provider, next.Id, _ct) is null);

        Require(await TestQueries.Plan(db, job.TaskId, _ct) is { HasDecoder: true, Finished: false });
        for (var attempt = 3; attempt <= _limits.MaxAttempts; ++attempt)
        {
            Advance(_limits.SweepSeconds + 1);
            var active = await AcceptAsync(service, job, next);
            var outcome = Present(await service.FailSubtaskAsync(active, _ct));
            Require(outcome.WasReassigned == (attempt < _limits.MaxAttempts));
            Require(outcome.TaskFailed == (attempt == _limits.MaxAttempts));
        }
        var failed = await TestQueries.State(db, job.Id, _ct);
        Require(failed.Leases == _limits.MaxAttempts);
        await CheckStoppedPlanAsync(job.TaskId);
        Require(failed is { Parent: TaskState.Failed, Status: SubtaskStatus.Failed, Earnings: 0, Debits: 0,
            LiveLeases: 0, Retry: false });
        Require((await restarted.RecoverExpiredAsync(_ct)).Count == 0);

        var interrupted = Jobs(_limits.BatchSize);
        interrupted.Status = TaskState.InProgress;
        foreach (var old in interrupted.Subtasks)
        {
            old.Status = SubtaskStatus.Executing;
            old.AssignedProviderId = next.ProviderId;
            old.DeviceId = next.Id;
        }
        db.Tasks.Add(interrupted);
        await SaveAsync(db);
        database.Sql.Reset();
        var restored = await restarted.RecoverExpiredAsync(_ct);
        var restoredCommands = database.Sql.Statements.Length;
        Require(restored.Count == _limits.BatchSize && restored.All(f => f.WasReassigned));
        Require(commands == restoredCommands);
        await AddPendingDecoderAsync(interrupted.Id);
        Require(!await service.CancelTaskAsync(interrupted.Id, Other, _ct));
        Require(await TestQueries.Plan(db, interrupted.Id, _ct) is { HasDecoder: true, Finished: false });
        Require(await service.CancelTaskAsync(interrupted.Id, Requester, _ct));
        await CheckStoppedPlanAsync(interrupted.Id);
        Console.WriteLine($"OK reconnect, expiry, retry ceiling, legacy jobs and cold restart ({commands} SQL for 1 and {_limits.BatchSize} jobs).");

        async Task AddPendingDecoderAsync(Guid task)
        {
            db.ExecutionPlans.Add(new Entity.ExecutionPlan
            {
                TaskId = task, Status = ExecutionPlanStatus.Running, SourceModelSha256 = new string('b', 64),
                MediaDecoderJson = """{"prompts":["private"]}"""
            });
            await SaveAsync(db);
        }

        async Task CheckStoppedPlanAsync(Guid task) =>
            Require(await TestQueries.Plan(db, task, _ct) is
                { Status: ExecutionPlanStatus.Failed, HasDecoder: false, Finished: true });
    }
}
