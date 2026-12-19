using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class TemporaryDocumentAudience : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Audience",
                schema: "leasing",
                table: "Documents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Slot",
                schema: "leasing",
                table: "Documents",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WarningRecipients",
                schema: "leasing",
                table: "Documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Documents_ScopeId_Slot",
                schema: "leasing",
                table: "Documents",
                columns: new[] { "ScopeId", "Slot" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Documents_ScopeId_Slot",
                schema: "leasing",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "Audience",
                schema: "leasing",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "Slot",
                schema: "leasing",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "WarningRecipients",
                schema: "leasing",
                table: "Documents");
        }
    }
}
