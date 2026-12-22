using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task<T[]> ParallelFinanceAsync<T>(int count, Func<FinanceStore, int, Task<T>> action)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<T> Run(int index)
        {
            await using var db = database.Open();
            await gate.Task.WaitAsync(_ct);
            return await action(new FinanceStore(db, database.Clock), index);
        }
        var tasks = Enumerable.Range(0, count).Select(Run).ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    private async Task ReversalsAsync(AppDbContext db)
    {
        var store = new FinanceStore(db, database.Clock);
        await SetBalanceAsync(db, 0m);
        var account = Present(Present(await store.FindWalletAsync(Requester, _ct)).ConnectedAccountId);
        var command = new ProcessPaymentCommand(Requester, Guid.NewGuid(), 40m);
        var pending = Present(await store.PrepareCardAsync(command, _ct));
        var paid = new CardIntent($"pi_{pending.Id:N}", pending.Id, Requester, 4000, 4000, "usd", "succeeded", null);
        Require(await store.BindCardAsync(pending, paid.Id, _ct));
        var captures = await ParallelFinanceAsync(4, (s, _) => s.CreditCardAsync(paid, _ct));
        Require(captures.All(c => c?.Status == Entity.PaymentStatus.Paid));
        Require(await TestQueries.Balance(db, Requester, _ct) == 40m);

        long[] refunds = [1000, 1000, 500, 2000, 2000, 1500];
        var processed = await ParallelFinanceAsync(refunds.Length, (s, i) =>
            s.RefundCardAsync(paid.Id, paid.Amount, refunds[i], paid.OperationId, Requester, _ct));
        Require(processed.All(ok => ok), "Concurrent cumulative refund deliveries must all be acknowledged.");
        Require(await TestQueries.Balance(db, Requester, _ct) == 20m);
        Require(Present(await store.FindPaymentAsync(paid.OperationId, Requester, _ct)).Refunded == 20m);
        Require(!await store.RefundCardAsync(paid.Id, paid.Amount, 4000, paid.OperationId, Other, _ct));

        var payout = new CreateSettlementCommand(Requester, Guid.NewGuid(), 10m);
        var reservations = await ParallelFinanceAsync(4, (s, _) => s.ReserveAsync(payout, account, _ct));
        Require(reservations.All(r => r?.Id == payout.RequestId));
        Require(await TestQueries.Balance(db, Requester, _ct) == 10m);
        var transfer = new Funding($"tr_{payout.RequestId:N}", payout.RequestId, account, 1000, "usd", false, 0);
        Require(Present(await store.ApplyTransferAsync(transfer, _ct)).Status == Entity.SettlementStatus.Completed);
        Require(Present(await store.ApplyTransferAsync(transfer with { ReversedAmount = 500 }, _ct)).NeedsReview);
        Require(await TestQueries.Balance(db, Requester, _ct) == 10m);
        Require(await store.ApplyTransferAsync(transfer with { Id = "tr_other", ReversedAmount = 1000 }, _ct) == null);
        var restored = await ParallelFinanceAsync(4, (s, _) =>
            s.ApplyTransferAsync(transfer with { ReversedAmount = 1000 }, _ct));
        Require(restored.All(r => r?.Released != null), "Duplicate reversals must acknowledge the single release.");
        Require(Present(await store.ApplyTransferAsync(transfer, _ct)).Released != null);
        Require(Present(await store.ReserveAsync(payout, account, _ct)).Released != null);
        Require(await TestQueries.Balance(db, Requester, _ct) == 20m);

        // A refund is an external fact. If it removes the funds for a live task, no participant
        // may be paid and no replacement attempt should be created after the settlement refusal.
        var price = new RateCard { CpuHourly = 16, CpuSecondsPerItem = 3000 }.Compute(2, GiB, 0, false, false);
        Require(price.Maximum == 20m);
        var job = Jobs();
        await RunAdmission.SaveAsync(db, job, price, null, _ct);
        db.ChangeTracker.Clear();
        var service = database.Service(db);
        var provider = await ConnectAsync(db, "admission-refund");
        var lease = await AcceptAsync(service, job.Subtasks.Single(), provider);
        Advance(10);
        var credit = await TestQueries.Balance(db, provider.ProviderId, _ct);
        Require(await store.RefundCardAsync(paid.Id, paid.Amount, 4000, paid.OperationId, Requester, _ct));
        Require(Present(await store.CreditCardAsync(paid, _ct)).Status == Entity.PaymentStatus.Refunded);
        var report = Result(lease);
        Require(await service.CompleteSubtaskAsync(lease, report, _ct) == null);
        Require(await service.CompleteSubtaskAsync(lease, report, _ct) == null);
        Require(await TestQueries.State(db, lease.SubtaskId, _ct) is
            { Parent: TaskState.Failed, Status: SubtaskStatus.Failed, LiveLeases: 0, Debits: 0, Earnings: 0, Retry: false });
        Require(await TestQueries.Balance(db, provider.ProviderId, _ct) == credit);
        Require(await FinancialStateAsync(db) is { Balance: 0m, Committed: 0m, Reserved: 0m });
        Console.WriteLine("PASS concurrent captures, cumulative refunds, transfer reversals and atomic settlement refusal after a refund.");
    }
}
