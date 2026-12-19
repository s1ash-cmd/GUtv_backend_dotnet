using System.Security.Cryptography;
using System.Text;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Services;

public class AnnouncementService(AppDbContext db, AnnouncementImageStore images)
{
    public const int MaxTitleLength = 100;
    public const int MaxBodyLength = 3000;

    public static void Validate(string title, string body)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > MaxTitleLength)
            throw new GraphQLException("Заголовок должен содержать от 1 до 100 символов");
        if (string.IsNullOrWhiteSpace(body) || body.Trim().Length > MaxBodyLength)
            throw new GraphQLException("Текст должен содержать от 1 до 3000 символов");
    }

    public async Task<List<Announcement>> GetAsync(int? beforeId, int take, CancellationToken ct)
    {
        return await db.Announcements.AsNoTracking()
            .Where(a => beforeId == null || a.Id < beforeId)
            .OrderByDescending(a => a.Id)
            .Take(Math.Clamp(take, 1, 50))
            .ToListAsync(ct);
    }

    public async Task<Announcement> PublishAsync(
        int authorId, Guid requestId, string title, string body, CancellationToken ct, string? imageBase64 = null)
    {
        Validate(title, body);
        if (requestId == Guid.Empty)
            throw new GraphQLException("Не указан идентификатор публикации");

        if (imageBase64 is not null && imageBase64.Length > (ImageFileStore.MaxFileSize + 2) / 3 * 4)
            throw new GraphQLException("Фото должно быть не больше 5 МБ");
        var photoHash = imageBase64 is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(imageBase64)));

        var normalizedTitle = title.Trim();
        var normalizedBody = body.Trim();

        // Fast pre-checks before encoding/saving image bytes so unauthorized or duplicate
        // requests never touch disk or hold a DB lock while processing images.
        var preAuthor = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == authorId, ct);
        if (preAuthor is null || preAuthor.Banned || preAuthor.Role != UserRole.Admin)
            throw new GraphQLException("Публиковать объявления могут только действующие администраторы");

        var preExisting = await db.Announcements.AsNoTracking().SingleOrDefaultAsync(a => a.RequestId == requestId, ct);
        if (preExisting is not null)
        {
            if (preExisting.AuthorId != authorId || preExisting.Title != normalizedTitle ||
                preExisting.Body != normalizedBody || preExisting.PhotoHash != photoHash)
                throw new GraphQLException("Этот идентификатор уже использован для другой публикации");
            return preExisting;
        }

        // Decode/encode the image outside the transaction and advisory lock.
        var photoUrl = imageBase64 is null ? null : await images.SaveAsync(imageBase64, ct);
        var committed = false;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // Serializes duplicate submissions, including a repeated Telegram callback.
            await AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.AnnouncementPublish, 0, ct, executeOnRelationalTestProvider: true);

            var author = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == authorId, ct);
            if (author is null || author.Banned || author.Role != UserRole.Admin)
                throw new GraphQLException("Публиковать объявления могут только действующие администраторы");

            var existing = await db.Announcements.AsNoTracking().SingleOrDefaultAsync(a => a.RequestId == requestId, ct);
            if (existing is not null)
            {
                if (existing.AuthorId != authorId || existing.Title != normalizedTitle ||
                    existing.Body != normalizedBody || existing.PhotoHash != photoHash)
                    throw new GraphQLException("Этот идентификатор уже использован для другой публикации");
                await transaction.CommitAsync(ct);
                // Another concurrent request already persisted this publication and its image.
                images.Delete(photoUrl);
                committed = true;
                return existing;
            }

            var announcement = new Announcement
            {
                Title = normalizedTitle, Body = normalizedBody, AuthorId = authorId,
                PhotoUrl = photoUrl, PhotoHash = photoHash,
                AuthorName = author.Name, CreatedAt = DateTime.UtcNow, RequestId = requestId
            };
            db.Announcements.Add(announcement);
            var chats = await db.Users.AsNoTracking()
                .Where(u => !u.Banned && u.TelegramChatId > 0)
                .Select(u => u.TelegramChatId!.Value).Distinct().ToListAsync(ct);
            db.AnnouncementDeliveries.AddRange(chats.Select(chat => new AnnouncementDelivery
            {
                Announcement = announcement, ChatId = chat, NextAttemptAt = announcement.CreatedAt
            }));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            committed = true;
            return announcement;
        }
        catch
        {
            db.ChangeTracker.Clear();
            if (!committed) images.Delete(photoUrl);
            throw;
        }
    }

    public async Task<bool> DeleteAsync(int announcementId, int adminId, CancellationToken ct)
    {
        if (announcementId <= 0)
            throw new GraphQLException("Некорректный идентификатор объявления");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            // Wait for an in-progress delivery claim/update before removing its announcement and queued messages.
            await AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.AnnouncementDelivery, 0, ct, executeOnRelationalTestProvider: true);

            var admin = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == adminId, ct);
            if (admin is null || admin.Banned || admin.Role != UserRole.Admin)
                throw new GraphQLException("Удалять объявления могут только действующие администраторы");

            var announcement = await db.Announcements.SingleOrDefaultAsync(a => a.Id == announcementId, ct);
            if (announcement is null)
                return false;

            db.Announcements.Remove(announcement);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            images.Delete(announcement.PhotoUrl);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw;
        }
    }
}
