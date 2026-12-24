using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using GUtv_backend_dotnet.Services.Telegram;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Telegram.Bot;

namespace GUtv_backend_dotnet.Tests;

// Exercises every PostgreSQL-specific batched/CTE query path against a real disposable PostgreSQL database.
public class PostgresPerformanceParityTests : IAsyncLifetime
{
    private string? databaseName;
    private string connectionString = "";
    private NpgsqlDataSource? dataSource;

    public async Task InitializeAsync()
    {
        var source = Environment.GetEnvironmentVariable("GUTV_SESSION_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(source)) return;

        databaseName = "gutv_perf_parity_" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(source) { Database = "postgres" };
        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin);
            await cmd.ExecuteNonQueryAsync();
        }

        builder.Database = databaseName;
        builder.MaxAutoPrepare = 64;
        builder.AutoPrepareMinUsages = 2;
        connectionString = builder.ConnectionString;
        dataSource = new NpgsqlDataSourceBuilder(connectionString).Build();

        await using var db = CreateDb();
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    public async Task DisposeAsync()
    {
        if (dataSource is not null)
            await dataSource.DisposeAsync();
        if (databaseName is null) return;

        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" };
        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
        await using var terminate = new NpgsqlCommand(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{databaseName}' AND pid <> pg_backend_pid()",
            admin);
        await terminate.ExecuteNonQueryAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\"", admin);
        await drop.ExecuteNonQueryAsync();
    }

    private AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(dataSource!).Options);

    [PostgresFact]
    public async Task AllPostgresFastPathsMatchExpectedSemanticsAndEdgeCases()
    {

        var nowUtc = new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Utc);
        int adminId, aliceId, bobId, camModelId, micModelId, cam1Id, cam2Id, camArchivedId, mic1Id;
        int approvedBookingId, pendingBookingId;

        await using (var db = CreateDb())
        {
            var admin = new User { Login = "admin_p", Name = "Админ Студии", PasswordHash = "x", Role = UserRole.Admin, JoinYear = 2023, TelegramUsername = "admin_tg" };
            var alice = new User { Login = "alice_p", Name = "Алиса Иванова", PasswordHash = "x", Role = UserRole.Osnova, JoinYear = 2024, TelegramUsername = "alice_tg" };
            var bob = new User { Login = "bob_p", Name = "Борис Петров", PasswordHash = "x", Role = UserRole.User, Banned = true, BanReason = "Test", JoinYear = 2025 };
            var ronin = new User { Login = "ronin_p", Name = "Вера Ронин", PasswordHash = "x", Role = UserRole.Ronin, JoinYear = 2024 };
            var regular = new User { Login = "reg_p", Name = "Глеб Участник", PasswordHash = "x", Role = UserRole.User, JoinYear = 2025 };
            db.Users.AddRange(admin, alice, bob, ronin, regular);

            var cam = new EqModel { Name = "Sony FX9", Category = EqCategory.Camera, Access = EqAccess.User };
            var mic = new EqModel { Name = "Rode NTG", Category = EqCategory.Sound, Access = EqAccess.User };
            db.EqModels.AddRange(cam, mic);
            await db.SaveChangesAsync();

            adminId = admin.Id;
            aliceId = alice.Id;
            bobId = bob.Id;
            camModelId = cam.Id;
            micModelId = mic.Id;

            var cam1 = new EqItem { EqModelId = cam.Id, InventoryNumber = "0-001-01", Operable = true };
            var cam2 = new EqItem { EqModelId = cam.Id, InventoryNumber = "0-001-02", Operable = false };
            var camArchived = new EqItem { EqModelId = cam.Id, InventoryNumber = "0-001-03", Operable = true, ArchivedAt = nowUtc.AddDays(-10) };
            var mic1 = new EqItem { EqModelId = mic.Id, InventoryNumber = "5-002-01", Operable = true };
            db.EqItems.AddRange(cam1, cam2, camArchived, mic1);
            await db.SaveChangesAsync();

            cam1Id = cam1.Id;
            cam2Id = cam2.Id;
            camArchivedId = camArchived.Id;
            mic1Id = mic1.Id;

            var oldOverdue = new Booking
            {
                UserId = aliceId, Reason = "Архив 100%_спецпроект", Status = BookingStatus.Approved,
                CreationTime = nowUtc.AddDays(-25), StartTime = nowUtc.AddDays(-20), EndTime = nowUtc.AddDays(-18),
                WarningsJson = "{}",
                BookingItems = [new BookingItem { EqItemId = cam1Id, StartDate = nowUtc.AddDays(-20), EndDate = nowUtc.AddDays(-18), IsReturned = false }]
            };
            var activeToday = new Booking
            {
                UserId = aliceId, Reason = "Интервью в студии", Status = BookingStatus.Approved,
                CreationTime = nowUtc.AddDays(-3), StartTime = nowUtc.AddHours(-1), EndTime = nowUtc.AddHours(3),
                WarningsJson = """{"invalidDate":"warn"}""",
                BookingItems =
                [
                    new BookingItem { EqItemId = cam1Id, StartDate = nowUtc.AddHours(-1), EndDate = nowUtc.AddHours(3), IsReturned = false },
                    new BookingItem { EqItemId = mic1Id, StartDate = nowUtc.AddHours(-1), EndDate = nowUtc.AddHours(3), IsReturned = true }
                ]
            };
            var pending = new Booking
            {
                UserId = bobId, Reason = "Срочная заявка", Status = BookingStatus.Pending,
                CreationTime = nowUtc.AddHours(-2), StartTime = nowUtc.AddHours(4), EndTime = nowUtc.AddHours(6),
                WarningsJson = """{"warn":"yes"}""",
                BookingItems = [new BookingItem { EqItemId = mic1Id, StartDate = nowUtc.AddHours(4), EndDate = nowUtc.AddHours(6), IsReturned = false }]
            };
            var cancelled = new Booking
            {
                UserId = aliceId, Reason = "Отменённая съёмка", Status = BookingStatus.Cancelled,
                CreationTime = nowUtc.AddDays(-1), StartTime = nowUtc.AddHours(1), EndTime = nowUtc.AddHours(2),
                WarningsJson = "{}",
                BookingItems = [new BookingItem { EqItemId = cam1Id, StartDate = nowUtc.AddHours(1), EndDate = nowUtc.AddHours(2), IsReturned = true }]
            };
            var completed = new Booking
            {
                UserId = aliceId, Reason = "Завершённая съёмка", Status = BookingStatus.Completed,
                CreationTime = nowUtc.AddDays(-4), StartTime = nowUtc.AddDays(-2), EndTime = nowUtc.AddDays(-1),
                WarningsJson = "{}",
                BookingItems = [new BookingItem { EqItemId = cam1Id, StartDate = nowUtc.AddDays(-2), EndDate = nowUtc.AddDays(-1), IsReturned = true }]
            };
            db.Bookings.AddRange(oldOverdue, activeToday, pending, cancelled, completed);
            await db.SaveChangesAsync();

            approvedBookingId = activeToday.Id;
            pendingBookingId = pending.Id;

            db.Carts.Add(new Cart
            {
                UserId = aliceId,
                EditingBookingId = approvedBookingId,
                EditingBookingRevision = activeToday.Revision,
                UpdatedAt = nowUtc,
                Items = [new CartItem { EqModelId = camModelId, Quantity = 1, SelectedItemIds = [camArchivedId] }]
            });

            var fb1 = new Feedback
            {
                UserId = aliceId, RequestId = Guid.NewGuid(), Kind = FeedbackKind.Problem,
                Subject = "Шум 50%_микрофона", Message = "Подробное описание проблемы",
                Status = FeedbackStatus.New, CreatedAt = nowUtc.AddHours(-1),
                Photos =
                [
                    new FeedbackPhoto { UserId = aliceId, RequestId = Guid.NewGuid(), Position = 1, Name = "b.webp", Content = [1, 2], CreatedAt = nowUtc },
                    new FeedbackPhoto { UserId = aliceId, RequestId = Guid.NewGuid(), Position = 0, Name = "a.webp", Content = [3, 4], CreatedAt = nowUtc }
                ]
            };
            var fb2 = new Feedback
            {
                UserId = bobId, RequestId = Guid.NewGuid(), Kind = FeedbackKind.Suggestion,
                Subject = "Новые стойки", Message = "Подробное описание предложения",
                Status = FeedbackStatus.InProgress, CreatedAt = nowUtc.AddMinutes(-30)
            };
            var fb3 = new Feedback
            {
                UserId = aliceId, RequestId = Guid.NewGuid(), Kind = FeedbackKind.Problem,
                Subject = "Закрыто", Message = "Подробное описание закрытого",
                Status = FeedbackStatus.Closed, CreatedAt = nowUtc.AddDays(-2)
            };
            db.Feedbacks.AddRange(fb1, fb2, fb3);
            await db.SaveChangesAsync();
        }

        await using (var db = CreateDb())
        {
            var bookingService = new BookingService(db, new TelegramNotificationService(
                new TelegramBotClient("123456:TESTTOKEN"), db, NullLogger<TelegramNotificationService>.Instance));
            var equipmentService = new EquipmentService(db);
            var cartService = new CartService(db, bookingService);
            var userService = new UserService(db);
            var dashboardService = new AdminDashboardService(db);
            var feedbackService = new FeedbackService(db, new FeedbackPhotoEncoder(), new RequestRateLimiter());

            // 1. AdminDashboardService (Npgsql DbBatch)
            var summary = await dashboardService.GetSummaryAsync(nowUtc);
            Assert.Equal(1, summary.PendingBookingsCount);
            Assert.Equal(1, summary.OverdueBookingsCount);
            Assert.Equal(1, summary.OldOverdueBookingsCount);
            Assert.Equal(1, summary.ActiveBookingsCount);
            Assert.Equal(1, summary.TodayPickupsCount);
            Assert.Equal(1, summary.TodayReturnsCount);
            Assert.Equal(1, summary.NewFeedbackCount);
            Assert.Equal(1, summary.InProgressFeedbackCount);
            Assert.Equal(2, summary.EquipmentModelsCount);
            Assert.Equal(3, summary.EquipmentUnitsCount);
            Assert.Equal(1, summary.InoperableUnitsCount);
            Assert.Equal(5, summary.TotalUsersCount);
            Assert.Equal(1, summary.BannedUsersCount);
            Assert.Equal(pendingBookingId, Assert.Single(summary.PendingBookings).Id);
            Assert.True(summary.PendingBookings[0].HasWarnings);
            Assert.Equal(2, Assert.Single(summary.TodaySchedule).EquipmentCount);
            Assert.Equal(2, summary.OpenFeedback.Count);
            Assert.Equal(FeedbackStatus.New, summary.OpenFeedback[0].Status);

            // 2. BookingService.GetBookingSummariesAsync (unfiltered, excludePending, search + wildcards, clamping)
            var allP1 = await bookingService.GetBookingSummariesAsync(null, 1, null, null, oldestFirst: false);
            Assert.Equal(5, allP1.TotalCount);
            Assert.Equal(5, allP1.Items.Count);
            Assert.Equal(2, allP1.Items.Single(b => b.Id == approvedBookingId).EquipmentCount);

            var noPending = await bookingService.GetBookingSummariesAsync(null, 1, null, null, oldestFirst: false, excludePending: true);
            Assert.Equal(4, noPending.TotalCount);
            Assert.DoesNotContain(noPending.Items, b => b.Status == BookingStatus.Pending);

            var literalWildcard = await bookingService.GetBookingSummariesAsync(null, 1, "%_", null, oldestFirst: false);
            Assert.Equal(1, literalWildcard.TotalCount);
            Assert.Contains("100%_спецпроект", Assert.Single(literalWildcard.Items).Reason);

            var byEqModel = await bookingService.GetBookingSummariesAsync(null, 1, "rode", null, oldestFirst: false);
            Assert.Equal(2, byEqModel.TotalCount);

            var byId = await bookingService.GetBookingSummariesAsync(null, 1, pendingBookingId.ToString(), null, oldestFirst: false);
            Assert.Equal(pendingBookingId, Assert.Single(byId.Items).Id);

            var clampedSearch = await bookingService.GetBookingSummariesAsync(null, 99, "съёмка", null, oldestFirst: true);
            Assert.Equal(1, clampedSearch.Page);
            Assert.Equal(2, clampedSearch.TotalCount);
            Assert.Equal(2, clampedSearch.Items.Count);

            var emptySearch = await bookingService.GetBookingSummariesAsync(null, 5, "несуществующая_фраза", null, oldestFirst: false);
            Assert.Equal(0, emptySearch.TotalCount);
            Assert.Equal(1, emptySearch.Page);
            Assert.Empty(emptySearch.Items);

            // 3. BookingService.GetUserBookingHistoryAsync & GetEquipmentUsageAsync
            var userHistory = await bookingService.GetUserBookingHistoryAsync(aliceId, 1);
            Assert.Equal(4, userHistory.TotalCount);
            Assert.Equal(4, userHistory.Items.Count);

            var usage = await bookingService.GetEquipmentUsageAsync(cam1Id, 1, null, null);
            Assert.Equal(4, usage.TotalCount);
            Assert.Equal(4, usage.Items.Count);
            var usageFiltered = await bookingService.GetEquipmentUsageAsync(cam1Id, 99, $" #{approvedBookingId} ", BookingStatus.Approved);
            Assert.Equal(1, usageFiltered.Page);
            var usageRow = Assert.Single(usageFiltered.Items);
            Assert.Equal(approvedBookingId, usageRow.Id);
            Assert.False(usageRow.Returned);

            // 4. BookingService.GetCalendarBookingsAsync (Npgsql DbBatch)
            var calendar = await bookingService.GetCalendarBookingsAsync(nowUtc.AddDays(-5), nowUtc.AddDays(5));
            Assert.Equal(3, calendar.Count); // completed + activeToday + pending (cancelled excluded!)
            Assert.DoesNotContain(calendar, c => c.Status == BookingStatus.Cancelled);
            var activeCal = calendar.Single(c => c.Id == approvedBookingId);
            Assert.Equal("alice_tg", activeCal.TelegramUsername);
            Assert.Equal(2, activeCal.Equipment.Count);
            Assert.True(activeCal.Equipment[0].Id < activeCal.Equipment[1].Id);

            // 5. EquipmentService.GetAvailabilityCountsAsync (Npgsql CTE with Cart.EditingBookingId)
            var guestAvail = await equipmentService.GetAvailabilityCountsAsync(nowUtc, nowUtc.AddHours(2), userId: null);
            Assert.Empty(guestAvail); // both cam1 and mic1 are booked in activeToday, cam2 is inoperable, camArchived is archived

            var aliceAvail = await equipmentService.GetAvailabilityCountsAsync(nowUtc, nowUtc.AddHours(2), userId: aliceId);
            Assert.Equal(2, aliceAvail.Count); // alice is editing activeToday, so both cam1 and mic1 are free for her!
            Assert.Equal(1, aliceAvail.Single(x => x.ModelId == camModelId).Count);
            Assert.Equal(1, aliceAvail.Single(x => x.ModelId == micModelId).Count);

            // 6. CartService.GetEquipmentOptionsBatchAsync & GetEquipmentOptionsAsync (Npgsql CTE)
            var optionsWithDates = await cartService.GetEquipmentOptionsBatchAsync(aliceId, [camModelId, micModelId], nowUtc, nowUtc.AddHours(2));
            var camOpts = optionsWithDates.Single(x => x.ModelId == camModelId).Options;
            Assert.Equal(3, camOpts.Count); // cam1 (operable+avail), cam2 (inoperable -> avail=false), camArchived (in cart -> archived=true, avail=false)
            Assert.True(camOpts.Single(o => o.Id == cam1Id).Available);
            Assert.False(camOpts.Single(o => o.Id == cam2Id).Available);
            var archivedOpt = camOpts.Single(o => o.Id == camArchivedId);
            Assert.True(archivedOpt.Archived);
            Assert.False(archivedOpt.Available);

            var optionsNoDates = await cartService.GetEquipmentOptionsAsync(aliceId, camModelId, null, null);
            Assert.Null(optionsNoDates.Single(o => o.Id == cam1Id).Available);
            Assert.Null(optionsNoDates.Single(o => o.Id == cam2Id).Available);
            Assert.False(optionsNoDates.Single(o => o.Id == camArchivedId).Available); // archived is always false even without dates!

            // 7. UserService.GetUsersPageAsync (Npgsql DbBatch + all 5 groups)
            var allUsers = await userService.GetUsersPageAsync(1, null, UserListGroup.All, descending: false);
            Assert.Equal(new UserGroupCounts(5, 1, 2, 1, 1), allUsers.Counts);
            Assert.Equal(5, allUsers.TotalCount);
            Assert.Equal(5, allUsers.Items.Count);
            Assert.Equal("Админ Студии", allUsers.Items[0].Name);

            var descUsers = await userService.GetUsersPageAsync(1, null, UserListGroup.Osnova, descending: true);
            Assert.Equal(2, descUsers.TotalCount);
            Assert.Equal(["Вера Ронин", "Алиса Иванова"], descUsers.Items.Select(u => u.Name).ToArray());

            var bannedUsers = await userService.GetUsersPageAsync(1, null, UserListGroup.Banned);
            Assert.Equal(bobId, Assert.Single(bannedUsers.Items).Id);

            // 8. FeedbackService.ListAsync (Npgsql DbBatch + counts + attachments + wildcard search)
            var adminFb = await feedbackService.ListAsync(null, null, null, null, null, default);
            Assert.Equal(new FeedbackCounts(1, 1, 1), adminFb.Counts);
            Assert.Equal(3, adminFb.Items.Count);
            var withPhotos = adminFb.Items.Single(f => f.Subject.Contains("50%_"));
            Assert.Equal(["a.webp", "b.webp"], withPhotos.Attachments.Select(a => a.Name).ToArray());

            var fbSearch = await feedbackService.ListAsync(null, null, null, null, "50%_", default);
            Assert.Single(fbSearch.Items);
            Assert.Equal(withPhotos.Id, fbSearch.Items[0].Id);

            var ownerFb = await feedbackService.ListAsync(aliceId, null, null, null, null, default);
            Assert.Null(ownerFb.Counts);
            Assert.Equal(2, ownerFb.Items.Count);

            // 9. Batch advisory locks on PostgreSQL (CompleteOverdueBookingsAsync + multi-model CreateBookingAsync)
            var closedCount = await bookingService.CompleteOverdueBookingsAsync(nowUtc.AddDays(-7), adminId);
            Assert.Equal(1, closedCount);

            var created = await bookingService.CreateBookingAsync(
                new CreateBookingInput("Мульти-модель", nowUtc.AddDays(10), nowUtc.AddDays(11), "коммент",
                    [
                        new CreateBookingEquipmentInput(micModelId, 1, [mic1Id]),
                        new CreateBookingEquipmentInput(camModelId, 1, [cam1Id])
                    ]),
                adminId);
            Assert.Equal(2, created.BookingItems.Count);
            Assert.Equal("Админ Студии", created.User.Name);
            Assert.Contains(created.BookingItems, i => i.EqItem.EqModel.Name == "Sony FX9");
            Assert.Contains(created.BookingItems, i => i.EqItem.EqModel.Name == "Rode NTG");

            // 10. Equipment batched reads, booking history batch, and trigram user search
            var allModels = await equipmentService.GetAllModelsAsync();
            Assert.Equal(2, allModels.Count);
            var modelsWithItems = await equipmentService.GetModelsWithItemsAsync();
            Assert.Equal(2, modelsWithItems.Count);
            Assert.Equal(2, modelsWithItems.Single(m => m.Id == camModelId).Items.Count); // excludes archived camArchived
            var history = await bookingService.GetBookingHistoryAsync(approvedBookingId, aliceId, isAdmin: false);
            Assert.Empty(history);
            var searchedUsers = await userService.GetUsersPageAsync(1, "@alice_tg");
            Assert.Equal(aliceId, Assert.Single(searchedUsers.Items).Id);

            // 11. Refresh rotation single-query join + auto-Osnova upgrade & SkipAutoOsnovaUpgrade
            var authConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:Key"] = "parity-test-jwt-signing-key-at-least-32-bytes",
                    ["Jwt:Issuer"] = "parity",
                    ["Jwt:Audience"] = "parity"
                }).Build();
            var sessionService = new UserSessionService(db, userService, new AuthService(authConfig));
            var eligibleUser = new User
            {
                Login = "auto_osnova_pg",
                Name = "Авто Основа",
                PasswordHash = "x",
                Role = UserRole.User,
                JoinYear = DateTime.UtcNow.Year - 2
            };
            var demotedUser = new User
            {
                Login = "demoted_pg",
                Name = "Пониженный",
                PasswordHash = "x",
                Role = UserRole.User,
                SkipAutoOsnovaUpgrade = true,
                JoinYear = DateTime.UtcNow.Year - 2
            };
            db.Users.AddRange(eligibleUser, demotedUser);
            await db.SaveChangesAsync();

            var eligibleCreated = await sessionService.CreateAsync(eligibleUser.Id, "pg-test");
            Assert.Equal(UserRole.Osnova, eligibleCreated.User.Role);
            var eligibleRotated = await sessionService.RotateAsync(eligibleCreated.RefreshToken);
            Assert.Equal(UserRole.Osnova, eligibleRotated.User.Role);

            var demotedCreated = await sessionService.CreateAsync(demotedUser.Id, "pg-test");
            Assert.Equal(UserRole.User, demotedCreated.User.Role);
            var demotedRotated = await sessionService.RotateAsync(demotedCreated.RefreshToken);
            Assert.Equal(UserRole.User, demotedRotated.User.Role);

            // Also verify auto-upgrade triggers directly during RotateAsync (not only CreateAsync)
            await db.Users.Where(u => u.Id == eligibleUser.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Role, UserRole.User));
            var upgradedOnRotate = await sessionService.RotateAsync(eligibleRotated.RefreshToken);
            Assert.Equal(UserRole.Osnova, upgradedOnRotate.User.Role);
            Assert.Equal(UserRole.Osnova, (await db.Users.AsNoTracking().SingleAsync(u => u.Id == eligibleUser.Id)).Role);
        }
    }
}
