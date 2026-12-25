using System.Text.Json;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed class Verifier : IProviderArtifactVerifier
    {
        public readonly List<ProviderArtifact> Files = [];
        public bool Available { get; set; }
        public Task<bool> VerifyAsync(string owner, Guid lease, ProviderArtifact[] files, CancellationToken ct)
        {
            Require(owner == Requester && lease != Guid.Empty);
            Files.AddRange(files);
            return Task.FromResult(Available);
        }
    }

    private static ActivationReceiptDto Receipt(WorkerLease source, ActivationAssignment link, ActivationFile file) =>
        new(link.Grant.Subtask.Id, link.Grant.LeaseId, source.SubtaskId, link.OutputIndex,
            file.Bytes, file.Sha256, link.Receipt);

    private async Task ActivationRulesAsync()
    {
        await using var db = database.Open();
        var verifier = new Verifier();
        var service = database.Service(db, artifacts: verifier);
        WorkerConnection[] workers = [await ConnectAsync(db, "direct-0", Provider, ActivationHardware()),
            await ConnectAsync(db, "direct-1", Other, ActivationHardware()),
            await ConnectAsync(db, "direct-2", Requester, ActivationHardware()),
            await ConnectAsync(db, "direct-3", Requester, ActivationHardware())];
        foreach (var worker in workers) LiveWorkers.Register(worker);
        var file = new ActivationFile("never opened", 4096, new string('A', 64));
        try
        {
            var job = await ActivationPlanAsync(db);
            var source = await AcceptAsync(service, job, workers[0]);
            Advance(3);
            var report = ActivationReport(job.TaskId, job.Id, source.LeaseId, [file]);
            foreach (var side in new[] { 0, 1 })
            {
                var off = workers[side] with { Capabilities = ActivationHardware(false) };
                LiveWorkers.Register(off);
                Require((await service.OfferActivationsAsync(source, report, _ct)).Count == 0);
                LiveWorkers.Register(workers[side]);
            }
            // The only eligible peer is busy. A failed reservation must leave no child or upload fence.
            var busy = await AcceptAsync(service, await OneAsync(db), workers[1]);
            Advance(3);
            Require((await service.OfferActivationsAsync(source, report, _ct)).Count == 0);
            Require(await service.ClaimActivationUploadsAsync(source, _ct) == null);
            Require((await TestQueries.State(db, source.SubtaskId, _ct)).LiveLeases == 1);
            Require(Present(await service.CompleteSubtaskAsync(busy, Result(busy, duration: 1), _ct)).TaskCompleted);
            Require((await service.OfferActivationsAsync(source with { ConnectionId = "stale" }, report, _ct)).Count == 0);
            var wrong = ActivationReport(job.TaskId, job.Id, source.LeaseId, [file with { Sha256 = "wrong" }]);
            Require((await service.OfferActivationsAsync(source, wrong, _ct)).Count == 0);
            var route = (await service.OfferActivationsAsync(source, report, _ct)).Single();
            var receiver = Lease(route.Grant);
            Require(receiver.DeviceId == workers[1].Id && receiver.ProviderId == Other);
            Require((await service.OfferActivationsAsync(source, report, _ct)).Count == 0);
            var proof = Receipt(source, route, file);
            Require(await service.ConfirmActivationAsync(source, proof, _ct) == null);
            Require(await service.ConfirmActivationAsync(receiver, proof with { Bytes = file.Bytes - 1 }, _ct) == null);
            Require(await service.ConfirmActivationAsync(receiver, proof with { Sha256 = new string('F', 64) }, _ct) == null);
            Require(await service.ConfirmActivationAsync(receiver, proof with { LeaseId = Guid.NewGuid() }, _ct) == null);
            Require(await service.ClaimActivationUploadsAsync(source, _ct) is [0]);
            Require(await service.ConfirmActivationAsync(receiver, proof, _ct) == null);
            Require(await service.CompleteSubtaskAsync(source, wrong, _ct) == null);
            Require(await service.CompleteSubtaskAsync(source, report, _ct) == null);
            Require(await service.ActivationReadyAsync(receiver, _ct) == false && verifier.Files.Count == 1);
            verifier.Available = true;
            var completed = Present(await service.CompleteSubtaskAsync(source, report, _ct));
            Require(completed is { Siblings: 2, TaskCompleted: false } && verifier.Files.Count == 2);
            Require(await service.ActivationReadyAsync(receiver, _ct) == true);
            Advance(3);
            Require(Present(await service.CompleteSubtaskAsync(receiver, LastReport(receiver.SubtaskId, receiver.LeaseId),
                _ct)).TaskCompleted);
            Console.WriteLine("PASS consent on both PCs, busy peer rollback, eligibility, stale lease, false proofs, fenced fallback and blob verification.");

            foreach (var personal in new[] { false, true })
            {
                job = await ActivationPlanAsync(db, personal: personal);
                var first = workers[personal ? 2 : 0];
                source = await AcceptAsync(service, job, first);
                Advance(3);
                report = ActivationReport(job.TaskId, job.Id, source.LeaseId, [file]);
                route = (await service.OfferActivationsAsync(source, report, _ct)).Single();
                receiver = Lease(route.Grant);
                Require(receiver.DeviceId == workers[personal ? 3 : 1].Id);
                Require(await database.Registry(db).DisconnectAsync(first, _ct));
                LiveWorkers.Remove(first);
                Require(await service.ConfirmActivationAsync(receiver, Receipt(source, route, file), _ct)
                    is { Completed.TaskCompleted: false });
                Require(await service.ConfirmActivationAsync(receiver, Receipt(source, route, file), _ct) == null);
                Advance(3);
                Require(Present(await service.CompleteSubtaskAsync(receiver, LastReport(receiver.SubtaskId, receiver.LeaseId),
                    _ct)).TaskCompleted);
                var parent = await TestQueries.State(db, source.SubtaskId, _ct);
                Require(parent.Status == SubtaskStatus.Completed && parent.LiveLeases == 0 && parent.Debits == (personal ? 0 : 1));
                var updated = await ConnectAsync(db, personal ? "direct-2" : "direct-0", first.ProviderId, ActivationHardware());
                workers[personal ? 2 : 0] = updated;
                LiveWorkers.Register(updated);
            }
            Console.WriteLine("PASS producer disconnected between final bytes and confirmation in private and paid runs.");

            foreach (bool expire in new[] { false, true })
            {
                job = await ActivationPlanAsync(db);
                source = await AcceptAsync(service, job, workers[0]);
                Advance(3);
                route = await OfferOneAsync(source);
                receiver = Lease(route.Grant);
                if (expire)
                {
                    Advance(_limits.LeaseSeconds + 1);
                    Require((await service.RecoverExpiredAsync(_ct)).Single().WasReassigned);
                }
                else Require(Present(await service.FailSubtaskAsync(source, _ct)).WasReassigned);
                Require(await service.ActivationReadyAsync(receiver, _ct) == null);
                Require(await service.ConfirmActivationAsync(receiver, Receipt(source, route, file), _ct) == null);
                Require(await service.CancelTaskAsync(job.TaskId, Requester, _ct));
            }
            Console.WriteLine("PASS failed producer and simultaneous expiry revoke unconfirmed inputs.");

            foreach (bool expire in new[] { false, true })
            {
                job = await ActivationPlanAsync(db, 3);
                source = await AcceptAsync(service, job, workers[0]);
                Advance(3);
                var link = await OfferOneAsync(source);
                var middle = Lease(link.Grant);
                Require(await service.ConfirmActivationAsync(middle, Receipt(source, link, file), _ct) != null);
                Advance(3);
                route = await OfferOneAsync(middle);
                receiver = Lease(route.Grant);
                Require(await service.ConfirmActivationAsync(receiver, Receipt(middle, route, file), _ct) != null);
                if (expire) Advance(_limits.LeaseSeconds + 1);
                var failure = expire ? (await service.RecoverExpiredAsync(_ct)).Single() :
                    Present(await service.FailSubtaskAsync(receiver, _ct));
                Require(failure.WasReassigned && failure.Siblings == 1 &&
                    failure.Subtask.ExecutionStageId == job.ExecutionStageId && failure.Subtask.Params == job.Params);
                Advance(_limits.SweepSeconds + 1);
                var restart = await AcceptAsync(service, failure.Subtask, workers[0]);
                Advance(3);
                link = await OfferOneAsync(restart);
                middle = Lease(link.Grant);
                Require(await service.ConfirmActivationAsync(middle, Receipt(restart, link, file), _ct) != null);
                Advance(3);
                route = await OfferOneAsync(middle);
                receiver = Lease(route.Grant);
                Require(await service.ConfirmActivationAsync(receiver, Receipt(middle, route, file), _ct) != null);
                Advance(3);
                var final = await service.CompleteSubtaskAsync(receiver, LastReport(receiver.SubtaskId, receiver.LeaseId), _ct);
                Require(final is { Siblings: 3, TaskCompleted: true });
            }
            Console.WriteLine("PASS lost receivers rebuilt a three-stage direct chain on failure and expiry.");
            Require(verifier.Files.Count == 2);

            async Task<ActivationAssignment> OfferOneAsync(WorkerLease lease) =>
                (await service.OfferActivationsAsync(lease, ActivationReport(job.TaskId, lease.SubtaskId,
                    lease.LeaseId, [file]), _ct)).Single();
        }
        finally { foreach (var worker in workers) LiveWorkers.Remove(worker); }
    }
}
