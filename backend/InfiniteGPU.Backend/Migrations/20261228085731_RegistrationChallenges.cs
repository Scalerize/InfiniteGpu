using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations;

/// <inheritdoc />
public partial class _20261228085731_RegistrationChallenges : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "RegistrationChallenges",
            columns: table => new
            {
                AddressHash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ProtectedCode = table.Column<byte[]>(type: "varbinary(512)", maxLength: 512, nullable: false),
                AttemptsLeft = table.Column<int>(type: "int", nullable: false),
                ResendUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                ExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RegistrationChallenges", x => x.AddressHash);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RegistrationChallenges_ExpiresUtc",
            table: "RegistrationChallenges",
            column: "ExpiresUtc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "RegistrationChallenges");
    }
}
