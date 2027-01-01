using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace InfiniteGPU.MigrationTests;

internal static partial class MigrationChain
{
    internal const string Deployed = "20260531152120_ChangeDeviceIdentifierUniqueIndex";
    internal const string August = "20260806202713_AddExecutionPlansAndLeases";
    internal const string Previous = "20261221173639_EnableDistributedExecutionAndSettlements";
    internal const string Templates = "20261222094434_UsefulWorkAndRequestTemplates";
    internal const string Newsletter = "20261222133602_NewsletterRegistrations";
    internal const string Acquisition = "20261223093557_AcquisitionAttribution";
    internal const string Personal = "20261223155537_PersonalExecution";
    internal const string Decoder = "20261224220354_CooperativeMediaDecoder";
    internal const string Studio = "20261225201726_StudioConversations";
    internal const string Regions = "20261227101649_RegionSessions";
    internal const string Review = "20261227132249_ReviewInbox";
    internal const string Cleanup = "20261227132921_RequesterCleanup";
    internal const string Budget = "20261227183217_RegionOperationBudget";
    internal const string Registration = "20261228085731_RegistrationChallenges";
    internal const string Release = "20270101150417_ToolConversations";
    internal const string Direct = "20261225105432_DirectPipelineActivations";
    internal const string Mixed = "20261225192049_MixedExecution";
    internal const int ReleaseCount = 27;

    internal static async Task<string> ReviewedScriptAsync()
    {
        await using var offline = new AppDbContextDesignFactory().CreateDbContext([]);
        Require(offline.Database.IsSqlServer() && string.IsNullOrEmpty(offline.Database.GetConnectionString()));
        Require(!offline.Database.HasPendingModelChanges());
        var assembly = offline.GetService<IMigrationsAssembly>();
        var ids = assembly.Migrations.Keys.ToArray();
        Require(ids.Length == ReleaseCount && ids[8] == Deployed && ids[11] == August &&
            ids[12] == Previous && ids[13] == Templates && ids[14] == Newsletter && ids[15] == Acquisition &&
            ids[16] == Personal && ids[17] == Decoder && ids[18] == Direct && ids[19] == Mixed &&
            ids[20] == Studio && ids[21] == Regions && ids[22] == Review && ids[23] == Cleanup &&
            ids[24] == Budget && ids[25] == Registration && ids[26] == Release);
        var allChanges = ids.Skip(9).Select(id =>
            assembly.CreateMigration(assembly.Migrations[id], offline.Database.ProviderName!)).ToArray();
        Require(allChanges[^1].UpOperations is [
            AddColumnOperation { Table: "Tasks", Name: "PreviousToolTaskId", IsNullable: true },
            AddColumnOperation { Table: "Tasks", Name: "ToolContextJson", IsNullable: true },
            AddColumnOperation { Table: "Tasks", Name: "ToolPolicyJson", IsNullable: true },
            AddColumnOperation { Table: "Tasks", Name: "ToolRootId", IsNullable: true },
            AddColumnOperation { Table: "StudioTurns", Name: "LatestTaskId", IsNullable: true },
            AddColumnOperation { Table: "StudioTurns", Name: "Stopped", DefaultValue: false },
            CreateIndexOperation { Table: "Tasks", Columns: ["ToolRootId", "CreatedAt", "Id"], Filter: "[ToolRootId] IS NOT NULL" },
            CreateIndexOperation { Table: "StudioTurns", Columns: ["LatestTaskId"] },
            AddForeignKeyOperation { Table: "StudioTurns", PrincipalTable: "Tasks", Columns: ["LatestTaskId"],
                OnDelete: ReferentialAction.Restrict } ]);
        Require(allChanges[^2].UpOperations is [
            CreateTableOperation { Name: "RegistrationChallenges", PrimaryKey.Columns: ["AddressHash"], Columns: [
                { Name: "AddressHash", ColumnType: "binary(32)", IsNullable: false },
                { Name: "Id", ColumnType: "uniqueidentifier", IsNullable: false },
                { Name: "ProtectedCode", ColumnType: "varbinary(512)", MaxLength: 512, IsNullable: false },
                { Name: "AttemptsLeft", ColumnType: "int", IsNullable: false },
                { Name: "ResendUtc", ColumnType: "datetime2", IsNullable: false },
                { Name: "ExpiresUtc", ColumnType: "datetime2", IsNullable: false }] },
            CreateIndexOperation { Table: "RegistrationChallenges", Name: "IX_RegistrationChallenges_ExpiresUtc",
                Columns: ["ExpiresUtc"], IsUnique: false } ]);
        Require(allChanges[^2].DownOperations is [DropTableOperation { Name: "RegistrationChallenges" }]);
        Require(allChanges[^3].UpOperations is [
            AddColumnOperation { Table: "RegionSessions", Name: "RemainingOperations", IsNullable: false, DefaultValue: 0 } ]);
        Require(allChanges[^4].UpOperations is [
            AddColumnOperation { Table: "ReviewRequests", Name: "ApprovedAtUtc", IsNullable: true },
            AddColumnOperation { Table: "ReviewRequests", Name: "DrainStartedAtUtc", IsNullable: true },
            AddColumnOperation { Table: "ReviewRequests", Name: "NextAttemptUtc", IsNullable: true },
            CreateIndexOperation { Table: "ReviewRequests", Columns: ["NextAttemptUtc", "Id"],
                Filter: "[ResolvedAtUtc] IS NULL AND [ApprovedAtUtc] IS NOT NULL AND [Kind] = 1" } ]);
        Require(allChanges[^5].UpOperations is [
            CreateTableOperation { Name: "ReviewRequests" },
            CreateIndexOperation { Columns: ["RequestedAtUtc", "Id"], Filter: "[ResolvedAtUtc] IS NULL" },
            CreateIndexOperation { Columns: ["UserId", "Kind", "TaskId"], IsUnique: true, Filter: "[ResolvedAtUtc] IS NULL" } ]);
        Require(allChanges[^6].UpOperations is [
            AddColumnOperation { Table: "Tasks", Name: "RegionExpiresAtUtc", IsNullable: true },
            AddColumnOperation { Table: "Tasks", Name: "RegionMaxOutputBytes", IsNullable: true },
            CreateTableOperation { Name: "RegionSessions" },
            CreateIndexOperation { Columns: ["ExpiresAtUtc", "Id"] },
            CreateIndexOperation { Columns: ["LastTaskId"], IsUnique: true },
            CreateIndexOperation { Columns: ["UserId", "ExpiresAtUtc"] } ]);
        var changes = allChanges[..^6];
        Require(changes[^1].UpOperations is [
            AddColumnOperation { Table: "RequestTemplates", Name: "Kind", DefaultValue: 0 },
            CreateTableOperation { Name: "StudioConversations" }, CreateTableOperation { Name: "StudioTurns" },
            CreateIndexOperation, CreateIndexOperation, CreateIndexOperation ]);
        var mixed = changes[^2];
        Require(mixed.UpOperations is [
            DropCheckConstraintOperation { Table: "Tasks", Name: "CK_Tasks_Personal" },
            AddColumnOperation { Table: "Tasks", Name: "Mixed", DefaultValue: false },
            AddCheckConstraintOperation { Table: "Tasks", Name: "CK_Tasks_Personal" }]);
        var upgrade = changes[^9];
        var templates = changes[^8];
        var newsletter = changes[^7];
        var acquisition = changes[^6];
        var personal = changes[^5];
        Require(changes[^3].UpOperations is [
            AddColumnOperation { Table: "Subtasks", Name: "ActivationOfferJson", ColumnType: "nvarchar(max)", IsNullable: true },
            AddColumnOperation { Table: "Subtasks", Name: "DirectActivationId", ColumnType: "uniqueidentifier", IsNullable: true },
            AddColumnOperation { Table: "Subtasks", Name: "PendingActivationId", ColumnType: "uniqueidentifier", IsNullable: true },
            CreateIndexOperation { Table: "Subtasks", Columns: ["PendingActivationId"], Filter: "[PendingActivationId] IS NOT NULL" }]);
        Require(changes[^4].UpOperations is [
            AddColumnOperation { Table: "ExecutionPlans", Name: "MediaDecoderJson", ColumnType: "nvarchar(max)",
                IsNullable: true, DefaultValue: null, DefaultValueSql: null, ComputedColumnSql: null }]);
        Require(personal.UpOperations is [
            AddColumnOperation { Table: "Devices", Name: "PersonalOnly", DefaultValue: false, IsNullable: false },
            AddColumnOperation { Table: "Tasks", Name: "Personal", DefaultValue: false, IsNullable: false },
            AddCheckConstraintOperation { Table: "Tasks", Name: "CK_Tasks_Personal" }]);
        foreach (var migration in allChanges)
            foreach (var operation in migration.UpOperations)
                Require(operation is AddColumnOperation or CreateTableOperation or CreateIndexOperation or
                    AddForeignKeyOperation or DropIndexOperation or SqlOperation { SuppressTransaction: false } ||
                    migration == mixed && operation is AddCheckConstraintOperation or DropCheckConstraintOperation ||
                    migration == personal && operation is AddCheckConstraintOperation ||
                    migration == templates && operation is AlterColumnOperation
                    { ColumnType: "decimal(28,12)", OldColumn.ColumnType: "decimal(18,6)" or "decimal(18,2)" });

        Require(templates.UpOperations.OfType<AlterColumnOperation>().Count() == 5);
        Require(upgrade.UpOperations[0] is SqlOperation);
        Require(upgrade.UpOperations.OfType<AddColumnOperation>().Count() == 15);
        Require(upgrade.UpOperations.OfType<CreateIndexOperation>().Count() == 13);
        Require(upgrade.UpOperations.OfType<DropIndexOperation>().Count() == 3);
        Require(newsletter.UpOperations.Count == 3);
        var registrations = newsletter.UpOperations.OfType<CreateTableOperation>().Single();
        Require(registrations.Name == "NewsletterRegistrations" && registrations.PrimaryKey?.Columns is ["UserId"]);
        Require(registrations.ForeignKeys.Single() is
            { PrincipalTable: "AspNetUsers", Columns: ["UserId"], PrincipalColumns: ["Id"], OnDelete: ReferentialAction.Cascade });
        Require(registrations.Columns.Select(c => c.Name).Order().SequenceEqual(new[]
            { "Attempts", "ConsentUtc", "CreatedUtc", "InitialContactId", "LeaseId", "NextAttemptUtc", "SucceededUtc", "UserId" }));
        var indexes = newsletter.UpOperations.OfType<CreateIndexOperation>().ToArray();
        Require(indexes.Length == 2 && indexes.All(i => i.Table == registrations.Name));
        Require(indexes.Any(i => i is { IsUnique: true, Columns: ["InitialContactId"], Filter: "[InitialContactId] IS NOT NULL" }));
        Require(indexes.Any(i => i is { Columns: ["NextAttemptUtc", "UserId"], Filter: "[NextAttemptUtc] IS NOT NULL" } &&
            i["SqlServer:Include"] is string[] fields && fields.SequenceEqual(["Attempts", "ConsentUtc", "InitialContactId"])));
        var attribution = acquisition.UpOperations.OfType<CreateTableOperation>().ToArray();
        Require(attribution.Select(t => t.Name).Order().SequenceEqual(
            ["AcquisitionEvent", "AcquisitionSession", "AcquisitionTouchpoint"]));
        Require(attribution.All(t => t.ForeignKeys.Single().OnDelete == ReferentialAction.Cascade));
        var unique = acquisition.UpOperations.OfType<CreateIndexOperation>().Where(i => i.IsUnique).ToArray();
        Require(unique.Length == 4 && unique.Any(i => i.Columns is ["SessionId", "Name"]) &&
            unique.Any(i => i.Columns is ["BrowserHash"]) &&
            unique.Any(i => i is { Columns: ["CodeHash"], Filter: "[CodeHash] IS NOT NULL" }) &&
            unique.Any(i => i is { Columns: ["UserId"], Filter: "[UserId] IS NOT NULL" }));
        var migrator = offline.GetService<IMigrator>();
        var script = migrator.GenerateScript(Deployed, Release, MigrationsSqlGenerationOptions.Idempotent);
        Require(!DestructiveDml().IsMatch(script));
        Require(script.Contains("THROW 51001") && script.Contains("THROW 51004"));
        foreach (var (from, to) in new[]
            { (Budget, Cleanup), (Cleanup, Review), (Review, Regions), (Regions, Studio), (Studio, Mixed), (Direct, Decoder), (Decoder, Personal), (Personal, Acquisition), (Acquisition, Newsletter), (Newsletter, Templates), (Templates, August) })
        {
            try
            {
                migrator.GenerateScript(from, to);
                throw new InvalidOperationException("Destructive downgrade was generated.");
            }
            catch (NotSupportedException ex) when (ex.Message.Contains("downgrade", StringComparison.Ordinal)) { }
        }

        Console.WriteLine("OK offline model, reviewed upgrade and downgrade operations and zero pending model changes.");
        // Execute separate DDL batches within a single SQL command. Even a client that continues
        // after errors cannot run a later batch after a guard fails. Only EF-generated text is used.
        var commands = BatchBoundary().Split(script).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        Require(commands.Length == allChanges.Length);
        var sql = string.Join("\n", commands.Select(s => $"EXEC sys.sp_executesql N'{s.Trim().Replace("'", "''")}';"));
        var known = string.Join(",\n", ids.Select((id, i) => $"({i + 1}, N'{id.Replace("'", "''")}')"));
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
            IF @applied NOT BETWEEN 9 AND {ReleaseCount} OR EXISTS (
                SELECT [MigrationId] FROM [dbo].[__EFMigrationsHistory]
                EXCEPT SELECT [MigrationId] FROM @steps WHERE [Ordinal] <= @applied)
                THROW 51013, 'Unexpected migration history. Check the target and reconcile the schema first.', 1;
            {sql}
            IF XACT_STATE() <> 1 OR @@TRANCOUNT <> 1 OR (SELECT COUNT(*) FROM [dbo].[__EFMigrationsHistory]) <> {ReleaseCount}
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
