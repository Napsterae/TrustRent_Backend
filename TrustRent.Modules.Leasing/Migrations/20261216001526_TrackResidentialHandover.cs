using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class TrackResidentialHandover : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CoTenantHandoverAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ExtensionRequestedBy",
                schema: "leasing",
                table: "Leases",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LandlordHandoverAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LifecycleVersion",
                schema: "leasing",
                table: "Leases",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PropertyReleasedAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "TenantHandoverAt",
                schema: "leasing",
                table: "Leases",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CoTenantHandoverAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "ExtensionRequestedBy",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "LandlordHandoverAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "LifecycleVersion",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "PropertyReleasedAt",
                schema: "leasing",
                table: "Leases");

            migrationBuilder.DropColumn(
                name: "TenantHandoverAt",
                schema: "leasing",
                table: "Leases");
        }
    }
}
