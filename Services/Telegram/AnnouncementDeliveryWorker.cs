using System.Collections.Concurrent;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Services.Telegram.Commands;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace GUtv_backend_dotnet.Services.Telegram;

public class AnnouncementDeliveryWorker(
    IServiceScopeFactory scopeFactory,
    ITelegramBotClient bot,
    ILogger<AnnouncementDeliveryWorker> logger) : BackgroundService
{
    public const int MaxAttempts = 10;
    private const int MaxCachedPhotoFileIds = 200;
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, string> _photoFileIds = new(StringComparer.Ordinal);

    private sealed record ClaimedDelivery(
        int AnnouncementId,
        long ChatId,
        int Attempts,
        bool PhotoSent,
        string AuthorName,
        string Title,
        string Body,
        string? PhotoUrl);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(5);
            try
            {
                delay = await DeliverNextAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Announcement delivery queue failed"); }

            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    public async Task<TimeSpan> DeliverNextAsync(CancellationToken ct)
    {
        var claimed = await TryClaimNextDeliveryAsync(ct);
        if (claimed is null) return TimeSpan.FromSeconds(5);

        var delay = TimeSpan.FromMilliseconds(100);
        var sentAt = (DateTime?)null;
        var failed = false;
        var lastError = (string?)null;
        var nextAttemptAt = DateTime.UtcNow;
        var newAttempts = claimed.Attempts;
        var isFloodLimit = false;

        try
        {
            await SendAnnouncementAsync(claimed, ct);
            sentAt = DateTime.UtcNow;
            newAttempts = claimed.Attempts + 1;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Release the claim lease promptly on graceful shutdown if nothing was delivered yet.
            await ReleaseClaimAsync(claimed.AnnouncementId, claimed.ChatId);
            throw;
        }
        catch (Exception ex)
        {
            lastError = ex.Message[..Math.Min(ex.Message.Length, 1000)];
            if (ex is ApiRequestException { ErrorCode: 429 } limited)
            {
                // Flood limit applies bot-wide and should not exhaust the per-recipient attempt limit.
                isFloodLimit = true;
                delay = TimeSpan.FromSeconds(Math.Max(1, limited.Parameters?.RetryAfter ?? 30));
                nextAttemptAt = DateTime.UtcNow.Add(delay);
            }
            else
            {
                newAttempts = claimed.Attempts + 1;
                var isPermanentError =
                    ex is ApiRequestException { ErrorCode: 400 or 403 } or
                    FileNotFoundException or DirectoryNotFoundException or InvalidOperationException;
                failed = isPermanentError || newAttempts >= MaxAttempts;
                nextAttemptAt = DateTime.UtcNow.AddSeconds(
                    Math.Min(3600, 30 * Math.Pow(2, Math.Min(newAttempts, 7))));
            }

            logger.LogWarning(ex, "Announcement {Id} delivery failed for chat {ChatId} (attempt {Attempt}/{MaxAttempts})",
                claimed.AnnouncementId, claimed.ChatId, newAttempts, MaxAttempts);
        }

        // Persist delivery outcome even if shutdown was requested right after Telegram accepted the message.
        await PersistOutcomeAsync(
            claimed.AnnouncementId,
            claimed.ChatId,
            newAttempts,
            sentAt,
            failed,
            lastError,
            nextAttemptAt,
            isFloodLimit);

        return delay;
    }

    private async Task<ClaimedDelivery?> TryClaimNextDeliveryAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Coordinate workers across application instances while claiming the next row;
        // release the lock before doing any Telegram HTTP I/O.
        var locked = await AdvisoryLocks.TryAcquireAsync(
            db, AdvisoryLockGroup.AnnouncementDelivery, 0, ct);
        if (!locked) return null;

        var now = DateTime.UtcNow;
        while (true)
        {
            var delivery = await db.AnnouncementDeliveries.Include(d => d.Announcement)
                .Where(d => d.SentAt == null && !d.Failed && d.NextAttemptAt <= now)
                .OrderBy(d => d.NextAttemptAt).ThenBy(d => d.AnnouncementId)
                .FirstOrDefaultAsync(ct);
            if (delivery is null)
            {
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return null;
            }

            if (!await db.Users.AsNoTracking().AnyAsync(u => !u.Banned && u.TelegramChatId == delivery.ChatId, ct))
            {
                delivery.Failed = true;
                delivery.LastError = "Аккаунт отвязан или заблокирован";
                await db.SaveChangesAsync(ct);
                continue;
            }

            delivery.NextAttemptAt = now.Add(ClaimLease);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            return new ClaimedDelivery(
                delivery.AnnouncementId,
                delivery.ChatId,
                delivery.Attempts,
                delivery.PhotoSent,
                delivery.Announcement.AuthorName,
                delivery.Announcement.Title,
                delivery.Announcement.Body,
                delivery.Announcement.PhotoUrl);
        }
    }

    private async Task SendAnnouncementAsync(ClaimedDelivery claimed, CancellationToken ct)
    {
        var message = TelegramText.AnnouncementMessage(claimed.AuthorName, claimed.Title, claimed.Body);
        if (claimed.PhotoUrl is null)
        {
            await bot.SendMessage(claimed.ChatId, message.Text, entities: message.Entities, cancellationToken: ct);
            return;
        }

        var needsSeparateText = message.Text.Length > 1024;
        if (!needsSeparateText || !claimed.PhotoSent)
        {
            await SendAnnouncementPhotoAsync(
                claimed.ChatId,
                claimed.PhotoUrl,
                caption: needsSeparateText ? null : message.Text,
                captionEntities: needsSeparateText ? null : message.Entities,
                ct);
            if (needsSeparateText)
            {
                // Persist photo delivery stage immediately so a restart or retry after text failure
                // never sends a duplicate photo.
                await MarkPhotoSentAsync(claimed.AnnouncementId, claimed.ChatId);
            }
        }

        if (needsSeparateText)
            await bot.SendMessage(claimed.ChatId, message.Text, entities: message.Entities, cancellationToken: ct);
    }

    private async Task MarkPhotoSentAsync(int announcementId, long chatId)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.AnnouncementDeliveries
            .Where(d => d.AnnouncementId == announcementId && d.ChatId == chatId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.PhotoSent, true), CancellationToken.None);
    }

    private async Task SendAnnouncementPhotoAsync(
        long chatId, string photoUrl, string? caption, MessageEntity[]? captionEntities, CancellationToken ct)
    {
        if (_photoFileIds.TryGetValue(photoUrl, out var cachedFileId))
        {
            try
            {
                await bot.SendPhoto(
                    chatId,
                    InputFile.FromFileId(cachedFileId),
                    caption: caption,
                    captionEntities: captionEntities,
                    cancellationToken: ct);
                return;
            }
            catch (ApiRequestException ex) when (ex.ErrorCode == 400)
            {
                // Cached Telegram file_id expired or invalid — drop cache entry and fall back to upload once.
                _photoFileIds.TryRemove(new KeyValuePair<string, string>(photoUrl, cachedFileId));
            }
        }

        using var scope = scopeFactory.CreateScope();
        var images = scope.ServiceProvider.GetRequiredService<AnnouncementImageStore>();
        var filename = System.IO.Path.GetFileName(photoUrl);
        var path = images.GetPath(filename)
            ?? throw new InvalidOperationException("Фото объявления не найдено");

        await using var photo = File.OpenRead(path);
        using var decoded = await Image.LoadAsync(photo, ct);
        await using var jpeg = new MemoryStream();
        await decoded.SaveAsJpegAsync(jpeg, ct);
        jpeg.Position = 0;

        var sent = await bot.SendPhoto(
            chatId,
            InputFile.FromStream(jpeg, "photo.jpg"),
            caption: caption,
            captionEntities: captionEntities,
            cancellationToken: ct);

        var fileId = sent.Photo?.LastOrDefault()?.FileId;
        if (!string.IsNullOrWhiteSpace(fileId))
        {
            if (_photoFileIds.Count >= MaxCachedPhotoFileIds)
                _photoFileIds.Clear();
            _photoFileIds[photoUrl] = fileId;
        }
    }

    private async Task ReleaseClaimAsync(int announcementId, long chatId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.AnnouncementDeliveries
                .Where(d => d.AnnouncementId == announcementId && d.ChatId == chatId && d.SentAt == null && !d.Failed)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.NextAttemptAt, DateTime.UtcNow), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not release delivery claim for announcement {Id}, chat {ChatId}", announcementId, chatId);
        }
    }

    private async Task PersistOutcomeAsync(
        int announcementId,
        long chatId,
        int attempts,
        DateTime? sentAt,
        bool failed,
        string? lastError,
        DateTime nextAttemptAt,
        bool isFloodLimit)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        await AdvisoryLocks.AcquireAsync(
            db, AdvisoryLockGroup.AnnouncementDelivery, 0, CancellationToken.None);

        var delivery = await db.AnnouncementDeliveries
            .SingleOrDefaultAsync(d => d.AnnouncementId == announcementId && d.ChatId == chatId, CancellationToken.None);
        if (delivery is null)
        {
            await transaction.CommitAsync(CancellationToken.None);
            return;
        }

        delivery.Attempts = attempts;
        delivery.SentAt = sentAt;
        delivery.Failed = failed;
        delivery.LastError = lastError;
        delivery.NextAttemptAt = nextAttemptAt;

        if (isFloodLimit)
        {
            // Telegram's flood limit applies to the whole bot, not just one recipient.
            await db.AnnouncementDeliveries
                .Where(d => d.SentAt == null && !d.Failed && d.NextAttemptAt < nextAttemptAt)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.NextAttemptAt, nextAttemptAt), CancellationToken.None);
        }

        await db.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
    }
}
