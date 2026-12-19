using System.Linq.Expressions;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services.Telegram;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Services;

public sealed class FeedbackService(AppDbContext db, FeedbackPhotoEncoder encoder, RequestRateLimiter rateLimiter,
    TelegramNotificationQueue? notificationQueue = null)
{
    public const int MaxPhotos = 10;
    public static readonly TimeSpan DraftLifetime = TimeSpan.FromDays(1);

    private static readonly Expression<Func<Feedback, FeedbackItem>> ToItem = item => new(
        item.Id, item.Kind, item.Subject, item.Message, item.Status, item.Reply, item.CreatedAt, item.Revision,
        new FeedbackAuthor(item.User.Name, item.User.Login, item.User.Role, item.User.AvatarSeed, item.User.AvatarUrl),
        item.Photos.OrderBy(photo => photo.Position).Select(photo => new FeedbackPhotoInfo(photo.Id, photo.Name)).ToList());

    public async Task<FeedbackPage> ListAsync(
        int? ownerId, int? beforeId, FeedbackKind? kind, FeedbackStatus? status, string? search, CancellationToken ct)
    {
        var query = db.Feedbacks.AsNoTracking();
        FeedbackCounts? counts = null;
        if (ownerId is int userId)
        {
            query = query.Where(item => item.UserId == userId);
        }
        else
        {
            var totals = await query.GroupBy(item => item.Status)
                .Select(group => new { Status = group.Key, Count = group.Count() })
                .ToDictionaryAsync(group => group.Status, group => group.Count, ct);
            counts = new FeedbackCounts(totals.GetValueOrDefault(FeedbackStatus.New),
                totals.GetValueOrDefault(FeedbackStatus.InProgress), totals.GetValueOrDefault(FeedbackStatus.Closed));
        }

        if (kind is { } feedbackKind) query = query.Where(item => item.Kind == feedbackKind);
        if (status is { } feedbackStatus) query = query.Where(item => item.Status == feedbackStatus);
        if (beforeId is int cursor) query = query.Where(item => item.Id < cursor);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            if (text.Length > 120) throw new GraphQLException("Поиск должен содержать не больше 120 символов");
            var id = int.TryParse(text.TrimStart('#', '№', ' '), out var number) ? number : 0;
            var pattern = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(item => item.Id == id || EF.Functions.ILike(item.Subject, pattern) ||
                EF.Functions.ILike(item.User.Name, pattern) || EF.Functions.ILike(item.User.Login, pattern));
        }

        const int pageSize = 20;
        var items = await query.OrderByDescending(item => item.Id).Take(pageSize + 1).Select(ToItem).ToListAsync(ct);
        int? nextCursor = null;
        if (items.Count > pageSize)
        {
            items.RemoveAt(pageSize);
            nextCursor = items[^1].Id;
        }
        return new FeedbackPage(items, nextCursor, counts);
    }

    public async Task<FeedbackItem> GetAsync(int id, int? ownerId, CancellationToken ct) =>
        await db.Feedbacks.AsNoTracking()
            .Where(item => item.Id == id && (ownerId == null || item.UserId == ownerId))
            .Select(ToItem).SingleOrDefaultAsync(ct)
        ?? throw new GraphQLException("Обращение не найдено");

    public async Task<string> GetPhotoAsync(int id, int userId, bool isAdmin, CancellationToken ct)
    {
        var bytes = await db.FeedbackPhotos.AsNoTracking()
            .Where(photo => photo.Id == id && photo.FeedbackId != null && (isAdmin || photo.UserId == userId))
            .Select(photo => photo.Content).SingleOrDefaultAsync(ct);
        return bytes is null ? throw new GraphQLException("Фото не найдено") : Convert.ToBase64String(bytes);
    }

    public async Task<bool> UploadPhotoAsync(
        int userId, Guid requestId, int position, string name, string imageBase64, CancellationToken ct)
    {
        if (requestId == Guid.Empty || position is < 0 or >= MaxPhotos)
            throw new GraphQLException("К обращению можно прикрепить до 10 фото");

        // Fast pre-checks outside the lock so retries and already-sent requests avoid encoding work.
        if (await db.FeedbackPhotos.AsNoTracking().AnyAsync(photo =>
            photo.UserId == userId && photo.RequestId == requestId && photo.Position == position, ct))
            return true;

        if (await db.Feedbacks.AsNoTracking().AnyAsync(item => item.UserId == userId && item.RequestId == requestId, ct))
            throw new GraphQLException("Это обращение уже отправлено");

        var displayName = System.IO.Path.GetFileName(name.Replace('\\', '/')).Replace("\0", "").Trim();
        if (displayName.Length == 0) displayName = "Фото";
        if (displayName.Length > 160) displayName = displayName[..160];

        // Encode outside the DB transaction/advisory lock so image CPU work never holds a DB connection lock.
        var content = await encoder.EncodeAsync(imageBase64, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await LockUserAsync(userId, ct);
            if (await db.FeedbackPhotos.AnyAsync(photo =>
                photo.UserId == userId && photo.RequestId == requestId && photo.Position == position, ct))
                return true;

            if (await db.Feedbacks.AnyAsync(item => item.UserId == userId && item.RequestId == requestId, ct))
                throw new GraphQLException("Это обращение уже отправлено");

            rateLimiter.Acquire(RateLimitPolicy.FeedbackUploadPerUser, userId.ToString());
            var pending = db.FeedbackPhotos.Where(photo => photo.UserId == userId && photo.FeedbackId == null);
            await pending.Where(photo => photo.CreatedAt < DateTime.UtcNow - DraftLifetime).ExecuteDeleteAsync(ct);
            if (await pending.CountAsync(ct) >= 60)
                throw new GraphQLException("Слишком много фото в незавершённых обращениях. Попробуйте позже");

            db.FeedbackPhotos.Add(new FeedbackPhoto
            {
                UserId = userId, RequestId = requestId, Position = position, Name = displayName,
                Content = content, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<FeedbackItem> CreateAsync(
        int userId, Guid requestId, FeedbackKind kind, string subject, string message, int photoCount, CancellationToken ct)
    {
        subject = subject.Trim();
        message = message.Trim();
        if (subject.Length is < 1 or > 120) throw new GraphQLException("Тема должна содержать от 1 до 120 символов");
        if (message.Length is < 10 or > 3000) throw new GraphQLException("Описание должно содержать от 10 до 3000 символов");
        if (requestId == Guid.Empty || !Enum.IsDefined(kind) || photoCount is < 0 or > MaxPhotos)
            throw new GraphQLException("Проверьте тип обращения и количество фото");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockUserAsync(userId, ct);
        var existingId = await db.Feedbacks.Where(item => item.UserId == userId && item.RequestId == requestId)
            .Select(item => (int?)item.Id).SingleOrDefaultAsync(ct);
        if (existingId is int id)
        {
            var existing = await GetAsync(id, userId, ct);
            if (existing.Kind != kind || existing.Subject != subject || existing.Message != message ||
                existing.Attachments.Count != photoCount)
                throw new GraphQLException("Этот идентификатор уже использован для другого обращения");
            return existing;
        }

        var staged = db.FeedbackPhotos.Where(photo =>
            photo.UserId == userId && photo.RequestId == requestId && photo.FeedbackId == null);
        var positions = await staged.Select(photo => photo.Position).OrderBy(position => position).ToListAsync(ct);
        if (!positions.SequenceEqual(Enumerable.Range(0, photoCount)))
            throw new GraphQLException("Фото не загрузились полностью. Повторите отправку");

        rateLimiter.Acquire(RateLimitPolicy.FeedbackCreatePerUser, userId.ToString());
        var feedback = new Feedback
        {
            UserId = userId, RequestId = requestId, Kind = kind, Subject = subject, Message = message,
            Status = FeedbackStatus.New, CreatedAt = DateTime.UtcNow
        };
        db.Feedbacks.Add(feedback);
        await db.SaveChangesAsync(ct);
        if (photoCount > 0)
        {
            var attached = await staged.ExecuteUpdateAsync(setters => setters.SetProperty(photo => photo.FeedbackId, feedback.Id), ct);
            if (attached != photoCount)
                throw new GraphQLException("Фото не загрузились полностью. Повторите отправку");
        }
        await tx.CommitAsync(ct);
        var feedbackId = feedback.Id;
        notificationQueue?.Enqueue((notifications, cancellationToken) =>
            notifications.NotifyAdminsNewFeedback(feedbackId, cancellationToken));
        return await GetAsync(feedback.Id, userId, ct);
    }

    public async Task<FeedbackItem> UpdateAsync(int id, int revision, FeedbackStatus status, string? reply, CancellationToken ct)
    {
        reply = reply?.Trim();
        if (!Enum.IsDefined(status) || reply?.Length > 3000)
            throw new GraphQLException("Проверьте статус и текст ответа. Максимум 3000 символов");

        var feedback = await db.Feedbacks.SingleOrDefaultAsync(item => item.Id == id, ct)
            ?? throw new GraphQLException("Обращение не найдено");
        if (feedback.Revision != revision) throw Changed();
        feedback.Status = status;
        feedback.Reply = string.IsNullOrEmpty(reply) ? null : reply;
        feedback.Revision++;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw Changed(); }
        return await GetAsync(id, null, ct);
    }

    // One lock per account prevents retries and concurrent uploads from racing the final submit.
    private Task LockUserAsync(int userId, CancellationToken ct) =>
        AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.FeedbackUser, userId, ct, executeOnRelationalTestProvider: true);

    private static GraphQLException Changed() => new(ErrorBuilder.New()
        .SetMessage("Обращение уже изменилось. Обновите его перед сохранением").SetCode("FEEDBACK_CHANGED").Build());
}
