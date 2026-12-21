using Microsoft.EntityFrameworkCore.Storage;

namespace InfiniteGPU.MigrationTests;

/// <summary>Connection details come only from this fixture. No configuration or command line is consulted.</summary>
internal sealed class LocalCatalog : IAsyncDisposable
{
    private const string Server = @"(localdb)\MSSQLLocalDB";
    private const string Prefix = "InfiniteGPU.MigrationTests.";
    private readonly string _name = Prefix + Guid.NewGuid().ToString("N");
    private readonly DbContextOptions<AppDbContext> _options;
    private bool _created;

    internal LocalCatalog()
    {
        var connection = new SqlConnectionStringBuilder
        {
            DataSource = Server, InitialCatalog = _name, IntegratedSecurity = true,
            TrustServerCertificate = true, Pooling = false, ConnectTimeout = 30
        };
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection.ConnectionString).Options;
    }

    internal AppDbContext Open() => new(_options);

    internal async Task CreateAsync(CancellationToken ct)
    {
        await using var db = Open();
        Require(!_created);
        var creator = db.GetService<IRelationalDatabaseCreator>();
        Require(!await creator.ExistsAsync(ct));
        await creator.CreateAsync(ct);
        _created = true;
    }

    internal async Task<SqlConnection> ConnectAsync(CancellationToken ct)
    {
        await using var db = Open();
        var connection = new SqlConnection(db.Database.GetConnectionString());
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_created) return;
        await using var db = Open();
        var destination = new SqlConnectionStringBuilder(db.Database.GetConnectionString());
        Require(destination.DataSource == Server && destination.InitialCatalog == _name &&
            _name.StartsWith(Prefix, StringComparison.Ordinal) && Guid.TryParseExact(_name[Prefix.Length..], "N", out _));
        await db.GetService<IRelationalDatabaseCreator>().DeleteAsync(CancellationToken.None);
        _created = false;
    }
}
