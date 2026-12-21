namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CooperativeRacesAsync()
    {
        await using var a = database.Open();
        await using var b = database.Open();
        await using var c = database.Open();
        var left = database.Service(a);
        var right = database.Service(b);
        var cancellation = database.Service(c);
        var x = await ConnectAsync(a, "race-language-a", Provider, Hardware(language: true));
        var y = await ConnectAsync(a, "race-language-b", Other, Hardware(language: true));
        const string limited = "synthetic-group-limited";
        // A single provider would fit. Settling both must credit both or neither.
        a.Users.Add(new Entity.ApplicationUser { Id = limited, Balance = 0.004m });
        await SaveAsync(a);

        foreach (var (owner, cancel) in new[] { (Requester, false), (Requester, true), (limited, false) })
        {
            var task = Language(2);
            task.UserId = owner;
            a.Tasks.Add(task);
            await SaveAsync(a);
            var grants = await left.ReserveBatchAsync([x.Id, y.Id], _ct);
            Require(grants.Count == 2 && grants.All(g => g.Subtask.TaskId == task.Id));
            var initial = await TestQueries.Balance(a, owner, _ct);
            var first = await TestQueries.Balance(a, Provider, _ct);
            var second = await TestQueries.Balance(a, Other, _ct);
            Advance(10);
            var reports = grants.Select(Report).ToArray();
            var results = await Task.WhenAll(left.CompleteGroupAsync(reports, _ct),
                right.CompleteGroupAsync(reports, _ct),
                cancel ? cancellation.CancelTaskAsync(task.Id, owner, _ct) : Task.FromResult(false));

            var paid = owner != limited && !results[2];
            Require(results[0] == paid && results[1] == paid);
            Require(!await cancellation.CancelTaskAsync(task.Id, owner, _ct));
            Require(await cancellation.CompleteGroupAsync(reports, _ct) == paid);
            foreach (var grant in grants)
            {
                var row = await TestQueries.State(a, grant.Subtask.Id, _ct);
                Require(row is { LiveLeases: 0, Leases: 1, Retry: false });
                Require(paid
                    ? row is { Parent: TaskState.Completed, Status: SubtaskStatus.Completed, Earnings: 1,
                        Debits: 1, Credit: 0.0026m, Debit: 0.00312m }
                    : row is { Parent: TaskState.Failed, Status: SubtaskStatus.Failed, Earnings: 0,
                        Debits: 0, Credit: 0m, Debit: 0m, Result: null });
            }
            Require(await TestQueries.Balance(a, owner, _ct) == initial - (paid ? 0.00624m : 0m));
            Require(await TestQueries.Balance(a, Provider, _ct) == first + (paid ? 0.0026m : 0m));
            Require(await TestQueries.Balance(a, Other, _ct) == second + (paid ? 0.0026m : 0m));
        }
        Console.WriteLine("OK 2 concurrent group completions, cancellation and insufficient balance across 2 providers.");
    }
}
