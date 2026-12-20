using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class MutualExitAgreements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ExitOriginalId",
                schema: "leasing",
                table: "Payments",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "FinalRent",
                schema: "leasing",
                table: "Leases",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "FinalRentStart",
                schema: "leasing",
                table: "Leases",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "MutualThrough",
                schema: "leasing",
                table: "Leases",
                type: "date",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MutualExits",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProposedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Through = table.Column<DateOnly>(type: "date", nullable: false),
                    Official = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    QuoteJson = table.Column<string>(type: "text", nullable: false),
                    FactsHash = table.Column<string>(type: "text", nullable: false),
                    Terms = table.Column<string>(type: "text", nullable: false),
                    TermsHash = table.Column<string>(type: "text", nullable: false),
                    PartiesJson = table.Column<string>(type: "text", nullable: false),
                    ReturnsJson = table.Column<string>(type: "text", nullable: false),
                    EnvelopeId = table.Column<string>(type: "text", nullable: true),
                    OriginalLocator = table.Column<string>(type: "text", nullable: true),
                    SignedLocator = table.Column<string>(type: "text", nullable: true),
                    SignedHash = table.Column<string>(type: "text", nullable: true),
                    AuditHash = table.Column<string>(type: "text", nullable: true),
                    AgreedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MutualExits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MutualExits_Leases_LeaseId",
                        column: x => x.LeaseId,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Payments_ExitOriginalId",
                schema: "leasing",
                table: "Payments",
                column: "ExitOriginalId",
                unique: true,
                filter: "\"FailedRefundVerifiedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MutualExits_EnvelopeId",
                schema: "leasing",
                table: "MutualExits",
                column: "EnvelopeId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MutualExits_LeaseId",
                schema: "leasing",
                table: "MutualExits",
                column: "LeaseId",
                unique: true,
                filter: "\"ClosedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MutualExits",
                schema: "leasing");

            migrationBuilder.DropIndex(
                name: "IX_Payments_ExitOriginalId",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "ExitOriginalId",
                schema: "leasing",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "FinalRent",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "FinalRentStart",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "MutualThrough",
                schema: "leasing",
                table: "Leases");
        }
    }
}
