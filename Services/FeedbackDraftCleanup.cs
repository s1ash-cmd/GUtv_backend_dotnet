using GUtv_backend_dotnet.Data;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Services;

public sealed class FeedbackDraftCleanup(
    IServiceScopeFactory scopes, ILogger<FeedbackDraftCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var cutoff = DateTime.UtcNow - FeedbackService.DraftLifetime;
                await db.FeedbackPhotos.Where(photo => photo.FeedbackId == null && photo.CreatedAt < cutoff)
                    .ExecuteDeleteAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not remove expired feedback draft photos");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
