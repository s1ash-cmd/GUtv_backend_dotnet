using System.Net;
using System.Text;
using System.Text.Json;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using GUtv_backend_dotnet.Services.Telegram;
using HotChocolate;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace GUtv_backend_dotnet.Tests;

public class ReviewFixesRegressionTests
{
    private static readonly DateTime Start = new(2030, 5, 10, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task StaleCartDraftCannotOverwriteApprovedBookingEvenWithFreshExpectedRevision()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);
        connection.CreateFunction("pg_advisory_xact_lock", (int _, int __) => 0);

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Users.AddRange(
            new Models.User { Id = 1, Login = "owner", Name = "Owner", Role = UserRole.User },
            new Models.User { Id = 2, Login = "admin", Name = "Admin", Role = UserRole.Admin });
        db.EqModels.Add(new EqModel { Id = 1, Name = "Camera", Access = EqAccess.User });
        db.EqItems.Add(new EqItem { Id = 10, EqModelId = 1, InventoryNumber = "CAM-10", Operable = true });
        await db.SaveChangesAsync();

        var notifications = new TelegramNotificationService(
            new TelegramBotClient("123456:TESTTOKEN", new HttpClient(new FakeTelegramHandler())),
            db,
            NullLogger<TelegramNotificationService>.Instance);
        var bookings = new BookingService(db, notifications);
        var carts = new CartService(db, bookings);

        // Booking created at revision 1
        var booking = await bookings.CreateBookingAsync(
            new CreateBookingInput("Initial", Start, Start.AddHours(2), null, [new CreateBookingEquipmentInput(1, 1, [10])]),
            userId: 1);
        Assert.Equal(1, booking.Revision);

        // User opens booking for edit (cart stores EditingBookingRevision = 1)
        var editCart = await carts.PrepareBookingEditAsync(userId: 1, booking.Id, isAdmin: false);
        Assert.Equal(1, editCart.EditingBookingRevision);

        // Admin approves booking -> revision becomes 2 with AdminComment
        var approved = await bookings.ApproveBookingAsync(booking.Id, expectedRevision: 1, actorUserId: 2, adminComment: "Approved!");
        Assert.Equal(BookingStatus.Approved, approved.Status);
        Assert.Equal(2, approved.Revision);

        // Even if a client sends expectedRevision=2 for the rev-1 draft, CartService MUST reject it
        var err = await Assert.ThrowsAsync<GraphQLException>(() =>
            carts.UpdateBookingFromCartAsync(userId: 1, booking.Id, isAdmin: false, expectedRevision: 2));
        Assert.Contains(err.Errors, e => e.Code == CartService.BookingChangedCode);

        // Booking remains Approved rev 2 with AdminComment intact
        var persisted = await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id);
        Assert.Equal(BookingStatus.Approved, persisted.Status);
        Assert.Equal(2, persisted.Revision);
        Assert.Equal("Approved!", persisted.AdminComment);

        // PrepareBookingEdit without replaceCart must ask for confirmation instead of returning stale rev 1 draft
        var replaceErr = await Assert.ThrowsAsync<GraphQLException>(() =>
            carts.PrepareBookingEditAsync(userId: 1, booking.Id, isAdmin: false, replaceCart: false));
        Assert.Contains(replaceErr.Errors, e => e.Code == CartService.ReplaceRequiredCode);

        // With replaceCart: true, cart reloads the fresh rev 2 booking
        var reloaded = await carts.PrepareBookingEditAsync(userId: 1, booking.Id, isAdmin: false, replaceCart: true);
        Assert.Equal(2, reloaded.EditingBookingRevision);

        // A stale tab holding rev 1 cannot overwrite the shared cart now at rev 2
        var staleWriteErr = await Assert.ThrowsAsync<GraphQLException>(() =>
            carts.SetCartDetailsAsync(
                userId: 1,
                new UpdateCartDetailsInput(Reason: "Stale tab"),
                expectedEditingBookingId: booking.Id,
                expectedEditingRevision: 1));
        Assert.Contains(staleWriteErr.Errors, e => e.Code == CartService.BookingChangedCode);
    }

    [Fact]
    public async Task LegacyCartDraftWithNullEditingRevisionIsRejectedWithoutOverwritingBooking()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);
        connection.CreateFunction("pg_advisory_xact_lock", (int _, int __) => 0);

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Users.Add(new Models.User { Id = 1, Login = "owner", Name = "Owner", Role = UserRole.User });
        db.EqModels.Add(new EqModel { Id = 1, Name = "Camera", Access = EqAccess.User });
        db.EqItems.Add(new EqItem { Id = 10, EqModelId = 1, InventoryNumber = "CAM-10", Operable = true });
        await db.SaveChangesAsync();

        var notifications = new TelegramNotificationService(
            new TelegramBotClient("123456:TESTTOKEN", new HttpClient(new FakeTelegramHandler())),
            db,
            NullLogger<TelegramNotificationService>.Instance);
        var bookings = new BookingService(db, notifications);
        var carts = new CartService(db, bookings);

        var booking = await bookings.CreateBookingAsync(
            new CreateBookingInput("Original", Start, Start.AddHours(2), null, [new CreateBookingEquipmentInput(1, 1, [10])]),
            userId: 1);
        await carts.PrepareBookingEditAsync(1, booking.Id, isAdmin: false);

        // Simulate legacy pre-migration draft where EditingBookingRevision is NULL
        await db.Carts.ExecuteUpdateAsync(s => s.SetProperty(c => c.EditingBookingRevision, (int?)null));

        // Both null and explicit expectedRevision MUST be rejected with BOOKING_CHANGED
        var errNull = await Assert.ThrowsAsync<GraphQLException>(() =>
            carts.UpdateBookingFromCartAsync(1, booking.Id, isAdmin: false, expectedRevision: null));
        Assert.Contains(errNull.Errors, e => e.Code == CartService.BookingChangedCode);

        var errExplicit = await Assert.ThrowsAsync<GraphQLException>(() =>
            carts.UpdateBookingFromCartAsync(1, booking.Id, isAdmin: false, expectedRevision: booking.Revision));
        Assert.Contains(errExplicit.Errors, e => e.Code == CartService.BookingChangedCode);

        // Draft contents are preserved until user explicitly confirms replacement
        var cart = await carts.GetOrCreateCartAsync(1);
        Assert.Single(cart.Items);
        Assert.Equal(booking.Id, cart.EditingBookingId);
    }

    [Fact]
    public async Task SplitPhotoAnnouncementDoesNotDuplicatePhotoAcrossWorkerRestart()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);

        var photoDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gutv-split-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AnnouncementPhotoStorage:Path"] = photoDir })
            .Build();
        var imageStore = new AnnouncementImageStore(config, NullLogger<AnnouncementImageStore>.Instance);

        try
        {
            string base64Photo;
            using (var img = new Image<Rgba32>(80, 80))
            using (var ms = new MemoryStream())
            {
                await img.SaveAsPngAsync(ms);
                base64Photo = Convert.ToBase64String(ms.ToArray());
            }
            var savedPhotoUrl = await imageStore.SaveAsync(base64Photo, default);

            var fakeHttp = new FakeTelegramHandler { FailSendMessageOnce = true };
            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(connection));
            services.AddSingleton(imageStore);
            var bot = new TelegramBotClient("123456:TESTTOKEN", new HttpClient(fakeHttp));
            await using var provider = services.BuildServiceProvider();

            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.Users.Add(new Models.User { Id = 1, Login = "u1", Name = "U1", Role = UserRole.User, TelegramChatId = 555 });
                db.Announcements.Add(new Announcement
                {
                    Id = 1,
                    Title = "Long News",
                    Body = new string('A', 1200), // > 1024 chars -> split sendPhoto + sendMessage
                    AuthorId = 1,
                    AuthorName = "Admin",
                    PhotoUrl = savedPhotoUrl,
                    CreatedAt = DateTime.UtcNow,
                    RequestId = Guid.NewGuid()
                });
                db.AnnouncementDeliveries.Add(new AnnouncementDelivery
                {
                    AnnouncementId = 1,
                    ChatId = 555,
                    NextAttemptAt = DateTime.UtcNow.AddSeconds(-10)
                });
                await db.SaveChangesAsync();
            }

            // First worker instance: sendPhoto succeeds, sendMessage fails
            var worker1 = new AnnouncementDeliveryWorker(
                provider.GetRequiredService<IServiceScopeFactory>(),
                bot,
                NullLogger<AnnouncementDeliveryWorker>.Instance);
            await worker1.DeliverNextAsync(default);

            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var delivery = await db.AnnouncementDeliveries.SingleAsync();
                Assert.True(delivery.PhotoSent);
                Assert.Null(delivery.SentAt);
                // Make it immediately due again for the restarted worker
                delivery.NextAttemptAt = DateTime.UtcNow.AddSeconds(-1);
                await db.SaveChangesAsync();
            }

            // Brand-new worker instance (simulates process restart: empty in-memory state!)
            var worker2 = new AnnouncementDeliveryWorker(
                provider.GetRequiredService<IServiceScopeFactory>(),
                bot,
                NullLogger<AnnouncementDeliveryWorker>.Instance);
            await worker2.DeliverNextAsync(default);

            // Photo must have been sent ONLY ONCE total; text was attempted twice (fail + success)
            Assert.Single(fakeHttp.Requests, r => r == "sendPhoto");
            Assert.Equal(2, fakeHttp.Requests.Count(r => r == "sendMessage"));

            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var delivery = await db.AnnouncementDeliveries.SingleAsync();
                Assert.NotNull(delivery.SentAt);
                Assert.False(delivery.Failed);
            }
        }
        finally
        {
            if (Directory.Exists(photoDir)) Directory.Delete(photoDir, recursive: true);
        }
    }

    [Fact]
    public async Task AnnouncementBotHandlerKeepsDraftIfCallbackAckFailsAndPublishes()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);
        connection.CreateFunction("pg_advisory_xact_lock", (int _, int __) => 0);

        var fakeHttp = new FakeTelegramHandler { FailAnswerCallbackOnce = true };
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(connection));
        services.AddScoped<UserService>();
        services.AddScoped<AnnouncementService>();
        services.AddSingleton<AnnouncementImageStore>(_ =>
            new AnnouncementImageStore(new ConfigurationBuilder().Build(), NullLogger<AnnouncementImageStore>.Instance));
        services.AddSingleton<AnnouncementBotHandler>();
        services.AddLogging();

        await using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new Models.User { Id = 1, Login = "admin", Name = "Admin", Role = UserRole.Admin, TelegramChatId = 777 });
            await db.SaveChangesAsync();
        }

        var bot = new TelegramBotClient("123456:TESTTOKEN", new HttpClient(fakeHttp));
        var handler = provider.GetRequiredService<AnnouncementBotHandler>();

        // 1. Start draft
        await handler.HandleMessageAsync(bot, new Message
        {
            Id = 1, Text = "/announce",
            From = new Telegram.Bot.Types.User { Id = 777, FirstName = "Admin" },
            Chat = new Chat { Id = 777, Type = ChatType.Private }
        }, default);

        // 2. Reply to prompt with title + body
        await handler.HandleMessageAsync(bot, new Message
        {
            Id = 2, Text = "Header\nBody content",
            ReplyToMessage = new Message { Id = 101 },
            From = new Telegram.Bot.Types.User { Id = 777, FirstName = "Admin" },
            Chat = new Chat { Id = 777, Type = ChatType.Private }
        }, default);

        Assert.NotNull(fakeHttp.LastPublishCallbackData);

        // 3. Click publish while answerCallbackQuery returns 500 -> must STILL publish cleanly!
        await handler.HandleCallbackAsync(bot, new CallbackQuery
        {
            Id = "cb1",
            Data = fakeHttp.LastPublishCallbackData,
            ChatInstance = "priv",
            From = new Telegram.Bot.Types.User { Id = 777, FirstName = "Admin" },
            Message = new Message { Id = 102, Chat = new Chat { Id = 777, Type = ChatType.Private } }
        }, default);

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var published = Assert.Single(await db.Announcements.ToListAsync());
            Assert.Equal("Header", published.Title);
        }
    }

    [Fact]
    public async Task EquipmentSummariesOmitPhotosAndToggleItemLocksSafely()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("btrim", (string v) => v.Trim(), isDeterministic: true);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var model = new EqModel
        {
            Id = 1,
            Name = "Sony FX3",
            Photos = [new EqPhoto { Url = "/equipment-photos/a.webp", Order = 0 }],
            EqItems = [new EqItem { Id = 10, InventoryNumber = "CAM-10", Operable = true }]
        };
        db.EqModels.Add(model);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var equipment = new EquipmentService(db);
        var summaries = await equipment.GetAllModelSummariesAsync();
        var summary = Assert.Single(summaries);
        Assert.Empty(summary.Photos);

        var toggled = await equipment.ToggleItemAvailabilityAsync(10);
        Assert.False(toggled.Operable);
    }

    private sealed class FakeTelegramHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public bool FailSendMessageOnce { get; set; }
        public bool FailAnswerCallbackOnce { get; set; }
        public string? LastPublishCallbackData { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = request.RequestUri!.AbsolutePath.Split('/').Last();
            Requests.Add(method);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);

            if (method == "sendMessage" && body.Contains("announce:publish:"))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("reply_markup", out var markup) &&
                    markup.TryGetProperty("inline_keyboard", out var kb))
                {
                    LastPublishCallbackData = kb[0][0].GetProperty("callback_data").GetString();
                }
            }

            if (method == "sendMessage" && FailSendMessageOnce)
            {
                FailSendMessageOnce = false;
                return ErrorResponse();
            }

            if (method == "answerCallbackQuery" && FailAnswerCallbackOnce)
            {
                FailAnswerCallbackOnce = false;
                return ErrorResponse();
            }

            object payload = method switch
            {
                "answerCallbackQuery" => true,
                "editMessageReplyMarkup" => true,
                "sendPhoto" => new
                {
                    message_id = 100 + Requests.Count,
                    date = 1700000000,
                    chat = new { id = 555, type = "private" },
                    photo = new[] { new { file_id = "fid-1", file_unique_id = "u-1", width = 80, height = 80 } }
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
                    JsonSerializer.Serialize(new { ok = true, result = payload }),
                    Encoding.UTF8,
                    "application/json")
            };
        }

        private static HttpResponseMessage ErrorResponse() =>
            new(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { ok = false, error_code = 500, description = "Transient error" }),
                    Encoding.UTF8,
                    "application/json")
            };
    }
}
