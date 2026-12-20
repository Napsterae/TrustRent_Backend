using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Admin.Migrations
{
    /// <inheritdoc />
    public partial class PrivateListingReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EncryptedGuestContact",
                schema: "admin",
                table: "SupportTickets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReportedPropertyId",
                schema: "admin",
                table: "SupportTickets",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ListingReportChallenges",
                schema: "admin",
                columns: table => new
                {
                    MailboxIndex = table.Column<string>(type: "text", nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    CodeIndex = table.Column<string>(type: "text", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    IssuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ListingReportChallenges", x => x.MailboxIndex);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ListingReportChallenges_ExpiresAt",
                schema: "admin",
                table: "ListingReportChallenges",
                column: "ExpiresAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ListingReportChallenges",
                schema: "admin");

            migrationBuilder.DropColumn(
                name: "EncryptedGuestContact",
                schema: "admin",
                table: "SupportTickets");

            migrationBuilder.DropColumn(
                name: "ReportedPropertyId",
                schema: "admin",
                table: "SupportTickets");
        }
    }
}
