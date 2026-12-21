using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations
{
    /// <inheritdoc />
    public partial class AddExecutionPlansAndLeases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ExecutionStageId",
                table: "Subtasks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ExecutionLeases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SubtaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProviderUserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    AcquiredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ReleasedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExecutionLeases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExecutionLeases_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ExecutionLeases_Subtasks_SubtaskId",
                        column: x => x.SubtaskId,
                        principalTable: "Subtasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ExecutionPlans",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    SourceModelSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MicroBatchCount = table.Column<int>(type: "int", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExecutionPlans", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExecutionPlans_Tasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "Tasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ExecutionStages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExecutionPlanId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Index = table.Column<int>(type: "int", nullable: false),
                    TopologyLevel = table.Column<int>(type: "int", nullable: false),
                    ModelBlobUri = table.Column<string>(type: "nvarchar(2048)", maxLength: 2048, nullable: false),
                    ModelSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ModelSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    EstimatedPeakMemoryBytes = table.Column<long>(type: "bigint", nullable: false),
                    InputNamesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    OutputNamesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    PredecessorIndicesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    IsTerminal = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExecutionStages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExecutionStages_ExecutionPlans_ExecutionPlanId",
                        column: x => x.ExecutionPlanId,
                        principalTable: "ExecutionPlans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_ExecutionStageId",
                table: "Subtasks",
                column: "ExecutionStageId");

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionLeases_DeviceId_ExpiresAtUtc",
                table: "ExecutionLeases",
                columns: new[] { "DeviceId", "ExpiresAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionLeases_SubtaskId",
                table: "ExecutionLeases",
                column: "SubtaskId",
                filter: "[ReleasedAtUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionPlans_TaskId",
                table: "ExecutionPlans",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionStages_ExecutionPlanId_Index",
                table: "ExecutionStages",
                columns: new[] { "ExecutionPlanId", "Index" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Subtasks_ExecutionStages_ExecutionStageId",
                table: "Subtasks",
                column: "ExecutionStageId",
                principalTable: "ExecutionStages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Subtasks_ExecutionStages_ExecutionStageId",
                table: "Subtasks");

            migrationBuilder.DropTable(
                name: "ExecutionLeases");

            migrationBuilder.DropTable(
                name: "ExecutionStages");

            migrationBuilder.DropTable(
                name: "ExecutionPlans");

            migrationBuilder.DropIndex(
                name: "IX_Subtasks_ExecutionStageId",
                table: "Subtasks");

            migrationBuilder.DropColumn(
                name: "ExecutionStageId",
                table: "Subtasks");
        }
    }
}
