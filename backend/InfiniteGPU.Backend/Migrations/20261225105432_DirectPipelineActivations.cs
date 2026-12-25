using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations;

/// <inheritdoc />
public partial class _20261225105432_DirectPipelineActivations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ActivationOfferJson",
            table: "Subtasks",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "DirectActivationId",
            table: "Subtasks",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "PendingActivationId",
            table: "Subtasks",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Subtasks_PendingActivationId",
            table: "Subtasks",
            column: "PendingActivationId",
            filter: "[PendingActivationId] IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Refusing a downgrade that would discard pending transfers and recovery points.");
}
