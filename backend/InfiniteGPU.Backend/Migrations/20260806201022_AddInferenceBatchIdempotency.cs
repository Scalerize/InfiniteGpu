using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations
{
    /// <inheritdoc />
    public partial class AddInferenceBatchIdempotency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "BatchGroupId",
                table: "Subtasks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClientRequestId",
                table: "Subtasks",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ShardCount",
                table: "Subtasks",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ShardIndex",
                table: "Subtasks",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_BatchGroupId",
                table: "Subtasks",
                column: "BatchGroupId");

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_TaskId_ClientRequestId",
                table: "Subtasks",
                columns: new[] { "TaskId", "ClientRequestId" },
                unique: true,
                filter: "[ClientRequestId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Subtasks_BatchGroupId",
                table: "Subtasks");

            migrationBuilder.DropIndex(
                name: "IX_Subtasks_TaskId_ClientRequestId",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "BatchGroupId",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "ClientRequestId",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "ShardCount",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "ShardIndex",
                table: "Subtasks");
        }
    }
}
