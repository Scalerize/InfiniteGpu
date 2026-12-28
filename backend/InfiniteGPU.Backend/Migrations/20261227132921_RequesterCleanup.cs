using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations;

/// <inheritdoc />
public partial class _20261227132921_RequesterCleanup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "ApprovedAtUtc",
            table: "ReviewRequests",
            type: "datetime2",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "DrainStartedAtUtc",
            table: "ReviewRequests",
            type: "datetime2",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "NextAttemptUtc",
            table: "ReviewRequests",
            type: "datetime2",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_ReviewRequests_NextAttemptUtc_Id",
            table: "ReviewRequests",
            columns: new[] { "NextAttemptUtc", "Id" },
            filter: "[ResolvedAtUtc] IS NULL AND [ApprovedAtUtc] IS NOT NULL AND [Kind] = 1");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Account closure approvals and cleanup leases prohibit a destructive downgrade.");
}
