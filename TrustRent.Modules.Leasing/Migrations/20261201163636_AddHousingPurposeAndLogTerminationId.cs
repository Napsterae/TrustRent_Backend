using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class AddHousingPurposeAndLogTerminationId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TerminationRequestId",
                schema: "leasing",
                table: "LegalCommunicationLogs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HousingPurpose",
                schema: "leasing",
                table: "Leases",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TerminationRequestId",
                schema: "leasing",
                table: "LegalCommunicationLogs");

            migrationBuilder.DropColumn(
                name: "HousingPurpose",
                schema: "leasing",
                table: "Leases");
        }
    }
}
