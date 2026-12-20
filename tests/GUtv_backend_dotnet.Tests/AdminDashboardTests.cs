using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Tests;

public class AdminDashboardTests
{
    [Fact]
    public async Task SummaryCountsBookingsScheduleEquipmentUsersAndFeedbackUsingMoscowDay()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase("admin-dashboard-" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new AppDbContext(options);

        // 2026-06-15 12:00 MSK == 2026-06-15 09:00 UTC.
        // Studio day bounds: [2026-06-14 21:00 UTC, 2026-06-15 21:00 UTC).
        var nowUtc = new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Utc);

        var alice = new User { Login = "alice", Name = "Алиса", PasswordHash = "x", Role = UserRole.User, JoinYear = 2025 };
        var bob = new User { Login = "bob", Name = "Боб", PasswordHash = "x", Role = UserRole.Osnova, JoinYear = 2025, Banned = true };
        var admin = new User { Login = "admin", Name = "Админ", PasswordHash = "x", Role = UserRole.Admin, JoinYear = 2024 };
        db.Users.AddRange(alice, bob, admin);

        var cam = new EqModel { Name = "Sony FX3", Category = EqCategory.Camera, Access = EqAccess.User };
        var mic = new EqModel { Name = "Rode NTG", Category = EqCategory.Sound, Access = EqAccess.User };
        db.EqModels.AddRange(cam, mic);
        await db.SaveChangesAsync();

        var cam1 = new EqItem { EqModelId = cam.Id, InventoryNumber = "CAM-1", Operable = true };
        var cam2 = new EqItem { EqModelId = cam.Id, InventoryNumber = "CAM-2", Operable = false };
        var archived = new EqItem { EqModelId = mic.Id, InventoryNumber = "MIC-OLD", Operable = false, ArchivedAt = nowUtc.AddDays(-5) };
        var mic1 = new EqItem { EqModelId = mic.Id, InventoryNumber = "MIC-1", Operable = true };
        db.EqItems.AddRange(cam1, cam2, archived, mic1);
        await db.SaveChangesAsync();

        var oldOverdue = new Booking
        {
            UserId = alice.Id,
            Reason = "Старый архивный репортаж",
            Status = BookingStatus.Approved,
            StartTime = nowUtc.AddDays(-20),
            EndTime = nowUtc.AddDays(-18),
            WarningsJson = "{}",
        };
        var overdue = new Booking
        {
            UserId = alice.Id,
            Reason = "Просроченный репортаж",
            Status = BookingStatus.Approved,
            StartTime = nowUtc.AddDays(-2),
            EndTime = nowUtc.AddHours(-2), // 10:00 MSK today -> both overdue AND today's return!
            WarningsJson = "{}",
            BookingItems = [new BookingItem { EqItemId = cam1.Id, StartDate = nowUtc.AddDays(-2), EndDate = nowUtc.AddHours(-2) }],
        };
        var activeToday = new Booking
        {
            UserId = alice.Id,
            Reason = "Интервью в студии",
            Status = BookingStatus.Approved,
            StartTime = new DateTime(2026, 6, 14, 22, 0, 0, DateTimeKind.Utc), // 01:00 MSK today (pickup today!)
            EndTime = nowUtc.AddHours(3), // 15:00 MSK today (return today!)
            WarningsJson = """{"warnings":["Низкий заряд"]}""",
            BookingItems =
            [
                new BookingItem { EqItemId = cam1.Id, StartDate = nowUtc.AddHours(-1), EndDate = nowUtc.AddHours(3) },
                new BookingItem { EqItemId = mic1.Id, StartDate = nowUtc.AddHours(-1), EndDate = nowUtc.AddHours(3) },
            ],
        };
        var upcomingToday = new Booking
        {
            UserId = admin.Id,
            Reason = "Вечерняя съёмка",
            Status = BookingStatus.Approved,
            StartTime = nowUtc.AddHours(5), // 17:00 MSK today (pickup today)
            EndTime = nowUtc.AddDays(1), // tomorrow (not return today)
            WarningsJson = "{}",
        };
        var pendingLater = new Booking
        {
            UserId = alice.Id,
            Reason = "Поздняя заявка",
            Status = BookingStatus.Pending,
            StartTime = nowUtc.AddDays(3),
            EndTime = nowUtc.AddDays(4),
            WarningsJson = "{}",
        };
        var pendingSooner = new Booking
        {
            UserId = bob.Id,
            Reason = "Срочная заявка",
            Status = BookingStatus.Pending,
            StartTime = nowUtc.AddHours(4),
            EndTime = nowUtc.AddHours(6),
            WarningsJson = """{"availability":["Конфликт"]}""",
        };
        var completed = new Booking
        {
            UserId = alice.Id,
            Reason = "Завершённая",
            Status = BookingStatus.Completed,
            StartTime = nowUtc.AddDays(-5),
            EndTime = nowUtc.AddDays(-4),
            WarningsJson = "{}",
        };
        var cancelled = new Booking
        {
            UserId = alice.Id,
            Reason = "Отменённая",
            Status = BookingStatus.Cancelled,
            StartTime = nowUtc.AddHours(1),
            EndTime = nowUtc.AddHours(2),
            WarningsJson = "{}",
        };
        db.Bookings.AddRange(oldOverdue, overdue, activeToday, upcomingToday, pendingLater, pendingSooner, completed, cancelled);

        db.Feedbacks.AddRange(
            new Feedback
            {
                UserId = alice.Id,
                RequestId = Guid.NewGuid(),
                Kind = FeedbackKind.Problem,
                Subject = "Не включается свет",
                Message = "Подробности",
                Status = FeedbackStatus.New,
                CreatedAt = nowUtc.AddHours(-1),
            },
            new Feedback
            {
                UserId = bob.Id,
                RequestId = Guid.NewGuid(),
                Kind = FeedbackKind.Suggestion,
                Subject = "Добавить фильтры",
                Message = "Подробности",
                Status = FeedbackStatus.InProgress,
                CreatedAt = nowUtc.AddMinutes(-10),
            },
            new Feedback
            {
                UserId = alice.Id,
                RequestId = Guid.NewGuid(),
                Kind = FeedbackKind.Problem,
                Subject = "Закрытое обращение",
                Message = "Решено",
                Status = FeedbackStatus.Closed,
                CreatedAt = nowUtc.AddDays(-1),
            });
        await db.SaveChangesAsync();

        var summary = await new AdminDashboardService(db).GetSummaryAsync(nowUtc);

        Assert.Equal(nowUtc, summary.GeneratedAt);
        Assert.Equal(2, summary.PendingBookingsCount);
        Assert.Equal(2, summary.OverdueBookingsCount);
        Assert.Equal(1, summary.OldOverdueBookingsCount);
        Assert.Equal(1, summary.ActiveBookingsCount);
        Assert.Equal(2, summary.TodayPickupsCount);
        Assert.Equal(2, summary.TodayReturnsCount);

        Assert.Equal(1, summary.NewFeedbackCount);
        Assert.Equal(1, summary.InProgressFeedbackCount);

        Assert.Equal(2, summary.EquipmentModelsCount);
        Assert.Equal(3, summary.EquipmentUnitsCount); // archived excluded
        Assert.Equal(1, summary.InoperableUnitsCount); // archived inoperable excluded

        Assert.Equal(3, summary.TotalUsersCount);
        Assert.Equal(1, summary.BannedUsersCount);

        // Pending sorted by soonest StartTime first, with warning detection.
        Assert.Equal([pendingSooner.Id, pendingLater.Id], summary.PendingBookings.Select(b => b.Id).ToArray());
        Assert.True(summary.PendingBookings[0].HasWarnings);
        Assert.False(summary.PendingBookings[1].HasWarnings);

        // Overdue is ordered newest-first (most recent missed return at the top), preserving revision and equipment count.
        Assert.Equal([overdue.Id, oldOverdue.Id], summary.OverdueBookings.Select(b => b.Id).ToArray());
        Assert.Equal(1, summary.OverdueBookings[0].EquipmentCount);
        Assert.Equal(overdue.Revision, summary.OverdueBookings[0].Revision);

        // Today schedule contains all approved bookings starting or ending today MSK, ordered by StartTime.
        Assert.Equal([overdue.Id, activeToday.Id, upcomingToday.Id], summary.TodaySchedule.Select(b => b.Id).ToArray());
        Assert.Equal(2, summary.TodaySchedule[1].EquipmentCount);
        Assert.True(summary.TodaySchedule[1].HasWarnings);

        // Feedback prioritizes New over InProgress and excludes Closed.
        Assert.Equal(2, summary.OpenFeedback.Count);
        Assert.Equal(FeedbackStatus.New, summary.OpenFeedback[0].Status);
        Assert.Equal("Не включается свет", summary.OpenFeedback[0].Subject);
        Assert.Equal(FeedbackStatus.InProgress, summary.OpenFeedback[1].Status);
    }
}
