using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class AddGuarantorRequirementTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Resposta do inquilino ao requisito OBRIGATÓRIO de fiador (0=Pending, 1=Accepted, 2=Refused)
            migrationBuilder.AddColumn<int>(
                name: "GuarantorRequirementResponse",
                schema: "catalog",
                table: "Applications",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "GuarantorRequirementRespondedAt",
                schema: "catalog",
                table: "Applications",
                type: "timestamp with time zone",
                nullable: true);

            // Estado da candidatura antes do pedido obrigatório (restaurado na dispensa)
            migrationBuilder.AddColumn<int>(
                name: "PreGuarantorRequestStatus",
                schema: "catalog",
                table: "Applications",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GuarantorRequirementResponse",
                schema: "catalog",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "GuarantorRequirementRespondedAt",
                schema: "catalog",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "PreGuarantorRequestStatus",
                schema: "catalog",
                table: "Applications");
        }
    }
}
