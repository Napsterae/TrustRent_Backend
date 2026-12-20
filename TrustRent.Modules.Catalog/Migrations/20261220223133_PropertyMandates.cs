using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class PropertyMandates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AdditionalOwners",
                schema: "catalog",
                table: "Properties",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "AuthorityComplete",
                schema: "catalog",
                table: "Properties",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "AuthorityConcurrency",
                schema: "catalog",
                table: "Properties",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "AuthorityRevision",
                schema: "catalog",
                table: "Properties",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.Sql("""
                UPDATE catalog."Properties"
                SET "AdditionalOwners" = "ExtractedHolderCount" - 1, "IsPublic" = FALSE,
                    "AuthorityRevision" = gen_random_uuid()
                WHERE "ExtractedHolderCount" > 1;
                """);

            migrationBuilder.CreateTable(
                name: "OwnerMandates",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ManagerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Email = table.Column<string>(type: "text", nullable: false),
                    Nif = table.Column<string>(type: "text", nullable: false),
                    IssuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    InviteUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    OriginalLocator = table.Column<string>(type: "text", nullable: false),
                    TermsHash = table.Column<string>(type: "text", nullable: false),
                    EnvelopeId = table.Column<string>(type: "text", nullable: true),
                    Recipient = table.Column<string>(type: "text", nullable: true),
                    OpenedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConventionVersion = table.Column<string>(type: "text", nullable: true),
                    SignedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SignedLocator = table.Column<string>(type: "text", nullable: true),
                    SignedHash = table.Column<string>(type: "text", nullable: true),
                    AuditHash = table.Column<string>(type: "text", nullable: true),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClosedBy = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OwnerMandates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OwnerMandates_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalSchema: "catalog",
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OwnerMandates_EnvelopeId",
                schema: "catalog",
                table: "OwnerMandates",
                column: "EnvelopeId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OwnerMandates_PropertyId_Revision",
                schema: "catalog",
                table: "OwnerMandates",
                columns: new[] { "PropertyId", "Revision" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OwnerMandates",
                schema: "catalog");

            migrationBuilder.DropColumn(
                name: "AdditionalOwners",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "AuthorityComplete",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "AuthorityConcurrency",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "AuthorityRevision",
                schema: "catalog",
                table: "Properties");
        }
    }
}
