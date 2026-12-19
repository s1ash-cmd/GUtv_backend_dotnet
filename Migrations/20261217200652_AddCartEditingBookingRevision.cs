using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GUtv_backend_dotnet.Migrations
{
    /// <inheritdoc />
    public partial class AddCartEditingBookingRevision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "EditingBookingRevision",
                table: "Carts",
                type: "integer",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Carts"
                SET "EditingBookingId" = NULL, "EditingBookingRevision" = NULL
                WHERE "EditingBookingId" IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM "Bookings" WHERE "Bookings"."Id" = "Carts"."EditingBookingId");
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Carts_EditingBookingId",
                table: "Carts",
                column: "EditingBookingId");

            migrationBuilder.AddForeignKey(
                name: "FK_Carts_Bookings_EditingBookingId",
                table: "Carts",
                column: "EditingBookingId",
                principalTable: "Bookings",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Carts_Bookings_EditingBookingId",
                table: "Carts");

            migrationBuilder.DropIndex(
                name: "IX_Carts_EditingBookingId",
                table: "Carts");

            migrationBuilder.DropColumn(
                name: "EditingBookingRevision",
                table: "Carts");
        }
    }
}
