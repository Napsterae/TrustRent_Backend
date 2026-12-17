using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class ManagementActivation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ActivationDiscount",
                schema: "leasing",
                table: "Payments",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "BillingVersion",
                schema: "leasing",
                table: "Leases",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<DateTime>(
                name: "ManagementEndedAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresServiceActivation",
                schema: "leasing",
                table: "Leases",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "ServiceAcceptedAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ServiceIntentId",
                schema: "leasing",
                table: "Leases",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ServicePaidAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ServiceTermsVersion",
                schema: "leasing",
                table: "Leases",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Leases_ServiceIntentId",
                schema: "leasing",
                table: "Leases",
                column: "ServiceIntentId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Leases_ServiceIntentId",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ActivationDiscount",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "BillingVersion",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ManagementEndedAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "RequiresServiceActivation",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ServiceAcceptedAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ServiceIntentId",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ServicePaidAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ServiceTermsVersion",
                schema: "leasing",
                table: "Leases");
        }
    }
}
