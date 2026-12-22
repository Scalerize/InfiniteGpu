using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

/// <summary>Opt-in startup conversion. No endpoint is bound on this instance before the conversion completes.</summary>
internal sealed partial class LegacyKeyMigration(IServiceScopeFactory scopes, IOptions<ServiceKeyOptions> options,
    ApiKeyProtector protector, ILogger<LegacyKeyMigration> logger) : IHostedService
{
    private sealed record LegacyRow(Guid Id, string Secret)
    {
        public override string ToString() => nameof(LegacyRow);
    }

    private sealed record Replacement(Guid Id, string Fingerprint);
    private readonly record struct Batch(Guid? Last, int Changed);

    // All historical keys, including revoked and expired keys, must leave plaintext storage.
    private static readonly Func<AppDbContext, Guid?, int, IAsyncEnumerable<LegacyRow>> Pending =
        EF.CompileAsyncQuery((AppDbContext db, Guid? after, int size) =>
            db.ApiKeys.TagWith("ApiKeys.LegacyBatch")
                .Where(k => !k.Key.StartsWith("v1:") && (!after.HasValue || k.Id.CompareTo(after.Value) > 0))
                .OrderBy(k => k.Id).Take(size).Select(k => new LegacyRow(k.Id, k.Key)));

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.MigrateLegacyOnStartup) return;
        // An explicitly provisioned secret is required even if older hosts used the JWT fallback.
        if (!ServiceKeyOptions.ValidSecret(settings.MasterSecret))
            throw new InvalidOperationException("Set ServiceKeys:MasterSecret before migrating legacy API keys.");
        var start = Stopwatch.GetTimestamp();
        long total = 0;
        Guid? after = null;
        Starting(logger, settings.MigrationBatchSize);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(
                    token => ConvertAsync(db, after, settings.MigrationBatchSize, token), cancellationToken);
                if (result.Changed == 0) break;
                after = result.Last;
                total += result.Changed;
                Committed(logger, result.Changed, total);
            }
            Finished(logger, total, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Cancelled(logger, total);
            throw;
        }
        catch (Exception ex)
        {
            // SQL error text may include a duplicate key value. Never forward provider messages to host startup logs.
            Failed(logger, ex.GetType().Name, total);
            throw new InvalidOperationException("Service key migration failed. Completed batches are safe to resume.");
        }
    }

    private async Task<Batch> ConvertAsync(AppDbContext db, Guid? after, int size, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // A transaction-owned SQL application lock coordinates simultaneous App Service starts. It is
        // released after this short batch even when execution fails, is cancelled or is retried.
        await db.Database.ExecuteSqlRawAsync("""
            DECLARE @status int;
            EXEC @status = sys.sp_getapplock @Resource = N'InfiniteGPU/ServiceKeys/v1',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            IF @status < 0 THROW 51001, 'Service key migration lock unavailable.', 1;
            """, ct);

        var changes = new List<Replacement>(size);
        await foreach (var row in Pending(db, after, size).WithCancellation(ct))
            changes.Add(new Replacement(row.Id, protector.Fingerprint(row.Secret)));
        if (changes.Count == 0)
        {
            await transaction.CommitAsync(ct);
            return new Batch(null, 0);
        }

        // EF ExecuteUpdate cannot bind a distinct in-memory fingerprint per row. Only IDs and HMACs
        // are sent back to SQL Server. Recheck the old format and update the entire batch in one command.
        var payload = JsonSerializer.Serialize(changes);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE k
               SET [Key] = p.[Fingerprint],
                   [Prefix] = CASE WHEN LEN(k.[Key]) <= 16
                       THEN LEFT(REPLACE(CONVERT(nvarchar(36), k.[Id]), N'-', N''), 16)
                       ELSE k.[Prefix] END
            FROM [ApiKeys] AS k
            JOIN OPENJSON({payload}) WITH (
                [Id] uniqueidentifier 'strict $.Id',
                [Fingerprint] nvarchar(67) 'strict $.Fingerprint'
            ) AS p ON p.[Id] = k.[Id]
            WHERE k.[Key] NOT LIKE N'v1:%';
            """, ct);
        if (changed != changes.Count) throw new InvalidOperationException("The legacy key set changed during conversion.");
        await transaction.CommitAsync(ct);
        return new Batch(changes[^1].Id, changed);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(7330, LogLevel.Information, "Starting service key migration in batches of {BatchSize}")]
    private static partial void Starting(ILogger logger, int batchSize);

    [LoggerMessage(7331, LogLevel.Information, "Service key migration committed {Rows} rows, {Total} in this process")]
    private static partial void Committed(ILogger logger, int rows, long total);

    [LoggerMessage(7332, LogLevel.Information, "Service key migration completed with {Rows} rows in {ElapsedMs} ms")]
    private static partial void Finished(ILogger logger, long rows, double elapsedMs);

    [LoggerMessage(7333, LogLevel.Error, "Service key migration failed with {ErrorType} after {Rows} committed rows")]
    private static partial void Failed(ILogger logger, string errorType, long rows);

    [LoggerMessage(7334, LogLevel.Warning, "Service key migration cancelled after {Rows} committed rows")]
    private static partial void Cancelled(ILogger logger, long rows);
}
