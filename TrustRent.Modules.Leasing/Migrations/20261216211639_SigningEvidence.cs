using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class SigningEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CertificateSha256",
                schema: "leasing",
                table: "LeaseSignatures",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OriginalContractPath",
                schema: "leasing",
                table: "Leases",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderSealCheckedAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderSealSha256",
                schema: "leasing",
                table: "Leases",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            // The previous verifier asserted chain trust without checking it. Preserve all original
            // signature records, subjects and files, but remove unsupported verification claims.
            migrationBuilder.Sql("""
                UPDATE leasing."LeaseSignatures"
                   SET "SignatureVerified" = FALSE, "VerificationError" = COALESCE("VerificationError", 'Legacy')
                 WHERE "SignatureVerified" AND "CertificateSha256" IS NULL;
                UPDATE leasing."Leases"
                   SET "LandlordSignatureVerified" = FALSE, "TenantSignatureVerified" = FALSE
                 WHERE "LandlordSignatureVerified" OR "TenantSignatureVerified";
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Leases_SignatureProvider_ExternalSigningRequestId",
                schema: "leasing",
                table: "Leases",
                columns: new[] { "SignatureProvider", "ExternalSigningRequestId" },
                unique: true,
                filter: "\"ExternalSigningRequestId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Leases_SignatureProvider_ExternalSigningRequestId",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "CertificateSha256",
                schema: "leasing",
                table: "LeaseSignatures");

            migrationBuilder.DropColumn(
                name: "OriginalContractPath",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ProviderSealCheckedAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ProviderSealSha256",
                schema: "leasing",
                table: "Leases");
        }
    }
}
