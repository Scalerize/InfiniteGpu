using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations;

/// <inheritdoc />
public partial class _20270101150417_ToolConversations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "PreviousToolTaskId",
            table: "Tasks",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ToolContextJson",
            table: "Tasks",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ToolPolicyJson",
            table: "Tasks",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "ToolRootId",
            table: "Tasks",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "LatestTaskId",
            table: "StudioTurns",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Stopped",
            table: "StudioTurns",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "IX_Tasks_ToolRootId_CreatedAt_Id",
            table: "Tasks",
            columns: new[] { "ToolRootId", "CreatedAt", "Id" },
            filter: "[ToolRootId] IS NOT NULL")
            .Annotation("SqlServer:Include", new[] { "UserId", "ChargedUsd", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_StudioTurns_LatestTaskId",
            table: "StudioTurns",
            column: "LatestTaskId");

        migrationBuilder.AddForeignKey(
            name: "FK_StudioTurns_Tasks_LatestTaskId",
            table: "StudioTurns",
            column: "LatestTaskId",
            principalTable: "Tasks",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_StudioTurns_Tasks_LatestTaskId",
            table: "StudioTurns");

        migrationBuilder.DropIndex(
            name: "IX_Tasks_ToolRootId_CreatedAt_Id",
            table: "Tasks");

        migrationBuilder.DropIndex(
            name: "IX_StudioTurns_LatestTaskId",
            table: "StudioTurns");

        migrationBuilder.DropColumn(
            name: "PreviousToolTaskId",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "ToolContextJson",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "ToolPolicyJson",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "ToolRootId",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "LatestTaskId",
            table: "StudioTurns");

        migrationBuilder.DropColumn(
            name: "Stopped",
            table: "StudioTurns");
    }
}
