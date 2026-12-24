using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using HotChocolate;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace GUtv_backend_dotnet.Services;

public class CartService(AppDbContext db, BookingService bookingService)
{
    // Returned when an operation would discard what the cart holds. The client asks the
    // user and repeats the call with replaceCart: true.
    public const string ReplaceRequiredCode = "CART_REPLACE_REQUIRED";
    public const string BookingChangedCode = "BOOKING_CHANGED";

    private static readonly Func<AppDbContext, int, Task<Cart?>> CartByUserIdNoTrackingQuery =
        EF.CompileAsyncQuery((AppDbContext ctx, int userId) =>
            ctx.Carts
                .AsNoTracking()
                .Include(c => c.Items)
                .ThenInclude(i => i.EqModel)
                .FirstOrDefault(c => c.UserId == userId));

    public async Task<Cart> GetOrCreateCartAsync(int userId)
    {
        var existing = PostgresBatchHelper.IsStandardNpgsql(db)
            ? await CartByUserIdNoTrackingQuery(db, userId)
            : await db.Carts
                .AsNoTracking()
                .Include(c => c.Items)
                .ThenInclude(i => i.EqModel)
                .FirstOrDefaultAsync(c => c.UserId == userId);
        if (existing is not null)
            return existing;

        return await WithCartLockAsync(userId, () => GetOrCreateCartCoreAsync(userId));
    }

    public Task<Cart> SetCartDetailsAsync(
        int userId,
        UpdateCartDetailsInput input,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null) =>
        WithCartLockAsync(userId, () =>
            SetCartDetailsCoreAsync(
                userId, input, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision));

    public Task<Cart> AddCartItemAsync(
        int userId,
        int eqModelId,
        int? selectedItemId = null,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null) =>
        WithCartLockAsync(userId, () =>
            AddCartItemCoreAsync(
                userId, eqModelId, selectedItemId, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision));

    public Task<Cart> SetCartItemSelectionAsync(
        int userId,
        int eqModelId,
        int[] selectedItemIds,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null) =>
        WithCartLockAsync(userId, () =>
            SetCartItemSelectionCoreAsync(
                userId, eqModelId, selectedItemIds, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision));

    public async Task<List<CartModelEquipmentOptions>> GetEquipmentOptionsBatchAsync(
        int userId, int[] eqModelIds, DateTime? start, DateTime? end)
    {
        if (start.HasValue != end.HasValue || (start.HasValue && start >= end))
            throw new GraphQLException("Укажите корректный период бронирования");

        var modelIds = eqModelIds.Where(id => id > 0).Distinct().ToArray();
        if (modelIds.Length == 0)
            return [];

        if (db.Database.IsNpgsql())
            return await GetEquipmentOptionsBatchNpgsqlAsync(userId, modelIds, start, end);

        var cart = await db.Carts.AsNoTracking()
            .Where(c => c.UserId == userId)
            .Select(c => new
            {
                c.EditingBookingId,
                Items = c.Items
                    .Where(item => modelIds.Contains(item.EqModelId))
                    .Select(item => new { item.EqModelId, item.SelectedItemIds })
                    .ToList()
            })
            .FirstOrDefaultAsync();

        var excludedBookingId = cart?.EditingBookingId;
        var selectedInCart = cart?.Items
            .SelectMany(item => item.SelectedItemIds)
            .Distinct()
            .ToArray() ?? [];

        var hasDates = start.HasValue;
        var startVal = start.GetValueOrDefault();
        var endVal = end.GetValueOrDefault();

        var items = await db.EqItems.AsNoTracking()
            .Where(item => modelIds.Contains(item.EqModelId) &&
                           (item.ArchivedAt == null || selectedInCart.Contains(item.Id)))
            .OrderBy(item => item.ArchivedAt != null)
            .ThenBy(item => item.InventoryNumber)
            .ThenBy(item => item.Id)
            .Select(item => new
            {
                item.Id,
                item.EqModelId,
                item.InventoryNumber,
                item.Operable,
                Archived = item.ArchivedAt != null,
                Available = item.ArchivedAt != null
                    ? (bool?)false
                    : !hasDates
                        ? (bool?)null
                        : item.Operable && !item.BookingItems.Any(bookingItem =>
                            (!excludedBookingId.HasValue || bookingItem.BookingId != excludedBookingId.Value) &&
                            (bookingItem.Booking.Status == BookingStatus.Pending ||
                             bookingItem.Booking.Status == BookingStatus.Approved) &&
                            startVal < bookingItem.EndDate && endVal > bookingItem.StartDate)
            })
            .ToListAsync();

        var byModel = items
            .GroupBy(item => item.EqModelId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => new CartEquipmentOption(
                    item.Id,
                    item.InventoryNumber,
                    item.Operable,
                    item.Available,
                    item.Archived)).ToList());

        return modelIds
            .Select(modelId => new CartModelEquipmentOptions(
                modelId,
                byModel.GetValueOrDefault(modelId) ?? []))
            .ToList();
    }

    private Task<List<CartModelEquipmentOptions>> GetEquipmentOptionsBatchNpgsqlAsync(
        int userId, int[] modelIds, DateTime? start, DateTime? end) =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            var hasDates = start.HasValue;
            var startUtc = hasDates ? PostgresBatchHelper.ToUtc(start!.Value) : DateTime.UnixEpoch;
            var endUtc = hasDates ? PostgresBatchHelper.ToUtc(end!.Value) : DateTime.UnixEpoch;

            await using var cmd = new NpgsqlCommand("""
                WITH cart_ctx AS (
                    SELECT c."Id" AS "CartId", c."EditingBookingId"
                    FROM "Carts" c
                    WHERE c."UserId" = @userId
                    LIMIT 1
                ),
                selected_in_cart AS (
                    SELECT DISTINCT unnest(ci."SelectedItemIds") AS "EqItemId"
                    FROM cart_ctx cc
                    INNER JOIN "CartItems" ci ON ci."CartId" = cc."CartId"
                    WHERE ci."EqModelId" = ANY(@modelIds)
                ),
                busy AS (
                    SELECT DISTINCT bi."EqItemId"
                    FROM "BookingItems" bi
                    INNER JOIN "Bookings" b ON b."Id" = bi."BookingId"
                    WHERE @hasDates
                      AND bi."EndDate" > @start
                      AND bi."StartDate" < @end
                      AND b."Status" IN (0, 2)
                      AND bi."BookingId" IS DISTINCT FROM (SELECT "EditingBookingId" FROM cart_ctx)
                )
                SELECT i."Id",
                       i."EqModelId",
                       i."InventoryNumber",
                       i."Operable",
                       (i."ArchivedAt" IS NOT NULL) AS "Archived",
                       CASE
                           WHEN i."ArchivedAt" IS NOT NULL THEN FALSE
                           WHEN NOT @hasDates THEN NULL
                           WHEN NOT i."Operable" THEN FALSE
                           ELSE NOT EXISTS (SELECT 1 FROM busy WHERE busy."EqItemId" = i."Id")
                       END AS "Available"
                FROM "EqItems" i
                WHERE i."EqModelId" = ANY(@modelIds)
                  AND (i."ArchivedAt" IS NULL OR i."Id" IN (SELECT "EqItemId" FROM selected_in_cart))
                ORDER BY (i."ArchivedAt" IS NOT NULL), i."InventoryNumber", i."Id"
                """, connection, transaction);
            cmd.WithParam("userId", userId)
               .WithParam("modelIds", modelIds)
               .WithParam("hasDates", hasDates)
               .WithParam("start", startUtc)
               .WithParam("end", endUtc);

            var byModel = new Dictionary<int, List<CartEquipmentOption>>(modelIds.Length);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var modelId = reader.GetInt32(1);
                if (!byModel.TryGetValue(modelId, out var list))
                    byModel[modelId] = list = new List<CartEquipmentOption>(8);

                list.Add(new CartEquipmentOption(
                    reader.GetInt32(0),
                    reader.GetString(2),
                    reader.GetBoolean(3),
                    reader.IsDBNull(5) ? null : reader.GetBoolean(5),
                    reader.GetBoolean(4)));
            }

            var result = new List<CartModelEquipmentOptions>(modelIds.Length);
            foreach (var modelId in modelIds)
                result.Add(new CartModelEquipmentOptions(modelId, byModel.GetValueOrDefault(modelId) ?? []));
            return result;
        });

    public async Task<List<CartEquipmentOption>> GetEquipmentOptionsAsync(
        int userId, int eqModelId, DateTime? start, DateTime? end)
    {
        if (start.HasValue != end.HasValue || (start.HasValue && start >= end))
            throw new GraphQLException("Укажите корректный период бронирования");

        if (eqModelId <= 0)
            return [];

        if (db.Database.IsNpgsql())
        {
            var batch = await GetEquipmentOptionsBatchNpgsqlAsync(userId, [eqModelId], start, end);
            return batch.Count > 0 ? batch[0].Options : [];
        }

        var cart = await db.Carts.AsNoTracking()
            .Where(c => c.UserId == userId)
            .Select(c => new
            {
                c.EditingBookingId,
                SelectedIds = c.Items
                    .Where(item => item.EqModelId == eqModelId)
                    .Select(item => item.SelectedItemIds)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync();
        // Editing may reuse its own assignments. The edit target is set only after checking access.
        var excludedBookingId = cart?.EditingBookingId;
        var selectedInCart = cart?.SelectedIds ?? [];
        var hasDates = start.HasValue;
        var startVal = start.GetValueOrDefault();
        var endVal = end.GetValueOrDefault();
        var options = await db.EqItems.AsNoTracking()
            .Where(item => item.EqModelId == eqModelId &&
                           (item.ArchivedAt == null || selectedInCart.Contains(item.Id)))
            .OrderBy(item => item.ArchivedAt != null)
            .ThenBy(item => item.InventoryNumber)
            .ThenBy(item => item.Id)
            .Select(item => new
            {
                item.Id,
                item.InventoryNumber,
                item.Operable,
                Archived = item.ArchivedAt != null,
                Available = item.ArchivedAt != null
                    ? (bool?)false
                    : !hasDates
                        ? (bool?)null
                        : item.Operable && !item.BookingItems.Any(bookingItem =>
                            (!excludedBookingId.HasValue || bookingItem.BookingId != excludedBookingId.Value) &&
                            (bookingItem.Booking.Status == BookingStatus.Pending ||
                             bookingItem.Booking.Status == BookingStatus.Approved) &&
                            startVal < bookingItem.EndDate && endVal > bookingItem.StartDate)
            })
            .ToListAsync();
        return options.Select(item => new CartEquipmentOption(
            item.Id,
            item.InventoryNumber,
            item.Operable,
            item.Available,
            item.Archived)).ToList();
    }

    public Task<Cart> UpdateCartItemQuantityAsync(
        int userId,
        int eqModelId,
        int quantity,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null) =>
        WithCartLockAsync(userId, () =>
            UpdateCartItemQuantityCoreAsync(
                userId, eqModelId, quantity, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision));

    public Task<Cart> RemoveCartItemAsync(
        int userId,
        int eqModelId,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null) =>
        WithCartLockAsync(userId, () =>
            RemoveCartItemCoreAsync(
                userId, eqModelId, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision));

    public Task<bool> ClearCartAsync(
        int userId,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null) =>
        WithCartLockAsync(userId, () =>
            ClearCartCoreAsync(userId, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision));

    public Task<Cart> AddBookingItemsToCartAsync(
        int userId,
        int bookingId,
        bool replaceCart = false,
        int? expectedCartRevision = null) =>
        WithCartLockAsync(userId, () =>
            AddBookingItemsToCartCoreAsync(userId, bookingId, replaceCart, expectedCartRevision));

    public Task<Cart> PrepareBookingEditAsync(
        int userId,
        int bookingId,
        bool isAdmin,
        bool replaceCart = false,
        int? expectedCartRevision = null) =>
        WithCartLockAsync(userId, () =>
            PrepareBookingEditCoreAsync(userId, bookingId, isAdmin, replaceCart, expectedCartRevision));

    public async Task<Booking> CreateBookingFromCartAsync(
        int userId,
        int? expectedCartRevision = null)
    {
        var booking = await WithCartLockAsync(userId, () =>
            CreateBookingFromCartCoreAsync(userId, expectedCartRevision));
        await bookingService.NotifyBookingCreatedAsync(booking);
        return booking;
    }

    public async Task<Booking> UpdateBookingFromCartAsync(
        int userId,
        int bookingId,
        bool isAdmin,
        int? expectedRevision = null,
        int? expectedCartRevision = null)
    {
        var booking = await WithCartLockAsync(userId, () =>
            UpdateBookingFromCartCoreAsync(userId, bookingId, isAdmin, expectedRevision, expectedCartRevision));
        await bookingService.NotifyBookingUpdatedAsync(booking, userId);
        return booking;
    }

    private async Task<T> WithCartLockAsync<T>(int userId, Func<Task<T>> operation)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        // Lock by user, even when their cart does not exist yet. This works across backend instances.
        // Lock order is cart -> booking -> equipment; booking operations never acquire cart locks.
        await AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.Cart, userId, executeOnRelationalTestProvider: true);

        // A GraphQL mutation may reuse this context for several root fields. Reload cart state
        // after taking the lock instead of retaining an earlier field's tracked snapshot.
        List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>? toDetach = null;
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.Entity is Cart or CartItem)
                (toDetach ??= []).Add(entry);
        }
        if (toDetach is not null)
        {
            foreach (var entry in toDetach)
                entry.State = EntityState.Detached;
        }

        try
        {
            var result = await operation();
            await transaction.CommitAsync();
            return result;
        }
        catch
        {
            await transaction.RollbackAsync();
            // Do not let a later GraphQL field save entities left over from a rolled-back checkout.
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<Cart> GetOrCreateCartCoreAsync(int userId)
    {
        var cart = await db.Carts
            .Include(c => c.Items)
            .ThenInclude(i => i.EqModel)
            .FirstOrDefaultAsync(c => c.UserId == userId);

        if (cart != null)
            return cart;

        cart = new Cart { UserId = userId, UpdatedAt = DateTime.UtcNow };
        db.Carts.Add(cart);
        await db.SaveChangesAsync();
        return cart;
    }

    private async Task<Cart> SetCartDetailsCoreAsync(
        int userId,
        UpdateCartDetailsInput input,
        Optional<int?> expectedEditingBookingId,
        Optional<int?> expectedEditingRevision,
        int? expectedCartRevision)
    {
        var cart = await GetCartTrackedAsync(userId);
        EnsureCartEditContext(cart, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);

        // An omitted field keeps its value; an explicit null clears it.
        var startTime = input.StartTime.HasValue ? input.StartTime.Value : cart.StartTime;
        var endTime = input.EndTime.HasValue ? input.EndTime.Value : cart.EndTime;
        if (startTime.HasValue && endTime.HasValue && startTime >= endTime)
            throw new GraphQLException("Дата начала должна быть раньше даты окончания");

        if (input.Reason.HasValue)
            cart.Reason = input.Reason.Value?.Trim() ?? "";
        if (input.Comment.HasValue)
            cart.Comment = string.IsNullOrWhiteSpace(input.Comment.Value) ? null : input.Comment.Value;
        cart.StartTime = startTime;
        cart.EndTime = endTime;
        cart.Revision++;
        cart.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync();
        return cart;
    }

    // The quantity of a cart position always equals the number of selected units.
    private async Task<Cart> AddCartItemCoreAsync(
        int userId,
        int eqModelId,
        int? selectedItemId,
        Optional<int?> expectedEditingBookingId,
        Optional<int?> expectedEditingRevision,
        int? expectedCartRevision)
    {
        var cart = await GetCartTrackedAsync(userId);
        EnsureCartEditContext(cart, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
        var item = cart.Items.FirstOrDefault(i => i.EqModelId == eqModelId);
        var eqModel = item?.EqModel ?? await db.EqModels.FindAsync(eqModelId)
            ?? throw new GraphQLException("Модель оборудования не найдена");

        var existingIds = item?.SelectedItemIds ?? [];
        var selectedIds = existingIds.Concat(selectedItemId.HasValue ? [selectedItemId.Value] : Array.Empty<int>()).ToArray();
        await ValidateSelectionAsync(eqModelId, selectedIds.Length, selectedIds, existingIds);
        if (item == null)
        {
            item = new CartItem
            {
                CartId = cart.Id,
                EqModelId = eqModel.Id,
                EqModel = eqModel,
                Quantity = selectedIds.Length,
                SelectedItemIds = selectedIds
            };
            cart.Items.Add(item);
            db.CartItems.Add(item);
        }
        else
        {
            item.Quantity = selectedIds.Length;
            item.SelectedItemIds = selectedIds;
        }

        cart.Revision++;
        cart.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return cart;
    }

    private async Task<Cart> SetCartItemSelectionCoreAsync(
        int userId,
        int eqModelId,
        int[] selectedItemIds,
        Optional<int?> expectedEditingBookingId,
        Optional<int?> expectedEditingRevision,
        int? expectedCartRevision)
    {
        var cart = await GetCartTrackedAsync(userId);
        EnsureCartEditContext(cart, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
        var item = cart.Items.FirstOrDefault(item => item.EqModelId == eqModelId);
        var existingIds = item?.SelectedItemIds ?? [];
        await ValidateSelectionAsync(eqModelId, selectedItemIds.Length, selectedItemIds, existingIds);
        var isNewItem = item is null;
        if (item is null)
        {
            if (selectedItemIds.Length == 0)
                throw new GraphQLException("Выберите хотя бы один инвентарный номер");
            item = new CartItem { CartId = cart.Id, EqModelId = eqModelId };
            db.CartItems.Add(item);
        }
        item.Quantity = selectedItemIds.Length;
        item.SelectedItemIds = selectedItemIds.ToArray();
        cart.Revision++;
        cart.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return isNewItem ? await GetOrCreateCartCoreAsync(userId) : cart;
    }

    private async Task ValidateSelectionAsync(
        int eqModelId, int quantity, int[] selectedIds, int[]? existingSelectedIds = null)
    {
        if (selectedIds.Length > quantity || selectedIds.Any(id => id <= 0) || selectedIds.Distinct().Count() != selectedIds.Length)
            throw new GraphQLException("Выберите разные инвентарные номера, не больше указанного количества оборудования");
        if (selectedIds.Length == 0) return;

        // Already-selected unavailable items (from repeating/editing an older booking) may remain
        // while the user unchecks other unavailable items or picks a replacement; checkout still rejects them.
        var existingSet = existingSelectedIds is { Length: > 0 } ? existingSelectedIds.ToHashSet() : null;
        var newlyAddedIds = existingSet is null
            ? selectedIds
            : selectedIds.Where(id => !existingSet.Contains(id)).ToArray();
        if (newlyAddedIds.Length == 0) return;

        var items = await db.EqItems.AsNoTracking()
            .Where(item => item.EqModelId == eqModelId && item.ArchivedAt == null &&
                           newlyAddedIds.Contains(item.Id)).ToListAsync();
        if (items.Count != newlyAddedIds.Length)
            throw new GraphQLException("Выбранный экземпляр не найден или не относится к этой модели");
        var faulty = items.FirstOrDefault(item => !item.Operable);
        if (faulty is not null)
            throw new GraphQLException($"Экземпляр {faulty.InventoryNumber} неисправен");
    }

    private async Task<Cart> UpdateCartItemQuantityCoreAsync(
        int userId,
        int eqModelId,
        int quantity,
        Optional<int?> expectedEditingBookingId,
        Optional<int?> expectedEditingRevision,
        int? expectedCartRevision)
    {
        var cart = await GetCartTrackedAsync(userId);
        EnsureCartEditContext(cart, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
        var item = cart.Items.FirstOrDefault(i => i.EqModelId == eqModelId)
            ?? throw new GraphQLException("Позиция корзины не найдена");

        if (quantity <= 0)
        {
            db.CartItems.Remove(item);
            cart.Items.Remove(item);
        }
        else
        {
            if (quantity != item.SelectedItemIds.Length)
                throw new GraphQLException("Количество определяется выбранными инвентарными номерами");
            item.Quantity = item.SelectedItemIds.Length;
        }

        cart.Revision++;
        cart.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return cart;
    }

    private async Task<Cart> RemoveCartItemCoreAsync(
        int userId,
        int eqModelId,
        Optional<int?> expectedEditingBookingId,
        Optional<int?> expectedEditingRevision,
        int? expectedCartRevision)
    {
        var cart = await GetCartTrackedAsync(userId);
        EnsureCartEditContext(cart, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
        var item = cart.Items.FirstOrDefault(i => i.EqModelId == eqModelId)
            ?? throw new GraphQLException("Позиция корзины не найдена");

        db.CartItems.Remove(item);
        cart.Items.Remove(item);
        cart.Revision++;
        cart.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return cart;
    }

    private async Task<bool> ClearCartCoreAsync(
        int userId,
        Optional<int?> expectedEditingBookingId,
        Optional<int?> expectedEditingRevision,
        int? expectedCartRevision)
    {
        var cart = await GetCartTrackedAsync(userId);
        EnsureCartEditContext(cart, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
        await ClearCartEntityAsync(cart);
        return true;
    }

    private async Task ClearCartEntityAsync(Cart cart)
    {
        db.CartItems.RemoveRange(cart.Items);
        cart.Items.Clear();
        cart.Reason = "";
        cart.StartTime = null;
        cart.EndTime = null;
        cart.Comment = null;
        cart.EditingBookingId = null;
        cart.EditingBookingRevision = null;
        cart.Revision++;
        cart.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync();
    }

    private async Task<Cart> AddBookingItemsToCartCoreAsync(
        int userId,
        int bookingId,
        bool replaceCart,
        int? expectedCartRevision)
    {
        var booking = await GetOwnedBookingAsync(userId, bookingId);
        var cart = await GetCartTrackedAsync(userId);

        // Consent to replace is bound to the cart snapshot the user actually confirmed.
        if (replaceCart && expectedCartRevision.HasValue && cart.Revision != expectedCartRevision.Value)
            throw ReplaceRequired(DescribeChangedCartForReplacement(cart, bookingId, isEditAction: false));

        // Items are normally added to what the cart holds. An edit in progress is a different
        // booking's draft, and it is only dropped when the user agreed to that.
        if (cart.EditingBookingId.HasValue && !replaceCart)
            throw ReplaceRequired(
                $"Сейчас в корзине изменение бронирования #{cart.EditingBookingId}. " +
                "Несохранённые изменения будут потеряны.");

        if (cart.EditingBookingId.HasValue)
        {
            db.CartItems.RemoveRange(cart.Items);
            cart.Items.Clear();
            cart.Reason = "";
            cart.StartTime = null;
            cart.EndTime = null;
            cart.Comment = null;
        }

        foreach (var group in booking.BookingItems.GroupBy(item => item.EqItem.EqModelId))
        {
            var selectedIds = group.Select(item => item.EqItemId).ToArray();
            var cartItem = cart.Items.FirstOrDefault(item => item.EqModelId == group.Key);
            if (cartItem == null)
            {
                db.CartItems.Add(new CartItem
                {
                    CartId = cart.Id,
                    EqModelId = group.Key,
                    Quantity = group.Count(),
                    SelectedItemIds = selectedIds
                });
            }
            else
            {
                var combinedIds = cartItem.SelectedItemIds.Concat(selectedIds).ToArray();
                if (combinedIds.Distinct().Count() != combinedIds.Length)
                    throw new GraphQLException("Этот инвентарный номер уже выбран в корзине");
                cartItem.Quantity = combinedIds.Length;
                cartItem.SelectedItemIds = combinedIds;
            }
        }

        cart.EditingBookingId = null;
        cart.EditingBookingRevision = null;
        cart.Revision++;
        cart.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await GetOrCreateCartCoreAsync(userId);
    }

    private async Task<Cart> PrepareBookingEditCoreAsync(
        int userId,
        int bookingId,
        bool isAdmin,
        bool replaceCart,
        int? expectedCartRevision)
    {
        // Lock booking after cart (cart -> booking -> equipment) so DeleteBooking cannot race this read.
        await AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.Booking, bookingId, executeOnRelationalTestProvider: true);
        var booking = await GetBookingForCartAsync(
            userId,
            bookingId,
            requireEditable: true,
            allowAdmin: isAdmin);
        var cart = await GetCartTrackedAsync(userId);

        // Even when replaceCart is true, verify that the cart snapshot the user agreed to
        // overwrite has not been replaced by another tab in the meantime.
        if (replaceCart && expectedCartRevision.HasValue && cart.Revision != expectedCartRevision.Value)
            throw ReplaceRequired(DescribeChangedCartForReplacement(cart, bookingId, isEditAction: true));

        if (!replaceCart)
        {
            // Continue an edit only when the draft is still based on the current booking revision.
            if (cart.EditingBookingId == bookingId)
            {
                if (cart.EditingBookingRevision == booking.Revision)
                    return await GetOrCreateCartCoreAsync(userId);

                throw ReplaceRequired(
                    $"Бронирование #{bookingId} изменилось с момента начала редактирования. " +
                    "Загрузить актуальную версию? Несохранённые изменения в черновике будут заменены.");
            }
            if (cart.EditingBookingId.HasValue)
                throw ReplaceRequired(
                    $"Сейчас в корзине изменение бронирования #{cart.EditingBookingId}. " +
                    "Несохранённые изменения будут потеряны.");
            if (cart.Items.Count > 0)
                throw ReplaceRequired(
                    "В корзине уже есть оборудование. Для изменения бронирования корзина будет заменена.");
        }

        db.CartItems.RemoveRange(cart.Items);
        foreach (var group in booking.BookingItems.GroupBy(item => item.EqItem.EqModelId))
        {
            db.CartItems.Add(new CartItem
            {
                CartId = cart.Id,
                EqModelId = group.Key,
                Quantity = group.Count(),
                SelectedItemIds = group.Select(item => item.EqItemId).ToArray()
            });
        }

        cart.Reason = booking.Reason;
        cart.StartTime = booking.StartTime;
        cart.EndTime = booking.EndTime;
        cart.Comment = booking.Comment;
        cart.EditingBookingId = booking.Id;
        cart.EditingBookingRevision = booking.Revision;
        cart.Revision++;
        cart.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync();
        return await GetOrCreateCartCoreAsync(userId);
    }

    private async Task<Booking> CreateBookingFromCartCoreAsync(int userId, int? expectedCartRevision)
    {
        var cart = await GetCartTrackedAsync(userId);
        if (expectedCartRevision.HasValue && cart.Revision != expectedCartRevision.Value)
            throw BookingChanged(
                "Состав или параметры корзины изменились в другой вкладке. Обновите страницу перед оформлением.");

        if (cart.EditingBookingId.HasValue)
            throw new GraphQLException("Корзина находится в режиме редактирования бронирования");

        if (cart.Items.Count == 0)
            throw new GraphQLException("Корзина пуста");

        if (string.IsNullOrWhiteSpace(cart.Reason))
            throw new GraphQLException("В корзине не указана причина бронирования");

        if (!cart.StartTime.HasValue || !cart.EndTime.HasValue)
            throw new GraphQLException("В корзине не указаны даты бронирования");

        var input = new CreateBookingInput(
            cart.Reason,
            cart.StartTime.Value,
            cart.EndTime.Value,
            cart.Comment,
            cart.Items.Select(i => new CreateBookingEquipmentInput(i.EqModelId, i.Quantity, i.SelectedItemIds)).ToList());

        var booking = await bookingService.CreateBookingInTransactionAsync(input, userId);
        await ClearCartEntityAsync(cart);
        return booking;
    }

    private async Task<Booking> UpdateBookingFromCartCoreAsync(
        int userId,
        int bookingId,
        bool isAdmin,
        int? expectedRevision,
        int? expectedCartRevision)
    {
        var cart = await GetCartTrackedAsync(userId);
        if (expectedCartRevision.HasValue && cart.Revision != expectedCartRevision.Value)
            throw BookingChanged(
                "Состав или параметры корзины изменились в другой вкладке. Обновите страницу перед сохранением.");

        if (cart.EditingBookingId != bookingId)
            throw new GraphQLException("Корзина не подготовлена для изменения этого бронирования");

        if (cart.Items.Count == 0)
            throw new GraphQLException("Бронирование не может быть пустым");

        if (string.IsNullOrWhiteSpace(cart.Reason))
            throw new GraphQLException("В корзине не указана причина бронирования");

        if (!cart.StartTime.HasValue || !cart.EndTime.HasValue)
            throw new GraphQLException("В корзине не указаны даты бронирования");

        var input = new CreateBookingInput(
            cart.Reason,
            cart.StartTime.Value,
            cart.EndTime.Value,
            cart.Comment,
            cart.Items.Select(i => new CreateBookingEquipmentInput(i.EqModelId, i.Quantity, i.SelectedItemIds)).ToList());

        // Require an exact match across: client expectedRevision (if sent), cart draft revision,
        // and the live booking revision in the database. Legacy drafts with NULL revision cannot
        // silently overwrite a booking without explicitly reloading its current state.
        if (!cart.EditingBookingRevision.HasValue)
            throw BookingChanged(
                "Исходная версия редактируемого бронирования неизвестна. Загрузите актуальную версию бронирования, чтобы не перезаписать изменения.");

        if (expectedRevision.HasValue && expectedRevision.Value != cart.EditingBookingRevision.Value)
            throw BookingChanged(
                "Черновик редактирования изменился в другой вкладке. Обновите страницу или загрузите актуальную версию бронирования.");

        var booking = await bookingService.UpdateBookingInTransactionAsync(
            bookingId, input, userId, isAdmin, cart.EditingBookingRevision.Value);
        await ClearCartEntityAsync(cart);
        return booking;
    }

    private static string DescribeChangedCartForReplacement(Cart cart, int targetBookingId, bool isEditAction)
    {
        if (cart.EditingBookingId.HasValue && cart.EditingBookingId.Value != targetBookingId)
            return $"Состояние корзины изменилось в другой вкладке: сейчас в ней черновик изменения бронирования #{cart.EditingBookingId}. Подтвердите, что готовы потерять эти несохранённые изменения.";

        if (cart.EditingBookingId == targetBookingId)
            return isEditAction
                ? $"Черновик бронирования #{targetBookingId} изменился в другой вкладке. Подтвердите загрузку актуальной версии с заменой текущих изменений."
                : $"Сейчас в корзине изменение бронирования #{targetBookingId}. Подтвердите, что готовы потерять несохранённые изменения.";

        var totalUnits = cart.Items.Sum(item => item.SelectedItemIds.Length > 0 ? item.SelectedItemIds.Length : item.Quantity);
        if (totalUnits > 0)
            return $"Состояние корзины изменилось в другой вкладке: сейчас в ней есть оборудование ({totalUnits} ед.). Подтвердите замену текущего содержимого корзины.";

        return "Состояние корзины изменилось в другой вкладке. Подтвердите действие ещё раз.";
    }

    private static void EnsureCartEditContext(
        Cart cart,
        Optional<int?> expectedEditingBookingId,
        Optional<int?> expectedEditingRevision,
        int? expectedCartRevision)
    {
        if (expectedCartRevision.HasValue && cart.Revision != expectedCartRevision.Value)
            throw BookingChanged(
                "Состав или параметры корзины изменились в другой вкладке. Обновите страницу перед продолжением.");

        // An omitted Optional preserves compatibility with older clients; an explicit null
        // means the caller expects normal cart mode (EditingBookingId == null) or unknown revision.
        if (expectedEditingBookingId.HasValue && cart.EditingBookingId != expectedEditingBookingId.Value)
            throw BookingChanged(
                "Режим корзины изменился в другой вкладке. Обновите страницу перед продолжением.");

        if (expectedEditingRevision.HasValue && cart.EditingBookingRevision != expectedEditingRevision.Value)
            throw BookingChanged(
                "Черновик бронирования был обновлён в другой вкладке. Обновите страницу перед сохранением.");

        if (expectedEditingBookingId.HasValue &&
            expectedEditingBookingId.Value.HasValue &&
            !expectedEditingRevision.HasValue &&
            cart.EditingBookingRevision.HasValue)
            throw BookingChanged(
                "Черновик бронирования был обновлён в другой вкладке. Обновите страницу перед сохранением.");
    }

    private static GraphQLException BookingChanged(string message) =>
        new(ErrorBuilder.New().SetMessage(message).SetCode(BookingChangedCode).Build());

    private static GraphQLException ReplaceRequired(string message) =>
        new(ErrorBuilder.New().SetMessage(message).SetCode(ReplaceRequiredCode).Build());

    private async Task<Booking> GetOwnedBookingAsync(int userId, int bookingId)
    {
        return await GetBookingForCartAsync(userId, bookingId);
    }

    private async Task<Booking> GetBookingForCartAsync(
        int userId,
        int bookingId,
        bool requireEditable = false,
        bool allowAdmin = false)
    {
        var booking = await db.Bookings
            .AsNoTracking()
            .Include(b => b.BookingItems)
            .ThenInclude(item => item.EqItem)
            .FirstOrDefaultAsync(b => b.Id == bookingId)
            ?? throw new GraphQLException($"Бронирование с ID {bookingId} не найдено");

        if (booking.UserId != userId && !allowAdmin)
            throw new GraphQLException("Вы не можете использовать чужое бронирование");

        if (booking.BookingItems.Count == 0)
            throw new GraphQLException("В бронировании нет оборудования");

        if (requireEditable && booking.Status is not (BookingStatus.Pending or BookingStatus.Approved))
            throw new GraphQLException("Изменить можно только ожидающее или одобренное бронирование");

        return booking;
    }

    private async Task<Cart> GetCartTrackedAsync(int userId)
    {
        var cart = await db.Carts
            .Include(c => c.Items)
            .ThenInclude(i => i.EqModel)
            .FirstOrDefaultAsync(c => c.UserId == userId);

        if (cart != null)
            return cart;

        cart = new Cart { UserId = userId, UpdatedAt = DateTime.UtcNow };
        db.Carts.Add(cart);
        await db.SaveChangesAsync();
        return cart;
    }
}

// Optional distinguishes "leave this field alone" (omitted) from "clear it" (null).
public record UpdateCartDetailsInput(
    Optional<string?> Reason = default,
    Optional<DateTime?> StartTime = default,
    Optional<DateTime?> EndTime = default,
    Optional<string?> Comment = default
);

public record CartEquipmentOption(int Id, string InventoryNumber, bool Operable, bool? Available, bool Archived = false);
public record CartModelEquipmentOptions(int ModelId, List<CartEquipmentOption> Options);
