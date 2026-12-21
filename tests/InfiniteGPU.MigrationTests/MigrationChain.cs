using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace InfiniteGPU.MigrationTests;

internal static partial class MigrationChain
{
    internal const string Deployed = "20260531152120_ChangeDeviceIdentifierUniqueIndex";
    internal const string August = "20260806202713_AddExecutionPlansAndLeases";
    internal const string Release = "20261221173639_EnableDistributedExecutionAndSettlements";

    internal static async Task<string> ReviewedScriptAsync()
    {
        await using var offline = new AppDbContextDesignFactory().CreateDbContext([]);
        Require(offline.Database.IsSqlServer() && string.IsNullOrEmpty(offline.Database.GetConnectionString()));
        Require(!offline.Database.HasPendingModelChanges());
        var assembly = offline.GetService<IMigrationsAssembly>();
        var ids = assembly.Migrations.Keys.ToArray();
        Require(ids[8] == Deployed && ids[11] == August && ids[12] == Release);
        var changes = ids.Skip(9).Take(4).Select(id =>
            assembly.CreateMigration(assembly.Migrations[id], offline.Database.ProviderName!)).ToArray();
        foreach (var migration in changes)
            foreach (var operation in migration.UpOperations)
                Require(operation is AddColumnOperation or CreateTableOperation or CreateIndexOperation or
                    AddForeignKeyOperation or DropIndexOperation or SqlOperation { SuppressTransaction: false });

        var upgrade = changes[^1];
        Require(upgrade.UpOperations[0] is SqlOperation);
        Require(upgrade.UpOperations.OfType<AddColumnOperation>().Count() == 15);
        Require(upgrade.UpOperations.OfType<CreateIndexOperation>().Count() == 13);
        Require(upgrade.UpOperations.OfType<DropIndexOperation>().Count() == 3);
        var migrator = offline.GetService<IMigrator>();
        var script = migrator.GenerateScript(Deployed, Release, MigrationsSqlGenerationOptions.Idempotent);
        Require(!DestructiveDml().IsMatch(script));
        Require(script.Contains("THROW 51001") && script.Contains("THROW 51004"));
        try
        {
            migrator.GenerateScript(Release, August);
            throw new InvalidOperationException("Destructive downgrade was generated.");
        }
        catch (NotSupportedException ex) when (ex.Message.Contains("downgrade", StringComparison.Ordinal)) { }

        Console.WriteLine("OK offline model, reviewed upgrade operations, forward-only policy and zero pending model changes.");
        // Execute separate DDL batches within a single SQL command. Even a client that continues
        // after errors cannot run a later batch after a guard fails. Only EF-generated text is used.
        var commands = BatchBoundary().Split(script).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        Require(commands.Length == changes.Length);
        var sql = string.Join("\n", commands.Select(s => $"EXEC sys.sp_executesql N'{s.Trim().Replace("'", "''")}';"));
        var known = string.Join(",\n", ids.Take(13).Select((id, i) => $"({i + 1}, N'{id.Replace("'", "''")}')"));
        return $"""
            -- InfiniteGPU. Run on a verified copy first. Execute this entire command in a dedicated session.
            -- Requires the existing EF schema in dbo. No connection or cost settings are embedded.
            SET XACT_ABORT ON;
            SET NOCOUNT ON;
            IF @@TRANCOUNT <> 0 THROW 51010, 'Use a fresh dedicated connection.', 1;
            IF SCHEMA_NAME() <> N'dbo' OR OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL
                THROW 51011, 'Expected the existing EF history in the default dbo schema.', 1;
            BEGIN TRY
            BEGIN TRANSACTION;
            DECLARE @lockResult int;
            EXEC @lockResult = sys.sp_getapplock @Resource = N'__EFMigrationsLock',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
            IF @lockResult < 0 THROW 51012, 'Another migration holds the database lock.', 1;

            DECLARE @steps TABLE ([Ordinal] int PRIMARY KEY, [MigrationId] nvarchar(150) UNIQUE);
            INSERT @steps ([Ordinal], [MigrationId]) VALUES
            {known};
            DECLARE @applied int = (SELECT COUNT(*) FROM [dbo].[__EFMigrationsHistory] WITH (UPDLOCK, HOLDLOCK));
            IF @applied NOT BETWEEN 9 AND 13 OR EXISTS (
                SELECT [MigrationId] FROM [dbo].[__EFMigrationsHistory]
                EXCEPT SELECT [MigrationId] FROM @steps WHERE [Ordinal] <= @applied)
                THROW 51013, 'Unexpected migration history. Check the target and reconcile the schema first.', 1;
            {sql}
            IF XACT_STATE() <> 1 OR @@TRANCOUNT <> 1 OR (SELECT COUNT(*) FROM [dbo].[__EFMigrationsHistory]) <> 13
                THROW 51014, 'Incomplete upgrade. Do not start the new API.', 1;
            COMMIT;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0 ROLLBACK;
                THROW;
            END CATCH;
            """;
    }

    // Foreign key declarations contain ON DELETE. They do not execute a DELETE during the upgrade.
    [GeneratedRegex(@"(?i)\b(?:DROP\s+(?:TABLE|COLUMN)|TRUNCATE|UPDATE|(?<!ON )DELETE|MERGE)\b")]
    private static partial Regex DestructiveDml();

    [GeneratedRegex(@"(?im)^[ \t]*GO[ \t]*\r?$")]
    private static partial Regex BatchBoundary();

    internal static async Task ApplyScriptAsync(LocalCatalog db, string script, CancellationToken ct)
    {
        await using var connection = await db.ConnectAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = script;
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "SELECT @@TRANCOUNT;";
        Require(await command.ExecuteScalarAsync(ct) is 0);
    }

    internal static async Task MigrateAsync(LocalCatalog catalog, string id, CancellationToken ct)
    {
        await using var db = catalog.Open();
        await db.GetService<IMigrator>().MigrateAsync(id, ct);
    }

    internal static async Task CheckHistoryAsync(LocalCatalog catalog, int originalCount, int expectedCount,
        CancellationToken ct)
    {
        await using var db = catalog.Open();
        var ids = db.Database.GetMigrations().Take(expectedCount).ToArray();
        var records = await db.GetService<IHistoryRepository>().GetAppliedMigrationsAsync(ct);
        Require(records.Count == expectedCount);
        for (var i = 0; i < expectedCount; i++)
        {
            Require(ids[i] == records[i].MigrationId);
            if (i < originalCount) Require(records[i].ProductVersion == (i == 0 ? "8.0.10" : "9.0.9"));
        }
    }
}
