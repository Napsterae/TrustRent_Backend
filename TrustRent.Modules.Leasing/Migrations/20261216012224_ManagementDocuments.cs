using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustRent.Modules.Leasing.Migrations
{
    /// <inheritdoc />
    public partial class ManagementDocuments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ManagementDocuments",
                schema: "leasing",
                columns: table => new
                {
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    LandlordId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    Hash = table.Column<string>(type: "text", nullable: false),
                    QuoteJson = table.Column<string>(type: "text", nullable: true),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RetryAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    ReviewedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReviewedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ReviewReference = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManagementDocuments", x => new { x.LeaseId, x.Kind });
                    table.ForeignKey(
                        name: "FK_ManagementDocuments_Leases_LeaseId",
                        column: x => x.LeaseId,
                        principalSchema: "leasing",
                        principalTable: "Leases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.Sql("""
                CREATE FUNCTION leasing.protect_management_document() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' OR
                       (OLD."LeaseId", OLD."Kind", OLD."LandlordId", OLD."RecordedAt", OLD."Body", OLD."Hash", OLD."QuoteJson")
                       IS DISTINCT FROM
                       (NEW."LeaseId", NEW."Kind", NEW."LandlordId", NEW."RecordedAt", NEW."Body", NEW."Hash", NEW."QuoteJson")
                    THEN
                        RAISE EXCEPTION 'Management document is immutable';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER protect_management_document BEFORE UPDATE OR DELETE ON leasing."ManagementDocuments"
                    FOR EACH ROW EXECUTE FUNCTION leasing.protect_management_document();
                """);

            migrationBuilder.CreateIndex(
                name: "IX_ManagementDocuments_Kind_ReviewedAt_RecordedAt",
                schema: "leasing",
                table: "ManagementDocuments",
                columns: new[] { "Kind", "ReviewedAt", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ManagementDocuments_SentAt_RetryAt",
                schema: "leasing",
                table: "ManagementDocuments",
                columns: new[] { "SentAt", "RetryAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ManagementDocuments",
                schema: "leasing");
            migrationBuilder.Sql("DROP FUNCTION leasing.protect_management_document();");
        }
    }
}
