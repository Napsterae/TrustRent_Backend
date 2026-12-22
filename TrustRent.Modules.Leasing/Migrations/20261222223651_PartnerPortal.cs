using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class PartnerPortal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CompanyName",
                schema: "leasing",
                table: "RepairPartners",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IsLawyer",
                schema: "leasing",
                table: "RepairPartners",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Logo",
                schema: "leasing",
                table: "RepairPartners",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Phone",
                schema: "leasing",
                table: "RepairPartners",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Registration",
                schema: "leasing",
                table: "RepairPartners",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Website",
                schema: "leasing",
                table: "RepairPartners",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTime>(
                name: "ProposedAtUtc",
                schema: "leasing",
                table: "RepairInvitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ProposedByPartner",
                schema: "leasing",
                table: "RepairInvitations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "ScheduledAtUtc",
                schema: "leasing",
                table: "RepairInvitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "VisitRevision",
                schema: "leasing",
                table: "RepairInvitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LegalRequests",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequesterId = table.Column<Guid>(type: "uuid", nullable: false),
                    LawyerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Topic = table.Column<string>(type: "text", nullable: false),
                    Brief = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    IncludeContract = table.Column<bool>(type: "boolean", nullable: false),
                    IncludePayments = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LegalRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LegalRequests_Leases_LeaseId",
                        column: x => x.LeaseId,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LegalRequests_RepairPartners_LawyerId",
                        column: x => x.LawyerId,
                        principalSchema: "leasing",
                        principalTable: "RepairPartners",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LegalAccesses",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LegalAccesses", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LegalAccesses_LegalRequests_RequestId",
                        column: x => x.RequestId,
                        principalSchema: "leasing",
                        principalTable: "LegalRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LegalAccesses_RequestId",
                schema: "leasing",
                table: "LegalAccesses",
                column: "RequestId");

            migrationBuilder.CreateIndex(
                name: "IX_LegalRequests_LawyerId",
                schema: "leasing",
                table: "LegalRequests",
                column: "LawyerId");

            migrationBuilder.CreateIndex(
                name: "IX_LegalRequests_LeaseId_LawyerId",
                schema: "leasing",
                table: "LegalRequests",
                columns: new[] { "LeaseId", "LawyerId" },
                unique: true,
                filter: "\"ClosedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LegalAccesses",
                schema: "leasing");

            migrationBuilder.DropTable(
                name: "LegalRequests",
                schema: "leasing");

            migrationBuilder.DropColumn(
                name: "CompanyName",
                schema: "leasing",
                table: "RepairPartners");

            migrationBuilder.DropColumn(
                name: "IsLawyer",
                schema: "leasing",
                table: "RepairPartners");

            migrationBuilder.DropColumn(
                name: "Logo",
                schema: "leasing",
                table: "RepairPartners");

            migrationBuilder.DropColumn(
                name: "Phone",
                schema: "leasing",
                table: "RepairPartners");

            migrationBuilder.DropColumn(
                name: "Registration",
                schema: "leasing",
                table: "RepairPartners");

            migrationBuilder.DropColumn(
                name: "Website",
                schema: "leasing",
                table: "RepairPartners");

            migrationBuilder.DropColumn(
                name: "ProposedAtUtc",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "ProposedByPartner",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "ScheduledAtUtc",
                schema: "leasing",
                table: "RepairInvitations");

            migrationBuilder.DropColumn(
                name: "VisitRevision",
                schema: "leasing",
                table: "RepairInvitations");
        }
    }
}
