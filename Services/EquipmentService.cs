using System.Text.Json;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using HotChocolate;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace GUtv_backend_dotnet.Services;

public record EquipmentAvailabilityCount(int ModelId, int Count);

public class EquipmentService(AppDbContext db, EquipmentImageStore? images = null)
{
    public const int MaxInitialItemCount = 100;

    private static readonly Func<AppDbContext, int, Task<EqModel?>> ModelByIdQuery =
        EF.CompileAsyncQuery((AppDbContext ctx, int id) =>
            ctx.EqModels
                .AsNoTracking()
                .Include(m => m.Photos.OrderBy(p => p.Order))
                .FirstOrDefault(m => m.Id == id));

    private static readonly Func<AppDbContext, int, Task<EqItem?>> ItemByIdQuery =
        EF.CompileAsyncQuery((AppDbContext ctx, int id) =>
            ctx.EqItems
                .AsNoTracking()
                .Include(i => i.EqModel)
                .FirstOrDefault(i => i.Id == id));

    private static readonly Func<AppDbContext, int, IAsyncEnumerable<EqItem>> ItemsByModelQuery =
        EF.CompileAsyncQuery((AppDbContext ctx, int eqModelId) =>
            ctx.EqItems
                .AsNoTracking()
                .Include(i => i.EqModel)
                .Where(i => i.EqModelId == eqModelId && i.ArchivedAt == null));

    public async Task<EqModel> CreateModelAsync(CreateEqModelInput input)
    {
        ValidateModelInput(input);
        if (input.InitialItemCount is < 0 or > MaxInitialItemCount)
            throw new GraphQLException($"Количество экземпляров должно быть от 0 до {MaxInitialItemCount}");

        var normalizedDescription = NormalizeDescription(input.Description);
        var normalizedName = input.Name.Trim();
        var lowerName = normalizedName.ToLowerInvariant();
        var attributesJson = NormalizeJson(input.AttributesJson);

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync() : null;
        try
        {
            var exists = await db.EqModels.AnyAsync(m => m.Name.ToLower() == lowerName);
            if (exists)
                throw new GraphQLException("Оборудование с таким названием уже существует");

            var model = new EqModel
            {
                Name = normalizedName,
                Description = normalizedDescription,
                Category = input.Category,
                Access = ResolveAccess(normalizedName, input.Osnova),
                AttributesJson = attributesJson
            };

            db.EqModels.Add(model);
            await db.SaveChangesAsync();

            if (input.InitialItemCount > 0)
            {
                var categoryCode = (int)model.Category;
                for (var sequence = 1; sequence <= input.InitialItemCount; sequence++)
                {
                    db.EqItems.Add(new EqItem
                    {
                        EqModelId = model.Id,
                        EqModel = model,
                        InventoryNumber = $"{categoryCode}-{model.Id:D3}-{sequence:D2}",
                        Operable = true
                    });
                }
                await db.SaveChangesAsync();
            }

            if (transaction is not null) await transaction.CommitAsync();
            return model;
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<List<EqModel>> GetAllModelsAsync()
    {
        if (db.Database.IsNpgsql())
            return await GetAllModelsNpgsqlAsync();

        return await db.EqModels
            .AsNoTracking()
            .Include(m => m.Photos.OrderBy(p => p.Order))
            .ToListAsync();
    }

    private Task<List<EqModel>> GetAllModelsNpgsqlAsync() =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            batch.AddCommand("""
                SELECT "Id", "Name", "Description", "Category", "Access", "AttributesJson"
                FROM "EqModels"
                """);
            batch.AddCommand("""
                SELECT "EqModelId", "Id", "Url", "Order"
                FROM "EqPhotos"
                ORDER BY "EqModelId", "Order", "Id"
                """);

            await using var reader = await batch.ExecuteReaderAsync(ct);
            var models = new List<EqModel>(128);
            var byId = new Dictionary<int, EqModel>(128);
            while (await reader.ReadAsync(ct))
            {
                var model = new EqModel
                {
                    Id = reader.GetInt32(0),
                    Name = reader.GetString(1),
                    Description = reader.GetString(2),
                    Category = (EqCategory)reader.GetInt32(3),
                    Access = (EqAccess)reader.GetInt32(4),
                    AttributesJson = reader.GetString(5),
                    Photos = []
                };
                models.Add(model);
                byId[model.Id] = model;
            }

            await reader.NextResultAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var modelId = reader.GetInt32(0);
                if (byId.TryGetValue(modelId, out var model))
                {
                    model.Photos.Add(new EqPhoto
                    {
                        Id = reader.GetInt32(1),
                        EqModelId = modelId,
                        Url = reader.GetString(2),
                        Order = reader.GetInt32(3)
                    });
                }
            }

            return models;
        });

    public async Task<List<EqModel>> GetAllModelSummariesAsync()
    {
        return await db.EqModels
            .AsNoTracking()
            .ToListAsync();
    }

    public async Task<EqModel> GetModelByIdAsync(int id)
    {
        if (id <= 0)
            throw new GraphQLException("Некорректный ID");

        var model = PostgresBatchHelper.IsStandardNpgsql(db)
            ? await ModelByIdQuery(db, id)
            : await db.EqModels
                .AsNoTracking()
                .Include(m => m.Photos.OrderBy(p => p.Order))
                .FirstOrDefaultAsync(m => m.Id == id);
        return model ?? throw new GraphQLException($"Модель оборудования с ID {id} не найдена");
    }

    public async Task<List<EqModel>> GetModelsByNameAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new GraphQLException("Название не может быть пустым");

        var lowerNeedle = name.Trim().ToLowerInvariant();
        var models = await db.EqModels
            .AsNoTracking()
            .Include(m => m.Photos.OrderBy(p => p.Order))
            .Where(m => m.Name.ToLower().Contains(lowerNeedle))
            .ToListAsync();

        if (models.Count == 0)
            throw new GraphQLException($"Оборудование с названием '{name}' не найдено");

        return models;
    }

    public async Task<List<EqModel>> GetModelsByCategoryAsync(EqCategory category)
    {
        var models = await db.EqModels
            .AsNoTracking()
            .Include(m => m.Photos.OrderBy(p => p.Order))
            .Where(m => m.Category == category)
            .ToListAsync();

        if (models.Count == 0)
            throw new GraphQLException($"Оборудование категории {category} не найдено");

        return models;
    }

    public IQueryable<EquipmentCatalogEntry> GetCatalog(UserRole? role)
    {
        var models = db.EqModels.AsNoTracking();
        if (role.HasValue)
            models = AccessibleModels(models, role.Value);

        return models.Select(m => new EquipmentCatalogEntry
        {
            Id = m.Id,
            Name = m.Name,
            Description = m.Description,
            Category = m.Category,
            Access = m.Access,
            AttributesJson = m.AttributesJson,
            // Inventory size drives the picker. Availability also depends on dates and condition.
            ItemsCount = m.EqItems.Count(i => i.ArchivedAt == null)
        });
    }

    public async Task<List<EqModel>> GetAvailableToUserAsync(int userId)
    {
        var role = await db.Users.Where(u => u.Id == userId).Select(u => (UserRole?)u.Role).SingleOrDefaultAsync()
            ?? throw new GraphQLException("Пользователь не найден");
        return await GetAvailableToRoleAsync(role);
    }

    public Task<List<EqModel>> GetAvailableToRoleAsync(UserRole role) =>
        AccessibleModels(db.EqModels.AsNoTracking(), role)
            .Include(m => m.Photos.OrderBy(p => p.Order))
            .ToListAsync();

    private static IQueryable<EqModel> AccessibleModels(IQueryable<EqModel> query, UserRole role) =>
        role switch
        {
            UserRole.Admin or UserRole.Ronin => query,
            UserRole.Osnova => query.Where(m =>
                m.Access == EqAccess.User || m.Access == EqAccess.Osnova),
            UserRole.User => query.Where(m => m.Access == EqAccess.User),
            _ => throw new GraphQLException("Неизвестная роль пользователя")
        };

    public async Task<List<EqModelWithItemsPayload>> GetModelsWithItemsAsync()
    {
        if (db.Database.IsNpgsql())
            return await GetModelsWithItemsNpgsqlAsync();

        var models = await db.EqModels
            .AsNoTracking()
            .AsSplitQuery()
            .Include(m => m.Photos.OrderBy(p => p.Order))
            .Include(m => m.EqItems.Where(i => i.ArchivedAt == null).OrderBy(i => i.Id))
            .ToListAsync();

        return models
            .Select(m => new EqModelWithItemsPayload(
                m.Id,
                m.Name,
                m.Description,
                m.Category,
                m.Access,
                m.AttributesJson,
                m.Photos,
                m.EqItems))
            .ToList();
    }

    private Task<List<EqModelWithItemsPayload>> GetModelsWithItemsNpgsqlAsync() =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            batch.AddCommand("""
                SELECT "Id", "Name", "Description", "Category", "Access", "AttributesJson"
                FROM "EqModels"
                """);
            batch.AddCommand("""
                SELECT "EqModelId", "Id", "Url", "Order"
                FROM "EqPhotos"
                ORDER BY "EqModelId", "Order", "Id"
                """);
            batch.AddCommand("""
                SELECT "EqModelId", "Id", "InventoryNumber", "Operable"
                FROM "EqItems"
                WHERE "ArchivedAt" IS NULL
                ORDER BY "EqModelId", "Id"
                """);

            await using var reader = await batch.ExecuteReaderAsync(ct);
            var payloads = new List<EqModelWithItemsPayload>(128);
            var modelById = new Dictionary<int, (EqModel Model, List<EqPhoto> Photos, List<EqItem> Items)>(128);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt32(0);
                var name = reader.GetString(1);
                var description = reader.GetString(2);
                var category = (EqCategory)reader.GetInt32(3);
                var access = (EqAccess)reader.GetInt32(4);
                var attributesJson = reader.GetString(5);
                var photos = new List<EqPhoto>(2);
                var items = new List<EqItem>(4);
                var model = new EqModel
                {
                    Id = id,
                    Name = name,
                    Description = description,
                    Category = category,
                    Access = access,
                    AttributesJson = attributesJson,
                    Photos = photos,
                    EqItems = items
                };
                modelById[id] = (model, photos, items);
                payloads.Add(new EqModelWithItemsPayload(
                    id, name, description, category, access, attributesJson, photos, items));
            }

            await reader.NextResultAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var modelId = reader.GetInt32(0);
                if (modelById.TryGetValue(modelId, out var entry))
                {
                    entry.Photos.Add(new EqPhoto
                    {
                        Id = reader.GetInt32(1),
                        EqModelId = modelId,
                        Url = reader.GetString(2),
                        Order = reader.GetInt32(3)
                    });
                }
            }

            await reader.NextResultAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var modelId = reader.GetInt32(0);
                if (modelById.TryGetValue(modelId, out var entry))
                {
                    entry.Items.Add(new EqItem
                    {
                        Id = reader.GetInt32(1),
                        EqModelId = modelId,
                        EqModel = entry.Model,
                        InventoryNumber = reader.GetString(2),
                        Operable = reader.GetBoolean(3)
                    });
                }
            }

            return payloads;
        });

    public async Task<EqModel> UpdateModelAsync(int id, CreateEqModelInput input)
    {
        if (id <= 0)
            throw new GraphQLException("ID должен быть положительным");

        ValidateModelInput(input);

        var normalizedDescription = NormalizeDescription(input.Description);
        var model = await db.EqModels.FindAsync(id)
            ?? throw new GraphQLException($"Модель оборудования с ID {id} не найдена");

        var normalizedName = input.Name.Trim();
        var lowerName = normalizedName.ToLowerInvariant();
        var nameExists = await db.EqModels.AnyAsync(m =>
            m.Id != id && m.Name.ToLower() == lowerName);
        if (nameExists)
            throw new GraphQLException("Оборудование с таким названием уже существует");

        model.Name = normalizedName;
        model.Description = normalizedDescription;
        model.Category = input.Category;
        model.Access = ResolveAccess(normalizedName, input.Osnova);
        model.AttributesJson = NormalizeJson(input.AttributesJson);

        await db.SaveChangesAsync();
        return model;
    }

    public async Task<EqModel> UpdateModelPropertiesAsync(int id, UpdateEqModelPropertiesInput input)
    {
        if (id <= 0)
            throw new GraphQLException("ID должен быть положительным");

        if (string.IsNullOrWhiteSpace(input.Name))
            throw new GraphQLException("Название не может быть пустым");

        var normalizedDescription = NormalizeDescription(input.Description);
        var model = await db.EqModels.FindAsync(id)
            ?? throw new GraphQLException($"Модель оборудования с ID {id} не найдена");

        var normalizedName = input.Name.Trim();
        var lowerName = normalizedName.ToLowerInvariant();
        var nameExists = await db.EqModels.AnyAsync(m =>
            m.Id != id && m.Name.ToLower() == lowerName);
        if (nameExists)
            throw new GraphQLException("Оборудование с таким названием уже существует");

        model.Name = normalizedName;
        model.Description = normalizedDescription;
        if (normalizedName.Contains("Ronin", StringComparison.OrdinalIgnoreCase))
            model.Access = EqAccess.Ronin;
        if (input.AttributesJson is not null)
            model.AttributesJson = NormalizeJson(input.AttributesJson);

        await db.SaveChangesAsync();

        return await db.EqModels
            .AsNoTracking()
            .Include(m => m.Photos.OrderBy(p => p.Order))
            .FirstAsync(m => m.Id == id);
    }

    public async Task<bool> DeleteModelAsync(int id)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync() : null;
        try
        {
            // Share the per-model advisory lock with booking allocation, item CRUD, and photo uploads.
            await AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.EquipmentModel, id);
            var model = await db.EqModels.Include(m => m.Photos).FirstOrDefaultAsync(m => m.Id == id)
                ?? throw new GraphQLException($"Модель оборудования с ID {id} не найдена");

            var hasBookingHistory = await db.BookingItems
                .AnyAsync(item => item.EqItem.EqModelId == id);
            if (hasBookingHistory)
            {
                throw new GraphQLException(
                    "Нельзя удалить модель оборудования, которая присутствует в истории бронирований");
            }

            db.EqModels.Remove(model);
            await db.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();
            foreach (var photo in model.Photos) images?.Delete(photo.Url);
            return true;
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<EqItem> CreateItemAsync(int eqModelId)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted) : null;

        try
        {
            await AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.EquipmentModel, eqModelId);

            var model = await db.EqModels.FirstOrDefaultAsync(m => m.Id == eqModelId)
                ?? throw new GraphQLException("Модель оборудования не найдена");
            var categoryCode = (int)model.Category;

            var itemNumbers = await db.EqItems
                .Where(i => i.EqModelId == eqModelId)
                .Select(i => i.InventoryNumber)
                .ToListAsync();

            var nextNumber = itemNumbers.Count == 0
                ? 1
                : itemNumbers.Max(GetInventorySequence) + 1;

            var item = new EqItem
            {
                EqModelId = eqModelId,
                EqModel = model,
                InventoryNumber = $"{categoryCode}-{eqModelId:D3}-{nextNumber:D2}",
                Operable = true
            };

            db.EqItems.Add(item);
            await db.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();

            return new EqItem
            {
                Id = item.Id,
                EqModelId = item.EqModelId,
                InventoryNumber = item.InventoryNumber,
                Operable = item.Operable,
                ArchivedAt = item.ArchivedAt,
                EqModel = new EqModel
                {
                    Id = model.Id,
                    Name = model.Name,
                    Description = model.Description,
                    Category = model.Category,
                    Access = model.Access,
                    AttributesJson = model.AttributesJson
                }
            };
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<List<EqItem>> GetAllItemsAsync()
    {
        return await db.EqItems
            .AsNoTracking()
            .Include(i => i.EqModel)
            .Where(i => i.ArchivedAt == null)
            .ToListAsync();
    }

    public async Task<EqItem> GetItemByIdAsync(int id)
    {
        if (id <= 0)
            throw new GraphQLException("Некорректный ID");

        var item = PostgresBatchHelper.IsStandardNpgsql(db)
            ? await ItemByIdQuery(db, id)
            : await db.EqItems
                .AsNoTracking()
                .Include(i => i.EqModel)
                .FirstOrDefaultAsync(i => i.Id == id);
        return item ?? throw new GraphQLException($"Экземпляр оборудования с ID {id} не найден");
    }

    public async Task<List<EqItem>> GetItemsByModelAsync(int eqModelId)
    {
        List<EqItem> items;
        if (PostgresBatchHelper.IsStandardNpgsql(db))
        {
            items = new List<EqItem>();
            await foreach (var item in ItemsByModelQuery(db, eqModelId))
                items.Add(item);
        }
        else
        {
            items = await db.EqItems
                .AsNoTracking()
                .Include(i => i.EqModel)
                .Where(i => i.EqModelId == eqModelId && i.ArchivedAt == null)
                .ToListAsync();
        }

        // A non-empty result already proves the parent exists.
        if (items.Count == 0 && !await db.EqModels.AsNoTracking().AnyAsync(m => m.Id == eqModelId))
            throw new GraphQLException($"Модель оборудования с ID {eqModelId} не найдена");

        return items;
    }

    public async Task<List<EquipmentAvailabilityCount>> GetAvailabilityCountsAsync(
        DateTime start, DateTime end, int? userId)
    {
        if (start >= end)
            throw new GraphQLException("Дата начала должна быть раньше даты окончания");

        if (db.Database.IsNpgsql())
        {
            var startUtc = PostgresBatchHelper.ToUtc(start);
            var endUtc = PostgresBatchHelper.ToUtc(end);
            return await PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
            {
                await using var cmd = new NpgsqlCommand("""
                    WITH busy AS (
                        SELECT DISTINCT bi."EqItemId"
                        FROM "BookingItems" bi
                        INNER JOIN "Bookings" b ON b."Id" = bi."BookingId"
                        WHERE bi."EndDate" > @start
                          AND bi."StartDate" < @end
                          AND b."Status" IN (0, 2)
                          AND (@userId IS NULL OR bi."BookingId" IS DISTINCT FROM (
                              SELECT c."EditingBookingId" FROM "Carts" c WHERE c."UserId" = @userId LIMIT 1
                          ))
                    )
                    SELECT i."EqModelId", COUNT(*)::int
                    FROM "EqItems" i
                    WHERE i."Operable"
                      AND i."ArchivedAt" IS NULL
                      AND NOT EXISTS (SELECT 1 FROM busy WHERE busy."EqItemId" = i."Id")
                    GROUP BY i."EqModelId"
                    """, connection, transaction);
                cmd.WithParam("start", startUtc)
                   .WithParam("end", endUtc)
                   .WithNullableParam("userId", userId, NpgsqlDbType.Integer);

                var result = new List<EquipmentAvailabilityCount>(128);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    result.Add(new EquipmentAvailabilityCount(reader.GetInt32(0), reader.GetInt32(1)));
                return result;
            });
        }

        var editingId = userId.HasValue
            ? await db.Carts.Where(cart => cart.UserId == userId.Value)
                .Select(cart => cart.EditingBookingId).FirstOrDefaultAsync()
            : null;
        return await EquipmentAvailability.ForPeriod(db.EqItems, start, end, editingId)
            .GroupBy(item => item.EqModelId)
            .Select(group => new EquipmentAvailabilityCount(group.Key, group.Count()))
            .ToListAsync();
    }

    public async Task<List<EqItem>> GetAvailableItemsByModelAsync(int eqModelId, DateTime start, DateTime end)
    {
        if (eqModelId <= 0)
            throw new GraphQLException("Некорректный ID модели");

        if (start >= end)
            throw new GraphQLException("Дата начала должна быть раньше даты окончания");

        var items = await EquipmentAvailability.ForModel(db.EqItems, eqModelId, start, end)
            .AsNoTracking()
            .Include(i => i.EqModel)
            .ToListAsync();

        if (items.Count == 0 && !await db.EqModels.AsNoTracking().AnyAsync(m => m.Id == eqModelId))
            throw new GraphQLException($"Модель оборудования с ID {eqModelId} не найдена");

        return items;
    }

    public async Task<EqItem> ToggleItemAvailabilityAsync(int id)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync() : null;
        try
        {
            var modelId = await db.EqItems.AsNoTracking()
                .Where(i => i.Id == id && i.ArchivedAt == null)
                .Select(i => (int?)i.EqModelId)
                .FirstOrDefaultAsync()
                ?? throw new GraphQLException($"Экземпляр оборудования с ID {id} не найден");

            // Share the per-model advisory lock with booking allocation and item mutations
            // so toggling operability cannot race a concurrent booking check.
            await AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.EquipmentModel, modelId);

            var item = await db.EqItems
                .Include(i => i.EqModel)
                .FirstOrDefaultAsync(i => i.Id == id && i.ArchivedAt == null)
                ?? throw new GraphQLException($"Экземпляр оборудования с ID {id} не найден");

            item.Operable = !item.Operable;
            await db.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();
            return item;
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    // Any unit can be removed. A unit that was never booked is deleted; one with booking
    // history is archived instead, so past bookings keep their inventory number.
    public async Task<bool> DeleteItemAsync(int id)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync() : null;
        try
        {
            var modelId = await db.EqItems.AsNoTracking()
                .Where(i => i.Id == id && i.ArchivedAt == null)
                .Select(i => (int?)i.EqModelId)
                .FirstOrDefaultAsync()
                ?? throw new GraphQLException($"Экземпляр оборудования с ID {id} не найден");

            // Booking allocation takes the same per-model lock, so a booking cannot claim
            // this unit between the checks below and its removal.
            await AdvisoryLocks.AcquireAsync(db, AdvisoryLockGroup.EquipmentModel, modelId);

            // Re-read inside the lock to eliminate TOCTOU races with concurrent deletion.
            var item = await db.EqItems
                .FirstOrDefaultAsync(i => i.Id == id && i.ArchivedAt == null)
                ?? throw new GraphQLException($"Экземпляр оборудования с ID {id} не найден");

            var activeBookingId = await db.BookingItems
                .Where(bi => bi.EqItemId == id &&
                             (bi.Booking.Status == BookingStatus.Pending ||
                              bi.Booking.Status == BookingStatus.Approved))
                .OrderBy(bi => bi.BookingId)
                .Select(bi => (int?)bi.BookingId)
                .FirstOrDefaultAsync();
            if (activeBookingId.HasValue)
                throw new GraphQLException(
                    $"Экземпляр {item.InventoryNumber} занят в активном бронировании #{activeBookingId}. " +
                    "Сначала отмените или завершите это бронирование.");

            // Carts store plain IDs, so nothing else removes the unit from them.
            var cartItemsQuery = db.CartItems.Where(ci => ci.EqModelId == item.EqModelId);
            var cartItems = db.Database.IsNpgsql()
                ? await cartItemsQuery.Where(ci => ci.SelectedItemIds.Contains(id)).ToListAsync()
                : (await cartItemsQuery.ToListAsync()).Where(ci => ci.SelectedItemIds.Contains(id)).ToList();
            foreach (var cartItem in cartItems)
            {
                cartItem.SelectedItemIds = cartItem.SelectedItemIds.Where(selected => selected != id).ToArray();
                cartItem.Quantity = cartItem.SelectedItemIds.Length;
            }

            if (await db.BookingItems.AnyAsync(bi => bi.EqItemId == id))
                item.ArchivedAt = DateTime.UtcNow;
            else
                db.EqItems.Remove(item);

            await db.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();
            return true;
        }
        catch
        {
            if (transaction is not null) await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private static EqAccess ResolveAccess(string name, bool osnova)
    {
        if (name.Contains("Ronin", StringComparison.OrdinalIgnoreCase))
            return EqAccess.Ronin;

        if (osnova)
            return EqAccess.Osnova;

        return EqAccess.User;
    }

    private static int GetInventorySequence(string inventoryNumber)
    {
        var span = inventoryNumber.AsSpan().TrimEnd('-');
        if (span.IsEmpty) return 0;
        var lastDash = span.LastIndexOf('-');
        var tail = lastDash >= 0 ? span[(lastDash + 1)..] : span;
        return int.TryParse(tail, out var sequence) ? sequence : 0;
    }

    private static string NormalizeJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "{}";

        var trimmed = json.Trim();
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new GraphQLException("JSON свойства оборудования должны быть объектом");

            return trimmed;
        }
        catch (GraphQLException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw new GraphQLException("JSON свойства оборудования заполнены некорректно");
        }
    }

    private static void ValidateModelInput(CreateEqModelInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
            throw new GraphQLException("Название не может быть пустым");
    }

    private static string NormalizeDescription(string? description)
    {
        var normalizedDescription = description?.Trim() ?? string.Empty;
        if (normalizedDescription.Length is > 0 and < 5)
            throw new GraphQLException("Описание должно содержать не менее 5 символов");

        return normalizedDescription;
    }
}

public record CreateEqModelInput(
    string Name,
    string? Description,
    EqCategory Category,
    string? AttributesJson,
    bool Osnova = false,
    int InitialItemCount = 0
);

public record UpdateEqModelPropertiesInput(
    string Name,
    string? Description,
    string? AttributesJson
);

public record EqModelWithItemsPayload(
    int Id,
    string Name,
    string Description,
    EqCategory Category,
    EqAccess Access,
    string AttributesJson,
    IReadOnlyList<EqPhoto> Photos,
    IReadOnlyList<EqItem> Items
);
