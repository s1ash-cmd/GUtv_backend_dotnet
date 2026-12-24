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
        var oldOverdueCutoffUtc = nowUtc.AddDays(-OldOverdueThresholdDays);

        if (db.Database.IsNpgsql())
            return await GetSummaryNpgsqlAsync(nowUtc, oldOverdueCutoffUtc, todayStartUtc, todayEndUtc, cancellationToken);

        var bookings = db.Bookings.AsNoTracking();
        var pendingQuery = bookings.Where(b => b.Status == BookingStatus.Pending);
        var overdueQuery = bookings.Where(b => b.Status == BookingStatus.Approved && b.EndTime < nowUtc);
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

    private Task<AdminDashboardSummary> GetSummaryNpgsqlAsync(
        DateTime nowUtc,
        DateTime oldOverdueCutoffUtc,
        DateTime todayStartUtc,
        DateTime todayEndUtc,
        CancellationToken cancellationToken) =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            await using var batch = new Npgsql.NpgsqlBatch(connection, transaction);

            batch.AddCommand("""
                SELECT
                    b."Pending",
                    b."Overdue",
                    b."OldOverdue",
                    b."Active",
                    b."TodayPickups",
                    b."TodayReturns",
                    f."NewFeedback",
                    f."InProgressFeedback",
                    (SELECT COUNT(*)::int FROM "EqModels") AS "EqModels",
                    ei."Units",
                    ei."Inoperable",
                    u."TotalUsers",
                    u."BannedUsers"
                FROM (
                    SELECT
                        COUNT(*) FILTER (WHERE "Status" = 0)::int AS "Pending",
                        COUNT(*) FILTER (WHERE "Status" = 2 AND "EndTime" < @nowUtc)::int AS "Overdue",
                        COUNT(*) FILTER (WHERE "Status" = 2 AND "EndTime" < @oldOverdueCutoffUtc)::int AS "OldOverdue",
                        COUNT(*) FILTER (WHERE "Status" = 2 AND "StartTime" <= @nowUtc AND "EndTime" >= @nowUtc)::int AS "Active",
                        COUNT(*) FILTER (WHERE "Status" = 2 AND "StartTime" >= @todayStartUtc AND "StartTime" < @todayEndUtc)::int AS "TodayPickups",
                        COUNT(*) FILTER (WHERE "Status" = 2 AND "EndTime" >= @todayStartUtc AND "EndTime" < @todayEndUtc)::int AS "TodayReturns"
                    FROM "Bookings"
                    WHERE "Status" IN (0, 2)
                ) b
                CROSS JOIN (
                    SELECT
                        COUNT(*) FILTER (WHERE "Status" = 0)::int AS "NewFeedback",
                        COUNT(*) FILTER (WHERE "Status" = 1)::int AS "InProgressFeedback"
                    FROM "Feedbacks"
                    WHERE "Status" IN (0, 1)
                ) f
                CROSS JOIN (
                    SELECT
                        COUNT(*)::int AS "Units",
                        COUNT(*) FILTER (WHERE NOT "Operable")::int AS "Inoperable"
                    FROM "EqItems"
                    WHERE "ArchivedAt" IS NULL
                ) ei
                CROSS JOIN (
                    SELECT
                        COUNT(*)::int AS "TotalUsers",
                        COUNT(*) FILTER (WHERE "Banned")::int AS "BannedUsers"
                    FROM "Users"
                ) u
                """)
                .WithParam("nowUtc", nowUtc)
                .WithParam("oldOverdueCutoffUtc", oldOverdueCutoffUtc)
                .WithParam("todayStartUtc", todayStartUtc)
                .WithParam("todayEndUtc", todayEndUtc);

            batch.AddCommand("""
                SELECT b."Id", b."Revision", b."Reason", b."StartTime", b."EndTime", b."Status",
                       (SELECT COUNT(*)::int FROM "BookingItems" bi WHERE bi."BookingId" = b."Id") AS "EquipmentCount",
                       b."WarningsJson",
                       u."Name", u."Login", u."Role", u."AvatarSeed", u."AvatarUrl"
                FROM (
                    SELECT "Id", "Revision", "Reason", "StartTime", "EndTime", "Status", "WarningsJson", "UserId", "CreationTime"
                    FROM "Bookings"
                    WHERE "Status" = 0
                    ORDER BY "StartTime", "CreationTime", "Id"
                    LIMIT @limit
                ) b
                INNER JOIN "Users" u ON u."Id" = b."UserId"
                ORDER BY b."StartTime", b."CreationTime", b."Id"
                """)
                .WithParam("limit", PendingLimit);

            batch.AddCommand("""
                SELECT b."Id", b."Revision", b."Reason", b."StartTime", b."EndTime", b."Status",
                       (SELECT COUNT(*)::int FROM "BookingItems" bi WHERE bi."BookingId" = b."Id") AS "EquipmentCount",
                       b."WarningsJson",
                       u."Name", u."Login", u."Role", u."AvatarSeed", u."AvatarUrl"
                FROM (
                    SELECT "Id", "Revision", "Reason", "StartTime", "EndTime", "Status", "WarningsJson", "UserId"
                    FROM "Bookings"
                    WHERE "Status" = 2 AND "EndTime" < @nowUtc
                    ORDER BY "EndTime" DESC, "Id" DESC
                    LIMIT @limit
                ) b
                INNER JOIN "Users" u ON u."Id" = b."UserId"
                ORDER BY b."EndTime" DESC, b."Id" DESC
                """)
                .WithParam("nowUtc", nowUtc)
                .WithParam("limit", OverdueLimit);

            batch.AddCommand("""
                SELECT b."Id", b."Revision", b."Reason", b."StartTime", b."EndTime", b."Status",
                       (SELECT COUNT(*)::int FROM "BookingItems" bi WHERE bi."BookingId" = b."Id") AS "EquipmentCount",
                       b."WarningsJson",
                       u."Name", u."Login", u."Role", u."AvatarSeed", u."AvatarUrl"
                FROM (
                    SELECT "Id", "Revision", "Reason", "StartTime", "EndTime", "Status", "WarningsJson", "UserId"
                    FROM "Bookings"
                    WHERE "Status" = 2 AND (
                        ("StartTime" >= @todayStartUtc AND "StartTime" < @todayEndUtc) OR
                        ("EndTime" >= @todayStartUtc AND "EndTime" < @todayEndUtc)
                    )
                    ORDER BY "StartTime", "EndTime", "Id"
                    LIMIT @limit
                ) b
                INNER JOIN "Users" u ON u."Id" = b."UserId"
                ORDER BY b."StartTime", b."EndTime", b."Id"
                """)
                .WithParam("todayStartUtc", todayStartUtc)
                .WithParam("todayEndUtc", todayEndUtc)
                .WithParam("limit", ScheduleLimit);

            batch.AddCommand("""
                SELECT f."Id", f."Kind", f."Subject", f."Status", f."CreatedAt", u."Name", u."Login"
                FROM (
                    SELECT "Id", "Kind", "Subject", "Status", "CreatedAt", "UserId"
                    FROM "Feedbacks"
                    WHERE "Status" IN (0, 1)
                    ORDER BY "Status", "CreatedAt" DESC, "Id" DESC
                    LIMIT @limit
                ) f
                INNER JOIN "Users" u ON u."Id" = f."UserId"
                ORDER BY f."Status", f."CreatedAt" DESC, f."Id" DESC
                """)
                .WithParam("limit", FeedbackLimit);

            await using var reader = await batch.ExecuteReaderAsync(ct);

            int pendingCount = 0, overdueCount = 0, oldOverdueCount = 0, activeCount = 0;
            int todayPickups = 0, todayReturns = 0, newFeedback = 0, inProgressFeedback = 0;
            int modelsCount = 0, unitsCount = 0, inoperableCount = 0, totalUsers = 0, bannedUsers = 0;

            if (await reader.ReadAsync(ct))
            {
                pendingCount = reader.GetInt32(0);
                overdueCount = reader.GetInt32(1);
                oldOverdueCount = reader.GetInt32(2);
                activeCount = reader.GetInt32(3);
                todayPickups = reader.GetInt32(4);
                todayReturns = reader.GetInt32(5);
                newFeedback = reader.GetInt32(6);
                inProgressFeedback = reader.GetInt32(7);
                modelsCount = reader.GetInt32(8);
                unitsCount = reader.GetInt32(9);
                inoperableCount = reader.GetInt32(10);
                totalUsers = reader.GetInt32(11);
                bannedUsers = reader.GetInt32(12);
            }

            await reader.NextResultAsync(ct);
            var pendingBookings = await ReadDashboardBookingsAsync(reader, PendingLimit, ct);

            await reader.NextResultAsync(ct);
            var overdueBookings = await ReadDashboardBookingsAsync(reader, OverdueLimit, ct);

            await reader.NextResultAsync(ct);
            var todaySchedule = await ReadDashboardBookingsAsync(reader, ScheduleLimit, ct);

            await reader.NextResultAsync(ct);
            var openFeedback = new List<AdminDashboardFeedback>(FeedbackLimit);
            while (await reader.ReadAsync(ct))
            {
                openFeedback.Add(new AdminDashboardFeedback(
                    reader.GetInt32(0),
                    (FeedbackKind)reader.GetInt32(1),
                    reader.GetString(2),
                    (FeedbackStatus)reader.GetInt32(3),
                    reader.GetUtcDateTime(4),
                    reader.GetString(5),
                    reader.GetString(6)));
            }

            return new AdminDashboardSummary(
                nowUtc,
                pendingCount,
                overdueCount,
                oldOverdueCount,
                activeCount,
                todayPickups,
                todayReturns,
                newFeedback,
                inProgressFeedback,
                modelsCount,
                unitsCount,
                inoperableCount,
                totalUsers,
                bannedUsers,
                pendingBookings,
                overdueBookings,
                todaySchedule,
                openFeedback);
        }, cancellationToken);

    private static async Task<List<AdminDashboardBooking>> ReadDashboardBookingsAsync(
        System.Data.Common.DbDataReader reader,
        int capacity,
        CancellationToken ct)
    {
        var items = new List<AdminDashboardBooking>(capacity);
        while (await reader.ReadAsync(ct))
        {
            items.Add(new AdminDashboardBooking(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetUtcDateTime(3),
                reader.GetUtcDateTime(4),
                (BookingStatus)reader.GetInt32(5),
                reader.GetInt32(6),
                HasWarnings(reader.GetNullableString(7)),
                reader.GetString(8),
                reader.GetString(9),
                (UserRole)reader.GetInt32(10),
                reader.GetNullableString(11),
                reader.GetNullableString(12)));
        }
        return items;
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
