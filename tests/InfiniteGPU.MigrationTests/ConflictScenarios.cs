using static InfiniteGPU.MigrationTests.MigrationChain;

namespace InfiniteGPU.MigrationTests;

internal static class ConflictScenarios
{
    internal static async Task RunAsync(string script, CancellationToken ct)
    {
        await RefuseAsync(51001, """
            INSERT dbo.Payments (Id, UserId, Amount, StripeId, Status)
            VALUES (NEWID(), N'legacy-provider', 50.00, N'pi_synthetic', 0);
            """, script, ct);
        await RefuseAsync(51002, """
            INSERT dbo.Settlements (Id, UserId, Amount, Status, BankAccountDetails, StripeTransferId)
            VALUES (NEWID(), N'legacy-requester', 50.00, 0, N'', N'po_synthetic');
            """, script, ct);
        await RefuseAsync(51003, """
            INSERT dbo.ExecutionLeases (Id, SubtaskId, DeviceId, ProviderUserId, AcquiredAtUtc, ExpiresAtUtc)
            SELECT NEWID(), SubtaskId, DeviceId, ProviderUserId, AcquiredAtUtc, ExpiresAtUtc
            FROM dbo.ExecutionLeases WHERE ReleasedAtUtc IS NULL;
            """, null, ct);
        await RefuseAsync(51004, """
            INSERT dbo.Subtasks (Id, TaskId, Status, Progress, Params, ExecutionSpecJson, CreatedAt, RequiresReassignment,
                                 BatchGroupId, ExecutionStageId, ShardCount, ShardIndex)
            SELECT NEWID(), TaskId, 0, 0, N'{}', N'{}', CreatedAt, 0, BatchGroupId, ExecutionStageId, ShardCount, ShardIndex
            FROM dbo.Subtasks WHERE ExecutionStageId IS NOT NULL;
            """, null, ct);
        await UnknownHistoryAsync(script, ct);
    }

    private static async Task UnknownHistoryAsync(string script, CancellationToken ct)
    {
        await using var catalog = new LocalCatalog();
        await catalog.CreateAsync(ct);
        await MigrateAsync(catalog, Deployed, ct);
        await using (var connection = await catalog.ConnectAsync(ct))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT dbo.__EFMigrationsHistory (MigrationId, ProductVersion)
                VALUES (N'20260701000000_Unexpected', N'9.0.9');
                """;
            Require(await command.ExecuteNonQueryAsync(ct) == 1);
        }

        var before = await DataSnapshot.ReadAsync(catalog, ct);
        var indexes = await ReadIndexesAsync(catalog, ct);
        try
        {
            await ApplyScriptAsync(catalog, script, ct);
            throw new InvalidOperationException("Accepted divergent migration history.");
        }
        catch (SqlException ex) when (ex.Number == 51013) { }
        before.Validate(await DataSnapshot.ReadAsync(catalog, ct), exact: true);
        Require(indexes == await ReadIndexesAsync(catalog, ct));
        await using var db = catalog.Open();
        var history = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        Require(history.Length == 10 && history[^1] == "20260701000000_Unexpected");
        Console.WriteLine("OK 51013 blocked a divergent deployment history.");
    }

    private static async Task RefuseAsync(int expected, string fixture, string? script, CancellationToken ct)
    {
        var august = expected is 51003 or 51004;
        var count = august ? 12 : 9;
        await using var catalog = new LocalCatalog();
        await catalog.CreateAsync(ct);
        await MigrateAsync(catalog, august ? August : Deployed, ct);
        await new Seed().LoadAsync(catalog, august, ct);
        await using (var connection = await catalog.ConnectAsync(ct))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = fixture;
            Require(await command.ExecuteNonQueryAsync(ct) == 1);
        }

        var before = await DataSnapshot.ReadAsync(catalog, ct);
        var indexes = await ReadIndexesAsync(catalog, ct);
        try
        {
            if (script is null) await MigrateAsync(catalog, Release, ct);
            else await ApplyScriptAsync(catalog, script, ct);
            throw new InvalidOperationException($"Expected a migration refusal with code {expected}.");
        }
        catch (SqlException ex) when (ex.Number == expected) { }

        before.Validate(await DataSnapshot.ReadAsync(catalog, ct), exact: true);
        Require(indexes == await ReadIndexesAsync(catalog, ct));
        await CheckHistoryAsync(catalog, count, count, ct);
        Console.WriteLine($"OK {expected} blocked the upgrade, preserving data, indexes and EF history including duplicates.");
    }

    private static async Task<string> ReadIndexesAsync(LocalCatalog catalog, CancellationToken ct)
    {
        await using var connection = await catalog.ConnectAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (
                SELECT t.name AS [table], ix.name AS [index], ix.is_unique, ix.filter_definition, ix.is_disabled,
                    col.name AS [column], ic.key_ordinal, ic.is_descending_key, ic.is_included_column
                FROM sys.tables AS t
                JOIN sys.indexes AS ix ON ix.object_id = t.object_id
                JOIN sys.index_columns AS ic ON ic.object_id = t.object_id AND ic.index_id = ix.index_id
                JOIN sys.columns AS col ON col.object_id = t.object_id AND col.column_id = ic.column_id
                WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.is_ms_shipped = 0
                ORDER BY t.name, ix.name, ic.index_column_id FOR JSON PATH, INCLUDE_NULL_VALUES
            );
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        Require(await reader.ReadAsync(ct));
        var indexes = reader.GetString(0);
        Require(indexes.Contains("IX_Payments_StripeId", StringComparison.Ordinal));
        Require(!await reader.ReadAsync(ct));
        return indexes;
    }
}
