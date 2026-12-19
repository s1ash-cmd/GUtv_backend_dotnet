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
