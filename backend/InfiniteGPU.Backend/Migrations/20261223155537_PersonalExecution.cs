using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations
{
    /// <inheritdoc />
    public partial class PersonalExecution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PersonalOnly",
                table: "Devices",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "Personal",
                table: "Tasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Tasks_Personal",
                table: "Tasks",
                sql: "[Personal] = 0 OR ([PricingJson] IS NOT NULL AND [EstimatedCost] = 0 AND ([ChargedUsd] IS NULL OR [ChargedUsd] = 0) AND [BillingKeyId] IS NULL AND [FillBindingsViaApi] = 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Refusing a downgrade that would expose personal tasks to the public network.");
    }
}
