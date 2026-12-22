using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task RetryBudgetAsync(AppDbContext db, Guid key)
    {
        var price = new RateCard { CpuHourly = 16, CpuSecondsPerItem = 3000 }.Compute(1, GiB, 0, false, false);
        var remainder = new RateCard { CpuHourly = 16, CpuSecondsPerItem = 600 }.Compute(1, GiB, 0, false, false);
        Require(price.Maximum == 10m && remainder.Maximum == 2m);
        await SetBalanceAsync(db, 100m);
        var scope = new RunContext { KeyId = key };
        var job = Jobs();
        await RunAdmission.SaveAsync(db, job, price, scope, _ct);
        db.ChangeTracker.Clear();
        var service = database.Service(db);
        var failed = await ConnectAsync(db, "admission-first-attempt");
        var next = await ConnectAsync(db, "admission-replacement", Other);
        var first = await AcceptAsync(service, job.Subtasks.Single(), failed);
        var replacement = Present(await service.FailSubtaskAsync(first, _ct));
        Require(replacement.WasReassigned && replacement.Subtask.Id != first.SubtaskId);
        Require((await FinancialStateAsync(db)).Reserved == price.Maximum);
        await RefusedAsync(429, () => RunAdmission.SaveAsync(db, Jobs(), remainder, scope, _ct));
        var accepted = await AcceptAsync(service, replacement.Subtask, next);
        Advance(10);
        var output = Result(accepted);
        Require(await service.CompleteSubtaskAsync(first, Result(first), _ct) == null);
        Require(Present(await service.CompleteSubtaskAsync(accepted, output, _ct)).TaskCompleted);
        Require(Present(await service.CompleteSubtaskAsync(accepted, output, _ct)).Replay);
        Require(await SettlementForRun(db, Requester, job.Id, _ct) is { Debits: 1, Charge: 8m, Credits: 1 });
        var other = Jobs();
        await RunAdmission.SaveAsync(db, other, remainder, scope, _ct);
        db.ChangeTracker.Clear();
        Require(await FinancialStateAsync(db) is { Balance: 92m, Reserved: 2m });
        await RefusedAsync(429, () => RunAdmission.SaveAsync(db, Jobs(), remainder, scope, _ct));
        Require(await service.CancelTaskAsync(other.Id, Requester, _ct));
        await RefusedAsync(429, () => RunAdmission.SaveAsync(db, Jobs(), price, scope, _ct));
        Console.WriteLine("PASS 10 USD key limit, one replacement, 8 USD settled once and only 2 USD reusable.");
    }

    private async Task PayoutAdmissionAsync(AppDbContext db)
    {
        const string account = "acct_admission";
        const decimal payout = 10m;
        var store = new FinanceStore(db, database.Clock);
        Require(await store.LinkAccountAsync(Requester, account, "US", _ct));
        var paid = Jobs(owner: Provider);
        paid.Status = TaskState.Completed;
        var work = paid.Subtasks.Single();
        work.AssignedProviderId = Requester;
        work.Status = SubtaskStatus.Completed;
        work.CompletedAt = Now;
        work.Earnings.Add(new Entity.Earning
        {
            ProviderUserId = Requester, Amount = 200m, Status = Entity.EarningStatus.Paid,
            CreatedAtUtc = Now, PaidAtUtc = Now, TaskId = paid.Id, SubtaskId = work.Id
        });
        db.Tasks.Add(paid);
        await SaveAsync(db);

        // A SQL subtraction against SUM(decimal(28,12)) may round up to the next cent.
        var price = new RateCard().Compute(1, GiB, 0, false, false);
        var reservation = Jobs();
        decimal original = payout + price.Maximum - SmallestUsd;
        await SetBalanceAsync(db, original);
        await RunAdmission.SaveAsync(db, reservation, price, null, _ct);
        db.ChangeTracker.Clear();
        database.Sql.Reset();
        database.Sql.CaptureSelectTag = "Finance.Wallet";
        var available = Present(await store.FindWalletAsync(Requester, _ct)).Available;
        Require(database.Sql.Statements.Length == 1);
        await database.Sql.InspectPlanAsync("Finance.Wallet", db, _ct);
        Require(available == payout - SmallestUsd, $"Withdrawal view calculated {available} instead of the exact available funds.");
        var request = new CreateSettlementCommand(Requester, Guid.NewGuid(), payout);
        Require(await store.ReserveAsync(request with { Amount = -1m }, account, _ct) == null);
        Require(await store.ReserveAsync(request with { Amount = .001m }, account, _ct) == null);
        Require(await store.ReserveAsync(request, account, _ct) == null, "Do not cash out a reserved fraction of a cent.");
        Require(await TestQueries.Balance(db, Requester, _ct) == original);
        Require(await database.Service(db).CancelTaskAsync(reservation.Id, Requester, _ct));
        var first = Present(await store.ReserveAsync(request, account, _ct));
        Require(first.Status == Entity.SettlementStatus.Pending);
        Require(await store.ReserveAsync(request, account, _ct) == first);
        Require(await TestQueries.Balance(db, Requester, _ct) == price.Maximum - SmallestUsd);
        await RefusedAsync(402, () => RunAdmission.SaveAsync(db, Jobs(), price, null, _ct));
        var released = Present(await store.ReleaseAsync(first.Id, account, payout, null, _ct));
        Require(released.Status == Entity.SettlementStatus.Failed);
        Require(Present(await store.ReleaseAsync(first.Id, account, payout, null, _ct)).Released != null);
        Require(Present(await store.ReserveAsync(request, account, _ct)).Released != null);
        Require(await TestQueries.Balance(db, Requester, _ct) == original);

        var equal = new RateCard { CpuHourly = 16, CpuSecondsPerItem = 3000 }.Compute(1, GiB, 0, false, false);
        Require(equal.Maximum == payout);
        var balance = 3 * payout - SmallestUsd;
        await SetBalanceAsync(db, balance);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(bool Payout, Guid? Accepted)> Spend(bool cash)
        {
            await using var session = database.Open();
            var job = Jobs();
            await start.Task.WaitAsync(_ct);
            if (cash)
            {
                var transfer = new CreateSettlementCommand(Requester, Guid.NewGuid(), payout);
                return (true, (await new FinanceStore(session, database.Clock).ReserveAsync(transfer, account, _ct))?.Id);
            }
            try
            {
                await RunAdmission.SaveAsync(session, job, equal, null, _ct);
                return (false, job.Id);
            }
            catch (AdmissionException e) when (e.Status == 402) { return (false, null); }
        }
        var pending = Enumerable.Range(0, 8).Select(i => Spend(i % 2 == 0)).ToArray();
        start.SetResult();
        var admitted = (await Task.WhenAll(pending)).Where(r => r.Accepted.HasValue).ToArray();
        Require(admitted.Length == 2);
        var totals = await FinancialStateAsync(db);
        Require(totals.Reserved == admitted.Count(a => !a.Payout) * payout);
        Require(totals.Committed == admitted.Count(a => a.Payout) * payout);
        Require(totals.Balance - totals.Reserved == payout - SmallestUsd);
        foreach (var item in admitted)
        {
            var id = item.Accepted!.Value;
            if (item.Payout) Require(Present(await store.ReleaseAsync(id, account, payout, null, _ct)).Released != null);
            else Require(await database.Service(db).CancelTaskAsync(id, Requester, _ct));
        }
        var final = await FinancialStateAsync(db);
        Require(final.Balance == balance && final.Reserved == 0 && final.Committed == 0);
        Console.WriteLine("PASS 8 concurrent compute/payout claims, 2 admitted. 12-place hold precision and idempotent transfer release.");
    }

    private static async Task RefusedAsync(int expected, Func<Task> command)
    {
        try { await command(); }
        catch (AdmissionException ex) when (ex.Status == expected) { return; }
        throw new InvalidOperationException($"Expected admission refusal {expected}.");
    }
}
