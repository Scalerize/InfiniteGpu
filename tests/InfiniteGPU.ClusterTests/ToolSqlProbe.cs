using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Job = InfiniteGPU.Backend.Data.Entities.Task;
using JobStatus = InfiniteGPU.Contracts.Models.TaskStatus;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.ClusterTests;

// The shared SqlTrace plan reader accepts only this isolated family of LocalDB catalogs.
// No request parameter, SQL text, plan XML, API key or provider key is printed by this probe.
internal sealed class ToolSqlProbe(DbContextOptions<AppDbContext> options, string testApiKey) : ILoggerProvider, ILogger
{
    internal const string Prefix = "InfiniteGPU.DispatchTests.ClusterTools.";
    internal const string Header = "X-Cluster-Read-Probe";
    internal string SearchCanary { get; } = Guid.NewGuid().ToString("N");
    private readonly SqlTrace _sql = new();
    private int _events;
    private int _leaked;

    internal void Register(IServiceCollection services)
    {
        var traced = new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(_sql).Options;
        services.AddHttpContextAccessor();
        // Dispatch workers and SignalR heartbeats continue to use independent, unmeasured contexts.
        services.AddScoped(provider =>
        {
            var http = provider.GetRequiredService<IHttpContextAccessor>().HttpContext;
            return new AppDbContext(http?.Request.Headers.ContainsKey(Header) == true ? traced : options);
        });
        services.AddLogging(builder => builder.AddProvider(this));
    }

    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
    {
        Interlocked.Increment(ref _events);
        if (ContainsSecret(format(state, error)) || error != null && ContainsSecret(error.ToString()))
            Interlocked.Exchange(ref _leaked, 1);
    }

    private bool ContainsSecret(string text) => text.Contains(testApiKey, StringComparison.Ordinal) ||
        text.Contains(SearchCanary, StringComparison.Ordinal);

    internal void VerifyLogs()
    {
        Check.Require(Volatile.Read(ref _events) > 0 && Volatile.Read(ref _leaked) == 0,
            "Test credentials must not occur in host logs.");
        Console.WriteLine("PASS synthetic API and search credentials absent from host logs.");
    }

    // The real active turn stays last. Older synthetic rows exercise the same joins and
    // per-turn sums. They are removed before the real continuation and billing checks.
    internal async Task VerifyReadsAsync(string owner, Guid studio, Guid thread, Guid request, int version,
        Func<Task<JsonElement>> history, Func<int, Task<JsonElement>> quote, CancellationToken ct)
    {
        await using var db = new AppDbContext(options);
        var local = db.Database.GetDbConnection();
        Check.Require(local.DataSource == @"(localdb)\MSSQLLocalDB" &&
            local.Database.StartsWith(Prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(local.Database.AsSpan(Prefix.Length), "N", out _), "Isolated ClusterTools catalog required.");

        async Task<(int History, int Continuation)> MeasureAsync(int count)
        {
            _sql.Reset();
            _sql.CaptureSelectTag = "Studio.History";
            var page = await history();
            var items = page.GetProperty("turns");
            Check.Require(items.GetArrayLength() == count &&
                items[count - 1].GetProperty("requestId").GetGuid() == request && !ContainsSecret(page.GetRawText()));
            int reads = _sql.Statements.Length;
            await _sql.InspectPlanAsync($"Studio.History ({count} turns)", db, ct);
            _sql.Reset();
            _sql.CaptureSelectTag = "ProgrammaticAccess.Continuation";
            var estimate = await quote(count - 1);
            Check.Require(estimate.GetProperty("quoteId").ValueKind == JsonValueKind.String &&
                !ContainsSecret(estimate.GetRawText()));
            int continuation = _sql.Statements.Length;
            await _sql.InspectPlanAsync($"ProgrammaticAccess.Continuation ({count} turns)", db, ct);
            _sql.Reset();
            return (reads, continuation);
        }

        var small = await MeasureAsync(1);
        const int earlier = 32;
        var active = await db.StudioTurns.SingleAsync(t => t.ConversationId == thread && t.RequestId == request, ct);
        Check.Require(active.Position == 0);
        active.Position = earlier;
        await db.SaveChangesAsync(ct);
        var turns = new List<StudioTurn>(earlier);
        var jobs = new List<Job>(2 * earlier);
        for (int position = 0; position < earlier; position++)
        {
            var id = Guid.NewGuid();
            Job Sample(Guid task, Guid? previous) => new()
            {
                Id = task, UserId = owner, TemplateId = studio, TemplateVersion = version,
                Type = InfiniteGPU.Contracts.Models.TaskType.Inference, Status = JobStatus.Completed, Synthetic = true,
                ToolRootId = id, PreviousToolTaskId = previous, ChargedUsd = 0, CompletionPercent = 100
            };
            var first = Sample(id, null);
            var second = Sample(Guid.NewGuid(), id);
            jobs.Add(first);
            jobs.Add(second);
            turns.Add(new StudioTurn
            {
                ConversationId = thread, RequestId = Guid.NewGuid(), Task = first, LatestTask = second,
                Position = position, InputsJson = """{"prompt":"synthetic"}""", Digest = new string('0', 64)
            });
        }
        db.StudioTurns.AddRange(turns);
        await db.SaveChangesAsync(ct);
        var large = await MeasureAsync(earlier + 1);
        Check.Require(small.History > 0 && small.Continuation > 0 && large == small,
            "The number of measured commands must not grow with history.");
        Console.WriteLine($"PASS SQL commands with 1 and {earlier + 1} turns: " +
            $"Studio history {small.History}, continuation quote {small.Continuation}.");
        db.StudioTurns.RemoveRange(turns);
        db.Tasks.RemoveRange(jobs);
        await db.SaveChangesAsync(ct);
        active.Position = 0;
        await db.SaveChangesAsync(ct);
    }
}
