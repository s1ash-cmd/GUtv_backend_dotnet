using System.Linq.Expressions;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services.Telegram;
using Microsoft.EntityFrameworkCore;
using Npgsql;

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
        if (db.Database.IsNpgsql())
            return await ListNpgsqlAsync(ownerId, beforeId, kind, status, search, ct);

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
            query = query.Where(item => item.Id == id || EF.Functions.ILike(item.Subject, pattern, "\\") ||
                EF.Functions.ILike(item.User.Name, pattern, "\\") || EF.Functions.ILike(item.User.Login, pattern, "\\"));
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

    private Task<FeedbackPage> ListNpgsqlAsync(
        int? ownerId, int? beforeId, FeedbackKind? kind, FeedbackStatus? status, string? search, CancellationToken ct)
    {
        string? pattern = null;
        int searchId = 0;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            if (text.Length > 120) throw new GraphQLException("Поиск должен содержать не больше 120 символов");
            searchId = int.TryParse(text.TrimStart('#', '№', ' '), out var number) ? number : 0;
            pattern = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        }

        return PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, token) =>
        {
            const int pageSize = 20;
            var filters = new List<string>(5);
            if (ownerId.HasValue) filters.Add("f.\"UserId\" = @ownerId");
            if (kind.HasValue) filters.Add("f.\"Kind\" = @kind");
            if (status.HasValue) filters.Add("f.\"Status\" = @status");
            if (beforeId.HasValue) filters.Add("f.\"Id\" < @beforeId");
            if (pattern is not null)
            {
                filters.Add(@"(f.""Id"" = @searchId OR f.""Subject"" ILIKE @pattern ESCAPE '\' OR u.""Name"" ILIKE @pattern ESCAPE '\' OR u.""Login"" ILIKE @pattern ESCAPE '\')");
            }
            var whereSql = filters.Count == 0 ? "" : "WHERE " + string.Join(" AND ", filters);

            await using var batch = new NpgsqlBatch(connection, transaction);

            if (!ownerId.HasValue)
            {
                batch.AddCommand("""
                    SELECT
                        COUNT(*) FILTER (WHERE "Status" = 0)::int,
                        COUNT(*) FILTER (WHERE "Status" = 1)::int,
                        COUNT(*) FILTER (WHERE "Status" = 2)::int
                    FROM "Feedbacks"
                    """);
            }

            var pageCmd = batch.AddCommand($"""
                SELECT f."Id", f."Kind", f."Subject", f."Message", f."Status", f."Reply", f."CreatedAt", f."Revision",
                       u."Name", u."Login", u."Role", u."AvatarSeed", u."AvatarUrl"
                FROM "Feedbacks" f
                INNER JOIN "Users" u ON u."Id" = f."UserId"
                {whereSql}
                ORDER BY f."Id" DESC
                LIMIT @limit
                """)
                .WithParam("limit", pageSize + 1);
            if (ownerId.HasValue) pageCmd.WithParam("ownerId", ownerId.Value);
            if (kind.HasValue) pageCmd.WithParam("kind", (int)kind.Value);
            if (status.HasValue) pageCmd.WithParam("status", (int)status.Value);
            if (beforeId.HasValue) pageCmd.WithParam("beforeId", beforeId.Value);
            if (pattern is not null)
            {
                pageCmd.WithParam("searchId", searchId);
                pageCmd.WithParam("pattern", pattern);
            }

            var photoCmd = batch.AddCommand($"""
                WITH page_ids AS (
                    SELECT f."Id"
                    FROM "Feedbacks" f
                    {(pattern is not null ? "INNER JOIN \"Users\" u ON u.\"Id\" = f.\"UserId\"" : "")}
                    {whereSql}
                    ORDER BY f."Id" DESC
                    LIMIT @limit
                )
                SELECT p."FeedbackId", p."Id", p."Name"
                FROM "FeedbackPhotos" p
                INNER JOIN page_ids pi ON pi."Id" = p."FeedbackId"
                WHERE p."FeedbackId" IS NOT NULL
                ORDER BY p."FeedbackId", p."Position"
                """)
                .WithParam("limit", pageSize + 1);
            if (ownerId.HasValue) photoCmd.WithParam("ownerId", ownerId.Value);
            if (kind.HasValue) photoCmd.WithParam("kind", (int)kind.Value);
            if (status.HasValue) photoCmd.WithParam("status", (int)status.Value);
            if (beforeId.HasValue) photoCmd.WithParam("beforeId", beforeId.Value);
            if (pattern is not null)
            {
                photoCmd.WithParam("searchId", searchId);
                photoCmd.WithParam("pattern", pattern);
            }

            await using var reader = await batch.ExecuteReaderAsync(token);

            FeedbackCounts? counts = null;
            if (!ownerId.HasValue)
            {
                if (await reader.ReadAsync(token))
                    counts = new FeedbackCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
                else
                    counts = new FeedbackCounts(0, 0, 0);
                await reader.NextResultAsync(token);
            }

            var items = new List<FeedbackItem>(pageSize + 1);
            var attachmentsByFeedback = new Dictionary<int, List<FeedbackPhotoInfo>>(pageSize + 1);
            while (await reader.ReadAsync(token))
            {
                var id = reader.GetInt32(0);
                var attachments = new List<FeedbackPhotoInfo>();
                attachmentsByFeedback[id] = attachments;
                items.Add(new FeedbackItem(
                    id,
                    (FeedbackKind)reader.GetInt32(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    (FeedbackStatus)reader.GetInt32(4),
                    reader.GetNullableString(5),
                    reader.GetUtcDateTime(6),
                    reader.GetInt32(7),
                    new FeedbackAuthor(
                        reader.GetString(8),
                        reader.GetString(9),
                        (UserRole)reader.GetInt32(10),
                        reader.GetNullableString(11),
                        reader.GetNullableString(12)),
                    attachments));
            }

            if (items.Count > 0)
            {
                await reader.NextResultAsync(token);
                while (await reader.ReadAsync(token))
                {
                    var feedbackId = reader.GetInt32(0);
                    if (attachmentsByFeedback.TryGetValue(feedbackId, out var list))
                        list.Add(new FeedbackPhotoInfo(reader.GetInt32(1), reader.GetString(2)));
                }
            }

            int? nextCursor = null;
            if (items.Count > pageSize)
            {
                items.RemoveAt(pageSize);
                nextCursor = items[^1].Id;
            }
            return new FeedbackPage(items, nextCursor, counts);
        }, ct);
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
