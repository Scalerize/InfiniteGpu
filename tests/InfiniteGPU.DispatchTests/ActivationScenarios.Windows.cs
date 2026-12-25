using System.Text.Json;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task ActivationWindowsAsync()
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
                workers.Add(await ConnectAsync(db, $"windows-{i}", i == 0 ? Provider : Other, ActivationHardware()));
                LiveWorkers.Register(workers[^1]);
            }

            // Compare a single window with a full partition. The number of reads to find and
            // reserve its successors and to restore the lost input must not grow with fan-out.
            (int Reserve, int Confirm, int Recover)? baseline = null;
            foreach (var count in new[] { 1, files.Length })
            {
                var job = await ActivationPlanAsync(db, 3, files.Length);
                var source = await AcceptAsync(service, job, workers[0]);
                Advance(3);
                var report = ActivationReport(job.TaskId, job.Id, source.LeaseId, files[..count]);
                database.Sql.Reset();
                var pairs = await service.OfferActivationsAsync(source, report, _ct);
                var reserve = Commands("reserve", count);
                Require(pairs.Count == count && pairs.Select(a => a.Grant.Subtask.DeviceId).Distinct().Count() == count);
                Require(pairs.Select(a => a.OutputIndex).Order().SequenceEqual(Enumerable.Range(0, count)));
                int confirm = 0;
                foreach (var pair in pairs.Reverse())
                {
                    var receiver = Lease(pair.Grant);
                    var part = Present(JsonSerializer.Deserialize<PipelineParameters>(pair.Grant.Subtask.Params,
                        JsonSerializerOptions.Web)?.Partition);
                    Require(part.Window?.Index == pair.OutputIndex && part.Input?.Bytes == files[pair.OutputIndex].Bytes);
                    database.Sql.Reset();
                    var result = Present(await service.ConfirmActivationAsync(receiver,
                        Receipt(source, pair, files[pair.OutputIndex]), _ct));
                    if (pair == pairs[0])
                    {
                        confirm = Commands("commit", count);
                        Require(result.Completed?.Subtask.ResultsJson?.Contains("igpa") == false);
                    }
                    else
                    {
                        Require(result.Completed == null);
                        Require(await service.ConfirmActivationAsync(receiver,
                            Receipt(source, pair, files[pair.OutputIndex]), _ct) == null);
                    }
                }
                Require(await service.ClaimActivationUploadsAsync(source, _ct) is []);
                foreach (var pair in pairs) Require(await service.ActivationReadyAsync(Lease(pair.Grant), _ct) == true);
                Advance(_limits.LeaseSeconds + 1);
                database.Sql.Reset();
                var retry = (await service.RecoverExpiredAsync(_ct)).Single();
                var recover = Commands("restore", count);
                Require(retry.WasReassigned && retry.Siblings == 1 && retry.Subtask.Params == job.Params);
                Require(database.Sql.Statements.Count(s => s.StartsWith("-- Dispatch.ActivationRoots")) == 1);
                Require(await service.CancelTaskAsync(job.TaskId, Requester, _ct));
                baseline ??= (reserve, confirm, recover);
                Require(baseline == (reserve, confirm, recover));
            }
            Require(verifier.Files.Count == 0);
            Console.WriteLine("PASS one and eight concurrent receivers, zero storage and one restart for simultaneous loss.");

            var parent = await ActivationPlanAsync(db, 3, files.Length);
            var first = await AcceptAsync(service, parent, workers[0]);
            Advance(3);
            var proposal = ActivationReport(parent.TaskId, parent.Id, first.LeaseId, files[..3]);
            var routes = (await service.OfferActivationsAsync(first, proposal, _ct)).OrderBy(a => a.OutputIndex).ToArray();
            Require(routes.Length == 3);
            foreach (var route in routes.Where(r => r.OutputIndex != 1))
            {
                Require(await service.ConfirmActivationAsync(Lease(route.Grant),
                    Receipt(first, route, files[route.OutputIndex]), _ct) is { Completed: null });
            }
            Require(await service.ClaimActivationUploadsAsync(first, _ct) is [1]);
            var missed = routes[1];
            Require(await service.ConfirmActivationAsync(Lease(missed.Grant), Receipt(first, missed, files[1]), _ct) == null);
            var accepted = Present(await service.CompleteSubtaskAsync(first, proposal, _ct));
            var stored = verifier.Files.Single();
            Require(stored.ExpectedBytes == files[1].Bytes && stored.Address.InputName == PipelinePartition.OutputName(1, 3));
            using (var published = JsonDocument.Parse(Present(accepted.Subtask.ResultsJson)))
            {
                var visible = published.RootElement.GetProperty("outputs").EnumerateArray().Single();
                Require(visible.GetProperty("fileUrl").GetString() == stored.Address.ToString());
            }

            // The final branch to finish is the middle one. The join must keep the original
            // input order and use the incoming channel only for slot one.
            Advance(3);
            foreach (int i in new[] { 2, 0, 1 })
            {
                var branch = Lease(routes[i].Grant);
                var report = ActivationReport(parent.TaskId, branch.SubtaskId, branch.LeaseId, [files[i]]);
                var next = await service.OfferActivationsAsync(branch, report, _ct);
                if (i != 1)
                {
                    Require(next.Count == 0 && await service.CompleteSubtaskAsync(branch, report, _ct) != null);
                    continue;
                }
                var last = next.Single();
                var join = Present(JsonSerializer.Deserialize<PipelineParameters>(last.Grant.Subtask.Params,
                    JsonSerializerOptions.Web)?.Partition?.Join);
                Require(last.InputIndex == i && last.OutputIndex == 0 && join.Length == 3);
                Require(join.Select(a => a.Sha256).SequenceEqual(files.Take(3).Select(f => f.Sha256)));
                var consumer = Lease(last.Grant);
                Require(await service.ConfirmActivationAsync(consumer, Receipt(branch, last, files[i]), _ct)
                    is { Completed.TaskCompleted: false });
                Advance(3);
                Require(await service.CompleteSubtaskAsync(consumer, LastReport(consumer.SubtaskId, consumer.LeaseId), _ct)
                    is { Siblings: 5, TaskCompleted: true });
            }
            Require(verifier.Files.Count == 3);
            Console.WriteLine("PASS mixed fan-out, only missing output verified, ordered join and terminal settlement.");
        }
        finally { foreach (var worker in workers) LiveWorkers.Remove(worker); }

        int Commands(string step, int count)
        {
            var commands = database.Sql.Statements;
            int reads = commands.Count(s => s.StartsWith("--") || s.StartsWith("SELECT "));
            Console.WriteLine($"Activation SQL {step}, {count} window(s): {reads} reads, {commands.Length} commands.");
            return reads;
        }
    }
}
