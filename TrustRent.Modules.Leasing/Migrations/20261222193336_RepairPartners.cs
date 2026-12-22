using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class RepairPartners : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AwardedInvitationId",
                schema: "leasing",
                table: "Tickets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RepairVersion",
                schema: "leasing",
                table: "Tickets",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RepairPartners",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    TaxNumber = table.Column<string>(type: "text", nullable: false),
                    Trades = table.Column<string[]>(type: "text[]", nullable: false),
                    District = table.Column<string>(type: "text", nullable: false),
                    Municipality = table.Column<string>(type: "text", nullable: false),
                    Latitude = table.Column<double>(type: "double precision", nullable: false),
                    Longitude = table.Column<double>(type: "double precision", nullable: false),
                    RadiusKm = table.Column<int>(type: "integer", nullable: false),
                    Terms = table.Column<string>(type: "text", nullable: false),
                    AppliedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    ReviewNote = table.Column<string>(type: "text", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepairPartners", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RepairInvitations",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TicketId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Trade = table.Column<string>(type: "text", nullable: false),
                    Stage = table.Column<string>(type: "text", nullable: false),
                    Brief = table.Column<string>(type: "text", nullable: false),
                    PhotoIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    InvitedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    QuoteId = table.Column<Guid>(type: "uuid", nullable: true),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProofId = table.Column<Guid>(type: "uuid", nullable: true),
                    ShareContact = table.Column<bool>(type: "boolean", nullable: false),
                    AwardedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConfirmedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepairInvitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RepairInvitations_RepairPartners_PartnerId",
                        column: x => x.PartnerId,
                        principalSchema: "leasing",
                        principalTable: "RepairPartners",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RepairInvitations_Tickets_TicketId",
                        column: x => x.TicketId,
                        principalSchema: "leasing",
                        principalTable: "Tickets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RepairEvents",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    InvitationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FileId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepairEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RepairEvents_RepairInvitations_InvitationId",
                        column: x => x.InvitationId,
                        principalSchema: "leasing",
                        principalTable: "RepairInvitations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RepairFile",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    InvitationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Total = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    Note = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepairFile", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RepairFile_RepairInvitations_InvitationId",
                        column: x => x.InvitationId,
                        principalSchema: "leasing",
                        principalTable: "RepairInvitations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RepairPdfs",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepairPdfs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RepairPdfs_RepairFile_Id",
                        column: x => x.Id,
                        principalSchema: "leasing",
                        principalTable: "RepairFile",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RepairEvents_InvitationId",
                schema: "leasing",
                table: "RepairEvents",
                column: "InvitationId");

            migrationBuilder.CreateIndex(
                name: "IX_RepairFile_InvitationId",
                schema: "leasing",
                table: "RepairFile",
                column: "InvitationId");

            migrationBuilder.CreateIndex(
                name: "IX_RepairInvitations_PartnerId",
                schema: "leasing",
                table: "RepairInvitations",
                column: "PartnerId");

            migrationBuilder.CreateIndex(
                name: "IX_RepairInvitations_TicketId",
                schema: "leasing",
                table: "RepairInvitations",
                column: "TicketId",
                unique: true,
                filter: "\"AwardedAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RepairInvitations_TicketId_PartnerId",
                schema: "leasing",
                table: "RepairInvitations",
                columns: new[] { "TicketId", "PartnerId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepairPartners_Status",
                schema: "leasing",
                table: "RepairPartners",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RepairEvents",
                schema: "leasing");

            migrationBuilder.DropTable(
                name: "RepairPdfs",
                schema: "leasing");

            migrationBuilder.DropTable(
                name: "RepairFile",
                schema: "leasing");

            migrationBuilder.DropTable(
                name: "RepairInvitations",
                schema: "leasing");

            migrationBuilder.DropTable(
                name: "RepairPartners",
                schema: "leasing");

            migrationBuilder.DropColumn(
                name: "AwardedInvitationId",
                schema: "leasing",
                table: "Tickets");

            migrationBuilder.DropColumn(
                name: "RepairVersion",
                schema: "leasing",
                table: "Tickets");
        }
    }
}
