using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations;

/// <inheritdoc />
public partial class _20261227101649_RegionSessions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "RegionExpiresAtUtc",
            table: "Tasks",
            type: "datetime2",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "RegionMaxOutputBytes",
            table: "Tasks",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "RegionSessions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UserId = table.Column<string>(type: "nvarchar(450)", nullable: false),
                Target = table.Column<int>(type: "int", nullable: false),
                ScopeSha256 = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                UnitPrice = table.Column<string>(type: "nvarchar(max)", nullable: false),
                MaxCalls = table.Column<int>(type: "int", nullable: false),
                Sequence = table.Column<int>(type: "int", nullable: false),
                RemainingBytes = table.Column<long>(type: "bigint", nullable: false),
                ReservedUsd = table.Column<decimal>(type: "decimal(28,12)", precision: 28, scale: 12, nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                ClosedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                LastTaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RegionSessions", x => x.Id);
                table.ForeignKey(
                    name: "FK_RegionSessions_AspNetUsers_UserId",
                    column: x => x.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RegionSessions_ExpiresAtUtc_Id",
            table: "RegionSessions",
            columns: new[] { "ExpiresAtUtc", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_RegionSessions_LastTaskId",
            table: "RegionSessions",
            column: "LastTaskId",
            unique: true,
            filter: "[LastTaskId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_RegionSessions_UserId_ExpiresAtUtc",
            table: "RegionSessions",
            columns: new[] { "UserId", "ExpiresAtUtc" })
            .Annotation("SqlServer:Include", new[] { "ReservedUsd", "ClosedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Region reservations prohibit a destructive downgrade.");
}
