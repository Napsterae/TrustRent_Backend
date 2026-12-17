using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class LeaseDisputeProtection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LeaseDisputes",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    DecisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    OpenedById = table.Column<Guid>(type: "uuid", nullable: false),
                    OpenedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HoldFrom = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReferredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ProposedById = table.Column<Guid>(type: "uuid", nullable: true),
                    Proposal = table.Column<string>(type: "text", nullable: true),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Resolution = table.Column<string>(type: "text", nullable: true),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaseDisputes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LeaseDisputes_Leases_LeaseId",
                        column: x => x.LeaseId,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LeaseDisputes_DecisionId",
                schema: "leasing",
                table: "LeaseDisputes",
                column: "DecisionId",
                unique: true,
                filter: "\"ResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LeaseDisputes_LeaseId",
                schema: "leasing",
                table: "LeaseDisputes",
                column: "LeaseId");

            // Keep earlier objections visible. Recheck previously reviewed early exits before billing.
            migrationBuilder.Sql("""
                INSERT INTO leasing."LeaseDisputes"
                    ("Id","LeaseId","DecisionId","Kind","OpenedById","OpenedAt","HoldFrom","Version")
                SELECT n."Id",n."LeaseId",n."Id",'Renewal',n."DisputedById",n."DisputedAt",l."EndDate",n."DecisionVersion"
                FROM leasing."LeaseRenewalNotifications" n JOIN leasing."Leases" l ON l."Id" = n."LeaseId"
                WHERE n."DisputedAt" IS NOT NULL AND n."DisputedById" IS NOT NULL AND NOT n."Processed";

                INSERT INTO leasing."LeaseDisputes"
                    ("Id","LeaseId","DecisionId","Kind","OpenedById","OpenedAt","Version")
                SELECT r."Id",r."LeaseId",r."Id",r."TerminationType",r."DisputedById",r."DisputedAt",r."DecisionVersion"
                FROM leasing."LeaseTerminationRequests" r JOIN leasing."Leases" l ON l."Id" = r."LeaseId"
                WHERE r."DisputedAt" IS NOT NULL AND r."DisputedById" IS NOT NULL AND r."Status" IN ('Pending','NeedsReview');

                UPDATE leasing."LeaseTerminationRequests" SET "Status" = 'Pending'
                WHERE "TerminationType" = 'EarlyTermination' AND "Status" = 'NeedsReview'
                  AND "DisputedAt" IS NOT NULL AND "DisputedById" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LeaseDisputes",
                schema: "leasing");
        }
    }
}
