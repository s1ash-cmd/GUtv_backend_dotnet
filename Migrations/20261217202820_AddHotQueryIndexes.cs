using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GUtv_backend_dotnet.Migrations
{
    /// <inheritdoc />
    public partial class AddHotQueryIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Users_TelegramChatId",
                table: "Users",
                column: "TelegramChatId",
                filter: "\"TelegramChatId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Users_TelegramLinkCode",
                table: "Users",
                column: "TelegramLinkCode",
                filter: "\"TelegramLinkCode\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_CreationTime_Id",
                table: "Bookings",
                columns: new[] { "CreationTime", "Id" },
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_Status_CreationTime_Id",
                table: "Bookings",
                columns: new[] { "Status", "CreationTime", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_Status_EndTime_StartTime",
                table: "Bookings",
                columns: new[] { "Status", "EndTime", "StartTime" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Users_TelegramChatId",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_Users_TelegramLinkCode",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_CreationTime_Id",
                table: "Bookings");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_Status_CreationTime_Id",
                table: "Bookings");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_Status_EndTime_StartTime",
                table: "Bookings");
        }
    }
}
