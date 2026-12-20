using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class ReviewCaseHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "NeedsModeration",
                schema: "leasing",
                table: "Reviews",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Reply",
                schema: "leasing",
                table: "Reviews",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReplyHidden",
                schema: "leasing",
                table: "Reviews",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ReviewAction",
                schema: "leasing",
                columns: table => new
                {
                    ReviewId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    OnReply = table.Column<bool>(type: "boolean", nullable: false),
                    Kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Text = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewAction", x => new { x.ReviewId, x.Sequence });
                    table.ForeignKey(
                        name: "FK_ReviewAction_Reviews_ReviewId",
                        column: x => x.ReviewId,
                        principalSchema: "leasing",
                        principalTable: "Reviews",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Reviews_NeedsModeration",
                schema: "leasing",
                table: "Reviews",
                column: "NeedsModeration");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewAction",
                schema: "leasing");

            migrationBuilder.DropIndex(
                name: "IX_Reviews_NeedsModeration",
                schema: "leasing",
                table: "Reviews");

            migrationBuilder.DropColumn(
                name: "NeedsModeration",
                schema: "leasing",
                table: "Reviews");

            migrationBuilder.DropColumn(
                name: "Reply",
                schema: "leasing",
                table: "Reviews");

            migrationBuilder.DropColumn(
                name: "ReplyHidden",
                schema: "leasing",
                table: "Reviews");
        }
    }
}
