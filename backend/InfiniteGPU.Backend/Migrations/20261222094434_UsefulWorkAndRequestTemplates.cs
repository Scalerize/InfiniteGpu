using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations
{
    /// <inheritdoc />
    public partial class UsefulWorkAndRequestTemplates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Subtasks_ExecutionStageId_BatchGroupId_ShardIndex",
                table: "Subtasks");

            migrationBuilder.DropIndex(
                name: "IX_Subtasks_TaskId_ClientRequestId",
                table: "Subtasks");

            migrationBuilder.AlterColumn<decimal>(
                name: "Amount",
                table: "Withdrawals",
                type: "decimal(28,12)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,6)");

            migrationBuilder.AlterColumn<decimal>(
                name: "EstimatedCost",
                table: "Tasks",
                type: "decimal(28,12)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AddColumn<Guid>(
                name: "BillingKeyId",
                table: "Tasks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ChargedUsd",
                table: "Tasks",
                type: "decimal(28,12)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PricingJson",
                table: "Tasks",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReferenceHourly",
                table: "Tasks",
                type: "decimal(28,12)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "ReplayKey",
                table: "Tasks",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestHash",
                table: "Tasks",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Synthetic",
                table: "Tasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "TemplateId",
                table: "Tasks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TemplateVersion",
                table: "Tasks",
                type: "int",
                nullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "CostUsd",
                table: "Subtasks",
                type: "decimal(28,12)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,6)",
                oldNullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MeterJson",
                table: "Subtasks",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Pipeline",
                table: "Subtasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "PreviousDeviceId",
                table: "Subtasks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PriorAttempts",
                table: "Subtasks",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ReceiptJson",
                table: "Subtasks",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplacedById",
                table: "Subtasks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "Amount",
                table: "Earnings",
                type: "decimal(28,12)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,6)");

            migrationBuilder.AddColumn<decimal>(
                name: "MinimumGrossHourly",
                table: "Devices",
                type: "decimal(18,6)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "PipelineRuntime",
                table: "Devices",
                type: "nvarchar(48)",
                maxLength: 48,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SupportsPipelines",
                table: "Devices",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<decimal>(
                name: "Balance",
                table: "AspNetUsers",
                type: "decimal(28,12)",
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,6)",
                oldDefaultValue: 0m);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExpiresAtUtc",
                table: "ApiKeys",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "MonthlyLimitUsd",
                table: "ApiKeys",
                type: "decimal(28,12)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RotatedFromId",
                table: "ApiKeys",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Synthetic",
                table: "ApiKeys",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "TemplatesOnly",
                table: "ApiKeys",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "RequestTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ApiKeyId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    State = table.Column<int>(type: "int", nullable: false),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    PublishedVersion = table.Column<int>(type: "int", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LegacyTaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RequestTemplates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RequestTemplates_ApiKeys_ApiKeyId",
                        column: x => x.ApiKeyId,
                        principalTable: "ApiKeys",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RequestTemplates_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaskItems",
                columns: table => new
                {
                    TaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    PublicId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ResultSubtaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RequestId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    LegacyTemplateId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    InputHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskItems", x => new { x.TaskId, x.Position });
                    table.ForeignKey(
                        name: "FK_TaskItems_Tasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "Tasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TemplateUploads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TemplateId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    ApiKeyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Field = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Artifact = table.Column<string>(type: "nvarchar(2048)", maxLength: 2048, nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    TaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TemplateUploads", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TemplateVersions",
                columns: table => new
                {
                    TemplateId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DefinitionJson = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TemplateVersions", x => new { x.TemplateId, x.Version });
                    table.ForeignKey(
                        name: "FK_TemplateVersions_RequestTemplates_TemplateId",
                        column: x => x.TemplateId,
                        principalTable: "RequestTemplates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_BillingKeyId_CreatedAt",
                table: "Tasks",
                columns: new[] { "BillingKeyId", "CreatedAt" },
                filter: "[BillingKeyId] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "Status", "EstimatedCost", "ChargedUsd", "TemplateId" });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_ReplayKey",
                table: "Tasks",
                column: "ReplayKey",
                unique: true,
                filter: "[ReplayKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_UserId_Status",
                table: "Tasks",
                columns: new[] { "UserId", "Status" })
                .Annotation("SqlServer:Include", new[] { "EstimatedCost" });

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_ExecutionStageId_BatchGroupId_ShardIndex",
                table: "Subtasks",
                columns: new[] { "ExecutionStageId", "BatchGroupId", "ShardIndex" },
                unique: true,
                filter: "[ExecutionStageId] IS NOT NULL AND [BatchGroupId] IS NOT NULL AND [ReplacedById] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Subtasks_TaskId_ClientRequestId",
                table: "Subtasks",
                columns: new[] { "TaskId", "ClientRequestId" },
                unique: true,
                filter: "[ClientRequestId] IS NOT NULL AND [ReplacedById] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RequestTemplates_ApiKeyId_State",
                table: "RequestTemplates",
                columns: new[] { "ApiKeyId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_RequestTemplates_UserId_UpdatedAtUtc_Id",
                table: "RequestTemplates",
                columns: new[] { "UserId", "UpdatedAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskItems_LegacyTemplateId_RequestId",
                table: "TaskItems",
                columns: new[] { "LegacyTemplateId", "RequestId" },
                unique: true,
                filter: "[LegacyTemplateId] IS NOT NULL AND [RequestId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TaskItems_PublicId",
                table: "TaskItems",
                column: "PublicId",
                unique: true,
                filter: "[PublicId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TaskItems_ResultSubtaskId",
                table: "TaskItems",
                column: "ResultSubtaskId",
                filter: "[ResultSubtaskId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TemplateUploads_TaskId_ExpiresUtc",
                table: "TemplateUploads",
                columns: new[] { "TaskId", "ExpiresUtc" });
            migrationBuilder.CreateIndex(
                name: "IX_ExecutionLeases_SubtaskId_AcquiredAtUtc_ReleasedAtUtc_Id",
                table: "ExecutionLeases",
                columns: new[] { "SubtaskId", "AcquiredAtUtc", "ReleasedAtUtc", "Id" },
                descending: new[] { false, true, true, true },
                filter: "[ReleasedAtUtc] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "DeviceId", "ProviderUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_ApiKeys_UserId_CreatedAtUtc_Id",
                table: "ApiKeys",
                columns: new[] { "UserId", "CreatedAtUtc", "Id" },
                descending: new[] { false, true, false });

            migrationBuilder.CreateIndex(
                name: "IX_ApiKeys_RotatedFromId",
                table: "ApiKeys",
                column: "RotatedFromId",
                filter: "[RotatedFromId] IS NOT NULL AND [IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_TemplateId_UserId_CreatedAt_Id",
                table: "Tasks",
                columns: new[] { "TemplateId", "UserId", "CreatedAt", "Id" },
                filter: "[TemplateId] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "Status", "BillingKeyId" });

            migrationBuilder.CreateIndex(
                name: "IX_Withdrawals_RequestorUserId_Status_SettledAtUtc",
                table: "Withdrawals",
                columns: new[] { "RequestorUserId", "Status", "SettledAtUtc" })
                .Annotation("SqlServer:Include", new[] { "Amount" });

            // Keep the legacy IDs valid for existing clients. Ambiguous credentials retain only the
            // original endpoint's rights until the owner explicitly selects a key.
            migrationBuilder.Sql("""
                INSERT INTO [RequestTemplates]
                    ([Id],[UserId],[Name],[ApiKeyId],[State],[Revision],[PublishedVersion],[UpdatedAtUtc],[LegacyTaskId])
                SELECT t.[Id],t.[UserId],LEFT(COALESCE(NULLIF(t.[Name],''),N'ONNX inference'),128),
                       CASE WHEN keysForUser.n=1 THEN keysForUser.k END,
                       CASE WHEN t.[Status]=4 THEN 2 ELSE 1 END,1,1,COALESCE(t.[UpdatedAt], t.[CreatedAt]),t.[Id]
                FROM [Tasks] t
                OUTER APPLY (SELECT COUNT(*) n,MIN([Id]) k FROM [ApiKeys] k
                    WHERE k.[UserId]=t.[UserId] AND k.[IsActive]=1) keysForUser
                WHERE t.[FillBindingsViaApi]=1 AND t.[Type]=1 AND t.[OnnxModelBlobUri] IS NOT NULL;

                INSERT INTO [TemplateVersions] ([TemplateId],[Version],[CreatedAtUtc],[DefinitionJson])
                SELECT t.[Id],1,t.[CreatedAt],
                    (SELECT N'onnx' [source], t.[OnnxModelBlobUri] [model],
                        JSON_QUERY((SELECT i.[TensorName] [name],
                             CASE i.[PayloadType] WHEN 2 THEN 'binary' WHEN 1 THEN 'text' ELSE 'json' END [kind]
                             FROM [TaskInferenceBindings] i WHERE i.[TaskId]=t.[Id] ORDER BY i.[TensorName] FOR JSON PATH)) [inputs],
                        JSON_QUERY((SELECT o.[TensorName] [name],o.[FileFormat] [format],
                             CASE o.[PayloadType] WHEN 2 THEN 'binary' WHEN 1 THEN 'text' ELSE 'json' END [kind]
                             FROM [TaskOutputBindings] o WHERE o.[TaskId]=t.[Id] ORDER BY o.[TensorName] FOR JSON PATH)) [outputs],
                        JSON_QUERY((SELECT t.[RequiredRamBytes] [ramBytes],t.[RequiredVideoMemoryBytes] [videoMemoryBytes],
                            t.[RequiredDiskBytes] [diskBytes],t.[RequiresGpu] [requiresGpu],t.[RequiresNpu] [requiresNpu],
                            t.[RequiredComputeTops] [minimumComputeTops],t.[RequiredNetworkMbps] [minimumNetworkMbps],
                            t.[ResourceSafetyFactor] [safetyFactor] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) [resources]
                        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
                FROM [Tasks] t INNER JOIN [RequestTemplates] r ON t.[Id]=r.[LegacyTaskId];
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Refusing a destructive downgrade of settled amounts, API access and run history.");
    }
}
