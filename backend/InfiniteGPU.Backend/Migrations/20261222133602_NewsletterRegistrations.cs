using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InfiniteGPU.Backend.Migrations
{
    /// <inheritdoc />
    public partial class NewsletterRegistrations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NewsletterRegistrations",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ConsentUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    NextAttemptUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LeaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SucceededUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    InitialContactId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NewsletterRegistrations", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_NewsletterRegistrations_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NewsletterRegistrations_InitialContactId",
                table: "NewsletterRegistrations",
                column: "InitialContactId",
                unique: true,
                filter: "[InitialContactId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_NewsletterRegistrations_NextAttemptUtc_UserId",
                table: "NewsletterRegistrations",
                columns: new[] { "NextAttemptUtc", "UserId" },
                filter: "[NextAttemptUtc] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "Attempts", "ConsentUtc", "InitialContactId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Refusing a destructive downgrade of newsletter consent and pending registrations.");
    }
}
