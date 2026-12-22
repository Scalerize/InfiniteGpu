using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private const int Sessions = 4;
    private const int Burst = Sessions * 2;
    private const int Waves = 5;
    private const int SimulatedWorkMs = 250;

    // TestDatabase retries transient SQL errors. An eventual success can hide a deadlock, so
    // count every failed attempt on the host as well as checking its final HTTP response.
    private sealed class AdmissionTrace : DbCommandInterceptor
    {
        internal int Deadlocks;

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData data, CancellationToken ct = default)
        {
            if (data.Exception is SqlException { Number: 1205 }) Interlocked.Increment(ref Deadlocks);
            return Task.CompletedTask;
        }
    }

    // A real loopback Kestrel / SQL Server orchestration run. The meters time admission through
    // response delivery, including a fixed delay instead of a native model and remote network.
    internal async Task AdmissionLoadAsync()
    {
        _devices = Enumerable.Range(0, Burst).Select(_ => Guid.NewGuid()).ToArray();
        await SeedApiAsync();
        var trace = new AdmissionTrace();
        await using var app = await HostAsync(CompletionLimits(Sessions), completions: true, trace: trace);
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, MaxResponseDrainSize = 0
        }) { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(45) };
        try
        {
            await AdmissionWaveAsync(app, http, -1, [], []);
            Require(trace.Deadlocks == 0, $"Warmup encountered {trace.Deadlocks} SQL deadlocks.");
            var admission = new List<double>();
            var completion = new List<double>();
            long bytesBefore = GC.GetTotalAllocatedBytes();
            var timer = Stopwatch.StartNew();
            for (int wave = 0; wave < Waves; ++wave)
                await AdmissionWaveAsync(app, http, wave, admission, completion);
            var elapsed = timer.Elapsed.TotalSeconds;
            var bytes = GC.GetTotalAllocatedBytes() - bytesBefore;
            Require(trace.Deadlocks == 0, $"Admission workload encountered {trace.Deadlocks} SQL deadlocks.");
            static double Percentile(List<double> values, double p) =>
                values.Order().ElementAt((int)Math.Ceiling(p * values.Count) - 1);
            Console.WriteLine($"PASS {Waves} x {Burst} API jobs on {Sessions} WebSocket sessions with {SimulatedWorkMs} ms simulated work. " +
                $"{Waves * Burst / elapsed:F2} jobs/s, admission p50/p95 {Percentile(admission, .5):F0}/{Percentile(admission, .95):F0} ms, " +
                $"end-to-end p50/p95 {Percentile(completion, .5):F0}/{Percentile(completion, .95):F0} ms, " +
                $"{trace.Deadlocks} SQL deadlocks, process allocations {bytes / 1048576d:F1} MiB including the harness.");
            await CheckPaymentsAsync(inspectPlans: true);
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    private async Task AdmissionWaveAsync(WebApplication app, HttpClient http, int wave,
        List<double> admission, List<double> completion)
    {
        database.Sql.Reset();
        var started = Stopwatch.GetTimestamp();
        var responses = await Task.WhenAll(Enumerable.Range(0, Burst).Select(async i =>
        {
            var replay = $"load-{wave}-{i}";
            var response = await ApiAsync(http, TextRoute, ApiBody(true, 1),
                key: (i & 1) == 0 ? _key : _other, replay: replay, headers: true);
            return (Response: response, Elapsed: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }));
        try
        {
            Require(responses.All(r => r.Response.IsSuccessStatusCode));
            var pending = responses.ToDictionary(r =>
                Guid.Parse(r.Response.Headers.GetValues("X-InfiniteGPU-Task-Id").Single()));
            admission.AddRange(responses.Select(r => r.Elapsed));
            await ErrorAsync(http, TextRoute, HttpStatusCode.TooManyRequests, ApiBody(workers: 1));
            Require(database.Sql.Statements.Count(q => q.Contains("INSERT INTO [Tasks]")) == Burst);
            while (pending.Count != 0)
            {
                var before = database.Sql.Statements.Length;
                await using var scope = app.Services.CreateAsyncScope();
                var scheduler = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();
                var grants = await scheduler.ReserveBatchAsync(_devices, _ct);
                var count = database.Sql.Statements.Length - before;
                bool privateInputs = grants.Any(g =>
                    SubtaskMapping.CreateDto(g.Subtask).ParametersJson.Contains("private synthetic text"));
                if (wave == -1) Console.WriteLine($"Observed {grants.Count} reservations for {Sessions} sessions, " +
                    $"{count} SQL commands, grant contains leader prompt = {privateInputs}.");
                Require(grants.Count == Sessions && !privateInputs);
                Require(grants.Select(g => g.Subtask.DeviceId).Distinct().Count() == Sessions);
                Require((await scheduler.ReserveBatchAsync(_devices, _ct)).Count == 0);
                database.Clock.Advance(1);
                var times = await Task.WhenAll(grants.Select(async grant =>
                {
                    var job = grant.Subtask;
                    var response = pending[job.TaskId].Response;
                    var spec = Present(JsonSerializer.Deserialize<LanguageSpec>(job.ExecutionSpecJson, LanguageStore.Json));
                    var group = new Group(spec.Job, [new WorkerLease(job.Id, grant.LeaseId,
                        job.DeviceId!.Value, job.AssignedProviderId!, grant.ConnectionId)]);
                    await using var session = await TicketsAsync(app, group);
                    await StartAsync(session, group);
                    await CompleteAsync(session, group, Results(group, []), Task.Delay(SimulatedWorkMs, _ct));
                    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(_ct));
                    var final = await FinishEventsAsync(reader, 1, 1, 1);
                    Require(final.Text.Single() == "synthetic" && final.Reasons.Single() == "length");
                    return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }));
                completion.AddRange(times);
                foreach (var grant in grants) Require(pending.Remove(grant.Subtask.TaskId));
            }

            var sql = database.Sql.Statements;
            Require(sql.Count(q => q.Contains("INSERT INTO [Earnings]")) == Burst);
            Require(sql.Count(q => q.Contains("INSERT INTO [Withdrawals]")) == Burst);
            if (wave == 0) Console.WriteLine($"PASS first measured wave: {sql.Length} SQL commands " +
                "including validation, one refused request and full-capacity checks.");
        }
        finally { foreach (var item in responses) item.Response.Dispose(); }
    }
}
