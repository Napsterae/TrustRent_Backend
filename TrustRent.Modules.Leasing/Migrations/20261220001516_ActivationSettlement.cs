using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class ActivationSettlement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ActivationCreditCents",
                schema: "leasing",
                table: "Leases",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ActivationMode",
                schema: "leasing",
                table: "Leases",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CreditDays",
                schema: "leasing",
                table: "Leases",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ActivationMode",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "text",
                nullable: false,
                defaultValue: "Credit");

            migrationBuilder.AddColumn<int>(
                name: "CreditDays",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.CreateTable(
                name: "ActivationCredits",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceLeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    LandlordId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReservedFor = table.Column<Guid>(type: "uuid", nullable: true),
                    Cents = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RefundStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RefundId = table.Column<string>(type: "text", nullable: true),
                    ReviewReason = table.Column<string>(type: "text", nullable: true),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ActivationCredits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ActivationCredits_Leases_LeaseId",
                        column: x => x.LeaseId,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ActivationCredits_Leases_ReservedFor",
                        column: x => x.ReservedFor,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ActivationCredits_Leases_SourceLeaseId",
                        column: x => x.SourceLeaseId,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.UpdateData(
                schema: "leasing",
                table: "AdvanceRentPolicies",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ActivationMode", "CreditDays" },
                values: new object[] { "Credit", 30 });

            migrationBuilder.CreateIndex(
                name: "IX_ActivationCredits_LandlordId_PropertyId_State",
                schema: "leasing",
                table: "ActivationCredits",
                columns: new[] { "LandlordId", "PropertyId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_ActivationCredits_LeaseId",
                schema: "leasing",
                table: "ActivationCredits",
                column: "LeaseId");

            migrationBuilder.CreateIndex(
                name: "IX_ActivationCredits_RefundId",
                schema: "leasing",
                table: "ActivationCredits",
                column: "RefundId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ActivationCredits_ReservedFor",
                schema: "leasing",
                table: "ActivationCredits",
                column: "ReservedFor");

            migrationBuilder.CreateIndex(
                name: "IX_ActivationCredits_SourceLeaseId",
                schema: "leasing",
                table: "ActivationCredits",
                column: "SourceLeaseId");

            migrationBuilder.CreateIndex(
                name: "IX_ActivationCredits_State_ExpiresAt",
                schema: "leasing",
                table: "ActivationCredits",
                columns: new[] { "State", "ExpiresAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ActivationCredits",
                schema: "leasing");

            migrationBuilder.DropColumn(
                name: "ActivationCreditCents",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ActivationMode",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "CreditDays",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ActivationMode",
                schema: "leasing",
                table: "AdvanceRentPolicies");

            migrationBuilder.DropColumn(
                name: "CreditDays",
                schema: "leasing",
                table: "AdvanceRentPolicies");
        }
    }
}
