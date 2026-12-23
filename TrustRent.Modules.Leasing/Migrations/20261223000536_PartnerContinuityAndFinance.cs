using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class PartnerContinuityAndFinance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RepairInvitations_TicketId",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.AddColumn<bool>(
                name: "LegalIntakePaused",
                schema: "leasing",
                table: "RepairPartners",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAt",
                schema: "leasing",
                table: "RepairInvitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Issue",
                schema: "leasing",
                table: "RepairInvitations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "IssueOpenedAt",
                schema: "leasing",
                table: "RepairInvitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "IssueOpenedBy",
                schema: "leasing",
                table: "RepairInvitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LandlordRating",
                schema: "leasing",
                table: "RepairInvitations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MissedVisits",
                schema: "leasing",
                table: "RepairInvitations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "RemindedAt",
                schema: "leasing",
                table: "RepairInvitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "RentCredit",
                schema: "leasing",
                table: "RepairInvitations",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "TenantPays",
                schema: "leasing",
                table: "RepairInvitations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "TenantRating",
                schema: "leasing",
                table: "RepairInvitations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "WarrantyUntil",
                schema: "leasing",
                table: "RepairInvitations",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Note",
                schema: "leasing",
                table: "RepairEvents",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "RepairOffset",
                schema: "leasing",
                table: "Payments",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "AgreedFeeId",
                schema: "leasing",
                table: "LegalRequests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ConsultationAtUtc",
                schema: "leasing",
                table: "LegalRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Historical",
                schema: "leasing",
                table: "LegalRequests",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "PendingConsultationId",
                schema: "leasing",
                table: "LegalRequests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PendingFeeId",
                schema: "leasing",
                table: "LegalRequests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Progress",
                schema: "leasing",
                table: "LegalRequests",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FinanceEntry",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Category = table.Column<string>(type: "text", nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    OccurredOn = table.Column<DateOnly>(type: "date", nullable: false),
                    RentPeriod = table.Column<DateOnly>(type: "date", nullable: true),
                    PayerId = table.Column<Guid>(type: "uuid", nullable: true),
                    HasProof = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClosedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    AcceptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AcceptedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinanceEntry", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FinanceEntry_Leases_LeaseId",
                        column: x => x.LeaseId,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LegalEntries",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromLawyer = table.Column<bool>(type: "boolean", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    ProposalId = table.Column<Guid>(type: "uuid", nullable: true),
                    FeeCents = table.Column<int>(type: "integer", nullable: true),
                    ConsultationAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LegalEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LegalEntries_LegalRequests_RequestId",
                        column: x => x.RequestId,
                        principalSchema: "leasing",
                        principalTable: "LegalRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "FinanceEvidence",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinanceEvidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FinanceEvidence_FinanceEntry_Id",
                        column: x => x.Id,
                        principalSchema: "leasing",
                        principalTable: "FinanceEntry",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "LegalAttachments",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LegalAttachments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LegalAttachments_LegalEntries_Id",
                        column: x => x.Id,
                        principalSchema: "leasing",
                        principalTable: "LegalEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RepairInvitations_Stage_UpdatedAt",
                schema: "leasing",
                table: "RepairInvitations",
                columns: new[] { "Stage", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RepairInvitations_TicketId",
                schema: "leasing",
                table: "RepairInvitations",
                column: "TicketId",
                unique: true,
                filter: "\"AwardedAt\" IS NOT NULL AND \"CancelledAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_FinanceEntry_AuthorId_OccurredOn",
                schema: "leasing",
                table: "FinanceEntry",
                columns: new[] { "AuthorId", "OccurredOn" });

            migrationBuilder.CreateIndex(
                name: "IX_FinanceEntry_LeaseId_PayerId_RentPeriod",
                schema: "leasing",
                table: "FinanceEntry",
                columns: new[] { "LeaseId", "PayerId", "RentPeriod" },
                unique: true,
                filter: "\"RentPeriod\" IS NOT NULL AND \"ClosedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LegalEntries_RequestId_CreatedAt",
                schema: "leasing",
                table: "LegalEntries",
                columns: new[] { "RequestId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM leasing."RepairInvitations" WHERE "CancelledAt" IS NOT NULL
                        OR "TenantPays" OR "Stage" = 'AwaitingTenantPayment' OR "RentCredit" > 0
                        OR "IssueOpenedAt" IS NOT NULL OR "Issue" IS NOT NULL OR "IssueOpenedBy" IS NOT NULL
                        OR "WarrantyUntil" IS NOT NULL OR "LandlordRating" IS NOT NULL OR "TenantRating" IS NOT NULL
                        OR "MissedVisits" <> 0 OR "RemindedAt" IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM leasing."RepairEvents" WHERE "Note" IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM leasing."RepairPartners" WHERE "LegalIntakePaused")
                        OR EXISTS (SELECT 1 FROM leasing."LegalRequests" WHERE "Historical" OR "Progress" IS NOT NULL
                            OR "ConsultationAtUtc" IS NOT NULL OR "AgreedFeeId" IS NOT NULL
                            OR "PendingFeeId" IS NOT NULL OR "PendingConsultationId" IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM leasing."FinanceEntry")
                        OR EXISTS (SELECT 1 FROM leasing."LegalEntries")
                        OR EXISTS (SELECT 1 FROM leasing."Payments" WHERE "RepairOffset" > 0)
                    THEN
                        RAISE EXCEPTION 'Preserve repair, financial and legal records before downgrading. Use a forward migration.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "FinanceEvidence",
                schema: "leasing");

            migrationBuilder.DropTable(
                name: "LegalAttachments",
                schema: "leasing");

            migrationBuilder.DropTable(
                name: "FinanceEntry",
                schema: "leasing");

            migrationBuilder.DropTable(
                name: "LegalEntries",
                schema: "leasing");

            migrationBuilder.DropIndex(
                name: "IX_RepairInvitations_Stage_UpdatedAt",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropIndex(
                name: "IX_RepairInvitations_TicketId",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "LegalIntakePaused",
                schema: "leasing",
                table: "RepairPartners");

            migrationBuilder.DropColumn(
                name: "CancelledAt",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "Issue",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "IssueOpenedAt",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "IssueOpenedBy",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "LandlordRating",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "MissedVisits",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "RemindedAt",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "RentCredit",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "TenantPays",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "TenantRating",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "WarrantyUntil",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "Note",
                schema: "leasing",
                table: "RepairEvents");

            migrationBuilder.DropColumn(
                name: "RepairOffset",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "AgreedFeeId",
                schema: "leasing",
                table: "LegalRequests");

            migrationBuilder.DropColumn(
                name: "ConsultationAtUtc",
                schema: "leasing",
                table: "LegalRequests");

            migrationBuilder.DropColumn(
                name: "Historical",
                schema: "leasing",
                table: "LegalRequests");

            migrationBuilder.DropColumn(
                name: "PendingConsultationId",
                schema: "leasing",
                table: "LegalRequests");

            migrationBuilder.DropColumn(
                name: "PendingFeeId",
                schema: "leasing",
                table: "LegalRequests");

            migrationBuilder.DropColumn(
                name: "Progress",
                schema: "leasing",
                table: "LegalRequests");

            migrationBuilder.CreateIndex(
                name: "IX_RepairInvitations_TicketId",
                schema: "leasing",
                table: "RepairInvitations",
                column: "TicketId",
                unique: true,
                filter: "\"AwardedAt\" IS NOT NULL");
        }
    }
}
