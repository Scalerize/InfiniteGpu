using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task PersonalActivationAsync()
    {
        await using var db = database.Open();
        var verifier = new Verifier();
        var service = database.Service(db, artifacts: verifier);
        var planner = new PipelineCapacityReader(db, database.Clock, database.Options);
        var owned = new[]
        {
            await ConnectAsync(db, "mine-private", Requester, ActivationHardware() with { PersonalOnly = true, MinimumGrossHourly = 1m }),
            await ConnectAsync(db, "mine-sharing", Requester, ActivationHardware())
        };
        var outsider = await ConnectAsync(db, "public", Other, ActivationHardware() with { MinimumGrossHourly = .058m });
        var file = new ActivationFile("never opened", 1024, new string('A', 64));
        foreach (var count in new[] { 0, 1, 600 })
        {
            var publicWorkers = Enumerable.Range(0, count).Select(i => i == 0 ? outsider :
                new WorkerConnection(Guid.NewGuid(), Provider, $"public-{i}", Now)
                { Capabilities = ActivationHardware() }).ToArray();
            foreach (var worker in publicWorkers.Concat(owned)) LiveWorkers.Register(worker);
            try
            {
                // The shared PC could also run this older public job. Private work takes
                // its own turn first, regardless of the size of the public network.
                var previous = Jobs(owner: Provider);
                previous.ReferenceHourly = PipelinePricingChecks.Rates.Standard;
                db.Tasks.Add(previous);
                await SaveAsync(db);
                var waiting = previous.Subtasks.Single();
                Advance(1);
                var job = await ActivationPlanAsync(db, personal: true);
                database.Sql.Reset();
                var offers = await planner.ReadAsync(Requester, RunTarget.Personal, 0, Model, _ct);
                Require(offers.Devices(0).Select(x => x.Id).ToHashSet().SetEquals(owned.Select(w => w.Id)));
                Require(database.Sql.Statements.Count(s => s.StartsWith("-- Dispatch.Offers")) == 1);
                if (count > 0)
                {
                    var rates = PipelinePricingChecks.Rates;
                    // The dispatch snapshot reads connected IDs in pages of 512.
                    int pages = count == 600 ? 2 : 1;
                    database.Sql.Reset();
                    var network = await planner.ReadAsync(Requester, RunTarget.Network, rates.Standard, Model, _ct);
                    await PipelinePricingChecks.VerifyAsync(network, outsider.Id);
                    Require(database.Sql.Statements.Count(s => s.StartsWith("-- Dispatch.Offers")) == pages);
                    database.Sql.Reset();
                    var mixed = await planner.ReadAsync(Requester, RunTarget.Mixed, rates.Standard, Model, _ct);
                    Require(mixed.Devices(rates.Standard).Any(d => d.Id == outsider.Id));
                    Require(mixed.Devices(rates.HighMemory).Select(d => d.Id).ToHashSet().SetEquals(owned.Select(w => w.Id)));
                    Require(database.Sql.Statements.Count(s => s.StartsWith("-- Dispatch.Offers")) == pages);
                    Console.WriteLine($"PASS network and mixed pricing: {pages} SQL page(s) each, no reread on a new cut.");
                }
                database.Sql.Reset();
                var grant = (await service.ReserveConnectedAsync(_ct)).Single();
                Require(grant.Subtask.Id == job.Id && grant.Subtask.Task.Personal);
                Require(database.Sql.Statements.Count(s => s.StartsWith("-- Dispatch.PersonalOwners")) == 1);
                var source = Lease(grant);
                Advance(3);
                var report = ActivationReport(job.TaskId, job.Id, source.LeaseId, [file]);
                var route = (await service.OfferActivationsAsync(source, report, _ct)).Single();
                var receiver = Lease(route.Grant);
                Require(source.ProviderId == Requester && receiver.ProviderId == Requester &&
                    source.DeviceId != receiver.DeviceId && owned.Any(w => w.Id == receiver.DeviceId));
                Require(await service.ConfirmActivationAsync(receiver, Receipt(source, route, file), _ct)
                    is { Completed.TaskCompleted: false });
                Advance(3);
                Require(await service.CompleteSubtaskAsync(receiver, LastReport(receiver.SubtaskId, receiver.LeaseId), _ct)
                    is { TaskCompleted: true });
                Require(verifier.Files.Count == 0 && (await TestQueries.State(db, source.SubtaskId, _ct)).Debits == 0);
                var queued = (await service.ReserveConnectedAsync(_ct)).Single();
                Require(queued.Subtask.Id == waiting.Id && !queued.Subtask.Task.Personal);
                Advance(3);
                var lease = Lease(queued);
                Require(Present(await service.CompleteSubtaskAsync(lease, Result(lease, duration: 1), _ct)).TaskCompleted);
                Console.WriteLine($"PASS My PCs with {count} unrelated connections: 1 capacity query, both own PCs first, no charges, public job next.");
            }
            finally
            {
                foreach (var worker in publicWorkers.Concat(owned)) LiveWorkers.Remove(worker);
            }
        }
    }
}
