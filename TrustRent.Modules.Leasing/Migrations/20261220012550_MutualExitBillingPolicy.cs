using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class MutualExitBillingPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MutualExitMode",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Prorate");

            migrationBuilder.UpdateData(
                schema: "leasing",
                table: "AdvanceRentPolicies",
                keyColumn: "Id",
                keyValue: 1,
                column: "MutualExitMode",
                value: "Prorate");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MutualExitMode",
                schema: "leasing",
                table: "AdvanceRentPolicies");
        }
    }
}
