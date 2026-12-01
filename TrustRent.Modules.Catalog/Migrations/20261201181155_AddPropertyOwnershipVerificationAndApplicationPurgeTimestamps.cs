using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class AddPropertyOwnershipVerificationAndApplicationPurgeTimestamps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CadernetaOwnerName",
                schema: "catalog",
                table: "Properties",
                type: "character varying(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CadernetaOwnerNif",
                schema: "catalog",
                table: "Properties",
                type: "character varying(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnershipVerificationStatus",
                schema: "catalog",
                table: "Properties",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Unverified");

            migrationBuilder.AddColumn<string>(
                name: "OwnershipVerificationWarning",
                schema: "catalog",
                table: "Properties",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "OwnershipVerifiedAt",
                schema: "catalog",
                table: "Properties",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OwnershipVerifiedByAdminId",
                schema: "catalog",
                table: "Properties",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DataPurgedAt",
                schema: "catalog",
                table: "Applications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RejectedAt",
                schema: "catalog",
                table: "Applications",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CadernetaOwnerName",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "CadernetaOwnerNif",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "OwnershipVerificationStatus",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "OwnershipVerificationWarning",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "OwnershipVerifiedAt",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "OwnershipVerifiedByAdminId",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "DataPurgedAt",
                schema: "catalog",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "RejectedAt",
                schema: "catalog",
                table: "Applications");
        }
    }
}
