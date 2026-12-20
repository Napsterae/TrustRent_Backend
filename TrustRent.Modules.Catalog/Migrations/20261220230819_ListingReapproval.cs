using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class ListingReapproval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ModerationVersion",
                schema: "catalog",
                table: "Properties",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RejectionNotice",
                schema: "catalog",
                table: "Properties",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewNote",
                schema: "catalog",
                table: "Properties",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReviewRequestedAt",
                schema: "catalog",
                table: "Properties",
                type: "timestamp with time zone",
                nullable: true);
            // Preserve old human decisions but never publish a previously hidden draft on upgrade.
            migrationBuilder.Sql("""
                UPDATE catalog."Properties"
                SET "IsPublic" = FALSE, "ModerationVersion" = gen_random_uuid()
                WHERE "ModerationStatus" IN ('rejected', 'flagged');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ModerationVersion",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "RejectionNotice",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "ReviewNote",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "ReviewRequestedAt",
                schema: "catalog",
                table: "Properties");
        }
    }
}
