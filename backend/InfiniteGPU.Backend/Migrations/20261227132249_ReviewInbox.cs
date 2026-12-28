using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations;

/// <inheritdoc />
public partial class _20261227132249_ReviewInbox : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ReviewRequests",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UserId = table.Column<string>(type: "nvarchar(450)", nullable: false),
                Kind = table.Column<int>(type: "int", nullable: false),
                TaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                RequestedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                ResolvedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ReviewRequests", x => x.Id);
                table.CheckConstraint("CK_ReviewRequests_Target", "([Kind] = 1 AND [TaskId] IS NULL) OR ([Kind] = 2 AND [TaskId] IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_ReviewRequests_AspNetUsers_UserId",
                    column: x => x.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ReviewRequests_RequestedAtUtc_Id",
            table: "ReviewRequests",
            columns: new[] { "RequestedAtUtc", "Id" },
            filter: "[ResolvedAtUtc] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_ReviewRequests_UserId_Kind_TaskId",
            table: "ReviewRequests",
            columns: new[] { "UserId", "Kind", "TaskId" },
            unique: true,
            filter: "[ResolvedAtUtc] IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Outstanding review and moderation requests prohibit a destructive downgrade.");
}
