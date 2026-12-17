using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class RentIncreaseDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AgreementDeclaration",
                schema: "leasing",
                table: "RentIncreaseRequests",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DeliveryId",
                schema: "leasing",
                table: "RentIncreaseRequests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewReason",
                schema: "leasing",
                table: "RentIncreaseRequests",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RentIncreaseRequests_DeliveryId",
                schema: "leasing",
                table: "RentIncreaseRequests",
                column: "DeliveryId");

            migrationBuilder.CreateIndex(
                name: "UX_RentIncrease_Open",
                schema: "leasing",
                table: "RentIncreaseRequests",
                column: "LeaseId",
                unique: true,
                filter: "\"Status\" IN ('AwaitingDelivery', 'Scheduled')");

            migrationBuilder.AddForeignKey(
                name: "FK_RentIncreaseRequests_NoticeDeliveries_DeliveryId",
                schema: "leasing",
                table: "RentIncreaseRequests",
                column: "DeliveryId",
                principalSchema: "leasing",
                principalTable: "NoticeDeliveries",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_RentIncreaseRequests_NoticeDeliveries_DeliveryId",
                schema: "leasing",
                table: "RentIncreaseRequests");

            migrationBuilder.DropIndex(
                name: "IX_RentIncreaseRequests_DeliveryId",
                schema: "leasing",
                table: "RentIncreaseRequests");

            migrationBuilder.DropIndex(
                name: "UX_RentIncrease_Open",
                schema: "leasing",
                table: "RentIncreaseRequests");

            migrationBuilder.DropColumn(
                name: "AgreementDeclaration",
                schema: "leasing",
                table: "RentIncreaseRequests");

            migrationBuilder.DropColumn(
                name: "DeliveryId",
                schema: "leasing",
                table: "RentIncreaseRequests");

            migrationBuilder.DropColumn(
                name: "ReviewReason",
                schema: "leasing",
                table: "RentIncreaseRequests");
        }
    }
}
