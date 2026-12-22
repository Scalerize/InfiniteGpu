using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Auth;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly Func<AppDbContext, CancellationToken, Task<int>> LegacyCount =
        EF.CompileAsyncQuery((AppDbContext db, CancellationToken ct) => db.ApiKeys.Count(k => !k.Key.StartsWith("v1:")));

    private sealed record StoredKey(Guid Id, string Fingerprint, string Prefix, bool Active);
    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<StoredKey>> StoredKeys =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] ids) => db.ApiKeys.Where(k => ids.Contains(k.Id))
            .Select(k => new StoredKey(k.Id, k.Key, k.Prefix, k.IsActive)));

    private sealed class InterruptBatch : DbCommandInterceptor
    {
        private int _writes;
        internal const string Marker = "confidential-test-database-message";

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE k", StringComparison.Ordinal) &&
                command.CommandText.Contains("OPENJSON", StringComparison.Ordinal) && Interlocked.Increment(ref _writes) == 2)
                throw new InvalidOperationException(Marker);
            return new(result);
        }
    }

    private sealed class KeyJournal : ILoggerProvider, ILogger
    {
        internal readonly ConcurrentQueue<(int Id, string Message)> Entries = new();

        public ILogger CreateLogger(string categoryName) => categoryName == "InfiniteGPU.Auth" ||
            categoryName == typeof(LegacyKeyMigration).FullName || categoryName == typeof(ApiKeyAuthenticationService).FullName
                ? this : NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? ex, Func<TState, Exception?, string> format) =>
            Entries.Enqueue((eventId.Id, format(state, ex) + ex?.Message));
    }

    internal async Task ApiKeysAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        Require(await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 5);
        var journal = new KeyJournal();
        var master = RandomNumberGenerator.GetHexString(64);
        var legacy = Enumerable.Range(0, 9).Select(i =>
        {
            var value = i == 0 ? RandomNumberGenerator.GetHexString(12) : "pk-" + RandomNumberGenerator.GetHexString(40);
            return new Entity.ApiKey
            {
                UserId = i switch { 0 => Other, 1 => Inactive, _ => Requester },
                Prefix = value[..Math.Min(16, value.Length)], Key = value, IsActive = i != 8,
                ExpiresAtUtc = i == 7 ? DateTime.UtcNow.AddDays(-1) : null,
                CreatedAtUtc = DateTime.UtcNow.AddHours(i - 10)
            };
        }).ToArray();
        db.ApiKeys.AddRange(legacy);
        await SaveAsync(db);
        var ids = legacy.Select(k => k.Id).ToArray();
        void Capture(IServiceCollection services) => services.AddSingleton<ILoggerProvider>(journal);
        void Enable(IConfiguration cfg)
        {
            cfg["ServiceKeys:MasterSecret"] = master;
            cfg["ServiceKeys:MigrateLegacyOnStartup"] = "true";
            cfg["ServiceKeys:MigrationBatchSize"] = "2";
        }

        string before;
        await using (var app = await StartHostAsync(new FakeGateway(), true, configure: cfg => cfg["Jwt:Key"] = master,
            replace: Capture))
        {
            var options = app.Services.GetRequiredService<IOptions<ServiceKeyOptions>>().Value;
            Require(!options.MigrateLegacyOnStartup && options.MigrationBatchSize == 64);
            using var http = HostClient(app);
            var user = Jwt(app, Requester);
            using var raw = await HostRequestAsync(http, "/api/auth/api-key", user);
            Require(raw.StatusCode == HttpStatusCode.OK && await FieldAsync(raw, "apiKey") == legacy[6].Key);
            using var issued = await HostRequestAsync(http, "/api/keys", user, new { name = "Pre-cutover", templatesOnly = false });
            Require(issued.StatusCode == HttpStatusCode.Created);
            before = await FieldAsync(issued, "secret");
            Require(await LegacyCount(db, _ct) == legacy.Length);
            await app.StopAsync(_ct);
        }

        await ThrowsAsync<OptionsValidationException>(() => StartHostAsync(new FakeGateway(), true,
            configure: cfg => cfg["ServiceKeys:MigrateLegacyOnStartup"] = "true"));
        await ThrowsAsync<OptionsValidationException>(() => StartHostAsync(new FakeGateway(), true,
            configure: cfg => { Enable(cfg); cfg["ServiceKeys:MigrationBatchSize"] = "0"; }));

        var interrupt = new InterruptBatch();
        try
        {
            await using var failed = await StartHostAsync(new FakeGateway(), true, configure: Enable, replace: services =>
            {
                Capture(services);
                services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(interrupt));
            });
            throw new InvalidOperationException("The startup failure fixture did not run.");
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Service key migration failed.", StringComparison.Ordinal))
        {
            Require(ex.InnerException == null && !ex.Message.Contains(InterruptBatch.Marker));
        }
        Require(await LegacyCount(db, _ct) == legacy.Length - 2);

        var starts = Enumerable.Range(0, 2).Select(_ =>
            StartHostAsync(new FakeGateway(), true, configure: Enable, replace: Capture)).ToArray();
        try
        {
            var hosts = await Task.WhenAll(starts);
            var app = hosts[0];
            var protector = app.Services.GetRequiredService<ApiKeyProtector>();
            Require(await LegacyCount(db, _ct) == 0);
            var converted = await StoredKeys(db, ids).ToDictionaryAsync(k => k.Id, cancellationToken: _ct);
            Require(converted.Count == legacy.Length);
            foreach (var old in legacy)
            {
                var current = converted[old.Id];
                Require(current.Fingerprint == protector.Fingerprint(old.Key) && current.Active == old.IsActive);
                Require(current.Prefix != old.Key);
            }
            using var http = HostClient(app);
            using var unavailable = await HostRequestAsync(http, "/api/auth/api-key", Jwt(app, Requester));
            Require(unavailable.StatusCode == HttpStatusCode.NotFound && unavailable.Headers.CacheControl?.NoStore == true);
            foreach (var value in new[] { before, legacy[6].Key })
            {
                using var valid = await HostRequestAsync(http, "/v1/key", value);
                Require(valid.StatusCode == HttpStatusCode.OK);
            }
            foreach (var value in new[] { legacy[1].Key, legacy[7].Key, legacy[8].Key, converted[legacy[6].Id].Fingerprint })
            {
                using var invalid = await HostRequestAsync(http, "/v1/key", value);
                Require(invalid.StatusCode == HttpStatusCode.Unauthorized);
            }
            var sensitive = await KeyRoutesAsync(app, db);
            var secrets = legacy.Select(k => k.Key).Concat(converted.Values.Select(k => k.Fingerprint))
                .Concat(sensitive).Append(master).Append(before).Append(InterruptBatch.Marker).ToArray();
            Require(journal.Entries.All(e => secrets.All(s => !e.Message.Contains(s, StringComparison.Ordinal))));
            Require(journal.Entries.Count(e => e.Id == 7333) == 1 && journal.Entries.Count(e => e.Id == 7332) == 2);
            Require(journal.Entries.Count(e => e.Id == 7331) == 5);
            Require(journal.Entries.Any(e => e.Id == 7311 && e.Message.Contains("RotateApiKey") && e.Message.Contains("409")));
        }
        finally
        {
            foreach (var start in starts.Where(s => s.IsCompletedSuccessfully))
            {
                await start.Result.StopAsync(CancellationToken.None);
                await start.Result.DisposeAsync();
            }
        }

        // Reopening with migration off and a different JWT signer must not reveal or invalidate prior credentials.
        await using var reopened = await StartHostAsync(new FakeGateway(), true,
            configure: cfg => cfg["ServiceKeys:MasterSecret"] = master);
        using var client = HostClient(reopened);
        using var hidden = await HostRequestAsync(client, "/api/auth/api-key", Jwt(reopened, Requester));
        Require(hidden.StatusCode == HttpStatusCode.NotFound);
        using var available = await HostRequestAsync(client, "/v1/key", legacy[6].Key);
        Require(available.StatusCode == HttpStatusCode.OK);
        await reopened.StopAsync(_ct);
        Console.WriteLine("PASS startup opt-in, validation, atomic rollback, two-host resume, stable fingerprints, redaction and legacy cutover.");
    }
}
