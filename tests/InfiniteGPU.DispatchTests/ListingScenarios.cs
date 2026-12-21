using System.Diagnostics;
using InfiniteGPU.Backend.Features.Subtasks.Handlers;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using InfiniteGPU.Backend.Shared.Hubs;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task ListingsAsync()
    {
        await using var db = database.Open();
        var service = database.Service(db);
        var worker = await ConnectAsync(db, "history");
        var history = Jobs(111);
        history.Status = TaskState.Completed;
        foreach (var job in history.Subtasks)
        {
            job.DeviceId = worker.Id;
            job.AssignedProviderId = Provider;
            job.ResultsJson = """{"private":"result"}""";
            job.Status = SubtaskStatus.Completed;
            job.CostUsd = 0.0026m;
        }
        var pending = Jobs(111);
        var self = Jobs(owner: Provider);
        var inactive = Jobs(owner: Inactive);
        var depleted = Jobs(owner: EmptyWallet);
        db.Tasks.AddRange(history, pending, self, inactive, depleted);
        await SaveAsync(db);

        var available = new GetAvailableSubtasksQueryHandler(db, database.Options);
        var device = new GetDeviceSubtasksQueryHandler(db, database.Options);
        var listJobs = new GetAvailableSubtasksQuery(Provider);
        var listHistory = new GetDeviceSubtasksQuery(Provider, "history");
        var pageSizes = new[] { 1, _limits.PageSize };
        foreach (var count in pageSizes)
        {
            database.Sql.Reset();
            database.Sql.CaptureNextSelect = count == _limits.PageSize;
            var jobs = await available.Handle(listJobs, _ct, take: count);
            AssertOnePage(count, jobs, pending.Id, database.Sql.Statements, false);
            if (count == _limits.PageSize) await database.Sql.InspectPlanAsync("Available", db, _ct);
            var cursor = jobs[^1];
            database.Sql.Reset();
            var next = await available.Handle(listJobs, _ct, cursor.CreatedAtUtc, cursor.Id, count);
            AssertOnePage(Math.Min(count, pending.Subtasks.Count - count), next, pending.Id, database.Sql.Statements, false);
            Require(!next.Select(j => j.Id).Intersect(jobs.Select(j => j.Id)).Any());

            database.Sql.Reset();
            database.Sql.CaptureNextSelect = count == _limits.PageSize;
            var visits = await device.Handle(listHistory, _ct, take: count);
            AssertOnePage(count, visits, history.Id, database.Sql.Statements, true);
            if (count == _limits.PageSize) await database.Sql.InspectPlanAsync("DeviceHistory", db, _ct);
            cursor = visits[^1];
            database.Sql.Reset();
            next = await device.Handle(listHistory, _ct, cursor.CreatedAtUtc, cursor.Id, count);
            AssertOnePage(Math.Min(count, history.Subtasks.Count - count), next, history.Id, database.Sql.Statements, true);
            Require(!next.Select(j => j.Id).Intersect(visits.Select(j => j.Id)).Any());
        }

        Require((await device.Handle(new(Other, "history"), _ct)).Count == 0);
        Require((await available.Handle(new(Inactive), _ct)).Count == 0);
        Require((await available.Handle(listJobs, _ct, take: int.MaxValue)).Count == _limits.PageSize);
        Require(TaskHub.CreateAvailabilityDto(pending.Subtasks.First()).ParametersJson == "{}");
        Require(await DispatchQueries.CanObserve(db, pending.Id, Requester, _ct));
        Require(!await DispatchQueries.CanObserve(db, pending.Id, Provider, _ct));
        Require(await service.AcceptSubtaskAsync(self.Subtasks.Single().Id, Provider, worker.Id, _ct) is null);
        Require(await service.AcceptSubtaskAsync(depleted.Subtasks.Single().Id, Provider, worker.Id, _ct) is null);
        Require(await service.AcceptSubtaskAsync(inactive.Subtasks.Single().Id, Provider, worker.Id, _ct) is null);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => available.Handle(listJobs, cancelled.Token));

        var samples = new double[100];
        database.Sql.Reset();
        var startBytes = GC.GetTotalAllocatedBytes();
        var total = Stopwatch.GetTimestamp();
        for (var i = 0; i < samples.Length; ++i)
        {
            var start = Stopwatch.GetTimestamp();
            Require((await available.Handle(listJobs, _ct)).Count == _limits.PageSize);
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var elapsed = Stopwatch.GetElapsedTime(total);
        var bytes = GC.GetTotalAllocatedBytes() - startBytes;
        Array.Sort(samples);
        Require(database.Sql.Statements.Length == samples.Length);
        Console.WriteLine($"OK keyset pages 1 and {_limits.PageSize}, both listings 1 SQL per page. Warm available {_limits.PageSize} × {samples.Length} p95 {samples[94]:F2}ms p99 {samples[98]:F2}ms, {samples.Length / elapsed.TotalSeconds:F0}/s, process {bytes / samples.Length} B/op.");
        Require(await service.CancelTaskAsync(pending.Id, Requester, _ct));
        Require(await service.CancelTaskAsync(self.Id, Provider, _ct));
        Require(await service.CancelTaskAsync(depleted.Id, EmptyWallet, _ct));
    }

    private static void AssertOnePage(int count, IReadOnlyList<SubtaskDto> page, Guid taskId,
        string[] statements, bool history)
    {
        Require(page.Count == count && statements.Length == 1);
        Require(page.All(j => j.TaskId == taskId && j.ParametersJson == "{}" && j.ExecutionSpec == null));
        var sql = statements.Single();
        Require(sql.Contains("TOP(", StringComparison.Ordinal) && sql.Contains("ORDER BY", StringComparison.Ordinal));
        Require(sql.Contains("[CreatedAt]", StringComparison.Ordinal) && sql.Contains("[Id]", StringComparison.Ordinal));
        Require(sql.Contains("[IsActive]", StringComparison.Ordinal));
        Require(sql.Contains(history ? "[DeviceIdentifier]" : "[Balance]", StringComparison.Ordinal));
        foreach (var forbidden in new[] { "[Params]", "[ResultData]", "[ExecutionSpecJson]", "[OnnxModelBlobUri]", "[PasswordHash]" })
            Require(!sql.Contains(forbidden, StringComparison.Ordinal));
    }

    private async Task CapacityAsync()
    {
        await using var db = database.Open();
        var worker = await ConnectAsync(db, "capacity", hardware: Hardware(slots: 128));
        var service = database.Service(db);
        var oversized = Jobs(_limits.CandidateWindow + 1, ram: 128 * GiB);
        db.Tasks.Add(oversized);
        Advance(1);
        var active = Jobs(2);
        active.Subtasks.First().RequiredRamBytes = 8 * GiB;
        active.Subtasks.Last().RequiredRamBytes = 5 * GiB;
        active.Subtasks.Last().CreatedAt = Now.AddMilliseconds(10);
        db.Tasks.Add(active);
        await SaveAsync(db);

        database.Sql.CaptureNextSelect = true;
        var grants = await service.ReserveBatchAsync([worker.Id], _ct);
        await database.Sql.InspectPlanAsync("Candidates", db, _ct);
        Require(grants.Count == 1 && grants.Single().Subtask.Id == active.Subtasks.First().Id);
        Require(await service.ClaimNextSubtaskAsync(Provider, worker.Id, _ct) is null);
        Require(!await service.CancelTaskAsync(active.Id, Other, _ct));
        Require(await service.CancelTaskAsync(active.Id, Requester, _ct));
        Require(!await service.CancelTaskAsync(active.Id, Requester, _ct));
        Require(await TestQueries.Count(db, active.Id, SubtaskStatus.Failed, _ct) == 2);
        Require((await TestQueries.State(db, grants[0].Subtask.Id, _ct)) is { LiveLeases: 0, Activities: 2 });
        Require(await service.UpdateProgressAsync(Lease(grants[0]), 30, _ct) is null);
        Require(await service.CancelTaskAsync(oversized.Id, Requester, _ct));

        var jobs = Jobs(8);
        db.Tasks.Add(jobs);
        await SaveAsync(db);
        var limited = await service.ReserveBatchAsync([worker.Id], _ct);
        Require(limited.Count == _limits.MaxParallelPerDevice);
        Require(await service.ClaimNextSubtaskAsync(Provider, worker.Id, _ct) is null);
        Require(await service.CancelTaskAsync(jobs.Id, Requester, _ct));
        var previous = await ConnectAsync(db, "warm-session", hardware: Hardware(tops: 1));
        Require(await database.Registry(db).ReplaceCachedModelsAsync(worker, [Model], _ct));
        var round = Jobs(2, type: TaskType.Train);
        foreach (var item in round.Subtasks) item.PreferredDeviceId = previous.Id;
        var firstId = round.Subtasks.First().Id;
        round.Subtasks.Last().CreatedAt = Now.AddMilliseconds(10);
        db.Tasks.Add(round);
        await SaveAsync(db);
        var assignments = await service.ReserveBatchAsync([worker.Id, previous.Id], _ct);
        Require(assignments.Count == 2 &&
            assignments.Single(a => a.Subtask.Id == firstId).Subtask.DeviceId == previous.Id &&
            assignments.Single(a => a.Subtask.Id != firstId).Subtask.DeviceId == worker.Id);
        Require(await service.CancelTaskAsync(round.Id, Requester, _ct));
        Require(await database.Registry(db).DisconnectAsync(previous, _ct));
        var fallback = Jobs(type: TaskType.Train);
        fallback.Subtasks.Single().PreferredDeviceId = previous.Id;
        db.Tasks.Add(fallback);
        await SaveAsync(db);
        Require((await service.ReserveBatchAsync([worker.Id, previous.Id], _ct)).Single().Subtask.DeviceId == worker.Id);
        Require(await service.CancelTaskAsync(fallback.Id, Requester, _ct));
        Console.WriteLine("OK warm session beats a disk cache, parallel placement still wins and a missing worker falls back.");
        Console.WriteLine("OK resource safety across simultaneous and subsequent claims, oversized queue, slot limits and ownership.");
    }
}
