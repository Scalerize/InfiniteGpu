using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks.Handlers;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task ReplacedHistoryAsync(AppDbContext db, WorkerLease failed, Subtask replacement)
    {
        database.Sql.Reset();
        var available = new GetAvailableSubtasksQueryHandler(db, database.Options);
        var pending = await available.Handle(new(Provider), _ct);
        Require(pending.Single().Id == replacement.Id && database.Sql.Statements.Single().Contains("[ReplacedById] IS NULL"));
        Require(await TestQueries.Count(db, replacement.TaskId, SubtaskStatus.Failed, _ct) == 0);

        // These two accounts intentionally use the same local name for different physical devices.
        var otherPc = await ConnectAsync(db, "metered-2", Provider);
        Require(otherPc.Id != failed.DeviceId);
        var history = new GetDeviceSubtasksQueryHandler(db, database.Options);
        Require((await history.Handle(new(Provider, "metered-2"), _ct)).Count == 0);
        Require((await history.Handle(new(Other, "metered-1"), _ct)).Count == 0);
        database.Sql.Reset();
        database.Sql.CaptureNextSelect = true;
        var page = await history.Handle(new(Other, "metered-2"), _ct, take: 1);
        AssertOnePage(1, page, replacement.TaskId, database.Sql.Statements, true);
        var attempt = page.Single();
        Require(attempt.Id == failed.SubtaskId && attempt.DeviceId == failed.DeviceId && attempt.AssignedProviderId == Other &&
            attempt is { Status: SubtaskStatus.Failed, FailedAtUtc: not null, CostUsd: null, EstimatedEarnings: 0,
                FailureReason: "The worker could not finish this calculation", ExecutionState: null,
                InputArtifacts.Count: 0, OutputArtifacts.Count: 0, Timeline.Count: 0, AssignmentHistory.Count: 0 });
        var sql = database.Sql.Statements.Single();
        Require(!sql.Contains("[MeterJson]") && !sql.Contains("[ReceiptJson]") && !sql.Contains("[ExecutionStateJson]"));
        await database.Sql.InspectPlanAsync("replaced device attempt", db, _ct);
        Require((await history.Handle(new(Other, "metered-2"), _ct, attempt.CreatedAtUtc, attempt.Id, 1)).Count == 0);
        var account = db.Users.Where(u => u.Id == Other);
        Require(await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false), _ct) == 1);
        Require((await history.Handle(new(Other, "metered-2"), _ct)).Count == 0);
        Require(await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, true), _ct) == 1);
        Console.WriteLine("PASS failed attempt visible only on the assigned active provider's PC, 1 SQL per page and no private fields.");
    }

    private async Task CheckpointLeaseAsync(AppDbContext db, WorkerConnection first, WorkerConnection second)
    {
        var training = Language(2, TaskType.Train);
        training.Status = TaskState.Completed;
        var stages = training.Subtasks.OrderBy(s => s.ShardIndex).ToArray();
        var now = Now;
        void AddLease(Subtask stage, Guid id, Guid device, string provider, int age, bool released = true) =>
            stage.ExecutionLeases.Add(new Entity.ExecutionLease
            {
                Id = id, DeviceId = device, ProviderUserId = provider, AcquiredAtUtc = now.AddSeconds(-age),
                ReleasedAtUtc = released ? now : null, ExpiresAtUtc = now.AddMinutes(1)
            });
        foreach (var (stage, worker) in stages.Zip(new[] { first, second }))
        {
            stage.Status = SubtaskStatus.Completed;
            stage.DeviceId = worker.Id;
            stage.AssignedProviderId = worker.ProviderId;
            stage.ResultsJson = """{"adapter":"private"}""";
        }
        var winner = Guid.Parse("00000000-0000-0000-0000-000000000002");
        AddLease(stages[0], Guid.Parse("00000000-0000-0000-0000-000000000001"), first.Id, first.ProviderId, 10);
        AddLease(stages[0], winner, first.Id, first.ProviderId, 10);
        AddLease(stages[0], Guid.NewGuid(), second.Id, first.ProviderId, 5);
        AddLease(stages[0], Guid.NewGuid(), first.Id, second.ProviderId, 5);
        AddLease(stages[0], Guid.NewGuid(), first.Id, first.ProviderId, 1, released: false);
        var other = Guid.NewGuid();
        AddLease(stages[1], other, second.Id, second.ProviderId, 10);
        db.Tasks.Add(training);
        await SaveAsync(db);

        var store = new LanguageStore(db, database.Clock);
        Require((await store.CheckpointsAsync(training.Id, Other, _ct)).Length == 0);
        database.Sql.Reset();
        database.Sql.CaptureSelectTag = "Language.Checkpoints";
        var rows = await store.CheckpointsAsync(training.Id, Requester, _ct);
        Require(rows.Length == 2 && rows[0].SubtaskId == stages[0].Id && rows[0].LeaseId == winner &&
            rows[1].SubtaskId == stages[1].Id && rows[1].LeaseId == other);
        // The covering index can hide a missing tie-breaker on small plans. Check the actual ordering as well.
        var sql = database.Sql.Statements.Single();
        var acquired = sql.IndexOf("[AcquiredAtUtc] DESC", StringComparison.Ordinal);
        var released = sql.IndexOf("[ReleasedAtUtc] DESC", StringComparison.Ordinal);
        var id = sql.IndexOf("[Id] DESC", StringComparison.Ordinal);
        Require(sql.Contains("[ReplacedById] IS NULL") && acquired >= 0 && acquired < released && released < id);
        await database.Sql.InspectPlanAsync("language checkpoints", db, _ct);
        Console.WriteLine("PASS checkpoint owner and released lease per stage, descending ID on timestamp ties, 1 SQL.");
    }
}
