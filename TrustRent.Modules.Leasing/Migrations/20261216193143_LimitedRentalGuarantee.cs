using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class LimitedRentalGuarantee : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "GuaranteeLimit",
                schema: "leasing",
                table: "Leases",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "GuaranteeThrough",
                schema: "leasing",
                table: "Leases",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GuaranteeLimit",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "GuaranteeThrough",
                schema: "leasing",
                table: "Leases");
        }
    }
}
