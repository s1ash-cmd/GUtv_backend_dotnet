using System.Text.Json;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Services;

public sealed class AdminDashboardService(AppDbContext db)
{
    private const int PendingLimit = 8;
    private const int OverdueLimit = 8;
    private const int ScheduleLimit = 12;
    private const int FeedbackLimit = 6;
    public const int OldOverdueThresholdDays = 7;

    private static readonly TimeZoneInfo StudioTimeZone =
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    public async Task<AdminDashboardSummary> GetSummaryAsync(
        DateTime? now = null,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.SpecifyKind(now ?? DateTime.UtcNow, DateTimeKind.Utc);
        var studioNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, StudioTimeZone);
        var studioDayStart = DateTime.SpecifyKind(studioNow.Date, DateTimeKind.Unspecified);
        var todayStartUtc = TimeZoneInfo.ConvertTimeToUtc(studioDayStart, StudioTimeZone);
        var todayEndUtc = TimeZoneInfo.ConvertTimeToUtc(studioDayStart.AddDays(1), StudioTimeZone);

        var bookings = db.Bookings.AsNoTracking();
        var pendingQuery = bookings.Where(b => b.Status == BookingStatus.Pending);
        var overdueQuery = bookings.Where(b => b.Status == BookingStatus.Approved && b.EndTime < nowUtc);
        var oldOverdueCutoffUtc = nowUtc.AddDays(-OldOverdueThresholdDays);
        var oldOverdueQuery = bookings.Where(b => b.Status == BookingStatus.Approved && b.EndTime < oldOverdueCutoffUtc);
        var activeQuery = bookings.Where(b =>
            b.Status == BookingStatus.Approved && b.StartTime <= nowUtc && b.EndTime >= nowUtc);
        var todayPickupsQuery = bookings.Where(b =>
            b.Status == BookingStatus.Approved && b.StartTime >= todayStartUtc && b.StartTime < todayEndUtc);
        var todayReturnsQuery = bookings.Where(b =>
            b.Status == BookingStatus.Approved && b.EndTime >= todayStartUtc && b.EndTime < todayEndUtc);
        var todayScheduleQuery = bookings.Where(b =>
            b.Status == BookingStatus.Approved &&
            ((b.StartTime >= todayStartUtc && b.StartTime < todayEndUtc) ||
             (b.EndTime >= todayStartUtc && b.EndTime < todayEndUtc)));

        var pendingBookingsCount = await pendingQuery.CountAsync(cancellationToken);
        var overdueBookingsCount = await overdueQuery.CountAsync(cancellationToken);
        var oldOverdueBookingsCount = await oldOverdueQuery.CountAsync(cancellationToken);
        var activeBookingsCount = await activeQuery.CountAsync(cancellationToken);
        var todayPickupsCount = await todayPickupsQuery.CountAsync(cancellationToken);
        var todayReturnsCount = await todayReturnsQuery.CountAsync(cancellationToken);

        var feedbackCounts = await db.Feedbacks.AsNoTracking()
            .Where(f => f.Status == FeedbackStatus.New || f.Status == FeedbackStatus.InProgress)
            .GroupBy(f => f.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var newFeedbackCount = feedbackCounts.FirstOrDefault(x => x.Status == FeedbackStatus.New)?.Count ?? 0;
        var inProgressFeedbackCount = feedbackCounts.FirstOrDefault(x => x.Status == FeedbackStatus.InProgress)?.Count ?? 0;

        var equipmentModelsCount = await db.EqModels.AsNoTracking().CountAsync(cancellationToken);
        var activeUnits = db.EqItems.AsNoTracking().Where(item => item.ArchivedAt == null);
        var equipmentUnitsCount = await activeUnits.CountAsync(cancellationToken);
        var inoperableUnitsCount = await activeUnits.CountAsync(item => !item.Operable, cancellationToken);

        var totalUsersCount = await db.Users.AsNoTracking().CountAsync(cancellationToken);
        var bannedUsersCount = await db.Users.AsNoTracking().CountAsync(user => user.Banned, cancellationToken);

        var pendingBookings = await ProjectBookingsAsync(
            pendingQuery
                .OrderBy(b => b.StartTime)
                .ThenBy(b => b.CreationTime)
                .ThenBy(b => b.Id)
                .Take(PendingLimit),
            cancellationToken);

        var overdueBookings = await ProjectBookingsAsync(
            overdueQuery
                .OrderByDescending(b => b.EndTime)
                .ThenByDescending(b => b.Id)
                .Take(OverdueLimit),
            cancellationToken);

        var todaySchedule = await ProjectBookingsAsync(
            todayScheduleQuery
                .OrderBy(b => b.StartTime)
                .ThenBy(b => b.EndTime)
                .ThenBy(b => b.Id)
                .Take(ScheduleLimit),
            cancellationToken);

        var openFeedback = await db.Feedbacks.AsNoTracking()
            .Where(f => f.Status == FeedbackStatus.New || f.Status == FeedbackStatus.InProgress)
            .OrderBy(f => f.Status)
            .ThenByDescending(f => f.CreatedAt)
            .ThenByDescending(f => f.Id)
            .Take(FeedbackLimit)
            .Select(f => new AdminDashboardFeedback(
                f.Id,
                f.Kind,
                f.Subject,
                f.Status,
                f.CreatedAt,
                f.User.Name,
                f.User.Login))
            .ToListAsync(cancellationToken);

        return new AdminDashboardSummary(
            nowUtc,
            pendingBookingsCount,
            overdueBookingsCount,
            oldOverdueBookingsCount,
            activeBookingsCount,
            todayPickupsCount,
            todayReturnsCount,
            newFeedbackCount,
            inProgressFeedbackCount,
            equipmentModelsCount,
            equipmentUnitsCount,
            inoperableUnitsCount,
            totalUsersCount,
            bannedUsersCount,
            pendingBookings,
            overdueBookings,
            todaySchedule,
            openFeedback);
    }

    private static async Task<List<AdminDashboardBooking>> ProjectBookingsAsync(
        IQueryable<Booking> query,
        CancellationToken cancellationToken)
    {
        var rows = await query
            .Select(b => new
            {
                b.Id,
                b.Revision,
                b.Reason,
                b.StartTime,
                b.EndTime,
                b.Status,
                EquipmentCount = b.BookingItems.Count,
                b.WarningsJson,
                UserName = b.User.Name,
                b.User.Login,
                UserRole = b.User.Role,
                UserAvatarSeed = b.User.AvatarSeed,
                UserAvatarUrl = b.User.AvatarUrl,
            })
            .ToListAsync(cancellationToken);

        return rows.Select(row => new AdminDashboardBooking(
            row.Id,
            row.Revision,
            row.Reason,
            row.StartTime,
            row.EndTime,
            row.Status,
            row.EquipmentCount,
            HasWarnings(row.WarningsJson),
            row.UserName,
            row.Login,
            row.UserRole,
            row.UserAvatarSeed,
            row.UserAvatarUrl)).ToList();
    }

    private static bool HasWarnings(string? warningsJson)
    {
        if (string.IsNullOrWhiteSpace(warningsJson))
            return false;

        var trimmed = warningsJson.Trim();
        if (trimmed is "{}" or "[]")
            return false;

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            return document.RootElement.ValueKind switch
            {
                JsonValueKind.Object => document.RootElement.EnumerateObject().Any(property =>
                    property.Value.ValueKind switch
                    {
                        JsonValueKind.Array => property.Value.GetArrayLength() > 0,
                        JsonValueKind.String => !string.IsNullOrWhiteSpace(property.Value.GetString()),
                        JsonValueKind.Null or JsonValueKind.Undefined => false,
                        _ => true,
                    }),
                JsonValueKind.Array => document.RootElement.GetArrayLength() > 0,
                _ => false,
            };
        }
        catch (JsonException)
        {
            return true;
        }
    }
}
