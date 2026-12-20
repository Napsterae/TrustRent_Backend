using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class ProgressiveSetup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastSetupReminderAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MinimumReadConfidence",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "OwnershipEvidence",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Either");

            migrationBuilder.AddColumn<int>(
                name: "OwnershipValidityDays",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 180);

            migrationBuilder.AddColumn<bool>(
                name: "PayoutAtPublication",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PermanentOwnershipStage",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Optional");

            migrationBuilder.AddColumn<int>(
                name: "SetupReminderDays",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TemporaryOwnershipStage",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Optional");

            migrationBuilder.UpdateData(
                schema: "leasing",
                table: "AdvanceRentPolicies",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "MinimumReadConfidence", "OwnershipEvidence", "OwnershipValidityDays", "PayoutAtPublication", "PermanentOwnershipStage", "SetupReminderDays", "TemporaryOwnershipStage" },
                values: new object[] { 0, "Either", 180, false, "Optional", 7, "Optional" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastSetupReminderAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "MinimumReadConfidence",
                schema: "leasing",
                table: "AdvanceRentPolicies");

            migrationBuilder.DropColumn(
                name: "OwnershipEvidence",
                schema: "leasing",
                table: "AdvanceRentPolicies");

            migrationBuilder.DropColumn(
                name: "OwnershipValidityDays",
                schema: "leasing",
                table: "AdvanceRentPolicies");

            migrationBuilder.DropColumn(
                name: "PayoutAtPublication",
                schema: "leasing",
                table: "AdvanceRentPolicies");

            migrationBuilder.DropColumn(
                name: "PermanentOwnershipStage",
                schema: "leasing",
                table: "AdvanceRentPolicies");

            migrationBuilder.DropColumn(
                name: "SetupReminderDays",
                schema: "leasing",
                table: "AdvanceRentPolicies");

            migrationBuilder.DropColumn(
                name: "TemporaryOwnershipStage",
                schema: "leasing",
                table: "AdvanceRentPolicies");
        }
    }
}
