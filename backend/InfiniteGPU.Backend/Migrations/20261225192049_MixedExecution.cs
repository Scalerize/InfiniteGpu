using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations;

/// <inheritdoc />
public partial class _20261225192049_MixedExecution : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_Tasks_Personal",
            table: "Tasks");

        migrationBuilder.AddColumn<bool>(
            name: "Mixed",
            table: "Tasks",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddCheckConstraint(
            name: "CK_Tasks_Personal",
            table: "Tasks",
            sql: "([Mixed] = 0 OR ([Personal] = 0 AND [PricingJson] IS NOT NULL)) AND ([Personal] = 0 OR ([PricingJson] IS NOT NULL AND [EstimatedCost] = 0 AND ([ChargedUsd] IS NULL OR [ChargedUsd] = 0) AND ([BillingKeyId] IS NULL OR [TemplateId] IS NOT NULL) AND [FillBindingsViaApi] = 0))");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_Tasks_Personal",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "Mixed",
            table: "Tasks");

        migrationBuilder.AddCheckConstraint(
            name: "CK_Tasks_Personal",
            table: "Tasks",
            sql: "[Personal] = 0 OR ([PricingJson] IS NOT NULL AND [EstimatedCost] = 0 AND ([ChargedUsd] IS NULL OR [ChargedUsd] = 0) AND [BillingKeyId] IS NULL AND [FillBindingsViaApi] = 0)");
    }
}
