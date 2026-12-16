using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class StripeChargeReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "DisputeDebits",
                schema: "leasing",
                table: "Payments",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "DisputeStatus",
                schema: "leasing",
                table: "Payments",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DisputedAmount",
                schema: "leasing",
                table: "Payments",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "FeeRefunded",
                schema: "leasing",
                table: "Payments",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "RefundedAmount",
                schema: "leasing",
                table: "Payments",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresReconciliation",
                schema: "leasing",
                table: "Payments",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "StripeDestination",
                schema: "leasing",
                table: "Payments",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TransferReversed",
                schema: "leasing",
                table: "Payments",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);
            // Older out-of-band rows did not record fee returns or transfer reversals.
            migrationBuilder.Sql("""
                UPDATE leasing."Payments" SET "RequiresReconciliation" = true
                WHERE "Type" IN ('MonthlyRent','InitialPayment') AND "Status" IN ('PartiallyRefunded','Refunded');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DisputeDebits",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "DisputeStatus",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "DisputedAmount",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "FeeRefunded",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "RefundedAmount",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "RequiresReconciliation",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "StripeDestination",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "TransferReversed",
                schema: "leasing",
                table: "Payments");
        }
    }
}
