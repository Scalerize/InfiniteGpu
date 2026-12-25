using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations;

/// <inheritdoc />
public partial class _20261225201726_StudioConversations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Kind",
            table: "RequestTemplates",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.CreateTable(
            name: "StudioConversations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                TemplateId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Version = table.Column<int>(type: "int", nullable: false),
                Title = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                Archived = table.Column<bool>(type: "bit", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StudioConversations", x => x.Id);
                table.ForeignKey(
                    name: "FK_StudioConversations_RequestTemplates_TemplateId",
                    column: x => x.TemplateId,
                    principalTable: "RequestTemplates",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "StudioTurns",
            columns: table => new
            {
                ConversationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                RequestId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                TaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Position = table.Column<int>(type: "int", nullable: false),
                InputsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Artifacts = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Digest = table.Column<string>(type: "nvarchar(max)", nullable: false),
                ContextTrimmed = table.Column<bool>(type: "bit", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StudioTurns", x => new { x.ConversationId, x.RequestId });
                table.ForeignKey(
                    name: "FK_StudioTurns_StudioConversations_ConversationId",
                    column: x => x.ConversationId,
                    principalTable: "StudioConversations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_StudioTurns_Tasks_TaskId",
                    column: x => x.TaskId,
                    principalTable: "Tasks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_StudioConversations_TemplateId_Archived_UpdatedAtUtc",
            table: "StudioConversations",
            columns: new[] { "TemplateId", "Archived", "UpdatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_StudioTurns_ConversationId_Position",
            table: "StudioTurns",
            columns: new[] { "ConversationId", "Position" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_StudioTurns_TaskId",
            table: "StudioTurns",
            column: "TaskId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Refusing a downgrade that would discard Studio conversations.");
}
