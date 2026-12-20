using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class LandlordActivationPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LandlordActivationMode",
                schema: "leasing",
                table: "Leases",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LandlordCreditDays",
                schema: "leasing",
                table: "Leases",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LandlordActivationMode",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "text",
                nullable: false,
                defaultValue: "Credit");

            migrationBuilder.AddColumn<int>(
                name: "LandlordCreditDays",
                schema: "leasing",
                table: "AdvanceRentPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.UpdateData(
                schema: "leasing",
                table: "AdvanceRentPolicies",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "LandlordActivationMode", "LandlordCreditDays" },
                values: new object[] { "Credit", 30 });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LandlordActivationMode",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "LandlordCreditDays",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "LandlordActivationMode",
                schema: "leasing",
                table: "AdvanceRentPolicies");

            migrationBuilder.DropColumn(
                name: "LandlordCreditDays",
                schema: "leasing",
                table: "AdvanceRentPolicies");
        }
    }
}
