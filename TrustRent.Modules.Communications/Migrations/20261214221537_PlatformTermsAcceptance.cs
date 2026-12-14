using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Communications.Migrations
{
    /// <inheritdoc />
    public partial class PlatformTermsAcceptance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AcceptanceCycle",
                schema: "communications",
                table: "LegalDocumentVersions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateTable(
                name: "PlatformTermsAcceptances",
                schema: "communications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcceptanceCycle = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    BodyHtml = table.Column<string>(type: "text", nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AcceptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformTermsAcceptances", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformTermsAcceptances_AcceptanceCycle_AcceptedAt",
                schema: "communications",
                table: "PlatformTermsAcceptances",
                columns: new[] { "AcceptanceCycle", "AcceptedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformTermsAcceptances_UserId_AcceptanceCycle",
                schema: "communications",
                table: "PlatformTermsAcceptances",
                columns: new[] { "UserId", "AcceptanceCycle" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlatformTermsAcceptances",
                schema: "communications");

            migrationBuilder.DropColumn(
                name: "AcceptanceCycle",
                schema: "communications",
                table: "LegalDocumentVersions");
        }
    }
}
