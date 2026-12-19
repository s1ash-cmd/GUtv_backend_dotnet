using GUtv_backend_dotnet.Data;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Services;

public sealed class SessionCleanupWorker(
    IServiceScopeFactory scopes,
    ILogger<SessionCleanupWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    public static Task<int> PurgeStaleSessionsAsync(AppDbContext db, DateTime utcNow, CancellationToken ct = default)
    {
        var cutoff = utcNow - Retention;
        return db.UserSessions
            .Where(s => s.ExpiresAt < cutoff || (s.RevokedAt != null && s.RevokedAt < cutoff))
            .ExecuteDeleteAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var deleted = await PurgeStaleSessionsAsync(db, DateTime.UtcNow, stoppingToken);
                if (deleted > 0)
                    logger.LogInformation("Purged {Count} expired or revoked user sessions", deleted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not purge expired or revoked user sessions");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
