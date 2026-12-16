using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class AdvanceRentAllocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AdvanceAtStart",
                schema: "leasing",
                table: "Leases",
                type: "boolean",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AdvanceRentPolicies",
                schema: "leasing",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    PermanentAtStart = table.Column<bool>(type: "boolean", nullable: false),
                    TemporaryAtStart = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdvanceRentPolicies", x => x.Id);
                });

            migrationBuilder.InsertData(
                schema: "leasing",
                table: "AdvanceRentPolicies",
                columns: new[] { "Id", "PermanentAtStart", "Revision", "TemporaryAtStart", "UpdatedAt", "UpdatedBy" },
                values: new object[] { 1, true, 0, true, null, null });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AdvanceRentPolicies",
                schema: "leasing");

            migrationBuilder.DropColumn(
                name: "AdvanceAtStart",
                schema: "leasing",
                table: "Leases");
        }
    }
}
