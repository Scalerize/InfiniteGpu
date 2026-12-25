using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task ActivationJoinAsync()
    {
        await using var db = database.Open();
        var verifier = new Verifier { Available = true };
        var service = database.Service(db, artifacts: verifier);
        var workers = new List<WorkerConnection>();
        var files = Enumerable.Range(0, 8).Select(i => new ActivationFile("never opened", 1024 + i,
            new string((char)('0' + i), 64))).ToArray();
        try
        {
            for (int i = 0; i <= files.Length; i++)
            {
                workers.Add(await ConnectAsync(db, $"join-{i}", i == 0 ? Provider : Other, ActivationHardware()));
                LiveWorkers.Register(workers[^1]);
            }
            int? commandCount = null;
            foreach (var (count, mode) in new[] { (2, "mixed"), (8, "all"), (3, "stopped"), (2, "lost"), (2, "expiry") })
            {
                var job = await ActivationPlanAsync(db, 3, files.Length);
                var first = await AcceptAsync(service, job, workers[0]);
                Advance(3);
                var report = ActivationReport(job.TaskId, job.Id, first.LeaseId, files[..count]);
                var firstHop = (await service.OfferActivationsAsync(first, report, _ct)).OrderBy(p => p.OutputIndex).ToArray();
                Require(firstHop.Length == count);
                foreach (var route in firstHop)
                    Require(await service.ConfirmActivationAsync(Lease(route.Grant),
                        Receipt(first, route, files[route.OutputIndex]), _ct) != null);
                Advance(3);
                var sources = firstHop.Select(r => Lease(r.Grant)).ToArray();
                var reports = sources.Select((s, i) => ActivationReport(job.TaskId, s.SubtaskId, s.LeaseId, [files[i]])).ToArray();
                var parts = new ActivationProposal[count];
                for (int i = 0; i < count; ++i)
                    parts[i] = Present(await service.PrepareActivationsAsync(sources[i], reports[i], _ct));
                Require(await service.ReserveActivationJoinAsync(parts.Reverse().ToArray(), _ct) == null);
                database.Sql.Reset();
                var links = Present(await service.ReserveActivationJoinAsync(parts, _ct));
                var sql = database.Sql.Statements;
                commandCount ??= sql.Length;
                Require(sql.Length == commandCount && sql.Count(s => s.StartsWith("-- Dispatch.ActivationSplit")) == 1);
                var target = Lease(links[0].Grant);
                Require(links.Length == count && links.All(p => p.Grant.LeaseId == target.LeaseId));
                Require(links.Select(l => l.InputIndex).SequenceEqual(Enumerable.Range(0, count)));
                Require(await service.ActivationReadyAsync(target, _ct) == false);
                Require(await service.ConfirmActivationAsync(target,
                    Receipt(sources[0], links[1], files[0]), _ct) == null);

                for (int i = count - 1; i >= 0; --i)
                {
                    Require(await service.ActivationReadyAsync(target, _ct) == false);
                    if (mode == "mixed" && i == 0)
                    {
                        Require(await service.ClaimActivationUploadsAsync(sources[i], _ct) is [0]);
                        Require(await service.CompleteSubtaskAsync(sources[i], reports[i], _ct) is { TaskCompleted: false });
                        continue;
                    }
                    if (i == 0 && mode is "stopped" or "expiry") break;
                    Require(await service.ConfirmActivationAsync(target,
                        Receipt(sources[i], links[i], files[i]), _ct) is { Completed.TaskCompleted: false });
                }

                if (mode is "stopped" or "expiry" or "lost")
                {
                    if (mode == "expiry") Advance(_limits.LeaseSeconds + 1);
                    var retry = mode == "expiry" ? (await service.RecoverExpiredAsync(_ct)).Single() :
                        Present(await service.FailSubtaskAsync(mode == "stopped" ? sources[0] : target, _ct));
                    Require(retry.WasReassigned && retry.Siblings == 1 && retry.Subtask.Params == job.Params);
                    Require(await service.ActivationReadyAsync(target, _ct) == null);
                    Require(await service.CancelTaskAsync(job.TaskId, Requester, _ct));
                }
                else
                {
                    Require(await service.ActivationReadyAsync(target, _ct) == true);
                    Advance(3);
                    Require(await service.CompleteSubtaskAsync(target, LastReport(target.SubtaskId, target.LeaseId), _ct)
                        is { TaskCompleted: true });
                }
                Require(verifier.Files.Single().ExpectedBytes == files[0].Bytes);
                Console.WriteLine($"PASS {mode} join, {count} sources, {sql.Length} SQL commands to reserve one consumer.");
            }
        }
        finally { foreach (var worker in workers) LiveWorkers.Remove(worker); }
    }
}
