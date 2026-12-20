using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class TaxTaskEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "InitialMonthlyRent",
                schema: "leasing",
                table: "Leases",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "TaxDeclaredAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE leasing."Leases" AS l
                SET "InitialMonthlyRent" = r."CurrentRent"
                FROM (
                    SELECT DISTINCT ON ("LeaseId") "LeaseId", "CurrentRent"
                    FROM leasing."RentIncreaseRequests"
                    WHERE "Applied" AND "CurrentRent" > 0
                    ORDER BY "LeaseId", "EffectiveDate", "Id"
                ) AS r
                WHERE l."Id" = r."LeaseId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InitialMonthlyRent",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "TaxDeclaredAt",
                schema: "leasing",
                table: "Leases");
        }
    }
}
