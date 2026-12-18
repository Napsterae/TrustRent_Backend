using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class RentTimingEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "InitiatedAt",
                schema: "leasing",
                table: "Payments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderConfirmedAt",
                schema: "leasing",
                table: "Payments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "WebhookReceivedAt",
                schema: "leasing",
                table: "Payments",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InitiatedAt",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "ProviderConfirmedAt",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "WebhookReceivedAt",
                schema: "leasing",
                table: "Payments");
        }
    }
}
