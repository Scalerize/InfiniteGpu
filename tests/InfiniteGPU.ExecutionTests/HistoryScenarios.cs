using System.Net;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Endpoints;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.ExecutionTests;

internal static class HistoryScenarios
{
    internal static async Task RunAsync(TestDatabase database)
    {
        var owner = "history-test";
        var ct = database.Token;
        await using var db = database.Open();
        var now = database.Clock.GetUtcNow().UtcDateTime;
        Guid id = Guid.NewGuid(), last = Guid.NewGuid();
        var main = new Entity.Task
        {
            Id = id, Type = TaskType.Inference, Name = "main", UserId = owner,
            CreatedAt = now, Status = TaskState.Completed, CompletionPercent = 100m, FillBindingsViaApi = true
        };
        db.Users.Add(new Entity.ApplicationUser { Id = owner, UserName = owner });
        for (int i = 0; i < 128; i++)
        {
            db.Tasks.Add(new Entity.Task
            {
                UserId = owner, Type = TaskType.Inference, CreatedAt = now.AddDays(-1),
                Name = "history", Status = TaskState.Completed
            });
            var job = new Subtask
            {
                Id = i == 0 ? last : Guid.NewGuid(), TaskId = id, Params = """{"payload":"private"}""",
                CreatedAt = now.AddSeconds(-i), DurationSeconds = i > 0 ? 1 : 0, Status = SubtaskStatus.Completed,
                CompletedAt = now, CostUsd = i == 0 ? 0.0026m : 0, ExecutionSpecJson = """{"runMode":"inference"}"""
            };
            job.TimelineEvents.Add(new Entity.SubtaskTimelineEvent { EventType = "received" });
            if (i == 0)
            {
                for (int j = 0; j < 110; j++)
                    job.TimelineEvents.Add(new Entity.SubtaskTimelineEvent { EventType = "progress" });
                job.Withdrawals.Add(new Entity.Withdrawal
                {
                    Amount = 0.00312m, TaskId = id, RequestorUserId = owner, Status = Entity.WithdrawalStatus.Settled
                });
            }
            main.Subtasks.Add(job);
        }
        for (int b = 0; b < 10; b++)
        {
            main.InferenceBindings.Add(new Entity.TaskInferenceBinding { TensorName = "input-" + b, Payload = "private" });
            main.OutputBindings.Add(new Entity.TaskOutputBinding { TensorName = "output-" + b });
        }
        db.Tasks.Add(main);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var history = new TaskReadStore(db, cache, database.Clock);
        var sql = database.Sql;
        sql.Reset();
        sql.CaptureNextSelect = true;
        var totals = await history.TotalsAsync(owner, ct);
        Require(totals is { Active: 0, Requested24h: 129, Completed24h: 129, ChargedUsd: 0.00312m } &&
            sql.Statements.Length == 1 && !sql.Statements[0].Contains("[Params]"));
        await sql.InspectPlanAsync("request totals", db, ct);
        Require(await history.TotalsAsync("foreign-owner", ct) == null);
        Require(HistoryPage.Parse(-1, 25) == null && HistoryPage.Parse(null, 201) == null);
        foreach (int take in new[] { 1, 100 })
        {
            var page = new HistoryPage(0, take);
            sql.Reset();
            sql.CaptureNextSelect = take == 100;
            var rows = await history.ListAsync(new RequestHistory(owner, null, page), ct);
            Require(rows.Length == take && rows[0].Id == id && rows[0].SubtasksCount == 128);
            Require(rows[0].DurationSeconds == 127 && rows[0].EstimatedCost == 0.00312m && rows[0].CompletionPercent == 100);
            Require(rows[0].Inference?.Bindings.Count == 10 && rows[0].Inference!.Bindings[0].Payload == null);
            Require(sql.Statements.Length == 1 && sql.Statements[0].Contains("OFFSET") && sql.Statements[0].Contains("ORDER BY")
                && !sql.Statements[0].Contains("[Payload]") && !sql.Statements[0].Contains("[Params]"));
            if (take == 100) await sql.InspectPlanAsync("request history", db, ct);
            sql.Reset();
            sql.CaptureNextSelect = take == 100;
            var jobs = await history.ListWorkAsync(new WorkHistory(owner, id, page), ct);
            Require(jobs.Length == take && jobs[0].Id == last && jobs[0].CostUsd == 0.00312m);
            Require(jobs[0].ParametersJson == "" && jobs[0].Timeline.Count == 0 && jobs[0].EstimatedEarnings == null);
            Require(sql.Statements.Length == 1 && sql.Statements[0].Contains("OFFSET") &&
                !sql.Statements[0].Contains("[Params]") && !sql.Statements[0].Contains("[SubtaskTimelineEvents]"));
            if (take == 100) await sql.InspectPlanAsync("work history", db, ct);
            sql.Reset();
            var sub = Present(await history.FindWorkAsync(new WorkDetails(owner, id, last, page), ct));
            Require(sub.Timeline.Count == take && sub.ParametersJson.Contains("private") && sql.Statements.Length == 2);
            Console.WriteLine($"PASS history x{take} task page 1, work page 1, timeline with work 2 SQL statements.");
        }
        sql.Reset();
        var task = Present(await history.FindAsync(owner, id, ct));
        Require(task.Inference?.Outputs.Count == 10 && task.Inference.Bindings[0].Payload == "private" && sql.Statements.Length == 3);
        sql.Reset();
        sql.CaptureNextSelect = true;
        var sample = await history.IntakeAsync(ct);
        Require(sample.TotalProvidedTasks == 128 && sample.CompletionCountLastHour == 128);
        Require(sample.ProviderEarningsUsd24h == 0m && sample.MeasuredAtUtc == now && sample.AvailableTasks == 0);
        Require((await history.IntakeAsync(ct)).TotalProvidedTasks == 128 && sql.Statements.Length == 1);
        await sql.InspectPlanAsync("requester summary", db, ct);
        Require((await history.ListAsync(new RequestHistory(owner, TaskState.Pending, new(0, 100)), ct)).Length == 0);
        Require(await history.FindAsync("stranger", id, ct) == null);
        Require(await history.FindWorkAsync(new WorkDetails(owner, Guid.NewGuid(), last, new(0, 1)), ct) == null);
        Require(await history.FindWorkAsync(new WorkDetails("stranger", id, last, new(0, 1)), ct) == null);
        Require(!db.ChangeTracker.Entries().Any());
        Console.WriteLine("PASS history cost, detail 3, summary 1, isolation, timeline access control, no tracking.");
        await SummaryWindowsAsync(database, owner);
        await PublicNetworkStatsAsync(database);
    }

    private static async Task PublicNetworkStatsAsync(TestDatabase database)
    {
        const string origin = "https://landing.example.invalid", foreign = "https://landing.example.invalid.evil.invalid";
        const string route = "/api/tasks/network-stats";
        var ct = database.Token;
        foreach (var invalid in new[] { "http://landing.example.invalid", "https://*.example.invalid", origin + "/path" })
        {
            var bad = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Frontend:NetworkStatsOrigins:0"] = invalid }).Build();
            await ThrowsAsync<InvalidDataException>(() =>
            {
                new ServiceCollection().AddNetworkStatistics(bad);
                return Task.CompletedTask;
            });
        }
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing", Args = [], ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:NetworkStatsOrigins:0"] = origin });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<TimeProvider>(database.Clock);
        builder.Services.AddScoped(_ => database.Open());
        builder.Services.AddScoped<ITaskHistory, TaskReadStore>();
        builder.Services.AddNetworkStatistics(builder.Configuration);
        await using var app = builder.Build();
        app.UseRouting();
        app.UseCors();
        app.UseRateLimiter();
        app.MapNetworkStatistics();
        await app.StartAsync(ct);
        try
        {
            var address = new Uri(app.Urls.Single());
            Require(address.IsLoopback);
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = address, Timeout = TimeSpan.FromSeconds(10) };
            async Task<HttpResponseMessage> SendAsync(HttpMethod method, string caller)
            {
                using var request = new HttpRequestMessage(method, route);
                request.Headers.Add("Origin", caller);
                if (method == HttpMethod.Options) request.Headers.Add("Access-Control-Request-Method", "GET");
                return await http.SendAsync(request, ct);
            }

            var sql = database.Sql;
            sql.Reset();
            using var head = await SendAsync(HttpMethod.Head, origin);
            Require(head.StatusCode == HttpStatusCode.NoContent && head.Headers.CacheControl?.NoStore == true);
            Require((await head.Content.ReadAsByteArrayAsync(ct)).Length == 0);
            Require(head.Headers.GetValues("Access-Control-Allow-Origin").Single() == origin);
            using var preflight = await SendAsync(HttpMethod.Options, origin);
            Require(preflight.StatusCode == HttpStatusCode.NoContent);
            var allowed = preflight.Headers.GetValues("Access-Control-Allow-Methods")
                .SelectMany(m => m.Split(',', StringSplitOptions.TrimEntries)).ToHashSet(StringComparer.Ordinal);
            Require(allowed.SetEquals(["GET", "HEAD"]));
            using var blocked = await SendAsync(HttpMethod.Options, foreign);
            Require(!blocked.Headers.Contains("Access-Control-Allow-Origin"));
            using var write = await SendAsync(HttpMethod.Post, origin);
            Require(write.StatusCode == HttpStatusCode.MethodNotAllowed && sql.Statements.Length == 0);

            using var get = await SendAsync(HttpMethod.Get, origin);
            Require(get.StatusCode == HttpStatusCode.OK && get.Headers.CacheControl?.Public == true);
            Require(get.Headers.CacheControl?.MaxAge == TimeSpan.FromSeconds(15));
            Require(get.Headers.GetValues("Access-Control-Allow-Origin").Single() == origin);
            Require(!get.Headers.Contains("Access-Control-Allow-Credentials") && !get.Headers.Contains("Set-Cookie"));
            using var response = JsonDocument.Parse(await get.Content.ReadAsByteArrayAsync(ct));
            var root = response.RootElement;
            Require(root.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(
                ["completionCountLastHour", "connectedNodes", "measuredAtUtc", "totalProvidedTasks"]));
            Require(root.GetProperty("totalProvidedTasks").GetInt32() == 128 &&
                root.GetProperty("completionCountLastHour").GetInt32() == 128 &&
                root.GetProperty("connectedNodes").GetInt32() >= 0 &&
                root.GetProperty("measuredAtUtc").GetDateTime() == database.Clock.GetUtcNow().UtcDateTime);
            using var other = await SendAsync(HttpMethod.Get, foreign);
            Require(!other.Headers.Contains("Access-Control-Allow-Origin") && sql.Statements.Length == 1);
            Console.WriteLine("PASS public Kestrel network counters only, HEAD and preflight 0 SQL, two GET 1 SQL, CORS allow-list.");
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    private static async Task SummaryWindowsAsync(TestDatabase database, string provider)
    {
        var ct = database.Token;
        await using var db = database.Open();
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var clock = new TestClock();
            var now = clock.GetUtcNow().UtcDateTime;
            const string owner = "intake-owner", disabled = "intake-disabled";
            db.Users.AddRange(
                new Entity.ApplicationUser { Id = owner, UserName = owner, Balance = 10 },
                new Entity.ApplicationUser { Id = disabled, UserName = disabled, IsActive = false, Balance = 10 });
            Entity.Task AddTask(string requester = owner, TaskState state = TaskState.InProgress, bool api = false) =>
                db.Tasks.Add(new Entity.Task { UserId = requester, Status = state, FillBindingsViaApi = api }).Entity;
            Subtask AddWork(Entity.Task task, SubtaskStatus status = SubtaskStatus.Pending, bool retry = false) =>
                db.Subtasks.Add(new Subtask
                {
                    TaskId = task.Id, Status = status, RequiresReassignment = retry, RequiredRamBytes = 512
                }).Entity;

            var current = AddTask();
            AddWork(current);
            AddWork(current, retry: true);
            AddWork(current, SubtaskStatus.Failed, retry: true);
            AddWork(AddTask(api: true));
            AddTask(api: true);
            AddWork(AddTask(disabled));
            AddWork(AddTask(provider)); // no credit
            AddWork(AddTask(state: TaskState.Failed));
            AddWork(AddTask(state: TaskState.Completed));
            AddWork(current, SubtaskStatus.Failed);
            AddWork(current, SubtaskStatus.Assigned);
            AddWork(current).RequiredRamBytes = 0;
            AddWork(current).ResourceSafetyFactor = 0.99m;
            var reserved = AddWork(current);
            db.ExecutionLeases.Add(new Entity.ExecutionLease
            {
                SubtaskId = reserved.Id, ProviderUserId = provider, ExpiresAtUtc = now.AddMinutes(2),
                Device = new Entity.Device { DeviceIdentifier = "intake-reserved", ProviderUserId = provider }
            });

            void Finished(DateTime done, DateTime? paid, decimal amount, Entity.EarningStatus status = Entity.EarningStatus.Paid)
            {
                var work = AddWork(current, SubtaskStatus.Completed);
                work.CompletedAt = done;
                work.CostUsd = 90m; // A historical estimate must not be used in place of a credit.
                db.Earnings.Add(new Entity.Earning
                {
                    TaskId = current.Id, ProviderUserId = provider, SubtaskId = work.Id, Status = status,
                    Amount = amount, PaidAtUtc = paid, CreatedAtUtc = done
                });
            }
            Finished(now.AddHours(-1), now.AddMinutes(-3), 0.000001m);
            Finished(now.AddDays(-1), now.AddDays(-1), 0.100001m);
            Finished(now.AddDays(-1).AddTicks(-1), now, 1.234567m);
            Finished(now.AddHours(-2), now.AddHours(1), 10m);
            Finished(now, now, 10m, Entity.EarningStatus.Pending);
            Finished(now.AddHours(1), now, 10m, Entity.EarningStatus.Failed);
            Finished(now.AddDays(-2), null, 10m);
            Finished(now.AddDays(-2), now.AddDays(-1).AddTicks(-1), 10m);
            var benchmark = AddTask(state: TaskState.Completed);
            benchmark.Synthetic = true;
            var recent = AddWork(benchmark, SubtaskStatus.Completed);
            recent.CompletedAt = now.AddMinutes(-20);
            AddWork(benchmark, SubtaskStatus.Completed).CompletedAt = now.AddHours(-3);
            AddWork(benchmark, SubtaskStatus.Completed).CompletedAt = now.AddHours(-25);
            AddWork(benchmark, SubtaskStatus.Failed, retry: true);
            db.Earnings.Add(new Entity.Earning
            {
                TaskId = benchmark.Id, ProviderUserId = provider, SubtaskId = recent.Id,
                Status = Entity.EarningStatus.Paid, Amount = 0.01m, PaidAtUtc = now, CreatedAtUtc = now
            });
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var reader = new TaskReadStore(db, cache, clock);
            var sql = database.Sql;
            sql.Reset();
            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => reader.IntakeAsync(ct)));
            Require(results.All(s => s.AvailableTasks == 4 && s.TotalProvidedTasks == 134 &&
                s.CompletionCountLastHour == 131 && s.ProviderEarningsUsd24h == 1.344569m &&
                s.MeasuredAtUtc == now && s.MeasuredAtUtc.Kind == DateTimeKind.Utc));
            Require(sql.Statements.Length == 1 && sql.Statements[0].Contains("UNION ALL") &&
                sql.Statements[0].Contains("[PaidAtUtc]") && !sql.Statements[0].Contains("[CostUsd]"));
            clock.Advance(14);
            Require((await reader.IntakeAsync(ct)).MeasuredAtUtc == now && sql.Statements.Length == 1);
            clock.Advance(1);
            var fresh = await reader.IntakeAsync(ct);
            Require(fresh.MeasuredAtUtc == now.AddSeconds(15) && fresh.TotalProvidedTasks == 133);
            Require(fresh.CompletionCountLastHour == 130 && fresh.ProviderEarningsUsd24h == 1.244568m);
            Require(sql.Statements.Length == 2 && !db.ChangeTracker.Entries().Any());
            await tx.RollbackAsync(ct);
        });
        Console.WriteLine("PASS 1 SQL for 16 concurrent summaries, exact hourly and daily windows, eligible retries, paid earnings.");
    }
}
