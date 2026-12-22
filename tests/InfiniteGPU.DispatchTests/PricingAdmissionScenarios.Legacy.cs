using System.Data.Common;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed class BeforeParentLock : DbCommandInterceptor
    {
        internal readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("[Tasks]", StringComparison.Ordinal) &&
                command.CommandText.Contains("[UpdatedAt]", StringComparison.Ordinal) && Reached.TrySetResult())
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            return result;
        }
    }

    private async Task LegacyAdmissionAsync(AppDbContext db)
    {
        const decimal legacyCost = .00312m;
        var price = new RateCard().Compute(1, GiB, 0, false, false);
        var service = database.Service(db);
        var worker = await ConnectAsync(db, "admission-legacy");
        await SetBalanceAsync(db, legacyCost);
        var prior = await OneAsync(db);
        var lease = await AcceptAsync(service, prior, worker);
        Advance(10);
        var output = Result(lease);

        // Start a real completion, then reserve funds between the legacy read and its guarded debit.
        var pause = new BeforeParentLock();
        await using var racing = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(database.DbOptions)
            .UseModel(db.Model).AddInterceptors(pause).Options);
        var active = Jobs();
        database.Sql.Reset();
        var completion = database.Service(racing).CompleteSubtaskAsync(lease, output, _ct);
        try
        {
            await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
            await RunAdmission.SaveAsync(db, active, price, null, _ct);
            db.ChangeTracker.Clear();
        }
        finally { pause.Resume.TrySetResult(); }
        Require(await completion == null);
        Require(database.Sql.Statements.Count(q => q.Contains("Pricing.ActiveHolds")) == 2);
        Require(await SettlementForRun(db, Requester, prior.TaskId, _ct) is { Debits: 0, Credits: 0 });
        Require(await TestQueries.Balance(db, Requester, _ct) == legacyCost);
        Require((await FinancialStateAsync(db)).Reserved == price.Maximum);
        Require(await service.CancelTaskAsync(active.Id, Requester, _ct));
        database.Sql.Reset();
        database.Sql.CaptureSelectTag = "Pricing.ActiveHolds";
        Require(Present(await service.CompleteSubtaskAsync(lease, output, _ct)).TaskCompleted);
        Require(database.Sql.Statements.Count(q => q.StartsWith("-- Pricing.", StringComparison.Ordinal)) == 2);
        await database.Sql.InspectPlanAsync("Pricing.ActiveHolds", db, _ct);
        Require(Present(await service.CompleteSubtaskAsync(lease, output, _ct)).Replay);
        Require(await TestQueries.Balance(db, Requester, _ct) == 0);

        var first = await ConnectAsync(db, "admission-legacy-1", Provider, Hardware(language: true));
        var second = await ConnectAsync(db, "admission-legacy-2", Other, Hardware(language: true));
        foreach (bool sufficient in new[] { false, true })
        {
            var balance = 2 * legacyCost + price.Maximum - (sufficient ? 0 : SmallestUsd);
            await SetBalanceAsync(db, balance);
            var cohort = Language(2);
            db.Tasks.Add(cohort);
            await SaveAsync(db);
            var grants = await service.ReserveBatchAsync([first.Id, second.Id], _ct);
            Require(grants.Count == 2 && grants.All(g => g.Subtask.TaskId == cohort.Id));
            var hold = Jobs();
            await RunAdmission.SaveAsync(db, hold, price, null, _ct);
            db.ChangeTracker.Clear();
            Advance(10);
            var reports = grants.Select(Report).ToArray();
            database.Sql.Reset();
            database.Sql.CaptureSelectTag = "Pricing.LegacyAccount";
            Require(await service.CompleteGroupAsync(reports, _ct) == sufficient);
            Require(database.Sql.Statements.Count(q => q.StartsWith("-- Pricing.", StringComparison.Ordinal)) == 2);
            if (sufficient) await database.Sql.InspectPlanAsync("Pricing.LegacyAccount", db, _ct);
            Require(await service.CompleteGroupAsync(reports, _ct) == sufficient);
            var settled = await SettlementForRun(db, Requester, cohort.Id, _ct);
            Require(sufficient ? settled is { Status: TaskState.Completed, Credits: 2, Debits: 2 }
                : settled is { Status: TaskState.Failed, Credits: 0, Debits: 0 });
            var after = await FinancialStateAsync(db);
            Require(after.Reserved == price.Maximum && after.Balance == (sufficient ? price.Maximum : balance));
            Require(await service.CancelTaskAsync(hold.Id, Requester, _ct));
        }
        Console.WriteLine("PASS legacy single debit retries after a new hold. Group debit protects active holds at 12-place boundaries.");
    }
}
