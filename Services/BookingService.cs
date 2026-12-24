using System.Text.Json;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services.Telegram;
using HotChocolate;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace GUtv_backend_dotnet.Services;

public class BookingService(
    AppDbContext db,
    TelegramNotificationService telegramNotificationService,
    TelegramNotificationQueue? notificationQueue = null)
{
    // Unpaginated list queries predate the paged ones and are kept for old clients only.
    public const int LegacyListLimit = 200;
    public const int CalendarMaxDays = 100;
    private const int DefaultPageSize = 30;
    private const int EquipmentHistoryPageSize = 10;

    private static readonly Func<AppDbContext, int, Task<Booking?>> BookingByIdQuery =
        EF.CompileAsyncQuery((AppDbContext ctx, int id) =>
            ctx.Bookings
                .AsNoTracking()
                .Include(b => b.User)
                .Include(b => b.BookingItems)
                .ThenInclude(bi => bi.EqItem)
                .ThenInclude(i => i.EqModel)
                .FirstOrDefault(b => b.Id == id));

    public async Task<Booking> CreateBookingAsync(CreateBookingInput input, int userId)
    {
        Booking booking;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            try
            {
                booking = await CreateBookingInTransactionAsync(input, userId);
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                db.ChangeTracker.Clear();
                throw;
            }
        }

        await NotifyBookingCreatedAsync(booking);
        return booking;
    }

    // The caller owns the transaction, including any cart changes, and sends notifications after commit.
    internal async Task<Booking> CreateBookingInTransactionAsync(CreateBookingInput input, int userId)
    {
        RequireTransaction();
        var user = await EnsureCanBookAsync(userId);

        ValidateBookingInput(input);

        var allocation = await AllocateEquipmentAsync(input, user);

        var booking = new Booking
        {
            UserId = user.Id,
            Reason = input.Reason.Trim(),
            CreationTime = DateTime.UtcNow,
            StartTime = input.StartTime,
            EndTime = input.EndTime,
            Status = BookingStatus.Pending,
            Comment = input.Comment,
            BookingItems = allocation.Items,
            WarningsJson = SerializeWarnings(allocation.Warnings)
        };

        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        return BuildDetachedBooking(booking, user, allocation);
    }

    public async Task<Booking> UpdateBookingAsync(
        int bookingId,
        CreateBookingInput input,
        int actorUserId,
        bool isAdmin,
        int? expectedRevision = null)
    {
        Booking booking;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            try
            {
                booking = await UpdateBookingInTransactionAsync(bookingId, input, actorUserId, isAdmin, expectedRevision);
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                db.ChangeTracker.Clear();
                throw;
            }
        }

        await NotifyBookingUpdatedAsync(booking, actorUserId);
        return booking;
    }

    internal async Task<Booking> UpdateBookingInTransactionAsync(
        int bookingId,
        CreateBookingInput input,
        int actorUserId,
        bool isAdmin,
        int? expectedRevision = null)
    {
        RequireTransaction();
        var actor = await EnsureCanBookAsync(actorUserId);
        await AcquireAdvisoryLockAsync(AdvisoryLockGroup.Booking, bookingId);
        DetachTrackedBooking(bookingId);

        var booking = await db.Bookings
            .Include(b => b.BookingItems)
            .FirstOrDefaultAsync(b => b.Id == bookingId)
            ?? throw new GraphQLException($"Бронирование с ID {bookingId} не найдено");
        var bookingUser = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == booking.UserId)
            ?? throw new GraphQLException("Владелец бронирования не найден");

        if (!isAdmin && booking.UserId != actorUserId)
            throw new GraphQLException("Вы не можете изменить чужое бронирование");

        if (expectedRevision.HasValue)
            EnsureRevision(booking, expectedRevision.Value,
                "Бронирование изменилось пока вы его редактировали. Откройте актуальную версию бронирования и повторите сохранение.");

        if (booking.Status is not (BookingStatus.Pending or BookingStatus.Approved))
            throw new GraphQLException("Изменить можно только ожидающее или одобренное бронирование");

        ValidateBookingInput(input);

        var allocation = await AllocateEquipmentAsync(input, bookingUser, isAdmin, bookingId);
        var equipment = await GetEquipmentChangesAsync(booking.BookingItems, allocation.Items);
        var before = GetHistoryValues(booking);

        db.BookingItems.RemoveRange(booking.BookingItems);
        booking.BookingItems = allocation.Items;
        booking.Reason = input.Reason.Trim();
        booking.StartTime = input.StartTime;
        booking.EndTime = input.EndTime;
        booking.Comment = input.Comment;
        booking.AdminComment = null;
        booking.Revision++;
        booking.Status = BookingStatus.Pending;
        booking.WarningsJson = SerializeWarnings(allocation.Warnings);
        RecordBookingChange(booking, actor, before, equipment);

        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            throw BookingChanged(
                "Бронирование изменилось пока вы его редактировали. Откройте актуальную версию бронирования и повторите сохранение.");
        }
        return BuildDetachedBooking(booking, bookingUser, allocation);
    }

    private async Task<EquipmentChangeDetails> GetEquipmentChangesAsync(
        List<BookingItem> oldItems, List<BookingItem> newItems)
    {
        var previousIds = oldItems.Select(item => item.EqItemId).ToHashSet();
        var currentIds = newItems.Select(item => item.EqItemId).ToHashSet();
        var changedIds = previousIds.ToHashSet();
        changedIds.SymmetricExceptWith(currentIds);
        if (changedIds.Count == 0)
            return new([], []);

        var snapshots = await db.EqItems.AsNoTracking()
            .Where(item => changedIds.Contains(item.Id))
            .OrderBy(item => item.EqModel.Name).ThenBy(item => item.InventoryNumber)
            .Select(item => new BookingEquipmentSnapshot(item.Id, item.EqModel.Name, item.InventoryNumber))
            .ToListAsync();

        return new(
            snapshots.Where(item => currentIds.Contains(item.EqItemId)).ToArray(),
            snapshots.Where(item => previousIds.Contains(item.EqItemId)).ToArray());
    }

    private static Dictionary<BookingHistoryField, string?> GetHistoryValues(Booking booking) => new()
    {
        [BookingHistoryField.StartTime] = DateTime.SpecifyKind(booking.StartTime, DateTimeKind.Utc).ToString("O"),
        [BookingHistoryField.EndTime] = DateTime.SpecifyKind(booking.EndTime, DateTimeKind.Utc).ToString("O"),
        [BookingHistoryField.Reason] = booking.Reason,
        [BookingHistoryField.Comment] = booking.Comment,
        [BookingHistoryField.AdminComment] = booking.AdminComment,
        [BookingHistoryField.Status] = booking.Status.ToString()
    };

    private void RecordBookingChange(
        Booking booking, User actor, Dictionary<BookingHistoryField, string?> before,
        EquipmentChangeDetails? equipment = null)
    {
        var fields = GetHistoryValues(booking)
            .Where(value => value.Value != before[value.Key])
            .Select(value => new BookingFieldChange(value.Key, before[value.Key], value.Value))
            .ToArray();
        equipment ??= new([], []);
        if (fields.Length == 0 && equipment.Added.Length == 0 && equipment.Removed.Length == 0)
            return;

        db.BookingEquipmentChanges.Add(new BookingEquipmentChange
        {
            BookingId = booking.Id,
            Revision = booking.Revision,
            ActorUserId = actor.Id,
            ActorName = string.IsNullOrWhiteSpace(actor.Name) ? actor.Login : actor.Name,
            ChangedAt = DateTime.UtcNow,
            EquipmentJson = JsonSerializer.Serialize(new BookingChangeDetails(equipment.Added, equipment.Removed, fields))
        });
    }

    private sealed record EquipmentChangeDetails(
        BookingEquipmentSnapshot[] Added, BookingEquipmentSnapshot[] Removed);

    // Older rows contain only Added and Removed in the existing EquipmentJson column.
    private sealed record BookingChangeDetails(
        BookingEquipmentSnapshot[] Added, BookingEquipmentSnapshot[] Removed, BookingFieldChange[]? Fields);

    internal Task NotifyBookingCreatedAsync(Booking booking) =>
        DispatchNotificationAsync((notifications, cancellationToken) =>
            notifications.NotifyBookingSubmittedAsync(booking, isUpdated: false, actorUserId: null, cancellationToken));

    internal Task NotifyBookingUpdatedAsync(Booking booking, int actorUserId) =>
        DispatchNotificationAsync((notifications, cancellationToken) =>
            notifications.NotifyBookingSubmittedAsync(booking, isUpdated: true, actorUserId, cancellationToken));

    private Task NotifyBookingStatusChangedAsync(Booking booking, BookingStatus oldStatus, int actorUserId) =>
        DispatchNotificationAsync((notifications, cancellationToken) =>
            notifications.NotifyBookingDecisionAsync(booking, oldStatus, actorUserId, cancellationToken));

    // Telegram is slow or unreachable at times, so a request never waits for it: the queue
    // sends after the response. Without a queue (tests, tools) the messages are sent inline.
    private Task DispatchNotificationAsync(Func<TelegramNotificationService, CancellationToken, Task> send)
    {
        if (notificationQueue is null)
            return send(telegramNotificationService, CancellationToken.None);

        notificationQueue.Enqueue(send);
        return Task.CompletedTask;
    }

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Booking changes require a transaction owned by the caller.");
    }

    public async Task<Booking> GetBookingByIdAsync(int id, int currentUserId, bool isAdmin)
    {
        var booking = (PostgresBatchHelper.IsStandardNpgsql(db)
                ? await BookingByIdQuery(db, id)
                : await FindBookingWithIncludes().FirstOrDefaultAsync(b => b.Id == id))
            ?? throw new GraphQLException($"Бронирование с ID {id} не найдено");

        EnsureCanViewBooking(booking.UserId, currentUserId, isAdmin);

        if (booking.BookingItems.Count == 0)
            throw new GraphQLException("У бронирования нет связанных элементов оборудования");

        return booking;
    }

    public async Task<List<BookingEquipmentChangePayload>> GetBookingEquipmentHistoryAsync(int id, int currentUserId, bool isAdmin)
    {
        var changes = await GetBookingHistoryAsync(id, currentUserId, isAdmin);
        return changes.Where(change => change.Added.Count > 0 || change.Removed.Count > 0)
            .Select(change => new BookingEquipmentChangePayload(
                change.Revision, change.ActorName, change.ChangedAt, change.Added, change.Removed))
            .ToList();
    }

    public async Task<List<BookingChangePayload>> GetBookingHistoryAsync(int id, int currentUserId, bool isAdmin)
    {
        if (db.Database.IsNpgsql())
            return await GetBookingHistoryNpgsqlAsync(id, currentUserId, isAdmin);

        var ownerId = await db.Bookings.Where(booking => booking.Id == id)
            .Select(booking => (int?)booking.UserId).SingleOrDefaultAsync()
            ?? throw new GraphQLException($"Бронирование с ID {id} не найдено");
        EnsureCanViewBooking(ownerId, currentUserId, isAdmin);

        var changes = await db.BookingEquipmentChanges.AsNoTracking()
            .Where(change => change.BookingId == id)
            .OrderByDescending(change => change.Revision)
            .ToListAsync();

        return changes.Select(change =>
        {
            var details = JsonSerializer.Deserialize<BookingChangeDetails>(change.EquipmentJson)!;
            return new BookingChangePayload(
                change.Revision, change.ActorName, change.ChangedAt, details.Added, details.Removed, details.Fields ?? []);
        }).ToList();
    }

    private Task<List<BookingChangePayload>> GetBookingHistoryNpgsqlAsync(int id, int currentUserId, bool isAdmin) =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            batch.AddCommand("SELECT \"UserId\" FROM \"Bookings\" WHERE \"Id\" = @id LIMIT 1")
                .WithParam("id", id);
            batch.AddCommand("""
                SELECT "Revision", "ActorName", "ChangedAt", "EquipmentJson"
                FROM "BookingEquipmentChanges"
                WHERE "BookingId" = @id
                ORDER BY "Revision" DESC
                """)
                .WithParam("id", id);

            await using var reader = await batch.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                throw new GraphQLException($"Бронирование с ID {id} не найдено");

            var ownerId = reader.GetInt32(0);
            EnsureCanViewBooking(ownerId, currentUserId, isAdmin);

            await reader.NextResultAsync(ct);
            var result = new List<BookingChangePayload>();
            while (await reader.ReadAsync(ct))
            {
                var details = JsonSerializer.Deserialize<BookingChangeDetails>(reader.GetString(3))!;
                result.Add(new BookingChangePayload(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetUtcDateTime(2),
                    details.Added,
                    details.Removed,
                    details.Fields ?? []));
            }
            return result;
        });

    private static void EnsureCanViewBooking(int ownerId, int currentUserId, bool isAdmin)
    {
        if (!isAdmin && ownerId != currentUserId)
            throw new GraphQLException("Вы не можете просматривать чужое бронирование");
    }

    public async Task<List<Booking>> GetBookingsByUserAsync(int userId)
    {
        return await NewestFirst(FindBookingWithIncludes().Where(b => b.UserId == userId))
            .ToListAsync();
    }

    public async Task<List<Booking>> GetAllBookingsAsync()
    {
        return await NewestFirst(FindBookingWithIncludes()).ToListAsync();
    }

    private static IQueryable<Booking> NewestFirst(IQueryable<Booking> query) =>
        query.OrderByDescending(b => b.CreationTime).ThenByDescending(b => b.Id).Take(LegacyListLimit);

    public Task<BookingPagePayload> GetAllBookingsPageAsync(
        int page = 1,
        string? search = null,
        BookingStatus? status = null,
        bool oldestFirst = false,
        bool excludePending = false) =>
        GetBookingsPageAsync(
            excludePending && !status.HasValue
                ? FindBookingWithIncludes().Where(b => b.Status != BookingStatus.Pending)
                : FindBookingWithIncludes(),
            page, search, status, oldestFirst);

    public Task<BookingPagePayload> GetBookingsPageByUserAsync(
        int userId,
        int page = 1,
        string? search = null,
        BookingStatus? status = null,
        bool oldestFirst = false) =>
        GetBookingsPageAsync(FindBookingWithIncludes().Where(b => b.UserId == userId),
            page, search, status, oldestFirst);

    // The usage history of one unit, most recent use first.
    public Task<BookingPagePayload> GetBookingsPageByEquipmentItemAsync(
        int eqItemId,
        int page = 1,
        string? search = null,
        BookingStatus? status = null) =>
        GetBookingsPageAsync(
            FindBookingWithIncludes().Where(b => b.BookingItems.Any(bi => bi.EqItemId == eqItemId)),
            page, search?.Trim().TrimStart('#'), status, oldestFirst: false,
            pageSize: EquipmentHistoryPageSize, orderByStartTime: true);

    public async Task<BookingSummaryPage> GetBookingSummariesAsync(
        int? userId, int page, string? search, BookingStatus? status, bool oldestFirst, bool excludePending = false)
    {
        if (page < 1)
            throw new GraphQLException("Номер страницы должен быть больше 0");

        if (db.Database.IsNpgsql())
            return await GetBookingSummariesNpgsqlAsync(userId, page, search, status, oldestFirst, excludePending);

        var query = db.Bookings.AsNoTracking();
        if (userId.HasValue)
            query = query.Where(b => b.UserId == userId.Value);
        if (excludePending && !status.HasValue)
            query = query.Where(b => b.Status != BookingStatus.Pending);

        var result = await PageQueryAsync(query, page, search, status, oldestFirst);
        var items = await result.Items.Select(b => new BookingSummary(
            b.Id, b.Revision, b.Reason, b.StartTime, b.EndTime, b.Status,
            b.WarningsJson, b.Comment, b.AdminComment, b.BookingItems.Count,
            b.User.Name, b.User.Login, b.User.Role, b.User.AvatarSeed, b.User.AvatarUrl)).ToListAsync();
        return new BookingSummaryPage(items, result.TotalCount, result.Page, result.PageSize);
    }

    private Task<BookingSummaryPage> GetBookingSummariesNpgsqlAsync(
        int? userId, int page, string? search, BookingStatus? status, bool oldestFirst, bool excludePending)
    {
        var effectiveExcludePending = excludePending && !status.HasValue;
        var searchTerm = search?.Trim().ToLowerInvariant();
        var hasSearch = !string.IsNullOrEmpty(searchTerm);
        var orderClause = oldestFirst
            ? "b.\"CreationTime\" ASC, b.\"Id\" ASC"
            : "b.\"CreationTime\" DESC, b.\"Id\" DESC";

        if (hasSearch)
            return GetBookingSummariesSearchNpgsqlAsync(userId, page, searchTerm!, status, effectiveExcludePending, orderClause);

        return GetBookingSummariesUnfilteredNpgsqlAsync(userId, page, status, effectiveExcludePending, orderClause);
    }

    private Task<BookingSummaryPage> GetBookingSummariesUnfilteredNpgsqlAsync(
        int? userId, int page, BookingStatus? status, bool excludePending, string orderClause) =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            var whereSql = BuildBookingWhereClause(userId.HasValue, status.HasValue, excludePending);

            void BindFilterParams(NpgsqlParameterCollection parameters)
            {
                if (userId.HasValue) parameters.Add(new NpgsqlParameter<int>("userId", userId.Value));
                if (status.HasValue) parameters.Add(new NpgsqlParameter<int>("status", (int)status.Value));
            }

            var pageSelectSql = $"""
                SELECT b."Id", b."Revision", b."Reason", b."StartTime", b."EndTime", b."Status",
                       b."WarningsJson", b."Comment", b."AdminComment",
                       (SELECT COUNT(*)::int FROM "BookingItems" bi WHERE bi."BookingId" = b."Id") AS "EquipmentCount",
                       u."Name", u."Login", u."Role", u."AvatarSeed", u."AvatarUrl"
                FROM (
                    SELECT "Id", "Revision", "Reason", "StartTime", "EndTime", "Status",
                           "WarningsJson", "Comment", "AdminComment", "UserId", "CreationTime"
                    FROM "Bookings" b
                    {whereSql}
                    ORDER BY {orderClause}
                    LIMIT @limit OFFSET @offset
                ) b
                INNER JOIN "Users" u ON u."Id" = b."UserId"
                ORDER BY {orderClause}
                """;

            // For single-user or pending views on page 1, total is typically <= pageSize:
            // fetch pageSize + 1 rows first to skip COUNT(*) altogether when everything fits on one page.
            if (page == 1 && (userId.HasValue || status == BookingStatus.Pending))
            {
                await using var cmd = new NpgsqlCommand(pageSelectSql, connection, transaction);
                BindFilterParams(cmd.Parameters);
                cmd.WithParam("limit", DefaultPageSize + 1).WithParam("offset", 0);

                var items = await ReadBookingSummariesAsync(cmd, DefaultPageSize + 1, ct);
                if (items.Count <= DefaultPageSize)
                    return new BookingSummaryPage(items, items.Count, 1, DefaultPageSize);

                items.RemoveAt(DefaultPageSize);
                await using var countCmd = new NpgsqlCommand($"SELECT COUNT(*)::int FROM \"Bookings\" b {whereSql}", connection, transaction);
                BindFilterParams(countCmd.Parameters);
                var total = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
                return new BookingSummaryPage(items, total, 1, DefaultPageSize);
            }

            // On page 1 for global lists, page is never clamped, so COUNT and page SELECT run in one pipelined batch.
            if (page == 1)
            {
                await using var batch = new NpgsqlBatch(connection, transaction);
                var countBatchCmd = batch.AddCommand($"SELECT COUNT(*)::int FROM \"Bookings\" b {whereSql}");
                BindFilterParams(countBatchCmd.Parameters);

                var itemsBatchCmd = batch.AddCommand(pageSelectSql);
                BindFilterParams(itemsBatchCmd.Parameters);
                itemsBatchCmd.WithParam("limit", DefaultPageSize).WithParam("offset", 0);

                await using var reader = await batch.ExecuteReaderAsync(ct);
                var totalCount = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;
                await reader.NextResultAsync(ct);
                var items = await ReadBookingSummariesFromReaderAsync(reader, DefaultPageSize, ct);
                return new BookingSummaryPage(items, totalCount, 1, DefaultPageSize);
            }

            int totalForPage;
            await using (var countCmd = new NpgsqlCommand($"SELECT COUNT(*)::int FROM \"Bookings\" b {whereSql}", connection, transaction))
            {
                BindFilterParams(countCmd.Parameters);
                totalForPage = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
            }
            var lastPage = totalForPage == 0 ? 1 : (totalForPage - 1) / DefaultPageSize + 1;
            var clampedPage = Math.Min(page, lastPage);
            if (totalForPage == 0)
                return new BookingSummaryPage([], 0, clampedPage, DefaultPageSize);

            await using var pageCmd = new NpgsqlCommand(pageSelectSql, connection, transaction);
            BindFilterParams(pageCmd.Parameters);
            pageCmd.WithParam("limit", DefaultPageSize).WithParam("offset", (clampedPage - 1) * DefaultPageSize);
            var pageItems = await ReadBookingSummariesAsync(pageCmd, DefaultPageSize, ct);
            return new BookingSummaryPage(pageItems, totalForPage, clampedPage, DefaultPageSize);
        });

    private Task<BookingSummaryPage> GetBookingSummariesSearchNpgsqlAsync(
        int? userId, int page, string searchTerm, BookingStatus? status, bool excludePending, string orderClause) =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            var searchId = int.TryParse(searchTerm, out var parsedId) ? parsedId : (int?)null;
            var likePattern = EscapeLikePattern(searchTerm);
            var baseWhere = BuildBookingWhereClause(userId.HasValue, status.HasValue, excludePending);
            var reasonUserFilter = userId.HasValue ? "b.\"UserId\" = @userId AND " : "";
            var matchedUserFilter = userId.HasValue ? "u.\"Id\" = @userId AND " : "";
            var idUnion = searchId.HasValue ? "\n                    UNION\n                    SELECT @searchId AS \"Id\"" : "";

            // UNION of separate search branches lets PostgreSQL use each table's pg_trgm GIN index
            // instead of falling back to a full sequential scan of Bookings for an OR with subqueries.
            var cteSql = $"""
                WITH matched_ids AS (
                    SELECT b."Id"
                    FROM "Bookings" b
                    WHERE {reasonUserFilter}b."Reason" ILIKE @pattern ESCAPE '\'
                    UNION
                    SELECT b."Id"
                    FROM "Users" u
                    INNER JOIN "Bookings" b ON b."UserId" = u."Id"
                    WHERE {matchedUserFilter}(u."Name" ILIKE @pattern ESCAPE '\' OR u."Login" ILIKE @pattern ESCAPE '\')
                    UNION
                    SELECT bi."BookingId" AS "Id"
                    FROM "EqModels" m
                    INNER JOIN "EqItems" i ON i."EqModelId" = m."Id"
                    INNER JOIN "BookingItems" bi ON bi."EqItemId" = i."Id"
                    WHERE m."Name" ILIKE @pattern ESCAPE '\'{idUnion}
                ),
                filtered AS (
                    SELECT b."Id", b."Revision", b."Reason", b."StartTime", b."EndTime", b."Status",
                           b."WarningsJson", b."Comment", b."AdminComment", b."UserId", b."CreationTime"
                    FROM matched_ids mi
                    INNER JOIN "Bookings" b ON b."Id" = mi."Id"
                    {baseWhere}
                )
                """;

            var selectSql = cteSql + $"""
                SELECT f."Id", f."Revision", f."Reason", f."StartTime", f."EndTime", f."Status",
                       f."WarningsJson", f."Comment", f."AdminComment",
                       (SELECT COUNT(*)::int FROM "BookingItems" bi WHERE bi."BookingId" = f."Id") AS "EquipmentCount",
                       u."Name", u."Login", u."Role", u."AvatarSeed", u."AvatarUrl",
                       f."TotalCount"
                FROM (
                    SELECT b.*, COUNT(*) OVER()::int AS "TotalCount"
                    FROM filtered b
                    ORDER BY {orderClause}
                    LIMIT @limit OFFSET @offset
                ) f
                INNER JOIN "Users" u ON u."Id" = f."UserId"
                ORDER BY {orderClause.Replace("b.", "f.")}
                """;

            void BindParams(NpgsqlParameterCollection parameters)
            {
                if (userId.HasValue) parameters.Add(new NpgsqlParameter<int>("userId", userId.Value));
                if (status.HasValue) parameters.Add(new NpgsqlParameter<int>("status", (int)status.Value));
                if (searchId.HasValue) parameters.Add(new NpgsqlParameter<int>("searchId", searchId.Value));
                parameters.Add(new NpgsqlParameter<string>("pattern", likePattern));
            }

            async Task<(List<BookingSummary> Items, int TotalCount)> RunPageAsync(int targetPage)
            {
                await using var cmd = new NpgsqlCommand(selectSql, connection, transaction);
                BindParams(cmd.Parameters);
                cmd.WithParam("limit", DefaultPageSize).WithParam("offset", (targetPage - 1) * DefaultPageSize);
                var list = new List<BookingSummary>(DefaultPageSize);
                var total = 0;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    total = reader.GetInt32(15);
                    list.Add(ReadBookingSummaryRow(reader));
                }
                return (list, total);
            }

            var (items, totalCount) = await RunPageAsync(page);
            if (items.Count > 0 || page == 1)
                return new BookingSummaryPage(items, totalCount, page, DefaultPageSize);

            // Requested page exceeded lastPage: count once, clamp, and fetch lastPage if non-empty.
            await using var countCmd = new NpgsqlCommand(cteSql + " SELECT COUNT(*)::int FROM filtered", connection, transaction);
            BindParams(countCmd.Parameters);
            totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
            var lastPage = totalCount == 0 ? 1 : (totalCount - 1) / DefaultPageSize + 1;
            var clampedPage = Math.Min(page, lastPage);
            if (totalCount == 0)
                return new BookingSummaryPage([], 0, clampedPage, DefaultPageSize);

            var (clampedItems, _) = await RunPageAsync(clampedPage);
            return new BookingSummaryPage(clampedItems, totalCount, clampedPage, DefaultPageSize);
        });

    private static string EscapeLikePattern(string value) =>
        "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    private static string BuildBookingWhereClause(bool hasUserId, bool hasStatus, bool excludePending)
    {
        if (!hasUserId && !hasStatus && !excludePending)
            return "";
        var parts = new List<string>(3);
        if (hasUserId) parts.Add("b.\"UserId\" = @userId");
        if (hasStatus) parts.Add("b.\"Status\" = @status");
        else if (excludePending) parts.Add("b.\"Status\" <> 0");
        return "WHERE " + string.Join(" AND ", parts);
    }

    private static async Task<List<BookingSummary>> ReadBookingSummariesAsync(
        NpgsqlCommand cmd, int capacity, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadBookingSummariesFromReaderAsync(reader, capacity, ct);
    }

    private static async Task<List<BookingSummary>> ReadBookingSummariesFromReaderAsync(
        System.Data.Common.DbDataReader reader, int capacity, CancellationToken ct)
    {
        var items = new List<BookingSummary>(capacity);
        while (await reader.ReadAsync(ct))
            items.Add(ReadBookingSummaryRow(reader));
        return items;
    }

    private static BookingSummary ReadBookingSummaryRow(System.Data.Common.DbDataReader reader) => new(
        reader.GetInt32(0),
        reader.GetInt32(1),
        reader.GetString(2),
        reader.GetUtcDateTime(3),
        reader.GetUtcDateTime(4),
        (BookingStatus)reader.GetInt32(5),
        reader.GetString(6),
        reader.GetNullableString(7),
        reader.GetNullableString(8),
        reader.GetInt32(9),
        reader.GetString(10),
        reader.GetString(11),
        (UserRole)reader.GetInt32(12),
        reader.GetNullableString(13),
        reader.GetNullableString(14));

    public async Task<UserBookingPage> GetUserBookingHistoryAsync(int userId, int page)
    {
        if (page < 1)
            throw new GraphQLException("Номер страницы должен быть больше 0");

        if (page == 1)
        {
            var items = await db.Bookings.AsNoTracking()
                .Where(b => b.UserId == userId)
                .OrderByDescending(b => b.CreationTime).ThenByDescending(b => b.Id)
                .Take(DefaultPageSize + 1)
                .Select(b => new UserBookingEntry(b.Id, b.Reason, b.StartTime, b.EndTime, b.Status))
                .ToListAsync();
            if (items.Count <= DefaultPageSize)
                return new UserBookingPage(items, items.Count, 1, DefaultPageSize);

            items.RemoveAt(DefaultPageSize);
            var total = await db.Bookings.AsNoTracking().CountAsync(b => b.UserId == userId);
            return new UserBookingPage(items, total, 1, DefaultPageSize);
        }

        var result = await PageQueryAsync(db.Bookings.AsNoTracking().Where(b => b.UserId == userId),
            page, null, null, oldestFirst: false);
        var pagedItems = await result.Items.Select(b => new UserBookingEntry(
            b.Id, b.Reason, b.StartTime, b.EndTime, b.Status)).ToListAsync();
        return new UserBookingPage(pagedItems, result.TotalCount, result.Page, result.PageSize);
    }

    public async Task<EquipmentUsagePage> GetEquipmentUsageAsync(
        int equipmentItemId, int page, string? search, BookingStatus? status)
    {
        if (page < 1)
            throw new GraphQLException("Номер страницы должен быть больше 0");

        if (db.Database.IsNpgsql())
            return await GetEquipmentUsageNpgsqlAsync(equipmentItemId, page, search, status);

        var result = await PageQueryAsync(
            db.Bookings.AsNoTracking().Where(b => b.BookingItems.Any(i => i.EqItemId == equipmentItemId)),
            page, search?.Trim().TrimStart('#'), status, oldestFirst: false,
            pageSize: EquipmentHistoryPageSize, orderByStartTime: true);
        var items = await result.Items.Select(b => new EquipmentUsageEntry(
            b.Id, b.Reason, b.Status, b.User.Name, b.User.Login,
            b.BookingItems.Where(i => i.EqItemId == equipmentItemId).Min(i => i.StartDate),
            b.BookingItems.Where(i => i.EqItemId == equipmentItemId).Max(i => i.EndDate),
            b.BookingItems.Where(i => i.EqItemId == equipmentItemId).All(i => i.IsReturned))).ToListAsync();
        return new EquipmentUsagePage(items, result.TotalCount, result.Page, result.PageSize);
    }

    private Task<EquipmentUsagePage> GetEquipmentUsageNpgsqlAsync(
        int equipmentItemId, int page, string? search, BookingStatus? status) =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            var searchTerm = search?.Trim().TrimStart('#').Trim().ToLowerInvariant();
            var hasSearch = !string.IsNullOrEmpty(searchTerm);
            var searchId = hasSearch && int.TryParse(searchTerm, out var parsedId) ? parsedId : (int?)null;

            var filters = new List<string>(2);
            if (status.HasValue) filters.Add("b.\"Status\" = @status");
            if (hasSearch)
            {
                var idMatch = searchId.HasValue ? "b.\"Id\" = @searchId OR " : "";
                filters.Add($"""
                    ({idMatch}
                     strpos(lower(u."Name"), @term) > 0 OR
                     strpos(lower(u."Login"), @term) > 0 OR
                     strpos(lower(b."Reason"), @term) > 0 OR
                     EXISTS (
                         SELECT 1 FROM "BookingItems" bi2
                         INNER JOIN "EqItems" ei2 ON ei2."Id" = bi2."EqItemId"
                         INNER JOIN "EqModels" em2 ON em2."Id" = ei2."EqModelId"
                         WHERE bi2."BookingId" = b."Id" AND strpos(lower(em2."Name"), @term) > 0
                     ))
                    """);
            }
            var whereSql = filters.Count == 0 ? "" : "WHERE " + string.Join(" AND ", filters);

            var cteSql = $"""
                WITH item_bookings AS (
                    SELECT bi."BookingId",
                           MIN(bi."StartDate") AS "Start",
                           MAX(bi."EndDate") AS "End",
                           BOOL_AND(bi."IsReturned") AS "Returned"
                    FROM "BookingItems" bi
                    WHERE bi."EqItemId" = @equipmentItemId
                    GROUP BY bi."BookingId"
                ),
                filtered AS (
                    SELECT b."Id", b."Reason", b."Status", b."StartTime",
                           u."Name", u."Login",
                           ib."Start", ib."End", ib."Returned"
                    FROM item_bookings ib
                    INNER JOIN "Bookings" b ON b."Id" = ib."BookingId"
                    INNER JOIN "Users" u ON u."Id" = b."UserId"
                    {whereSql}
                )
                """;

            var selectSql = cteSql + """
                SELECT "Id", "Reason", "Status", "Name", "Login", "Start", "End", "Returned",
                       COUNT(*) OVER()::int AS "TotalCount"
                FROM filtered
                ORDER BY "StartTime" DESC, "Id" DESC
                LIMIT @limit OFFSET @offset
                """;

            void BindParams(NpgsqlParameterCollection parameters)
            {
                parameters.Add(new NpgsqlParameter<int>("equipmentItemId", equipmentItemId));
                if (status.HasValue) parameters.Add(new NpgsqlParameter<int>("status", (int)status.Value));
                if (searchId.HasValue) parameters.Add(new NpgsqlParameter<int>("searchId", searchId.Value));
                if (hasSearch) parameters.Add(new NpgsqlParameter<string>("term", searchTerm!));
            }

            async Task<(List<EquipmentUsageEntry> Items, int TotalCount)> RunPageAsync(int targetPage)
            {
                await using var cmd = new NpgsqlCommand(selectSql, connection, transaction);
                BindParams(cmd.Parameters);
                cmd.WithParam("limit", EquipmentHistoryPageSize).WithParam("offset", (targetPage - 1) * EquipmentHistoryPageSize);
                var list = new List<EquipmentUsageEntry>(EquipmentHistoryPageSize);
                var total = 0;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    total = reader.GetInt32(8);
                    list.Add(new EquipmentUsageEntry(
                        reader.GetInt32(0),
                        reader.GetString(1),
                        (BookingStatus)reader.GetInt32(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetUtcDateTime(5),
                        reader.GetUtcDateTime(6),
                        reader.GetBoolean(7)));
                }
                return (list, total);
            }

            var (items, totalCount) = await RunPageAsync(page);
            if (items.Count > 0 || page == 1)
                return new EquipmentUsagePage(items, totalCount, page, EquipmentHistoryPageSize);

            await using var countCmd = new NpgsqlCommand(cteSql + " SELECT COUNT(*)::int FROM filtered", connection, transaction);
            BindParams(countCmd.Parameters);
            totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
            var lastPage = totalCount == 0 ? 1 : (totalCount - 1) / EquipmentHistoryPageSize + 1;
            var clampedPage = Math.Min(page, lastPage);
            if (totalCount == 0)
                return new EquipmentUsagePage([], 0, clampedPage, EquipmentHistoryPageSize);

            var (clampedItems, _) = await RunPageAsync(clampedPage);
            return new EquipmentUsagePage(clampedItems, totalCount, clampedPage, EquipmentHistoryPageSize);
        });

    private async Task<BookingPagePayload> GetBookingsPageAsync(
        IQueryable<Booking> query,
        int page,
        string? search,
        BookingStatus? status,
        bool oldestFirst,
        int pageSize = DefaultPageSize,
        bool orderByStartTime = false)
    {
        var result = await PageQueryAsync(query, page, search, status, oldestFirst, pageSize, orderByStartTime);
        return new BookingPagePayload(await result.Items.ToListAsync(), result.TotalCount, result.Page, result.PageSize);
    }

    private static async Task<(IQueryable<Booking> Items, int TotalCount, int Page, int PageSize)> PageQueryAsync(
        IQueryable<Booking> query,
        int page,
        string? search,
        BookingStatus? status,
        bool oldestFirst,
        int pageSize = DefaultPageSize,
        bool orderByStartTime = false)
    {
        if (page < 1)
            throw new GraphQLException("Номер страницы должен быть больше 0");

        if (status.HasValue)
            query = query.Where(b => b.Status == status.Value);

        var searchTerm = search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(searchTerm))
        {
            var searchId = int.TryParse(searchTerm, out var id) ? id : (int?)null;
            // Contains is translated to a literal substring search, including '%' and '_'.
            query = query.Where(b =>
                (searchId.HasValue && b.Id == searchId.Value) ||
                b.User.Name.ToLower().Contains(searchTerm) ||
                b.User.Login.ToLower().Contains(searchTerm) ||
                b.Reason.ToLower().Contains(searchTerm) ||
                b.BookingItems.Any(item => item.EqItem.EqModel.Name.ToLower().Contains(searchTerm)));
        }

        var totalCount = await query.CountAsync();
        var lastPage = totalCount == 0 ? 1 : (totalCount - 1) / pageSize + 1;
        page = Math.Min(page, lastPage);
        var orderedQuery = orderByStartTime
            ? query.OrderByDescending(b => b.StartTime).ThenByDescending(b => b.Id)
            : oldestFirst
                ? query.OrderBy(b => b.CreationTime).ThenBy(b => b.Id)
                : query.OrderByDescending(b => b.CreationTime).ThenByDescending(b => b.Id);
        var items = orderedQuery.Skip((page - 1) * pageSize).Take(pageSize);

        return (items, totalCount, page, pageSize);
    }

    public async Task<List<CalendarBookingPayload>> GetCalendarBookingsAsync(DateTime? start = null, DateTime? end = null)
    {
        // The calendar always asks for the weeks it shows. An open-ended request would return
        // every visible booking with its owner's name, so it is refused.
        if (!start.HasValue || !end.HasValue)
            throw new GraphQLException("Укажите начало и конец периода календаря");
        if (start.Value >= end.Value)
            throw new GraphQLException("Начало периода должно быть раньше конца");
        if (end.Value - start.Value > TimeSpan.FromDays(CalendarMaxDays))
            throw new GraphQLException($"Период календаря не может превышать {CalendarMaxDays} дней");

        if (db.Database.IsNpgsql())
            return await GetCalendarBookingsNpgsqlAsync(
                PostgresBatchHelper.ToUtc(start.Value),
                PostgresBatchHelper.ToUtc(end.Value));

        var query = db.Bookings.AsNoTracking()
            .Where(b => b.Status == BookingStatus.Pending || b.Status == BookingStatus.Approved ||
                        b.Status == BookingStatus.Completed)
            .Where(b => b.StartTime < end.Value && b.EndTime > start.Value);

        return await query
            .OrderBy(b => b.StartTime)
            .Select(b => new CalendarBookingPayload(
                b.Id,
                b.User.Name,
                b.User.TelegramUsername,
                b.Reason,
                b.StartTime,
                b.EndTime,
                b.Status,
                b.BookingItems.OrderBy(item => item.Id)
                    .Select(item => new CalendarEquipmentPayload(
                        item.Id, item.EqItem.EqModel.Name, item.EqItem.InventoryNumber))
                    .ToList()))
            .ToListAsync();
    }

    private Task<List<CalendarBookingPayload>> GetCalendarBookingsNpgsqlAsync(DateTime startUtc, DateTime endUtc) =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            await using var batch = new NpgsqlBatch(connection, transaction);

            batch.AddCommand("""
                SELECT b."Id", u."Name", u."TelegramUsername", b."Reason", b."StartTime", b."EndTime", b."Status"
                FROM "Bookings" b
                INNER JOIN "Users" u ON u."Id" = b."UserId"
                WHERE b."Status" IN (0, 2, 3) AND b."StartTime" < @end AND b."EndTime" > @start
                ORDER BY b."StartTime", b."Id"
                """)
                .WithParam("start", startUtc)
                .WithParam("end", endUtc);

            batch.AddCommand("""
                SELECT bi."BookingId", bi."Id", m."Name", i."InventoryNumber"
                FROM "Bookings" b
                INNER JOIN "BookingItems" bi ON bi."BookingId" = b."Id"
                INNER JOIN "EqItems" i ON i."Id" = bi."EqItemId"
                INNER JOIN "EqModels" m ON m."Id" = i."EqModelId"
                WHERE b."Status" IN (0, 2, 3) AND b."StartTime" < @end AND b."EndTime" > @start
                """)
                .WithParam("start", startUtc)
                .WithParam("end", endUtc);

            await using var reader = await batch.ExecuteReaderAsync(ct);

            var bookings = new List<CalendarBookingPayload>(128);
            var equipmentByBooking = new Dictionary<int, List<CalendarEquipmentPayload>>(128);
            while (await reader.ReadAsync(ct))
            {
                var bookingId = reader.GetInt32(0);
                var equipment = new List<CalendarEquipmentPayload>(4);
                equipmentByBooking[bookingId] = equipment;
                bookings.Add(new CalendarBookingPayload(
                    bookingId,
                    reader.GetString(1),
                    reader.GetNullableString(2),
                    reader.GetString(3),
                    reader.GetUtcDateTime(4),
                    reader.GetUtcDateTime(5),
                    (BookingStatus)reader.GetInt32(6),
                    equipment));
            }

            if (bookings.Count == 0)
                return bookings;

            await reader.NextResultAsync(ct);
            var lastBookingId = -1;
            List<CalendarEquipmentPayload>? currentList = null;
            while (await reader.ReadAsync(ct))
            {
                var bookingId = reader.GetInt32(0);
                if (bookingId != lastBookingId)
                {
                    lastBookingId = bookingId;
                    equipmentByBooking.TryGetValue(bookingId, out currentList);
                }

                currentList?.Add(new CalendarEquipmentPayload(
                    reader.GetInt32(1),
                    reader.GetString(2),
                    reader.GetString(3)));
            }

            foreach (var equipment in equipmentByBooking.Values)
            {
                if (equipment.Count > 1)
                    equipment.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            }

            return bookings;
        });

    public async Task<List<Booking>> GetBookingsByEquipmentItemAsync(int eqItemId)
    {
        return await NewestFirst(FindBookingWithIncludes()
                .Where(b => b.BookingItems.Any(bi => bi.EqItemId == eqItemId)))
            .ToListAsync();
    }

    public async Task<List<Booking>> GetBookingsByStatusAsync(BookingStatus status)
    {
        var bookings = await NewestFirst(FindBookingWithIncludes().Where(b => b.Status == status))
            .ToListAsync();

        if (bookings.Count == 0)
            throw new GraphQLException($"Нет бронирований со статусом {status}");

        return bookings;
    }

    public async Task<List<Booking>> GetBookingsByInventoryNumberAsync(string inventoryNumber)
    {
        if (string.IsNullOrWhiteSpace(inventoryNumber))
            throw new GraphQLException("Инвентарный номер не может быть пустым");

        var eqItem = await db.EqItems.AsNoTracking()
            .FirstOrDefaultAsync(i => i.InventoryNumber.ToLower() == inventoryNumber.ToLower())
            ?? throw new GraphQLException(
                $"Оборудование с инвентарным номером {inventoryNumber} не найдено");

        var bookings = await NewestFirst(FindBookingWithIncludes()
                .Where(b => b.BookingItems.Any(bi => bi.EqItemId == eqItem.Id)))
            .ToListAsync();

        if (bookings.Count == 0)
            throw new GraphQLException(
                $"Нет бронирований для оборудования с инвентарным номером {inventoryNumber}");

        return bookings;
    }

    public async Task<Booking> ApproveBookingAsync(
        int bookingId, int expectedRevision, int actorUserId, string? adminComment = null, bool formatAdminComment = false)
    {
        var oldStatus = await ExecuteBookingTransactionAsync(bookingId, async () =>
        {
            var booking = await db.Bookings.SingleOrDefaultAsync(b => b.Id == bookingId)
                ?? throw new GraphQLException($"Бронирование с ID {bookingId} не найдено");

            var actor = await RequireDecisionActorAsync(actorUserId, requireAdmin: true);
            EnsureRevision(booking, expectedRevision);

            if (booking.Status != BookingStatus.Pending)
                throw new GraphQLException("Бронирование недоступно для обработки");

            var before = GetHistoryValues(booking);
            var previousStatus = booking.Status;
            booking.Status = BookingStatus.Approved;
            booking.Revision++;
            var effectiveComment = formatAdminComment
                ? BookingAdminCommentFormatter.Format(actor, adminComment)
                : adminComment;
            if (!string.IsNullOrWhiteSpace(effectiveComment))
                booking.AdminComment = effectiveComment;

            RecordBookingChange(booking, actor, before);
            await db.SaveChangesAsync();
            return previousStatus;
        });
        var updatedBooking = await GetBookingEntityByIdAsync(bookingId);
        await NotifyBookingStatusChangedAsync(updatedBooking, oldStatus, actorUserId);

        return updatedBooking;
    }

    public async Task<Booking> CompleteBookingAsync(int bookingId, int expectedRevision, int actorUserId)
    {
        var oldStatus = await ExecuteBookingTransactionAsync(bookingId, async () =>
        {
            var booking = await db.Bookings.SingleOrDefaultAsync(b => b.Id == bookingId)
                ?? throw new GraphQLException($"Бронирование с ID {bookingId} не найдено");

            var actor = await RequireDecisionActorAsync(actorUserId, requireAdmin: true);
            EnsureRevision(booking, expectedRevision);

            if (booking.Status != BookingStatus.Approved)
                throw new GraphQLException("Завершить можно только одобренное бронирование");

            var before = GetHistoryValues(booking);
            var previousStatus = booking.Status;
            booking.Status = BookingStatus.Completed;
            booking.Revision++;
            RecordBookingChange(booking, actor, before);
            await db.SaveChangesAsync();
            return previousStatus;
        });
        var updatedBooking = await GetBookingEntityByIdAsync(bookingId);
        await NotifyBookingStatusChangedAsync(updatedBooking, oldStatus, actorUserId);

        return updatedBooking;
    }

    public async Task<int> CompleteOverdueBookingsAsync(DateTime before, int actorUserId)
    {
        var cutoffUtc = DateTime.SpecifyKind(
            before.Kind == DateTimeKind.Unspecified ? before : before.ToUniversalTime(),
            DateTimeKind.Utc);
        var nowUtc = DateTime.UtcNow;
        if (cutoffUtc > nowUtc)
            cutoffUtc = nowUtc;

        var actor = await RequireDecisionActorAsync(actorUserId, requireAdmin: true);
        var candidateIds = await db.Bookings.AsNoTracking()
            .Where(b => b.Status == BookingStatus.Approved && b.EndTime < cutoffUtc)
            .OrderBy(b => b.Id)
            .Select(b => b.Id)
            .ToListAsync();

        if (candidateIds.Count == 0)
            return 0;

        var completedCount = 0;
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            await AdvisoryLocks.AcquireManyAsync(
                db, AdvisoryLockGroup.Booking, candidateIds, executeOnRelationalTestProvider: true);

            db.ChangeTracker.Clear();
            var bookings = await db.Bookings
                .Where(b => candidateIds.Contains(b.Id) && b.Status == BookingStatus.Approved && b.EndTime < cutoffUtc)
                .OrderBy(b => b.Id)
                .ToListAsync();

            foreach (var booking in bookings)
            {
                var beforeValues = GetHistoryValues(booking);
                booking.Status = BookingStatus.Completed;
                booking.Revision++;
                RecordBookingChange(booking, actor, beforeValues);
                completedCount++;
            }

            if (completedCount > 0)
                await db.SaveChangesAsync();

            await transaction.CommitAsync();
            return completedCount;
        }
        catch
        {
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<Booking> CancelBookingAsync(
        int bookingId, int userId, bool isAdmin, int expectedRevision, string? adminComment = null, bool formatAdminComment = false)
    {
        var oldStatus = await ExecuteBookingTransactionAsync(bookingId, async () =>
        {
            var booking = await db.Bookings.SingleOrDefaultAsync(b => b.Id == bookingId)
                ?? throw new GraphQLException($"Бронирование с ID {bookingId} не найдено");

            var actor = await RequireDecisionActorAsync(userId, requireAdmin: isAdmin);
            EnsureRevision(booking, expectedRevision);
            var isOwner = booking.UserId == userId;

            if (!isAdmin && !isOwner)
                throw new GraphQLException("Вы не можете отменить чужое бронирование");

            if (booking.Status == BookingStatus.Cancelled)
                throw new GraphQLException("Это бронирование уже отменено");

            var canCancelAsOwner =
                isOwner &&
                (booking.Status == BookingStatus.Pending || booking.Status == BookingStatus.Approved);
            var canCancelAsAdmin = isAdmin && booking.Status == BookingStatus.Pending;

            if (!canCancelAsOwner && !canCancelAsAdmin)
                throw new GraphQLException("Бронирование недоступно для обработки");

            var before = GetHistoryValues(booking);
            var previousStatus = booking.Status;
            booking.Status = BookingStatus.Cancelled;
            booking.Revision++;

            if (isAdmin)
            {
                var effectiveComment = formatAdminComment
                    ? BookingAdminCommentFormatter.Format(actor, adminComment)
                    : adminComment;
                if (!string.IsNullOrWhiteSpace(effectiveComment))
                    booking.AdminComment = effectiveComment;
            }

            RecordBookingChange(booking, actor, before);
            await db.SaveChangesAsync();
            return previousStatus;
        });
        var updatedBooking = await GetBookingEntityByIdAsync(bookingId);
        await NotifyBookingStatusChangedAsync(updatedBooking, oldStatus, userId);

        return updatedBooking;
    }

    // Removes the booking and its items for good, unlike cancellation which keeps the record.
    public Task<bool> DeleteBookingAsync(int bookingId, int expectedRevision, int actorUserId) =>
        ExecuteBookingTransactionAsync(bookingId, async () =>
        {
            var booking = await db.Bookings
                .Include(b => b.BookingItems)
                .FirstOrDefaultAsync(b => b.Id == bookingId)
                ?? throw new GraphQLException($"Бронирование с ID {bookingId} не найдено");

            await RequireDecisionActorAsync(actorUserId, requireAdmin: true);
            EnsureRevision(booking, expectedRevision);

            // A cart editing this booking would otherwise keep a draft that can never be saved.
            var editingCarts = await db.Carts
                .Include(c => c.Items)
                .Where(c => c.EditingBookingId == bookingId)
                .ToListAsync();
            foreach (var cart in editingCarts)
            {
                db.CartItems.RemoveRange(cart.Items);
                cart.Reason = "";
                cart.StartTime = null;
                cart.EndTime = null;
                cart.Comment = null;
                cart.EditingBookingId = null;
                cart.EditingBookingRevision = null;
                cart.UpdatedAt = DateTime.UtcNow;
            }

            db.BookingItems.RemoveRange(booking.BookingItems);
            db.Bookings.Remove(booking);
            await db.SaveChangesAsync();
            return true;
        });

    private async Task<T> ExecuteBookingTransactionAsync<T>(int bookingId, Func<Task<T>> operation)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            await AcquireAdvisoryLockAsync(AdvisoryLockGroup.Booking, bookingId);
            DetachTrackedBooking(bookingId);

            var result = await operation();
            await transaction.CommitAsync();
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw BookingChanged();
        }
        catch
        {
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public string GetWarningsJson(Booking booking)
    {
        return string.IsNullOrWhiteSpace(booking.WarningsJson) ? "{}" : booking.WarningsJson;
    }

    // Creation and editing share access checks, warnings and allocation. During editing,
    // the current booking is excluded from conflicts and administrators can grant Ronin equipment.
    private async Task<EquipmentAllocation> AllocateEquipmentAsync(
        CreateBookingInput input,
        User owner,
        bool isAdmin = false,
        int? excludedBookingId = null)
    {
        var warnings = new Dictionary<string, object>();
        if ((input.StartTime - DateTime.UtcNow).TotalDays < 3)
            warnings["invalidDate"] = "Бронирование создается меньше чем за 3 дня";

        var normalized = NormalizeRequestedEquipment(input.Equipment);

        // Lock every involved model in deterministic ascending order before reading availability.
        var requestedModelIds = normalized.Select(r => r.EqModelId).ToArray();
        await AdvisoryLocks.AcquireManyAsync(
            db, AdvisoryLockGroup.EquipmentModel, requestedModelIds, executeOnRelationalTestProvider: true);

        var modelsById = await db.EqModels.AsNoTracking()
            .Where(m => requestedModelIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id);

        var allSelectedIds = normalized
            .SelectMany(r => r.SelectedItemIds ?? [])
            .Distinct()
            .ToArray();
        var selectedItemRows = await db.EqItems.AsNoTracking()
            .Where(item => allSelectedIds.Contains(item.Id))
            .Select(item => new
            {
                Item = item,
                IsAvailable = item.Operable && item.ArchivedAt == null &&
                    !item.BookingItems.Any(bookingItem =>
                        (!excludedBookingId.HasValue || bookingItem.BookingId != excludedBookingId.Value) &&
                        (bookingItem.Booking.Status == BookingStatus.Pending ||
                         bookingItem.Booking.Status == BookingStatus.Approved) &&
                        input.StartTime < bookingItem.EndDate && input.EndTime > bookingItem.StartDate)
            })
            .ToListAsync();
        var selectedItemsById = selectedItemRows.ToDictionary(row => row.Item.Id, row => row.Item);
        var availableSelectedIds = selectedItemRows.Where(row => row.IsAvailable).Select(row => row.Item.Id).ToHashSet();

        var items = new List<BookingItem>(allSelectedIds.Length);
        foreach (var requestedItem in normalized)
        {
            if (!modelsById.TryGetValue(requestedItem.EqModelId, out var model))
                throw new GraphQLException($"Модель оборудования с ID {requestedItem.EqModelId} не найдена");

            var hasAccess = HasEquipmentAccess(owner.Role, model.Access);
            if (!isAdmin && !hasAccess && model.Access == EqAccess.Ronin)
                throw new GraphQLException(
                    $"У вас нет доступа к оборудованию {model.Name}. Требуется разрешение на Ronin");
            if (!hasAccess && model.Access == EqAccess.Osnova)
                warnings[$"missingOsnovaAccess_{model.Id}"] =
                    $"Для оборудования {model.Name} требуется доступ «Основа»";

            var selectedIds = requestedItem.SelectedItemIds ?? [];
            var selected = new List<EqItem>(selectedIds.Count);
            foreach (var selectedId in selectedIds)
            {
                if (!selectedItemsById.TryGetValue(selectedId, out var eqItem) || eqItem.EqModelId != model.Id)
                    throw new GraphQLException($"Выбранный экземпляр не найден или не относится к модели {model.Name}");
                selected.Add(eqItem);
            }

            var archived = selected.FirstOrDefault(item => item.ArchivedAt != null);
            if (archived is not null)
                throw new GraphQLException(
                    $"Экземпляр {archived.InventoryNumber} ({model.Name}) удалён из каталога и больше недоступен. Выберите другой инвентарный номер.");

            foreach (var selectedItem in selected)
            {
                if (!selectedItem.Operable)
                    throw new GraphQLException($"Экземпляр {selectedItem.InventoryNumber} ({model.Name}) неисправен. Выберите другой инвентарный номер.");
                if (!availableSelectedIds.Contains(selectedItem.Id))
                    throw new GraphQLException($"Экземпляр {selectedItem.InventoryNumber} ({model.Name}) занят в выбранный период. Выберите другой инвентарный номер.");
            }

            items.AddRange(selected.Select(item => new BookingItem
            {
                BookingId = excludedBookingId ?? 0,
                EqItemId = item.Id,
                StartDate = input.StartTime,
                EndDate = input.EndTime,
                IsReturned = false,
                IsExplicitlySelected = true
            }));
        }

        return new EquipmentAllocation(items, warnings, modelsById, selectedItemsById);
    }

    private sealed record EquipmentAllocation(
        List<BookingItem> Items,
        Dictionary<string, object> Warnings,
        Dictionary<int, EqModel> ModelsById,
        Dictionary<int, EqItem> SelectedItemsById);

    private static Booking BuildDetachedBooking(Booking saved, User owner, EquipmentAllocation allocation)
    {
        var items = new List<BookingItem>(allocation.Items.Count);
        foreach (var item in allocation.Items)
        {
            var srcItem = allocation.SelectedItemsById[item.EqItemId];
            var srcModel = allocation.ModelsById[srcItem.EqModelId];
            items.Add(new BookingItem
            {
                Id = item.Id,
                BookingId = saved.Id,
                EqItemId = item.EqItemId,
                StartDate = item.StartDate,
                EndDate = item.EndDate,
                IsReturned = item.IsReturned,
                IsExplicitlySelected = item.IsExplicitlySelected,
                EqItem = new EqItem
                {
                    Id = srcItem.Id,
                    EqModelId = srcItem.EqModelId,
                    InventoryNumber = srcItem.InventoryNumber,
                    Operable = srcItem.Operable,
                    ArchivedAt = srcItem.ArchivedAt,
                    EqModel = srcModel
                }
            });
        }

        return new Booking
        {
            Id = saved.Id,
            Revision = saved.Revision,
            UserId = saved.UserId,
            User = owner,
            Reason = saved.Reason,
            CreationTime = saved.CreationTime,
            Status = saved.Status,
            StartTime = saved.StartTime,
            EndTime = saved.EndTime,
            WarningsJson = saved.WarningsJson,
            Comment = saved.Comment,
            AdminComment = saved.AdminComment,
            BookingItems = items
        };
    }

    private IQueryable<Booking> FindBookingWithIncludes()
    {
        return db.Bookings
            .AsNoTracking()
            .Include(b => b.User)
            .Include(b => b.BookingItems)
            .ThenInclude(bi => bi.EqItem)
            .ThenInclude(i => i.EqModel);
    }

    private async Task<Booking> GetBookingEntityByIdAsync(int id)
    {
        return (PostgresBatchHelper.IsStandardNpgsql(db)
                ? await BookingByIdQuery(db, id)
                : await FindBookingWithIncludes().FirstOrDefaultAsync(b => b.Id == id))
            ?? throw new InvalidOperationException($"Бронирование с ID {id} не найдено");
    }

    private static string SerializeWarnings(Dictionary<string, object> warnings)
    {
        return JsonSerializer.Serialize(warnings);
    }

    private async Task<User> EnsureCanBookAsync(int userId)
    {
        // Read current state even when an earlier request operation already tracked this user.
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId)
            ?? throw new GraphQLException("Пользователь не найден");
        if (user.Banned)
        {
            var message = "Вам запрещено бронировать оборудование";
            if (!string.IsNullOrWhiteSpace(user.BanReason))
                message += $". Причина блокировки: {user.BanReason}";
            throw new GraphQLException(message);
        }
        return user;
    }

    private static void ValidateBookingInput(CreateBookingInput input)
    {
        if (input.StartTime >= input.EndTime)
            throw new GraphQLException("Дата начала должна быть раньше даты окончания");
        if (string.IsNullOrWhiteSpace(input.Reason))
            throw new GraphQLException("Причина бронирования не может быть пустой");
        if (input.Equipment is null || input.Equipment.Count == 0)
            throw new GraphQLException("Не выбрано оборудование для бронирования");
    }

    private async Task<User> RequireDecisionActorAsync(int userId, bool requireAdmin)
    {
        var actor = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == userId);
        if (actor is null || (requireAdmin && (actor.Banned || actor.Role != UserRole.Admin)))
            throw new GraphQLException("У вас нет прав для этого действия");
        return actor;
    }

    private void DetachTrackedBooking(int bookingId)
    {
        foreach (var entry in db.ChangeTracker.Entries<Booking>()
                     .Where(entry => entry.Entity.Id == bookingId).ToList())
            entry.State = EntityState.Detached;
    }

    private static GraphQLException BookingChanged(
        string message = "Бронирование изменилось. Обновите страницу и проверьте актуальные условия перед решением.") =>
        new(ErrorBuilder.New().SetMessage(message).SetCode("BOOKING_CHANGED").Build());

    private static void EnsureRevision(Booking booking, int expectedRevision, string? message = null)
    {
        if (expectedRevision < 1 || booking.Revision != expectedRevision)
            throw message is null ? BookingChanged() : BookingChanged(message);
    }

    private static bool HasEquipmentAccess(UserRole role, EqAccess access)
    {
        return access switch
        {
            EqAccess.User => role is UserRole.User or UserRole.Osnova or UserRole.Ronin or UserRole.Admin,
            EqAccess.Osnova => role is UserRole.Osnova or UserRole.Ronin or UserRole.Admin,
            EqAccess.Ronin => role is UserRole.Ronin or UserRole.Admin,
            _ => false
        };
    }

    private static IReadOnlyList<CreateBookingEquipmentInput> NormalizeRequestedEquipment(
        IReadOnlyList<CreateBookingEquipmentInput> equipment)
    {
        foreach (var item in equipment)
        {
            if (item.EqModelId <= 0)
                throw new GraphQLException("ID модели оборудования должен быть больше 0");

            if (item.Quantity <= 0)
                throw new GraphQLException($"Выберите хотя бы один инвентарный номер для модели с ID {item.EqModelId}");

            var selected = item.SelectedItemIds ?? [];
            if (selected.Count != item.Quantity)
                throw new GraphQLException("Выберите инвентарные номера для каждого экземпляра оборудования");
            if (selected.Any(id => id <= 0) || selected.Distinct().Count() != selected.Count)
                throw new GraphQLException("Один инвентарный номер нельзя выбрать несколько раз");
        }

        return equipment
            .GroupBy(item => item.EqModelId)
            .OrderBy(group => group.Key)
            .Select(group => new CreateBookingEquipmentInput(
                group.Key,
                SumQuantity(group),
                MergeSelectedIds(group)))
            .ToList();

        static int SumQuantity(IGrouping<int, CreateBookingEquipmentInput> group)
        {
            var quantity = group.Sum(item => (long)item.Quantity);
            if (quantity > int.MaxValue)
                throw new GraphQLException($"Слишком большое количество для модели с ID {group.Key}");
            return (int)quantity;
        }

        static int[] MergeSelectedIds(IGrouping<int, CreateBookingEquipmentInput> group)
        {
            var ids = group.SelectMany(item => item.SelectedItemIds ?? []).ToArray();
            if (ids.Distinct().Count() != ids.Length)
                throw new GraphQLException("Один инвентарный номер нельзя выбрать несколько раз");
            return ids;
        }
    }

    private Task AcquireAdvisoryLockAsync(AdvisoryLockGroup lockGroup, int entityId) =>
        AdvisoryLocks.AcquireAsync(db, lockGroup, entityId, executeOnRelationalTestProvider: true);
}

public record CreateBookingInput(
    string Reason,
    DateTime StartTime,
    DateTime EndTime,
    string? Comment,
    IReadOnlyList<CreateBookingEquipmentInput> Equipment
);

public record CreateBookingEquipmentInput(
    int EqModelId,
    int Quantity,
    IReadOnlyList<int>? SelectedItemIds = null
);
