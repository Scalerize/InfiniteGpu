namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task GuidanceReservationPagesAsync()
    {
        await using var db = database.Open();
        var verifier = new Verifier { Available = true };
        var service = database.Service(db, artifacts: verifier);
        var leaderPc = await ConnectAsync(db, "guidance-window", Provider, GuidanceHardware());
        var peers = new List<WorkerConnection>();
        LiveWorkers.Register(leaderPc);
        try
        {
            // A preferred pair can be declined before launch. The worker
            // then returns a normal, durable activation without a second lease.
            var (serial, first) = await StartGuidanceAsync(db, service, leaderPc, RunTarget.Network, false);
            Require(await service.ReserveGuidanceAsync(first, _ct) == null);
            var activation = ActivationReport(serial.TaskId, serial.Id, first.LeaseId, [GuidedOutput]);
            Require(await service.CompleteSubtaskAsync(first, activation, _ct) is { TaskCompleted: false });
            Require(await db.Subtasks.CountAsync(s => s.TaskId == serial.TaskId, _ct) == 3);
            Require(await service.CancelTaskAsync(serial.TaskId, Requester, _ct));

            var (strict, blocked) = await StartGuidanceAsync(db, service, leaderPc, RunTarget.Network, true);
            Require(await service.ReserveGuidanceAsync(blocked, _ct) == null);
            var failure = Present(await service.FailSubtaskAsync(blocked, _ct));
            Require(failure.Reason.Contains("direct connection", StringComparison.Ordinal) &&
                ReadGuided(failure.Subtask.Params).Partition!.Stages[1].Guidance is { Required: true });
            Require((await TestQueries.State(db, failure.Subtask.Id, _ct)) is
                { LiveLeases: 0, Earnings: 0, Debits: 0 });
            Require(await service.CancelTaskAsync(strict.TaskId, Requester, _ct));

            int? selects = null;
            foreach (int count in new[] { 1, 8 })
            {
                while (peers.Count < count)
                {
                    var pc = await ConnectAsync(db, $"guidance-candidate-{peers.Count}", Other, GuidanceHardware());
                    LiveWorkers.Register(pc);
                    peers.Add(pc);
                }
                var (job, leader) = await StartGuidanceAsync(db, service, leaderPc, RunTarget.Network, true);
                database.Sql.Reset();
                var assignment = Present(await service.ReserveGuidanceAsync(leader, _ct));
                int reads = database.Sql.Statements.Count(IsSelect);
                selects ??= reads;
                Require(reads > 0 && reads == selects && peers.Any(p => p.Id == assignment.Grant.Subtask.DeviceId));
                Require(await service.CancelTaskAsync(job.TaskId, Requester, _ct));
                Console.WriteLine($"PASS guidance reservation, {count} candidate(s), {reads} SELECTs.");
            }
        }
        finally
        {
            LiveWorkers.Remove(leaderPc);
            foreach (var peer in peers) LiveWorkers.Remove(peer);
        }

        static bool IsSelect(string statement)
        {
            var command = statement.AsSpan().TrimStart();
            int end = command.IndexOf('\n');
            if (end >= 0 && command.StartsWith("-- "))
                command = command[(end + 1)..].TrimStart();
            return command.StartsWith("SELECT");
        }
    }
}
