using System.Threading.Channels;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks.Handlers;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Shared.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Caching.Memory;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task<Subtask> PersonalAsync(AppDbContext db, string owner)
    {
        var task = Jobs(owner: owner);
        var rate = new RateCard().Compute(1, GiB, 0, false, false);
        await RunAdmission.SaveAsync(db, task, rate, new RunContext { Personal = true }, _ct);
        db.ChangeTracker.Clear();
        Require(task.Personal && task.EstimatedCost == 0 && rate.Maximum > 0);
        return task.Subtasks.Single();
    }

    private async Task PersonalDispatchAsync()
    {
        await using var db = database.Open();
        var service = database.Service(db);
        var registry = database.Registry(db);
        var privatePc = await ConnectAsync(db, "private", EmptyWallet, Hardware() with { PersonalOnly = true });
        var sharingPc = await ConnectAsync(db, "both", EmptyWallet, Hardware() with { MinimumGrossHourly = 10000 });
        var outsider = await ConnectAsync(db, "outsider", Other);
        var network = await OneAsync(db);
        var personal = await PersonalAsync(db, EmptyWallet);
        var other = await PersonalAsync(db, Requester);

        // A funded owner must not expose their personal request in any public listing.
        var available = new GetAvailableSubtasksQueryHandler(db, database.Options);
        var listed = await available.Handle(new GetAvailableSubtasksQuery(Other), _ct);
        Require(listed.Single().Id == network.Id);
        using (var snapshot = new MemoryCache(new MemoryCacheOptions()))
        {
            var requests = new TaskReadStore(db, snapshot, database.Clock);
            Require((await requests.IntakeAsync(_ct)).AvailableTasks == 1);
        }
        Require(await service.AcceptSubtaskAsync(network.Id, EmptyWallet, privatePc.Id, _ct) == null);
        Require(await service.AcceptSubtaskAsync(other.Id, EmptyWallet, privatePc.Id, _ct) == null);
        Require(await service.AcceptSubtaskAsync(other.Id, Other, outsider.Id, _ct) == null);
        Require(await service.AcceptSubtaskAsync(personal.Id, Other, outsider.Id, _ct) == null);
        Require(await service.CancelTaskAsync(network.TaskId, Requester, _ct));
        Require((await service.ReserveBatchAsync([outsider.Id], _ct)).Count == 0);

        var first = await AcceptAsync(service, personal, privatePc);
        Advance(1);
        var replacement = Present(await service.FailSubtaskAsync(first, _ct));
        Require(replacement.WasReassigned);
        Require(await service.AcceptSubtaskAsync(replacement.Subtask.Id, Other, outsider.Id, _ct) == null);
        var second = await AcceptAsync(service, replacement.Subtask, sharingPc);
        Advance(10);
        Require(Present(await service.CompleteSubtaskAsync(second, Result(second), _ct)).TaskCompleted);
        Require(await TestQueries.Balance(db, EmptyWallet, _ct) == 0);
        Require((await TestQueries.State(db, second.SubtaskId, _ct)) is { Debits: 0, Earnings: 0 });
        Require(await service.CancelTaskAsync(other.TaskId, Requester, _ct));
        await VerifyPersonalHistoryAsync(db, personal.TaskId);
        foreach (var pc in new[] { privatePc, sharingPc, outsider })
            Require(await registry.DisconnectAsync(pc, _ct));
        Console.WriteLine("OK personal dispatch, no public listing or cross-account claims, private retry and zero settlement.");
    }

    private async Task VerifyPersonalHistoryAsync(AppDbContext db, Guid id)
    {
        using var snapshot = new MemoryCache(new MemoryCacheOptions());
        var requests = new TaskReadStore(db, snapshot, database.Clock);
        Require(await requests.IntakeAsync(_ct) is { AvailableTasks: 0, CompletionCountLastHour: 0, TotalProvidedTasks: 0 });
        Require(await requests.FindAsync(Other, id, _ct) == null);
        Require(await requests.FindAsync(EmptyWallet, id, _ct) is { Personal: true, EstimatedCost: 0 });
        Require(await requests.TotalsAsync(EmptyWallet, _ct) is { Active: 0, Requested24h: 1, Completed24h: 1, ChargedUsd: 0 });

        // Build a full history page in a rolled back transaction to isolate subsequent scenarios.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(_ct);
            var price = new RunContext { Personal = true }.PriceForTarget(new RateCard().Compute(1, GiB, 0, false, false));
            for (var index = 1; index < 100; ++index)
            {
                var prior = Jobs(owner: EmptyWallet);
                prior.Personal = true;
                prior.Status = TaskState.Completed;
                prior.PricingJson = price.Freeze();
                prior.ChargedUsd = 0;
                prior.Subtasks.Single().Status = SubtaskStatus.Completed;
                db.Tasks.Add(prior);
            }
            await SaveAsync(db);
            foreach (var take in new[] { 1, 100 })
            {
                database.Sql.Reset();
                var page = await requests.ListAsync(new RequestHistory(EmptyWallet, null, new HistoryPage(0, take)), _ct);
                Require(database.Sql.Statements.Length == 1 && page.Length == take);
                Require(page.All(t => t.Personal && t.EstimatedCost == 0 && !t.ViaApi));
            }
            await tx.RollbackAsync(_ct);
        });
        Console.WriteLine("OK personal history, account isolation, public totals and request pages of 1 and 100 in one SQL read.");
    }

    private async Task VerifyPersonalLeaseAsync(AppDbContext db, HubConnection owner, HubConnection outsider,
        ChannelReader<(HubConnection Client, ExecutionRequestedDto Work)> offers, ChannelReader<TaskDto> completed,
        ChannelReader<AvailableSubtasksChangedDto> updates)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        await owner.InvokeAsync("JoinAvailableTasks", Requester, "Provider", Hardware(), ct);
        Require(TaskHub.GetConnectionStats() == (3, 2, 3));
        var job = await PersonalAsync(db, Requester);
        await outsider.InvokeAsync("BroadcastAvailableTasks", ct);
        var (pc, work) = await offers.ReadAsync(ct);
        Require(pc == owner && work.Personal && work.Subtask.Id == job.Id);
        await ThrowsAsync<HubException>(() => outsider.InvokeAsync("JoinTask", job.TaskId, ct));
        await owner.InvokeAsync("JoinPersonalTasks", (HardwareCapabilitiesDto?)null, ct);
        Require(TaskHub.GetConnectionStats() == (2, 1, 2));
        var lease = new WorkerLease(job.Id, work.LeaseId, work.Subtask.DeviceId!.Value, Requester, owner.ConnectionId!);
        Advance(10);
        await owner.InvokeAsync("ReportLeaseProgress", job.Id, work.LeaseId, 50, ct);
        await owner.InvokeAsync("SubmitResult", Result(lease), ct);
        // The previous public task sends one completion to its user group and one to its task group.
        TaskDto result;
        do { result = await completed.ReadAsync(ct); } while (result.Id != job.TaskId);
        Require(result.Status == TaskState.Completed && result.Personal);
        while (updates.TryRead(out var update)) Require(update.SubtaskId != job.Id);
        Console.WriteLine("OK public sharing paused in place, private lease preserved, public statistics and events isolated.");
    }

    private async Task PersonalLanguageAsync(bool mixed = false)
    {
        await using var db = database.Open();
        var service = database.Service(db);
        var hardware = Hardware(language: true);
        var first = await ConnectAsync(db, "language-private", Requester, hardware with { PersonalOnly = true });
        var second = await ConnectAsync(db, "language-both", Requester, hardware);
        var outsider = await ConnectAsync(db, "language-external", Provider, hardware);
        var workers = new[] { first, second, outsider };
        foreach (var worker in workers) LiveWorkers.Register(worker);
        try
        {
            var scope = new RunContext { Personal = true };
            var personal = new LanguageStore(db, database.Clock, scope: scope);
            var network = new LanguageStore(db, database.Clock);
            foreach (var take in new[] { 1, 24 })
            {
                database.Sql.Reset();
                var offers = await personal.CandidatesAsync(Requester, "model", take, 5, _ct);
                Require(offers.Length == Math.Min(2, take) && offers.All(x => x.Id == first.Id || x.Id == second.Id));
                Require(database.Sql.Statements.Length == 1);
            }
            Require((await network.CandidatesAsync(Requester, "model", 24, 5, _ct)).Single().Id == outsider.Id);
            Require((await network.CandidatesAsync(Provider, "model", 24, 5, _ct)).Single().Id == second.Id);

            if (mixed)
            {
                scope.Target = RunTarget.Mixed;
                database.Sql.Reset();
                var offers = await personal.CandidatesAsync(Requester, "model", 24, 5, _ct);
                Require(offers.Length == 3 && database.Sql.Statements.Length == 1);
            }
            var job = Language(2);
            foreach (var stage in job.Subtasks)
                stage.ExecutionSpecJson = """{"runMode":"language-stage","language":{"layerCount":8}}""";
            await RunAdmission.SaveAsync(db, job, new RateCard().Tokens(16, 8, GiB), scope, _ct);
            db.ChangeTracker.Clear();
            var grants = await service.ReserveBatchAsync([first.Id, outsider.Id], _ct);
            if (!mixed)
            {
                Require(grants.Count == 0);
                grants = await service.ReserveBatchAsync([first.Id, second.Id, outsider.Id], _ct);
            }
            Require(grants.Count == 2 && grants.Count(g => g.Subtask.AssignedProviderId == Requester) == (mixed ? 1 : 2));
            Advance(10);
            foreach (var grant in grants)
            {
                var ticket = new LanguageTicketRequest(grant.Subtask.Id, grant.LeaseId);
                await ThrowsAsync<UnauthorizedAccessException>(() => network.AuthorizeAsync(ticket, Other, _ct));
                var authorized = await network.AuthorizeAsync(ticket, grant.Subtask.AssignedProviderId!, _ct);
                Require(authorized.Owner == Requester && authorized.Job == job.Id && authorized.Lease == Lease(grant));
            }
            var reports = grants.Select(Report).ToArray();
            var leader = reports[0];
            reports[0] = (leader.Lease, new SubmitResultDto
            {
                SubtaskId = leader.Lease.SubtaskId, LeaseId = leader.Lease.LeaseId, Outputs = leader.Result.Outputs,
                CompletedAtUtc = leader.Result.CompletedAtUtc,
                Metrics = new ExecutionMetricsDto { Device = "cpu", DurationSeconds = 10, MemoryGBytes = 16,
                    InputUnits = 4, OutputUnits = 2 }
            });
            Require(await service.CompleteGroupAsync(reports, _ct));
            var settled = await SettlementForRun(db, Requester, job.Id, _ct);
            if (mixed)
            {
                Require(settled is { Charge: > 0, Debits: 1, Credits: 1 } && settled.Charge < settled.Maximum);
                Console.WriteLine("OK mixed language cohort, scoped tickets and only one network debit.");
                return;
            }
            Require(settled is { Charge: 0, Maximum: 0, Debited: 0, Paid: 0, Debits: 0, Credits: 0 });
            Console.WriteLine("OK private language offers (1 SQL for 1 and 24), complete cohort, lease authorization and zero settlement.");
        }
        finally
        {
            foreach (var worker in workers)
            {
                LiveWorkers.Remove(worker);
                await database.Registry(db).DisconnectAsync(worker, _ct);
            }
        }
    }
}
