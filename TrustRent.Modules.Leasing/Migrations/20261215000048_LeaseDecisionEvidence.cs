using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class LeaseDecisionEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RecipientDeclaration",
                schema: "leasing",
                table: "NoticeDeliveries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DecisionVersion",
                schema: "leasing",
                table: "LeaseTerminationRequests",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<DateTime>(
                name: "DisputedAt",
                schema: "leasing",
                table: "LeaseTerminationRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DisputedById",
                schema: "leasing",
                table: "LeaseTerminationRequests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DecisionVersion",
                schema: "leasing",
                table: "LeaseRenewalNotifications",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<DateTime>(
                name: "DisputedAt",
                schema: "leasing",
                table: "LeaseRenewalNotifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DisputedById",
                schema: "leasing",
                table: "LeaseRenewalNotifications",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Outcome",
                schema: "leasing",
                table: "LeaseRenewalNotifications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "TermEnd",
                schema: "leasing",
                table: "LeaseRenewalNotifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_LeaseRenewalNotifications_LeaseId_TermEnd",
                schema: "leasing",
                table: "LeaseRenewalNotifications",
                columns: new[] { "LeaseId", "TermEnd" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LeaseRenewalNotifications_LeaseId_TermEnd",
                schema: "leasing",
                table: "LeaseRenewalNotifications");

            migrationBuilder.DropColumn(
                name: "RecipientDeclaration",
                schema: "leasing",
                table: "NoticeDeliveries");

            migrationBuilder.DropColumn(
                name: "DecisionVersion",
                schema: "leasing",
                table: "LeaseTerminationRequests");

            migrationBuilder.DropColumn(
                name: "DisputedAt",
                schema: "leasing",
                table: "LeaseTerminationRequests");

            migrationBuilder.DropColumn(
                name: "DisputedById",
                schema: "leasing",
                table: "LeaseTerminationRequests");

            migrationBuilder.DropColumn(
                name: "DecisionVersion",
                schema: "leasing",
                table: "LeaseRenewalNotifications");

            migrationBuilder.DropColumn(
                name: "DisputedAt",
                schema: "leasing",
                table: "LeaseRenewalNotifications");

            migrationBuilder.DropColumn(
                name: "DisputedById",
                schema: "leasing",
                table: "LeaseRenewalNotifications");

            migrationBuilder.DropColumn(
                name: "Outcome",
                schema: "leasing",
                table: "LeaseRenewalNotifications");

            migrationBuilder.DropColumn(
                name: "TermEnd",
                schema: "leasing",
                table: "LeaseRenewalNotifications");
        }
    }
}
