using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations
{
    /// <inheritdoc />
    public partial class EnableDistributedExecutionAndSettlements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Match the index predicates and the database collation exactly. Hold matching ranges
            // until the migration commits so that validation and index creation cannot race.
            migrationBuilder.Sql("""
                IF EXISTS (
                    SELECT [StripeId] FROM [dbo].[Payments] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [StripeId] IS NOT NULL AND [StripeId] <> N''
                    GROUP BY [StripeId] HAVING COUNT_BIG(*) > 1)
                    THROW 51001, 'Duplicate Payments.StripeId. Reconcile payment records before retrying.', 1;

                IF EXISTS (
                    SELECT [StripeTransferId] FROM [dbo].[Settlements] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [StripeTransferId] IS NOT NULL AND [StripeTransferId] <> N''
                    GROUP BY [StripeTransferId] HAVING COUNT_BIG(*) > 1)
                    THROW 51002, 'Duplicate Settlements.StripeTransferId. Reconcile payout records before retrying.', 1;

                IF EXISTS (
                    SELECT [SubtaskId] FROM [dbo].[ExecutionLeases] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [ReleasedAtUtc] IS NULL
                    GROUP BY [SubtaskId] HAVING COUNT_BIG(*) > 1)
                    THROW 51003, 'Multiple open leases on a subtask. Reconcile running jobs before retrying.', 1;

                IF EXISTS (
                    SELECT [ExecutionStageId], [BatchGroupId], [ShardIndex] FROM [dbo].[Subtasks] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [ExecutionStageId] IS NOT NULL AND [BatchGroupId] IS NOT NULL
                    GROUP BY [ExecutionStageId], [BatchGroupId], [ShardIndex] HAVING COUNT_BIG(*) > 1)
                    THROW 51004, 'Duplicate stage, batch and shard. Reconcile execution history before retrying.', 1;
                """);

            migrationBuilder.DropIndex(
                name: "IX_Subtasks_ExecutionStageId",
                table: "Subtasks");

            migrationBuilder.DropIndex(
                name: "IX_Payments_StripeId",
                table: "Payments");

            migrationBuilder.DropIndex(
                name: "IX_ExecutionLeases_SubtaskId",
                table: "ExecutionLeases");

            migrationBuilder.AddColumn<string>(
                name: "SubmissionSha256",
                table: "Tasks",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Cooperative",
                table: "Subtasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "PreferredDeviceId",
                table: "Subtasks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConnectedAccountId",
                table: "Settlements",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FundingTransferId",
                table: "Settlements",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReleasedAtUtc",
                table: "Settlements",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReservedAtUtc",
                table: "Settlements",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "RefundedAmount",
                table: "Payments",
                type: "decimal(18,6)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "CompilerLeaseId",
                table: "ExecutionPlans",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubmissionSha256",
                table: "ExecutionPlans",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "LanguageCacheBytes",
                table: "Devices",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "LanguageMemoryBytes",
                table: "Devices",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<double>(
                name: "MemoryBandwidthGBps",
                table: "Devices",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ProtocolVersion",
                table: "Devices",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "SupportsLanguage",
                table: "Devices",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_UserId_CreatedAt_Id",
                table: "Tasks",
                columns: new[] { "UserId", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SubtaskTimelineEvents_SubtaskId_CreatedAtUtc_Id",
                table: "SubtaskTimelineEvents",
                columns: new[] { "SubtaskId", "CreatedAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_BatchGroupId_ShardIndex_Status",
                table: "Subtasks",
                columns: new[] { "BatchGroupId", "ShardIndex", "Status" },
                filter: "[BatchGroupId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_ExecutionStageId_BatchGroupId_ShardIndex",
                table: "Subtasks",
                columns: new[] { "ExecutionStageId", "BatchGroupId", "ShardIndex" },
                unique: true,
                filter: "[ExecutionStageId] IS NOT NULL AND [BatchGroupId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_Status_CompletedAt",
                table: "Subtasks",
                columns: new[] { "Status", "CompletedAt" })
                .Annotation("SqlServer:Include", new[] { "CostUsd" });

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_Status_RequiresReassignment_CreatedAt_Id",
                table: "Subtasks",
                columns: new[] { "Status", "RequiresReassignment", "CreatedAt", "Id" },
                descending: new[] { false, true, false, false });

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_TaskId_CreatedAt_Id",
                table: "Subtasks",
                columns: new[] { "TaskId", "CreatedAt", "Id" })
                .Annotation("SqlServer:Include", new[] { "DurationSeconds", "Status" });

            // FundingTransferId is introduced above as nullable, with no default or historical values.
            migrationBuilder.CreateIndex(
                name: "IX_Settlements_FundingTransferId",
                table: "Settlements",
                column: "FundingTransferId",
                unique: true,
                filter: "[FundingTransferId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Settlements_StripeTransferId",
                table: "Settlements",
                column: "StripeTransferId",
                unique: true,
                filter: "[StripeTransferId] IS NOT NULL AND [StripeTransferId] <> N''");

            migrationBuilder.CreateIndex(
                name: "IX_Settlements_UserId_Status_CreatedAtUtc",
                table: "Settlements",
                columns: new[] { "UserId", "Status", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Payments_StripeId",
                table: "Payments",
                column: "StripeId",
                unique: true,
                filter: "[StripeId] IS NOT NULL AND [StripeId] <> N''");

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionLeases_ExpiresAtUtc",
                table: "ExecutionLeases",
                column: "ExpiresAtUtc",
                filter: "[ReleasedAtUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionLeases_SubtaskId",
                table: "ExecutionLeases",
                column: "SubtaskId",
                unique: true,
                filter: "[ReleasedAtUtc] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException(
                "A downgrade would erase payment, reservation and execution records. Apply a reviewed forward migration.");
    }
}
