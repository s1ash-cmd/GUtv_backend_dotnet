using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GUtv_backend_dotnet.Migrations
{
    /// <inheritdoc />
    public partial class AddPerformanceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FeedbackPhotos_FeedbackId",
                table: "FeedbackPhotos");

            migrationBuilder.DropIndex(
                name: "IX_EqPhotos_EqModelId",
                table: "EqPhotos");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_UserId",
                table: "Bookings");

            migrationBuilder.DropIndex(
                name: "IX_BookingItems_BookingId",
                table: "BookingItems");

            migrationBuilder.DropIndex(
                name: "IX_BookingItems_EqItemId",
                table: "BookingItems");

            migrationBuilder.CreateIndex(
                name: "IX_Users_Banned_Role",
                table: "Users",
                columns: new[] { "Banned", "Role" });

            migrationBuilder.CreateIndex(
                name: "IX_Feedbacks_Status_CreatedAt_Id",
                table: "Feedbacks",
                columns: new[] { "Status", "CreatedAt", "Id" },
                descending: new[] { false, true, true },
                filter: "\"Status\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_FeedbackPhotos_FeedbackId_Position",
                table: "FeedbackPhotos",
                columns: new[] { "FeedbackId", "Position" },
                filter: "\"FeedbackId\" IS NOT NULL")
                .Annotation("Npgsql:IndexInclude", new[] { "Id", "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_EqPhotos_EqModelId_Order",
                table: "EqPhotos",
                columns: new[] { "EqModelId", "Order" })
                .Annotation("Npgsql:IndexInclude", new[] { "Id", "Url" });

            migrationBuilder.CreateIndex(
                name: "IX_EqItems_EqModelId_Operable_Id",
                table: "EqItems",
                columns: new[] { "EqModelId", "Operable", "Id" },
                filter: "\"ArchivedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_Status_StartTime_EndTime_CreationTime_Id",
                table: "Bookings",
                columns: new[] { "Status", "StartTime", "EndTime", "CreationTime", "Id" },
                filter: "\"Status\" IN (0, 2)");

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_UserId_CreationTime_Id",
                table: "Bookings",
                columns: new[] { "UserId", "CreationTime", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_UserId_Status_CreationTime_Id",
                table: "Bookings",
                columns: new[] { "UserId", "Status", "CreationTime", "Id" },
                descending: new[] { false, false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_BookingItems_BookingId_Id",
                table: "BookingItems",
                columns: new[] { "BookingId", "Id" })
                .Annotation("Npgsql:IndexInclude", new[] { "EqItemId", "StartDate", "EndDate", "IsReturned" });

            migrationBuilder.CreateIndex(
                name: "IX_BookingItems_EndDate_StartDate",
                table: "BookingItems",
                columns: new[] { "EndDate", "StartDate" })
                .Annotation("Npgsql:IndexInclude", new[] { "BookingId", "EqItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_BookingItems_EqItemId_EndDate_StartDate",
                table: "BookingItems",
                columns: new[] { "EqItemId", "EndDate", "StartDate" })
                .Annotation("Npgsql:IndexInclude", new[] { "BookingId", "IsReturned" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Users_Banned_Role",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_Feedbacks_Status_CreatedAt_Id",
                table: "Feedbacks");

            migrationBuilder.DropIndex(
                name: "IX_FeedbackPhotos_FeedbackId_Position",
                table: "FeedbackPhotos");

            migrationBuilder.DropIndex(
                name: "IX_EqPhotos_EqModelId_Order",
                table: "EqPhotos");

            migrationBuilder.DropIndex(
                name: "IX_EqItems_EqModelId_Operable_Id",
                table: "EqItems");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_Status_StartTime_EndTime_CreationTime_Id",
                table: "Bookings");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_UserId_CreationTime_Id",
                table: "Bookings");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_UserId_Status_CreationTime_Id",
                table: "Bookings");

            migrationBuilder.DropIndex(
                name: "IX_BookingItems_BookingId_Id",
                table: "BookingItems");

            migrationBuilder.DropIndex(
                name: "IX_BookingItems_EndDate_StartDate",
                table: "BookingItems");

            migrationBuilder.DropIndex(
                name: "IX_BookingItems_EqItemId_EndDate_StartDate",
                table: "BookingItems");

            migrationBuilder.CreateIndex(
                name: "IX_FeedbackPhotos_FeedbackId",
                table: "FeedbackPhotos",
                column: "FeedbackId");

            migrationBuilder.CreateIndex(
                name: "IX_EqPhotos_EqModelId",
                table: "EqPhotos",
                column: "EqModelId");

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_UserId",
                table: "Bookings",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_BookingItems_BookingId",
                table: "BookingItems",
                column: "BookingId");

            migrationBuilder.CreateIndex(
                name: "IX_BookingItems_EqItemId",
                table: "BookingItems",
                column: "EqItemId");
        }
    }
}
