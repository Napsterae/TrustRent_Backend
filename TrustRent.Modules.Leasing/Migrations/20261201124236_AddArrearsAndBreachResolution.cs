using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class AddArrearsAndBreachResolution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "MarkedLateAt",
                schema: "leasing",
                table: "Payments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArrearsEvidence",
                schema: "leasing",
                table: "LeaseTerminationRequests",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CureDeadline",
                schema: "leasing",
                table: "LeaseTerminationRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CuredAt",
                schema: "leasing",
                table: "LeaseTerminationRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "BreachCureUsed",
                schema: "leasing",
                table: "Leases",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "BreachCureUsedAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LateSince",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MarkedLateAt",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "ArrearsEvidence",
                schema: "leasing",
                table: "LeaseTerminationRequests");

            migrationBuilder.DropColumn(
                name: "CureDeadline",
                schema: "leasing",
                table: "LeaseTerminationRequests");

            migrationBuilder.DropColumn(
                name: "CuredAt",
                schema: "leasing",
                table: "LeaseTerminationRequests");

            migrationBuilder.DropColumn(
                name: "BreachCureUsed",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "BreachCureUsedAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "LateSince",
                schema: "leasing",
                table: "Leases");
        }
    }
}
