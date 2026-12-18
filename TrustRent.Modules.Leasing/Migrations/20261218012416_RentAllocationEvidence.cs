using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class RentAllocationEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AdvanceMonths",
                schema: "leasing",
                table: "Payments",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "AmountReceived",
                schema: "leasing",
                table: "Payments",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "BillingMonth",
                schema: "leasing",
                table: "Payments",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "FirstAdvanceMonth",
                schema: "leasing",
                table: "Payments",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "RentDueOn",
                schema: "leasing",
                table: "Payments",
                type: "date",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Payments_LeaseId_TenantId_BillingMonth",
                schema: "leasing",
                table: "Payments",
                columns: new[] { "LeaseId", "TenantId", "BillingMonth" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Payments_LeaseId_TenantId_BillingMonth",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "AdvanceMonths",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "AmountReceived",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "BillingMonth",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "FirstAdvanceMonth",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "RentDueOn",
                schema: "leasing",
                table: "Payments");
        }
    }
}
