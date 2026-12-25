using System.Text.Json;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private Entity.Task Language(int count = 3, TaskType type = TaskType.Inference)
    {
        var task = Jobs(count, type: type);
        foreach (var job in task.Subtasks)
        {
            job.Cooperative = true;
            job.BatchGroupId = task.Id;
            job.ExecutionSpecJson = """{"runMode":"language-stage"}""";
            job.RequiredRamBytes = job.ShardIndex switch { 0 => 2 * GiB, 1 => 6 * GiB, _ => 12 * GiB };
        }
        return task;
    }

    private (WorkerLease Lease, SubmitResultDto Result) Report(Assignment grant)
    {
        var lease = Lease(grant);
        var job = grant.Subtask;
        var outputs = new List<object>
        {
            new { tensorName = "stage", payloadType = "Json", payload = JsonSerializer.Serialize(new { index = job.ShardIndex }) }
        };
        if (job.Task.Type == TaskType.Train)
            outputs.Add(new
            {
                tensorName = "adapter", payloadType = "Binary", format = "safetensors",
                fileUrl = ArtifactReference.Create(job.TaskId, job.Id, TaskUploadFileType.Output, "adapter", "safetensors")
            });
        else if (job.ShardIndex == 0)
            outputs.Add(new { tensorName = "text", payloadType = "Text", payload = "Hi 👋 " + new string('z', 4200) });

        return (lease, Result(lease, outputs: outputs));
    }

    private async Task CooperativeAsync()
    {
        await using var db = database.Open();
        var service = database.Service(db);
        var large = await ConnectAsync(db, "large", hardware: Hardware(slots: 4, execution: "gpu", language: true));
        var medium = await ConnectAsync(db, "medium", Other, Hardware(available: 8 * GiB, language: true));
        var small = await ConnectAsync(db, "small", hardware: Hardware(available: 4 * GiB, language: true));
        var legacy = await ConnectAsync(db, "legacy");
        Guid[] devices = [large.Id, medium.Id, small.Id, legacy.Id];
        var task = Language();
        db.Tasks.Add(task);
        await SaveAsync(db);

        Require(await service.AcceptSubtaskAsync(task.Subtasks.First().Id, Provider, large.Id, _ct) is null);
        Require((await service.ReserveBatchAsync([large.Id, small.Id, legacy.Id], _ct)).Count == 0);
        Require(await TestQueries.Count(db, task.Id, SubtaskStatus.Pending, _ct) == 3);

        database.Sql.Reset();
        var grants = (await service.ReserveBatchAsync(devices, _ct)).OrderBy(g => g.Subtask.ShardIndex).ToArray();
        var grantCommands = database.Sql.Statements.Length;
        Require(grants.Length == 3);
        Require(grants.Select(g => g.Subtask.DeviceId).SequenceEqual(new Guid?[] { small.Id, medium.Id, large.Id }));
        Require(grants.Select(g => g.ConnectionId).Distinct().Count() == 3);
        var before = await TestQueries.Balance(db, Provider, _ct);
        var beforeOther = await TestQueries.Balance(db, Other, _ct);
        var beforeRequester = await TestQueries.Balance(db, Requester, _ct);
        Advance(10);
        var reports = grants.Select(Report).ToArray();
        var entry = reports[0];
        Require(await service.CompleteSubtaskAsync(entry.Lease, entry.Result, _ct) is null);
        Require(!await service.CompleteGroupAsync(reports[..^1], _ct));
        Require(!await service.CompleteGroupAsync([entry, entry, reports[2]], _ct));
        Require(!await service.CompleteGroupAsync([
            (entry.Lease with { ConnectionId = "replaced" }, entry.Result), reports[1], reports[2]], _ct));
        Require(!await service.CompleteGroupAsync([
            (entry.Lease, Result(entry.Lease)), reports[1], reports[2]], _ct));
        Require(await TestQueries.Count(db, task.Id, SubtaskStatus.Assigned, _ct) == 3);
        Require(await TestQueries.Balance(db, Provider, _ct) == before);

        database.Sql.Reset();
        Require(await service.CompleteGroupAsync(reports, _ct));
        var commands = database.Sql.Statements.Length;
        Require(await service.CompleteGroupAsync(reports, _ct));
        Require(await TestQueries.Count(db, task.Id, SubtaskStatus.Completed, _ct) == 3);
        Require(await TestQueries.Balance(db, Provider, _ct) == before + 2 * 0.0026m);
        Require(await TestQueries.Balance(db, Other, _ct) == beforeOther + 0.0026m);
        Require(await TestQueries.Balance(db, Requester, _ct) == beforeRequester - 3 * 0.00312m);
        var final = await TestQueries.State(db, entry.Lease.SubtaskId, _ct);
        Require(final is { Status: SubtaskStatus.Completed, Parent: TaskState.Completed, LiveLeases: 0,
            Leases: 1, Earnings: 1, Debits: 1, Credit: 0.0026m, Debit: 0.00312m });
        using var persisted = JsonDocument.Parse(Present(final.Result));
        Require(persisted.RootElement.GetProperty("outputs")[1].GetProperty("payload").GetString()!.Length > 4200);

        var training = Language(type: TaskType.Train);
        db.Tasks.Add(training);
        await SaveAsync(db);
        var firstAttempt = await service.ReserveBatchAsync(devices, _ct);
        Require(firstAttempt.Count == 3);
        var failed = Present(await service.FailSubtaskAsync(Lease(firstAttempt[1]), _ct));
        Require(failed.WasReassigned && !failed.TaskFailed);
        Require(await TestQueries.Count(db, training.Id, SubtaskStatus.Pending, _ct) == 3);
        Require(await service.UpdateProgressAsync(Lease(firstAttempt[2]), 90, _ct) is null);
        Require((await service.ReserveBatchAsync(devices, _ct)).Count == 0);

        Advance(_limits.SweepSeconds + 1);
        var second = await service.ReserveBatchAsync(devices, _ct);
        Require(second.Count == 3);
        Advance(10);
        var survivor = Lease(second[0]);
        Require(await service.UpdateProgressAsync(survivor, 50, _ct) is not null);
        Advance(_limits.LeaseSeconds - 9);
        database.Sql.Reset();
        var expired = await service.RecoverExpiredAsync(_ct);
        var recoverCommands = database.Sql.Statements.Length;
        Require(expired.Count == 2 && expired.All(x => x.WasReassigned && !x.TaskFailed &&
            x.Subtask.Id != survivor.SubtaskId));
        Require(await service.UpdateProgressAsync(survivor, 60, _ct) is null);
        Require(await TestQueries.Count(db, training.Id, SubtaskStatus.Pending, _ct) == 3);

        Advance(_limits.SweepSeconds + 1);
        var third = await service.ReserveBatchAsync(devices, _ct);
        Require(third.Count == 3);
        Advance(10);
        var payloads = third.Select(Report).ToArray();
        Require(!await service.CompleteGroupAsync(second.Select(Report).ToArray(), _ct));
        Require(await service.CompleteGroupAsync(payloads, _ct));
        Require(await TestQueries.Count(db, training.Id, SubtaskStatus.Completed, _ct) == 3);
        var successful = await TestQueries.State(db, survivor.SubtaskId, _ct);
        Require(successful is { LiveLeases: 0, Leases: 3, Earnings: 1, Debits: 1 });
        Require(successful.Result!.Contains("safetensors", StringComparison.Ordinal));
        Console.WriteLine($"OK atomic barrier across 3 devices, 2 providers. SQL commands per grant {grantCommands}, completion {commands}, group recovery {recoverCommands}.");
    }
}
