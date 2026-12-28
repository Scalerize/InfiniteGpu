using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.DispatchTests;

// Synthetic scheduler fixtures have no blob service. The real API host and the Azurite
// scenarios use the production verifier.
internal sealed class FixtureArtifacts(AppDbContext db) : IProviderArtifactVerifier
{
    public Task<bool> VerifyAsync(string owner, Guid lease, ProviderArtifact[] files, CancellationToken ct)
    {
        Require(db.Database.CurrentTransaction == null && lease != Guid.Empty && files.Length > 0);
        return Task.FromResult(true);
    }
}

// The broker and placement fixtures submit directly to LanguageStore. Use the same
// quote cache, price calculation and destination binding as the HTTP scenarios.
internal sealed class FixtureTrainingQuotes(TimeProvider clock, RunContext scope) : IDisposable
{
    // Advance only the quote issuer and validator. JWTs, live SignalR grants and
    // worker heartbeats in the same process continue to use their normal clocks.
    internal static void UseQuoteClock(IServiceCollection services, TestClock clock) =>
        services.AddScoped(sp => new Quotes(sp.GetRequiredService<QuoteCache>(), clock,
            sp.GetRequiredService<RunContext>(), sp.GetRequiredService<IOptions<RateCard>>()));

    private readonly QuoteCache _cache = new(Options.Create(new QuoteSettings()));
    private readonly IOptions<RateCard> _rates = Options.Create(new RateCard());

    internal TrainingPrices Prices => new(new Quotes(_cache, clock, scope, _rates), _rates,
        Options.Create(new LanguageOptions { MaxTrainingSteps = 10_000 }), Options.Create(new InferenceOptions()), scope);

    internal LanguageTaskRequest Accept(string owner, LanguageTaskRequest command, int steps)
    {
        if (command.Type != TaskType.Train) return command;
        var quote = Prices.Issue(owner, new(command.TaskId, "language", steps));
        return command with
        {
            MaxTrainingSteps = steps, QuoteId = quote.QuoteId,
            MaxCostUsd = decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture)
        };
    }

    public void Dispose() => _cache.Dispose();
}

internal static class Check
{
    internal static void Require(bool result, [CallerArgumentExpression(nameof(result))] string? message = null)
    {
        if (!result) throw new InvalidOperationException($"Failed assertion {message}");
    }

    internal static T Present<T>(T? value, [CallerArgumentExpression(nameof(value))] string? message = null) where T : class =>
        value ?? throw new InvalidOperationException($"Unexpected null for {message}");

    internal static async Task ThrowsAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }
}

internal sealed class TestClock : TimeProvider
{
    private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    public void Advance(int seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
}

internal sealed class SqlTrace : DbCommandInterceptor
{
    private readonly ConcurrentQueue<string> _sql = new();
    private (string Text, SqlParameter[] Parameters)? _capture;
    public bool CaptureNextSelect { get; set; }
    public string? CaptureSelectTag { get; set; }
    public int SelectsToSkip { get; set; }
    public void Reset() => _sql.Clear();
    public string[] Statements => _sql.ToArray();

    public static bool IsUpdate(string command)
    {
        // EF Core 11 prefixes SQL Server updates with SET NOCOUNT OFF.
        const string prefix = "SET NOCOUNT OFF;";
        var sql = command.AsSpan();
        if (sql.StartsWith(prefix, StringComparison.Ordinal))
            sql = sql[prefix.Length..].TrimStart();
        return sql.StartsWith("UPDATE ", StringComparison.Ordinal);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
    {
        _sql.Enqueue(command.CommandText);
        var select = command.CommandText.AsSpan();
        if (CaptureSelectTag != null)
        {
            if (!select.StartsWith("-- " + CaptureSelectTag + "\n", StringComparison.Ordinal) &&
                !select.StartsWith("-- " + CaptureSelectTag + "\r\n", StringComparison.Ordinal)) return new(result);
            select = select[(select.IndexOf('\n') + 1)..].TrimStart();
        }
        if ((CaptureNextSelect || CaptureSelectTag != null) && select.StartsWith("SELECT", StringComparison.Ordinal))
        {
            if (SelectsToSkip > 0) { SelectsToSkip--; return new(result); }
            CaptureNextSelect = false;
            CaptureSelectTag = null;
            _capture = (command.CommandText, command.Parameters.Cast<SqlParameter>()
                .Select(p => (SqlParameter)((ICloneable)p).Clone()).ToArray());
        }
        return new(result);
    }

    public async Task InspectPlanAsync(string name, AppDbContext db, CancellationToken ct)
    {
        var saved = _capture ?? throw new InvalidOperationException("No captured SELECT.");
        _capture = null;
        var local = db.Database.GetDbConnection();
        Require(local.DataSource.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase));
        Require(local.Database.StartsWith("InfiniteGPU.DispatchTests.", StringComparison.Ordinal));
        await using var connection = new SqlConnection(local.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SET STATISTICS XML ON; {saved.Text}; SET STATISTICS XML OFF;";
        command.Parameters.AddRange(saved.Parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.NextResultAsync(ct))
        {
            if (reader.FieldCount != 1 || !await reader.ReadAsync(ct)) continue;
            var plan = XDocument.Parse(reader.GetString(0));
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var indexes = plan.Descendants(ns + "Object").Attributes("Index")
                .Select(a => a.Value).Distinct().Order().ToArray();
            Require(indexes.Length != 0 && plan.Descendants(ns + "RunTimeCountersPerThread").Any());
            var spills = plan.Descendants(ns + "SpillToTempDb").Count();
            var reads = plan.Descendants(ns + "RunTimeCountersPerThread").Attributes("ActualLogicalReads")
                .Sum(attribute => (long)attribute);
            Console.WriteLine($"SQL actual plan {name}, spills {spills}, logical reads {reads}, indexes {string.Join(", ", indexes)}");
            return;
        }
        throw new InvalidOperationException("SQL Server returned no statistics.");
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        _sql.Enqueue(command.CommandText);
        return new(result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken ct = default)
    {
        _sql.Enqueue(command.CommandText);
        return new(result);
    }
}

internal sealed class TestDatabase : IAsyncDisposable
{
    // Never use a deployment connection string, even when a local environment variable is present.
    private const string LocalDb = @"(localdb)\MSSQLLocalDB";
    private readonly string _name = $"InfiniteGPU.DispatchTests.{Guid.NewGuid():N}";
    private readonly DbContextOptions<AppDbContext> _dbOptions;
    public IConfiguration Settings { get; }
    public IOptions<DispatchOptions> Options { get; }
    private static readonly IOptions<LanguageOptions> Sessions =
        Microsoft.Extensions.Options.Options.Create(new LanguageOptions
        {
            MaxSessions = 8, MaxWorkers = 8, OfferLimit = 32, MaxProfileAgeMinutes = 15, FrameMiB = 1
        });
    public TestClock Clock { get; } = new();
    public SqlTrace Sql { get; } = new();
    public CancellationToken Token { get; }
    private bool _canDelete;

    public TestDatabase(IConfiguration settings, CancellationToken token)
    {
        Token = token;
        Settings = settings;
        using var services = new ServiceCollection().AddDispatch(settings).BuildServiceProvider();
        Options = Microsoft.Extensions.Options.Options.Create(services.GetRequiredService<IOptions<DispatchOptions>>().Value);
        var connection = new SqlConnectionStringBuilder
        {
            DataSource = LocalDb, InitialCatalog = _name, IntegratedSecurity = true,
            TrustServerCertificate = true, ConnectTimeout = 35, Pooling = true
        };
        _dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.EnableRetryOnFailure())
            .AddInterceptors(Sql).Options;
    }

    public DbContextOptions<AppDbContext> DbOptions => _dbOptions;
    public AppDbContext Open() => new(_dbOptions);

    // Keep a context's SQL measurements independent of concurrent reads by hosted services.
    public AppDbContext Open(SqlTrace trace) =>
        new(new DbContextOptionsBuilder<AppDbContext>(_dbOptions).AddInterceptors(trace).Options);
    public WorkerRegistry Registry(AppDbContext db) => new(db, new DispatchStore(db, Clock, Options, Sessions), Options);
    public TaskAssignmentService Service(AppDbContext db, IDistributedTrainingService? training = null,
        IExecutionPlanService? plans = null, IProviderArtifactVerifier? artifacts = null,
        IOptions<InferenceOptions>? inference = null) => new(
            new DispatchStore(db, Clock, Options, Sessions, inference: inference), new DispatchWakeup(),
            plans ?? new ExecutionPlanService(db, Clock),
            training ?? new DistributedTrainingService(db), Options, NullLogger<TaskAssignmentService>.Instance,
            artifacts ?? new FixtureArtifacts(db));

    public async Task CreateAsync()
    {
        await using var db = Open();
        Require(!await db.Database.CanConnectAsync(Token));
        _canDelete = await db.Database.EnsureCreatedAsync(Token);
        Require(_canDelete);
        Console.WriteLine("Isolated SQL Server LocalDB schema created.");
    }

    public async ValueTask DisposeAsync()
    {
        if (!_canDelete) return;
        await using var db = Open();
        var connection = db.Database.GetDbConnection();
        Require(connection.DataSource == LocalDb && connection.Database == _name);
        Require(await db.Database.EnsureDeletedAsync());
        Console.WriteLine("Removed only the database created for this run.");
    }
}
