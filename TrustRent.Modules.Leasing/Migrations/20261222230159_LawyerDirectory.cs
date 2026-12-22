using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class LawyerDirectory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ListedAt",
                schema: "leasing",
                table: "RepairPartners",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepairPartners_Revision",
                schema: "leasing",
                table: "RepairPartners",
                column: "Revision",
                unique: true,
                filter: "\"ListedAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RepairPartners_Revision",
                schema: "leasing",
                table: "RepairPartners");

            migrationBuilder.DropColumn(
                name: "ListedAt",
                schema: "leasing",
                table: "RepairPartners");
        }
    }
}
