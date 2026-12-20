using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class OwnershipEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Legacy automatic matches relied on form values and cannot stand in for manual review.
            migrationBuilder.Sql("""
                UPDATE catalog."Properties" SET "OwnershipVerificationStatus" = 'Unverified', "OwnershipVerifiedAt" = NULL
                WHERE "OwnershipVerificationStatus" = 'Verified' AND "OwnershipVerifiedByAdminId" IS NULL
                """);
            migrationBuilder.AddColumn<int>(
                name: "ExtractedHolderCount",
                schema: "catalog",
                table: "Properties",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "OwnershipReadAt",
                schema: "catalog",
                table: "Properties",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExtractedHolderCount",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "OwnershipReadAt",
                schema: "catalog",
                table: "Properties");
        }
    }
}
