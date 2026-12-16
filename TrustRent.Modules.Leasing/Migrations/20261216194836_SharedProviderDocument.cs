using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class SharedProviderDocument : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LeaseSignatures_LeaseId_SignedFileHash",
                schema: "leasing",
                table: "LeaseSignatures");

            migrationBuilder.CreateIndex(
                name: "IX_LeaseSignatures_LeaseId_SignedFileHash",
                schema: "leasing",
                table: "LeaseSignatures",
                columns: new[] { "LeaseId", "SignedFileHash" },
                unique: true,
                filter: "\"SignedFileHash\" IS NOT NULL AND \"SignatureVerified\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LeaseSignatures_LeaseId_SignedFileHash",
                schema: "leasing",
                table: "LeaseSignatures");

            migrationBuilder.CreateIndex(
                name: "IX_LeaseSignatures_LeaseId_SignedFileHash",
                schema: "leasing",
                table: "LeaseSignatures",
                columns: new[] { "LeaseId", "SignedFileHash" },
                unique: true,
                filter: "\"SignedFileHash\" IS NOT NULL");
        }
    }
}
