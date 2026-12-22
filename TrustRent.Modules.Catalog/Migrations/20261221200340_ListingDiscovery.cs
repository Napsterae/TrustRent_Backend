using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class ListingDiscovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ListingCycleStartedAt",
                schema: "catalog",
                table: "Properties",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PublishedInCycleAt",
                schema: "catalog",
                table: "Properties",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""UPDATE catalog."Properties" SET "PublishedInCycleAt" = "CreatedAt" WHERE "IsPublic" """);

            migrationBuilder.CreateTable(
                name: "DigestMatches",
                schema: "catalog",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClaimedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DigestMatches", x => new { x.UserId, x.PropertyId, x.PublishedAt });
                });

            migrationBuilder.CreateTable(
                name: "DiscoveryPreferences",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StatisticsConsentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastDigestAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastFailureAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoveryPreferences", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ListingVisits",
                schema: "catalog",
                columns: table => new
                {
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    ViewedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ListingVisits", x => new { x.PropertyId, x.UserId, x.Day });
                });

            migrationBuilder.CreateTable(
                name: "SavedHomes",
                schema: "catalog",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    SavedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UnavailableSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SavedHomes", x => new { x.UserId, x.PropertyId });
                });

            migrationBuilder.CreateTable(
                name: "SavedSearches",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    FilterKey = table.Column<string>(type: "text", nullable: false),
                    ProtectedFilters = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Frequency = table.Column<string>(type: "text", nullable: false),
                    OptedInAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PausedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastCheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SavedSearches", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DigestMatches_ClaimedAt",
                schema: "catalog",
                table: "DigestMatches",
                column: "ClaimedAt");

            migrationBuilder.CreateIndex(
                name: "IX_ListingVisits_Day",
                schema: "catalog",
                table: "ListingVisits",
                column: "Day");

            migrationBuilder.CreateIndex(
                name: "IX_SavedHomes_PropertyId_SavedAt",
                schema: "catalog",
                table: "SavedHomes",
                columns: new[] { "PropertyId", "SavedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SavedSearches_ExpiresAt",
                schema: "catalog",
                table: "SavedSearches",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_SavedSearches_UserId_FilterKey",
                schema: "catalog",
                table: "SavedSearches",
                columns: new[] { "UserId", "FilterKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DigestMatches",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "DiscoveryPreferences",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "ListingVisits",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "SavedHomes",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "SavedSearches",
                schema: "catalog");

            migrationBuilder.DropColumn(
                name: "ListingCycleStartedAt",
                schema: "catalog",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "PublishedInCycleAt",
                schema: "catalog",
                table: "Properties");
        }
    }
}
