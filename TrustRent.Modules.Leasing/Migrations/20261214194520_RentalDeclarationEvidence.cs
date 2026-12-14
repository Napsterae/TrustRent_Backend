using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class RentalDeclarationEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AgreementText",
                schema: "leasing",
                table: "Leases",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RentDeclarationId",
                schema: "leasing",
                table: "Leases",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AgreementText",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "RentDeclarationId",
                schema: "leasing",
                table: "Leases");
        }
    }
}
