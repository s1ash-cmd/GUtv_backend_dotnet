using GUtv_backend_dotnet.Data;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Services;

// Central registry of PostgreSQL transaction-scoped advisory locks.
// Strict acquisition order when holding multiple locks:
//   Cart (3) -> Booking (2) -> EquipmentModel (1)
internal enum AdvisoryLockGroup
{
    EquipmentModel = 1,
    Booking = 2,
    Cart = 3,
    UserRegistration = 4,
    AnnouncementDelivery = 5,
    AnnouncementPublish = 6,
    TelegramLink = 7,
    FeedbackUser = 8,
    UserAvatar = 9
}

internal static class AdvisoryLocks
{
    public static Task AcquireAsync(
        AppDbContext db,
        AdvisoryLockGroup group,
        int entityId,
        CancellationToken cancellationToken = default,
        bool executeOnRelationalTestProvider = false)
    {
        if (!db.Database.IsNpgsql() && !(executeOnRelationalTestProvider && db.Database.IsRelational()))
            return Task.CompletedTask;

        return db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({(int)group}, {entityId})",
            cancellationToken);
    }

    // Acquires multiple locks of the same group in deterministic ascending order in one PostgreSQL roundtrip.
    public static async Task AcquireManyAsync(
        AppDbContext db,
        AdvisoryLockGroup group,
        IReadOnlyList<int> sortedEntityIds,
        CancellationToken cancellationToken = default,
        bool executeOnRelationalTestProvider = false)
    {
        if (sortedEntityIds.Count == 0)
            return;

        if (sortedEntityIds.Count == 1 || !db.Database.IsNpgsql())
        {
            foreach (var entityId in sortedEntityIds)
                await AcquireAsync(db, group, entityId, cancellationToken, executeOnRelationalTestProvider);
            return;
        }

        var ids = sortedEntityIds is int[] array ? array : sortedEntityIds.ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({(int)group}, ordered.id) FROM (SELECT DISTINCT id FROM unnest({ids}) AS id ORDER BY id) AS ordered",
            cancellationToken);
    }

    public static async Task<bool> TryAcquireAsync(
        AppDbContext db,
        AdvisoryLockGroup group,
        int entityId,
        CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsNpgsql())
            return true;

        return await db.Database.SqlQuery<bool>(
            $"SELECT pg_try_advisory_xact_lock({(int)group}, {entityId}) AS \"Value\"")
            .SingleAsync(cancellationToken);
    }
}
