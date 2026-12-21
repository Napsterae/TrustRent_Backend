using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class PrivateListingDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

            migrationBuilder.CreateTable(
                name: "ListingDrafts",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    SavedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WarnAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WarnedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ProtectedData = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ListingDrafts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DraftBlobs",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DraftId = table.Column<Guid>(type: "uuid", nullable: true),
                    CleanupAfter = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    KeyId = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DraftBlobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DraftBlobs_ListingDrafts_DraftId",
                        column: x => x.DraftId,
                        principalSchema: "catalog",
                        principalTable: "ListingDrafts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DraftBlobs_DraftId_CleanupAfter",
                schema: "catalog",
                table: "DraftBlobs",
                columns: new[] { "DraftId", "CleanupAfter" });

            migrationBuilder.CreateIndex(
                name: "IX_ListingDrafts_ExpiresAt",
                schema: "catalog",
                table: "ListingDrafts",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_ListingDrafts_OwnerId_ExpiresAt",
                schema: "catalog",
                table: "ListingDrafts",
                columns: new[] { "OwnerId", "ExpiresAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DraftBlobs",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "ListingDrafts",
                schema: "catalog");

        }
    }
}
