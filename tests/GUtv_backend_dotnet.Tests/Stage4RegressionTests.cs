using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using GUtv_backend_dotnet.Services.Telegram;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace GUtv_backend_dotnet.Tests;

public class Stage4RegressionTests
{
    [Fact]
    public async Task AllocateEquipmentBatchesQueriesAndKeepsSortedModelLocks()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);
        var interceptor = new QueryAndLockInterceptor();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Users.Add(new Models.User { Id = 1, Login = "u1", Name = "User 1", Role = UserRole.Admin });
        for (var i = 1; i <= 5; i++)
        {
            db.EqModels.Add(new EqModel { Id = i, Name = $"Model {i}", Access = EqAccess.User });
            db.EqItems.Add(new EqItem { Id = i * 10, EqModelId = i, InventoryNumber = $"M-{i}", Operable = true });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        interceptor.Reset();

        var notifications = new TelegramNotificationService(
            new TelegramBotClient("123456:TESTTOKEN", new HttpClient(new FakeTelegramHandler())),
            db,
            NullLogger<TelegramNotificationService>.Instance);
        var bookings = new BookingService(db, notifications);
        var start = DateTime.UtcNow.AddDays(5);
        var input = new CreateBookingInput(
            "Batch test",
            start,
            start.AddHours(2),
            null,
            [
                new CreateBookingEquipmentInput(5, 1, [50]),
                new CreateBookingEquipmentInput(2, 1, [20]),
                new CreateBookingEquipmentInput(4, 1, [40]),
                new CreateBookingEquipmentInput(1, 1, [10]),
                new CreateBookingEquipmentInput(3, 1, [30]),
            ]);

        var booking = await bookings.CreateBookingAsync(input, 1);
        Assert.Equal(5, booking.BookingItems.Count);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, interceptor.ModelLockIds);

        // With 5 models, batched allocation issues 3 SELECTs (models, items, availability)
        // instead of 3*5 = 15 SELECTs. Even including user check, reload, and notification load,
        // total SELECTs stay <= 8.
        Assert.True(interceptor.SelectCount <= 8, $"Expected <= 8 SELECTs for 5-model booking, got {interceptor.SelectCount}");
    }

    [Fact]
    public async Task SessionCleanupPurgesOnlyExpiredOrRevokedSessionsOlderThanRetention()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        db.Users.Add(new Models.User { Id = 1, Login = "u1", Name = "User 1", Role = UserRole.User });
        db.UserSessions.AddRange(
            new UserSession
            {
                Id = Guid.NewGuid(), UserId = 1, RefreshTokenHash = "active",
                CreatedAt = now.AddDays(-5), LastUsedAt = now, ExpiresAt = now.AddDays(10)
            },
            new UserSession
            {
                Id = Guid.NewGuid(), UserId = 1, RefreshTokenHash = "recent-expired",
                CreatedAt = now.AddDays(-20), LastUsedAt = now.AddDays(-15), ExpiresAt = now.AddDays(-5)
            },
            new UserSession
            {
                Id = Guid.NewGuid(), UserId = 1, RefreshTokenHash = "recent-revoked",
                CreatedAt = now.AddDays(-15), LastUsedAt = now.AddDays(-10), ExpiresAt = now.AddDays(5),
                RevokedAt = now.AddDays(-10)
            },
            new UserSession
            {
                Id = Guid.NewGuid(), UserId = 1, RefreshTokenHash = "old-expired",
                CreatedAt = now.AddDays(-60), LastUsedAt = now.AddDays(-50), ExpiresAt = now.AddDays(-35)
            },
            new UserSession
            {
                Id = Guid.NewGuid(), UserId = 1, RefreshTokenHash = "old-revoked",
                CreatedAt = now.AddDays(-60), LastUsedAt = now.AddDays(-50), ExpiresAt = now.AddDays(5),
                RevokedAt = now.AddDays(-31)
            });
        await db.SaveChangesAsync();

        var deleted = await SessionCleanupWorker.PurgeStaleSessionsAsync(db, now);
        Assert.Equal(2, deleted);

        var remaining = await db.UserSessions.AsNoTracking().Select(s => s.RefreshTokenHash).Order().ToListAsync();
        Assert.Equal(new[] { "active", "recent-expired", "recent-revoked" }, remaining);
    }

    [Fact]
    public async Task TelegramMenuButtonClearsPendingCommentAndAnnouncementDraft()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);

        var fakeHttp = new FakeTelegramHandler();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(connection));
        services.AddScoped<UserService>();
        services.AddScoped<BookingService>();
        services.AddScoped<AnnouncementService>();
        services.AddSingleton<AnnouncementImageStore>(_ =>
            new AnnouncementImageStore(new ConfigurationBuilder().Build(), NullLogger<AnnouncementImageStore>.Instance));
        services.AddSingleton<ITelegramBotClient>(_ =>
            new TelegramBotClient("123456:TESTTOKEN", new HttpClient(fakeHttp)));
        services.AddSingleton<AnnouncementBotHandler>();
        services.AddSingleton<TelegramUpdateHandler>();
        services.AddScoped<TelegramNotificationService>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();

        await using var provider = services.BuildServiceProvider();
        using (var initScope = provider.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
            var admin = new Models.User { Id = 1, Login = "admin", Name = "Admin", Role = UserRole.Admin, TelegramChatId = 777 };
            var model = new EqModel { Id = 1, Name = "Camera" };
            var item = new EqItem { Id = 1, EqModel = model, InventoryNumber = "CAM-1", Operable = true };
            var booking = new Booking
            {
                Id = 1, User = admin, Reason = "Shoot", Status = BookingStatus.Pending, Revision = 1,
                StartTime = DateTime.UtcNow.AddDays(2), EndTime = DateTime.UtcNow.AddDays(3),
                BookingItems = [new BookingItem { EqItem = item }]
            };
            db.Users.Add(admin);
            db.Bookings.Add(booking);
            await db.SaveChangesAsync();
        }

        var bot = provider.GetRequiredService<ITelegramBotClient>();
        var handler = provider.GetRequiredService<TelegramUpdateHandler>();

        // 1. Trigger pending comment via booking:approve callback
        await handler.HandleUpdateAsync(bot, new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "cb1",
                Data = "booking:approve:1:1",
                ChatInstance = "priv",
                From = new Telegram.Bot.Types.User { Id = 777, FirstName = "Admin" },
                Message = new Message
                {
                    Id = 10,
                    Chat = new Chat { Id = 777, Type = ChatType.Private }
                }
            }
        }, default);

        fakeHttp.Requests.Clear();

        // 2. Press menu button "ℹ️ Помощь" — should clear pending comment and execute HelpCommand
        await handler.HandleUpdateAsync(bot, new Update
        {
            Message = new Message
            {
                Id = 11,
                Text = "ℹ️ Помощь",
                From = new Telegram.Bot.Types.User { Id = 777, FirstName = "Admin" },
                Chat = new Chat { Id = 777, Type = ChatType.Private }
            }
        }, default);

        var helpReply = Assert.Single(fakeHttp.Requests, r => r.Method == "sendMessage");
        Assert.DoesNotContain("Ответьте на сообщение с запросом комментария", helpReply.Body);

        // 3. Start announcement draft, then press "ℹ️ Помощь" — should cancel draft and run HelpCommand
        await handler.HandleUpdateAsync(bot, new Update
        {
            Message = new Message
            {
                Id = 12,
                Text = "/announce",
                From = new Telegram.Bot.Types.User { Id = 777, FirstName = "Admin" },
                Chat = new Chat { Id = 777, Type = ChatType.Private }
            }
        }, default);

        fakeHttp.Requests.Clear();

        await handler.HandleUpdateAsync(bot, new Update
        {
            Message = new Message
            {
                Id = 13,
                Text = "ℹ️ Помощь",
                From = new Telegram.Bot.Types.User { Id = 777, FirstName = "Admin" },
                Chat = new Chat { Id = 777, Type = ChatType.Private }
            }
        }, default);

        var helpAfterAnnounce = Assert.Single(fakeHttp.Requests, r => r.Method == "sendMessage");
        Assert.DoesNotContain("Отправьте заголовок и текст ответом", helpAfterAnnounce.Body);
    }

    [Fact]
    public async Task AnnouncementDeliveryCachesPhotoFileIdAndStopsAtMaxAttempts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);

        var photoDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gutv-stage4-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AnnouncementPhotoStorage:Path"] = photoDir })
            .Build();
        var imageStore = new AnnouncementImageStore(config, NullLogger<AnnouncementImageStore>.Instance);

        try
        {
            string base64Photo;
            using (var img = new Image<Rgba32>(100, 100))
            using (var ms = new MemoryStream())
            {
                await img.SaveAsPngAsync(ms);
                base64Photo = Convert.ToBase64String(ms.ToArray());
            }
            var savedPhotoUrl = await imageStore.SaveAsync(base64Photo, default);

            var fakeHttp = new FakeTelegramHandler();
            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(connection));
            services.AddSingleton(imageStore);
            var bot = new TelegramBotClient("123456:TESTTOKEN", new HttpClient(fakeHttp));
            await using var provider = services.BuildServiceProvider();

            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.Users.AddRange(
                    new Models.User { Id = 1, Login = "u1", Name = "U1", Role = UserRole.User, TelegramChatId = 1001 },
                    new Models.User { Id = 2, Login = "u2", Name = "U2", Role = UserRole.User, TelegramChatId = 1002 },
                    new Models.User { Id = 3, Login = "u3", Name = "U3", Role = UserRole.User, TelegramChatId = 1003 });
                var ann = new Announcement
                {
                    Id = 1, Title = "News", Body = "Body text", AuthorId = 1, AuthorName = "Admin",
                    PhotoUrl = savedPhotoUrl, CreatedAt = DateTime.UtcNow, RequestId = Guid.NewGuid()
                };
                db.Announcements.Add(ann);
                db.AnnouncementDeliveries.AddRange(
                    new AnnouncementDelivery { AnnouncementId = 1, ChatId = 1001, NextAttemptAt = DateTime.UtcNow.AddSeconds(-10) },
                    new AnnouncementDelivery { AnnouncementId = 1, ChatId = 1002, NextAttemptAt = DateTime.UtcNow.AddSeconds(-5) },
                    new AnnouncementDelivery { AnnouncementId = 1, ChatId = 1003, Attempts = AnnouncementDeliveryWorker.MaxAttempts - 1, NextAttemptAt = DateTime.UtcNow.AddSeconds(-1) });
                await db.SaveChangesAsync();
            }

            var worker = new AnnouncementDeliveryWorker(
                provider.GetRequiredService<IServiceScopeFactory>(),
                bot,
                NullLogger<AnnouncementDeliveryWorker>.Instance);

            // First recipient uploads multipart photo and caches returned file_id
            await worker.DeliverNextAsync(default);
            // Second recipient reuses cached file_id (no multipart upload!)
            await worker.DeliverNextAsync(default);

            var photoCalls = fakeHttp.Requests.Where(r => r.Method == "sendPhoto").ToList();
            Assert.Equal(2, photoCalls.Count);
            Assert.True(photoCalls[0].IsMultipart, "First photo send should upload stream bytes");
            Assert.False(photoCalls[1].IsMultipart, "Second photo send should reuse cached file_id");
            Assert.Contains("cached-file-id-123", photoCalls[1].Body);

            // Third recipient fails on its final attempt (attempt 10/10) -> marked Failed = true
            fakeHttp.FailNextWithServerError = true;
            await worker.DeliverNextAsync(default);

            using (var checkScope = provider.CreateScope())
            {
                var db = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var d3 = await db.AnnouncementDeliveries.SingleAsync(d => d.AnnouncementId == 1 && d.ChatId == 1003);
                Assert.True(d3.Failed);
                Assert.Equal(AnnouncementDeliveryWorker.MaxAttempts, d3.Attempts);
            }
        }
        finally
        {
            if (Directory.Exists(photoDir)) Directory.Delete(photoDir, recursive: true);
        }
    }

    private sealed class QueryAndLockInterceptor : DbCommandInterceptor
    {
        public List<int> ModelLockIds { get; } = [];
        public int SelectCount { get; private set; }

        public void Reset()
        {
            ModelLockIds.Clear();
            SelectCount = 0;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                if (command.Parameters.Count >= 2 && Convert.ToInt32(command.Parameters[0].Value) == 1)
                    ModelLockIds.Add(Convert.ToInt32(command.Parameters[1].Value));
                return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                SelectCount++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FakeTelegramHandler : HttpMessageHandler
    {
        public sealed record RecordedRequest(string Method, string Body, bool IsMultipart);
        public List<RecordedRequest> Requests { get; } = [];
        public bool FailNextWithServerError { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = request.RequestUri!.AbsolutePath.Split('/').Last();
            var isMultipart = request.Content is MultipartFormDataContent;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new RecordedRequest(method, body, isMultipart));

            if (FailNextWithServerError)
            {
                FailNextWithServerError = false;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { ok = false, error_code = 500, description = "Internal Telegram Error" }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            object resultPayload = method switch
            {
                "answerCallbackQuery" => true,
                "sendPhoto" => new
                {
                    message_id = 100 + Requests.Count,
                    date = 1700000000,
                    chat = new { id = 1001, type = "private" },
                    photo = new[]
                    {
                        new { file_id = "cached-file-id-123", file_unique_id = "u123", width = 100, height = 100 }
                    }
                },
                _ => new
                {
                    message_id = 100 + Requests.Count,
                    date = 1700000000,
                    chat = new { id = 777, type = "private" },
                    text = "ok"
                }
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { ok = true, result = resultPayload }),
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
}
