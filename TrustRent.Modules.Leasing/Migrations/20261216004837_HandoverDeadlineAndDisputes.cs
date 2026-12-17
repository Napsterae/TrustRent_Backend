using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class HandoverDeadlineAndDisputes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "HandoverAssumedAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "HandoverDays",
                schema: "leasing",
                table: "Leases",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "HandoverDueOn",
                schema: "leasing",
                table: "Leases",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "HandoverPausedOn",
                schema: "leasing",
                table: "Leases",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DisputedAmount",
                schema: "leasing",
                table: "LeaseDisputes",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IssueReason",
                schema: "leasing",
                table: "LeaseDisputes",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "HandoverDays",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 14);

            migrationBuilder.UpdateData(
                schema: "leasing",
                table: "AdvanceRentPolicies",
                keyColumn: "Id",
                keyValue: 1,
                column: "HandoverDays",
                value: 14);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HandoverAssumedAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "HandoverDays",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "HandoverDueOn",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "HandoverPausedOn",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "DisputedAmount",
                schema: "leasing",
                table: "LeaseDisputes");

            migrationBuilder.DropColumn(
                name: "IssueReason",
                schema: "leasing",
                table: "LeaseDisputes");

            migrationBuilder.DropColumn(
                name: "HandoverDays",
                schema: "leasing",
                table: "AdvanceRentPolicies");
        }
    }
}
