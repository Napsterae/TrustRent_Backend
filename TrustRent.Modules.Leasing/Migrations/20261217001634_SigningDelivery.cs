using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class SigningDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SigningDeliveries",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    SignerId = table.Column<Guid>(type: "uuid", nullable: false),
                    EncryptedEmail = table.Column<string>(type: "text", nullable: false),
                    Final = table.Column<bool>(type: "boolean", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RetryAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SigningDeliveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SigningDeliveries_Leases_LeaseId",
                        column: x => x.LeaseId,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LeaseSignatures_SignedFileHash",
                schema: "leasing",
                table: "LeaseSignatures",
                column: "SignedFileHash");

            migrationBuilder.CreateIndex(
                name: "IX_SigningDeliveries_LeaseId_SignerId_Final",
                schema: "leasing",
                table: "SigningDeliveries",
                columns: new[] { "LeaseId", "SignerId", "Final" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SigningDeliveries_SentAt_RetryAt",
                schema: "leasing",
                table: "SigningDeliveries",
                columns: new[] { "SentAt", "RetryAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SigningDeliveries",
                schema: "leasing");

            migrationBuilder.DropIndex(
                name: "IX_LeaseSignatures_SignedFileHash",
                schema: "leasing",
                table: "LeaseSignatures");
        }
    }
}
