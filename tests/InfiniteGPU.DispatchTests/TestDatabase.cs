using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using InfiniteGPU.Backend.Features.Language.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.DispatchTests;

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
    public int SelectsToSkip { get; set; }
    public void Reset() => _sql.Clear();
    public string[] Statements => _sql.ToArray();

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
    {
        _sql.Enqueue(command.CommandText);
        if (CaptureNextSelect && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal))
        {
            if (SelectsToSkip > 0) { SelectsToSkip--; return new(result); }
            CaptureNextSelect = false;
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
            Console.WriteLine($"SQL actual plan {name}, spills {spills}, indexes {string.Join(", ", indexes)}");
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
        Microsoft.Extensions.Options.Options.Create(new LanguageOptions { MaxSessions = 8 });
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
    public WorkerRegistry Registry(AppDbContext db) => new(db, new DispatchStore(db, Clock, Options, Sessions), Options);
    public TaskAssignmentService Service(AppDbContext db, IDistributedTrainingService? training = null,
        IExecutionPlanService? plans = null) => new(
            new DispatchStore(db, Clock, Options, Sessions), new DispatchWakeup(), plans ?? new ExecutionPlanService(db, Clock),
            training ?? new DistributedTrainingService(db), Options, NullLogger<TaskAssignmentService>.Instance);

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
