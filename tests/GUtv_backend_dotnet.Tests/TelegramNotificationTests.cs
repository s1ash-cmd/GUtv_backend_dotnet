using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using GUtv_backend_dotnet.Services.Telegram;
using HotChocolate;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using GUtv_backend_dotnet.Services.Telegram.Commands;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Telegram.Bot;

namespace GUtv_backend_dotnet.Tests;

public class TelegramNotificationTests
{
    private const long OwnerChat = 101;
    private const long AdminChat = 201;
    private const long SecondAdminChat = 301;

    [Fact]
    public async Task UnknownLoginCannotNotifyAdminsOrBeApprovedAndSharesTheSameRateLimit()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var provider = fixture.CreateNotificationServices();
        await using var scope = provider.CreateAsyncScope();
        var passwords = scope.ServiceProvider.GetRequiredService<PasswordService>();
        var context = new Microsoft.AspNetCore.Http.HttpContextAccessor();
        using var limiter = new RequestRateLimiter();
        var mutation = new GraphQL.Mutations.UserMutation();
        var ticket = await mutation.RequestPasswordReset("missing", passwords, context, limiter);
        var request = await fixture.Db.PasswordResetRequests.SingleAsync();
        await fixture.Notifications.NotifyAdminsPasswordReset(request.Id, default);
        Assert.Empty(fixture.Handler.Requests);
        Assert.False(await passwords.DecideAsync(request.Id, AdminChat, true));
        Assert.Equal(PasswordResetStatus.Pending, await passwords.StatusAsync(ticket.Token));
        await mutation.RequestPasswordReset("Missing", passwords, context, limiter);
        await mutation.RequestPasswordReset(" missing ", passwords, context, limiter);
        var error = await Assert.ThrowsAsync<GraphQLException>(() =>
            mutation.RequestPasswordReset("MISSING", passwords, context, limiter));
        Assert.True(RequestRateLimiter.IsRateLimited(error));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasswordResetGoesOnlyToActiveAdminsAndTheirFirstDecisionWins(bool approve)
    {
        await using var fixture = await Fixture.CreateAsync(ownerChat: null);
        var db = fixture.Db;
        var second = await db.Users.FindAsync(3);
        second!.Banned = true;
        await db.SaveChangesAsync();
        await using var provider = fixture.CreateNotificationServices();
        await using var scope = provider.CreateAsyncScope();
        var passwords = scope.ServiceProvider.GetRequiredService<PasswordService>();
        var ticket = await passwords.RequestAsync("owner");
        var request = await db.PasswordResetRequests.AsNoTracking().SingleAsync();
        await fixture.Notifications.NotifyAdminsPasswordReset(request.Id, default);
        var sent = Assert.Single(fixture.Handler.Requests);
        Assert.Equal(AdminChat, sent.ChatId);
        Assert.Contains(ticket.Reference, sent.Text);
        Assert.Contains("owner", sent.Text);
        Assert.DoesNotContain(ticket.Token, sent.Payload.ToString());
        var buttons = sent.Payload.GetProperty("reply_markup").GetProperty("inline_keyboard")[0];
        var callback = buttons[approve ? 0 : 1].GetProperty("callback_data").GetString();
        Assert.False(await passwords.DecideAsync(request.Id, SecondAdminChat, true));
        Assert.False(await passwords.DecideAsync(request.Id, OwnerChat, true));
        var handler = provider.GetRequiredService<TelegramUpdateHandler>();
        await handler.HandleUpdateAsync(provider.GetRequiredService<ITelegramBotClient>(), new Telegram.Bot.Types.Update
        {
            CallbackQuery = new Telegram.Bot.Types.CallbackQuery
            {
                Id = "callback", Data = callback, ChatInstance = "private",
                From = new Telegram.Bot.Types.User { Id = AdminChat, FirstName = "Admin" },
                Message = new Telegram.Bot.Types.Message
                {
                    Id = 1, Text = sent.Text,
                    Chat = new Telegram.Bot.Types.Chat { Id = AdminChat, Type = Telegram.Bot.Types.Enums.ChatType.Private }
                }
            }
        }, default);
        Assert.Equal(approve ? PasswordResetStatus.Approved : PasswordResetStatus.Rejected,
            await passwords.StatusAsync(ticket.Token));
        second.Banned = false;
        await db.SaveChangesAsync();
        Assert.False(await passwords.DecideAsync(request.Id, SecondAdminChat, !approve));
        Assert.Equal(PasswordResetStatus.Expired, await passwords.StatusAsync(ticket.Reference));
        await Assert.ThrowsAsync<GraphQLException>(() => passwords.ResetAsync(ticket.Token, "short"));
        if (!approve)
            await Assert.ThrowsAsync<GraphQLException>(() => passwords.ResetAsync(ticket.Token, "new-password"));
        await db.PasswordResetRequests.ExecuteUpdateAsync(s => s.SetProperty(r => r.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        Assert.Equal(PasswordResetStatus.Expired, await passwords.StatusAsync(ticket.Token));
        await Assert.ThrowsAsync<GraphQLException>(() => passwords.ResetAsync(ticket.Token, "new-password"));
    }

    [Theory]
    [InlineData(UserRole.User)]
    [InlineData(UserRole.Admin)]
    public async Task CreatedConfirmationReachesLinkedOwnerRegardlessOfRole(UserRole ownerRole)
    {
        await using var fixture = await Fixture.CreateAsync(ownerRole: ownerRole);

        await fixture.Notifications.NotifyUserBookingCreated(await fixture.Db.Bookings.SingleAsync());

        var sent = Assert.Single(fixture.Handler.Requests);
        Assert.Equal(OwnerChat, sent.ChatId);
        Assert.Contains("Ваша заявка создана.", sent.Text);
        Assert.Contains("Бронирование #1", sent.Text);
        Assert.Contains("Camera", sent.Text);
        Assert.Contains("CAM-1", sent.Text);
        Assert.Contains("МСК", sent.Text);
        Assert.False(sent.HasParseMode);
        Assert.False(sent.Payload.TryGetProperty("reply_markup", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-101L)]
    public async Task OwnerWithoutPrivateChatReceivesNoCreatedOrUpdatedConfirmation(long? chatId)
    {
        await using var fixture = await Fixture.CreateAsync(ownerChat: chatId);
        var booking = await fixture.Db.Bookings.SingleAsync();

        await fixture.Notifications.NotifyUserBookingCreated(booking);
        await fixture.Notifications.NotifyUserBookingUpdated(booking, 1);

        Assert.Empty(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task UpdatedConfirmationGoesToOwnerAndIdentifiesAdministratorChanges(int actorId, bool byAdmin)
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.Notifications.NotifyUserBookingUpdated(await fixture.Db.Bookings.SingleAsync(), actorId);

        var sent = Assert.Single(fixture.Handler.Requests);
        Assert.Equal(OwnerChat, sent.ChatId);
        Assert.Contains("Ваша заявка изменена.", sent.Text);
        Assert.Equal(byAdmin, sent.Text.Contains("Изменения внесены администратором.", StringComparison.Ordinal));
        Assert.False(sent.HasParseMode);
    }

    [Fact]
    public async Task OwnerConfirmationKeepsMarkupLiteralAndBoundsLongUnicodeFields()
    {
        await using var fixture = await Fixture.CreateAsync();
        var booking = await fixture.Db.Bookings.SingleAsync();
        booking.Reason = "<b>literal & reason</b> " + string.Concat(Enumerable.Repeat("😀", 3000));
        booking.Comment = "<script>literal & comment</script> " + string.Concat(Enumerable.Repeat("🚀", 1000));
        var model = await fixture.Db.EqModels.SingleAsync();
        model.Name = "Camera <&> " + string.Concat(Enumerable.Repeat("📷", 100));
        var item = await fixture.Db.EqItems.SingleAsync();
        item.InventoryNumber = "CAM<&>" + string.Concat(Enumerable.Repeat("🧰", 50));
        for (var id = 2; id <= 15; id++)
        {
            var extraItem = new EqItem
            {
                Id = id, EqModelId = model.Id, InventoryNumber = "Extra" + id, Operable = true
            };
            fixture.Db.BookingItems.Add(new BookingItem
            {
                BookingId = booking.Id, EqItem = extraItem,
                StartDate = booking.StartTime, EndDate = booking.EndTime
            });
        }
        await fixture.Db.SaveChangesAsync();

        await fixture.Notifications.NotifyUserBookingCreated(booking);

        var sent = Assert.Single(fixture.Handler.Requests);
        Assert.False(sent.HasParseMode);
        Assert.Contains("<b>literal & reason</b>", sent.Text);
        Assert.Contains("<script>literal & comment</script>", sent.Text);
        Assert.Contains("Camera <&>", sent.Text);
        Assert.DoesNotContain("&lt;", sent.Text);
        Assert.InRange(sent.Text.Length, 1, 4000);
        Assert.DoesNotContain("Extra15", sent.Text);
        AssertValidUtf16(sent.Text);
    }

    [Fact]
    public async Task BlockedOwnerDoesNotMakeNotificationThrow()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.BlockedChats.Add(OwnerChat);

        await fixture.Notifications.NotifyUserBookingCreated(await fixture.Db.Bookings.SingleAsync());

        var attempted = Assert.Single(fixture.Handler.Requests);
        Assert.Equal(OwnerChat, attempted.ChatId);
        Assert.False(attempted.Succeeded);
        Assert.Equal(BookingStatus.Pending, (await fixture.Db.Bookings.SingleAsync()).Status);
    }

    [Fact]
    public async Task StatusNotificationPreservesHtmlStatusTransitionAndAdminComment()
    {
        await using var fixture = await Fixture.CreateAsync();
        var booking = await fixture.Db.Bookings.SingleAsync();
        booking.Status = BookingStatus.Approved;
        booking.AdminComment = "Approved <carefully> & checked";
        await fixture.Db.SaveChangesAsync();

        await fixture.Notifications.NotifyUserBookingStatusChanged(booking, BookingStatus.Pending);

        var sent = Assert.Single(fixture.Handler.Requests);
        Assert.Equal(OwnerChat, sent.ChatId);
        Assert.Equal("Html", sent.Payload.GetProperty("parse_mode").GetString());
        Assert.Contains("<s>Ожидает</s> → <b>Одобрено</b>", sent.Text);
        Assert.Contains("Approved &lt;carefully&gt; &amp; checked", sent.Text);
        Assert.DoesNotContain("Ваша заявка создана", sent.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeAdminNotificationKeepsDecisionButtonsAndValidBoundedHtml(bool isUpdated)
    {
        await using var fixture = await Fixture.CreateAsync();
        var booking = await PrepareLargeBookingAsync(fixture);

        if (isUpdated) await fixture.Notifications.NotifyAdminsBookingUpdated(booking);
        else await fixture.Notifications.NotifyAdminsNewBooking(booking);

        Assert.Equal(2, fixture.Handler.Requests.Count);
        foreach (var sent in fixture.Handler.Requests)
        {
            var plainText = AssertBoundedHtml(sent);
            Assert.Contains("Бронирование #1", plainText);
            Assert.Contains("Owner <&>", plainText);
            Assert.Contains("Reason <&>", plainText);
            Assert.Contains("Comment <&>", plainText);
            Assert.Contains("Warning <&>", plainText);
            Assert.Contains("Camera <&>", plainText);
            Assert.Contains("… и ещё 140 экземпляров.", plainText);
            Assert.Contains("Статус: Ожидает", plainText);
            Assert.Contains(isUpdated ? "Заявка изменена" : "Новая заявка", plainText);
            var callbacks = sent.Payload.GetProperty("reply_markup").GetProperty("inline_keyboard")[0];
            Assert.StartsWith("booking:approve:1", callbacks[0].GetProperty("callback_data").GetString());
            Assert.StartsWith("booking:reject:1", callbacks[1].GetProperty("callback_data").GetString());
        }
    }

    [Fact]
    public async Task LargeStatusNotificationKeepsTransitionCommentAndValidBoundedHtml()
    {
        await using var fixture = await Fixture.CreateAsync();
        var booking = await PrepareLargeBookingAsync(fixture);
        booking.Status = BookingStatus.Approved;
        booking.AdminComment = "Admin comment <&> " + string.Concat(Enumerable.Repeat("😀<&>", 3000));
        await fixture.Db.SaveChangesAsync();

        await fixture.Notifications.NotifyUserBookingStatusChanged(booking, BookingStatus.Pending);

        var sent = Assert.Single(fixture.Handler.Requests);
        var plainText = AssertBoundedHtml(sent);
        Assert.Equal(OwnerChat, sent.ChatId);
        Assert.Contains("<s>Ожидает</s> → <b>Одобрено</b>", sent.Text);
        Assert.Contains("Reason <&>", plainText);
        Assert.Contains("Admin comment <&>", plainText);
        Assert.Contains("Camera <&>", plainText);
        Assert.Contains("… и ещё 140 экземпляров.", plainText);
    }

    private static string AssertBoundedHtml(SentRequest sent)
    {
        Assert.True(sent.Succeeded);
        Assert.Equal("Html", sent.Payload.GetProperty("parse_mode").GetString());
        Assert.InRange(sent.Text.Length, 1, 4096);
        AssertValidUtf16(sent.Text);
        // Parsing also rejects a cut entity, unmatched formatting tag, or unescaped user markup.
        var document = XDocument.Parse("<message>" + sent.Text + "</message>");
        var plainText = document.Root!.Value;
        AssertValidUtf16(plainText);
        Assert.All(document.Root.Descendants(), node => Assert.Contains(node.Name.LocalName, new[] { "b", "s" }));
        return plainText;
    }

    private static async Task<Booking> PrepareLargeBookingAsync(Fixture fixture)
    {
        var booking = await fixture.Db.Bookings.SingleAsync();
        var longUnicode = string.Concat(Enumerable.Repeat("😀<&>", 3000));
        booking.Reason = "Reason <&> " + longUnicode;
        booking.Comment = "Comment <&> " + longUnicode;
        var longEquipmentField = string.Concat(Enumerable.Repeat("😀<&>", 100));
        booking.WarningsJson = JsonSerializer.Serialize(Enumerable.Range(1, 20)
            .ToDictionary(index => "warning" + index, index => "Warning <&> " + longEquipmentField));
        var owner = await fixture.Db.Users.SingleAsync(user => user.Id == 1);
        owner.Name = "Owner <&> " + longUnicode;
        owner.TelegramUsername = "owner" + longUnicode;
        var model = await fixture.Db.EqModels.SingleAsync();
        model.Name = "Camera <&> " + longEquipmentField;
        var originalItem = await fixture.Db.EqItems.SingleAsync();
        originalItem.InventoryNumber = "CAM-1<&>" + longEquipmentField;
        for (var id = 2; id <= 150; id++)
            fixture.Db.BookingItems.Add(new BookingItem
            {
                BookingId = booking.Id,
                EqItem = new EqItem
                {
                    Id = id, EqModelId = model.Id, InventoryNumber = "CAM-" + id + longEquipmentField
                },
                StartDate = booking.StartTime, EndDate = booking.EndTime
            });
        await fixture.Db.SaveChangesAsync();
        return booking;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectAndCartCreateNotifyOwnerAndAdminsOnlyAfterCommit(bool fromCart)
    {
        await using var fixture = await Fixture.CreateAsync(seedBooking: false);

        var booking = await CreateBookingAsync(fixture, fromCart);

        Assert.Equal(1, await fixture.Db.Bookings.CountAsync());
        Assert.Equal(booking.Id, (await fixture.Db.Bookings.AsNoTracking().SingleAsync()).Id);
        AssertOwnerAndAdminNotifications(fixture, "Ваша заявка создана.");
        Assert.All(fixture.Handler.Requests, request => Assert.False(request.HadActiveTransaction));
        if (fromCart)
        {
            Assert.Empty(await fixture.Db.CartItems.ToListAsync());
            Assert.Equal("", (await fixture.Db.Carts.SingleAsync()).Reason);
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task DirectAndCartUpdateNotifyOriginalOwnerAfterCommit(bool fromCart, int actorId)
    {
        await using var fixture = await Fixture.CreateAsync();
        Booking booking;
        if (fromCart)
        {
            await fixture.Carts.PrepareBookingEditAsync(actorId, 1, actorId == 2);
            await fixture.Carts.SetCartDetailsAsync(actorId, new UpdateCartDetailsInput("Updated reason"));
            booking = await fixture.Carts.UpdateBookingFromCartAsync(actorId, 1, actorId == 2);
        }
        else
        {
            booking = await fixture.Bookings.UpdateBookingAsync(1, CreateInput("Updated reason"), actorId, actorId == 2);
        }

        Assert.Equal(1, booking.UserId);
        Assert.Equal("Updated reason", (await fixture.Db.Bookings.AsNoTracking().SingleAsync()).Reason);
        AssertOwnerAndAdminNotifications(fixture, "Ваша заявка изменена.");
        var owner = Assert.Single(fixture.Handler.Requests, request => request.ChatId == OwnerChat);
        Assert.Equal(actorId == 2, owner.Text.Contains("Изменения внесены администратором.", StringComparison.Ordinal));
        Assert.All(fixture.Handler.Requests, request => Assert.False(request.HadActiveTransaction));
        if (fromCart) Assert.Empty(await fixture.Db.CartItems.ToListAsync());
    }

    [Fact]
    public async Task FailureForOneAdminDoesNotPreventOtherAdminsOrOwnerConfirmation()
    {
        await using var fixture = await Fixture.CreateAsync(seedBooking: false);
        fixture.Handler.BlockedChats.Add(AdminChat);

        var booking = await fixture.Bookings.CreateBookingAsync(CreateInput(), 1);

        Assert.Equal(BookingStatus.Pending, booking.Status);
        Assert.Equal(3, fixture.Handler.Requests.Count);
        Assert.False(Assert.Single(fixture.Handler.Requests, request => request.ChatId == AdminChat).Succeeded);
        Assert.True(Assert.Single(fixture.Handler.Requests, request => request.ChatId == SecondAdminChat).Succeeded);
        Assert.True(Assert.Single(fixture.Handler.Requests, request => request.ChatId == OwnerChat).Succeeded);
        Assert.Equal(1, await fixture.Db.Bookings.CountAsync());
    }

    [Fact]
    public async Task OwnerDeliveryFailureDoesNotUndoBookingOrAdminNotifications()
    {
        await using var fixture = await Fixture.CreateAsync(seedBooking: false);
        fixture.Handler.BlockedChats.Add(OwnerChat);

        var booking = await fixture.Bookings.CreateBookingAsync(CreateInput(), 1);

        Assert.Equal(BookingStatus.Pending, booking.Status);
        Assert.Equal(1, await fixture.Db.Bookings.CountAsync());
        Assert.Equal(2, fixture.Handler.Requests.Count(request => request.Succeeded));
        Assert.False(Assert.Single(fixture.Handler.Requests, request => request.ChatId == OwnerChat).Succeeded);
    }

    [Fact]
    public async Task AdministratorOwnerGetsBothPersonalConfirmationAndActionableAdminNotification()
    {
        await using var fixture = await Fixture.CreateAsync(seedBooking: false, ownerRole: UserRole.Admin);

        await fixture.Bookings.CreateBookingAsync(CreateInput(), 1);

        Assert.Equal(4, fixture.Handler.Requests.Count);
        var personal = Assert.Single(fixture.Handler.Requests,
            request => request.ChatId == OwnerChat && !request.HasParseMode);
        Assert.Contains("Ваша заявка создана.", personal.Text);
        var admin = Assert.Single(fixture.Handler.Requests,
            request => request.ChatId == OwnerChat && request.HasParseMode);
        Assert.True(admin.Payload.TryGetProperty("reply_markup", out _));
    }

    [Fact]
    public async Task CreatedConfirmationReportsPersistedStatusIfDecisionAlreadyChangedIt()
    {
        await using var fixture = await Fixture.CreateAsync();
        var booking = await fixture.Db.Bookings.SingleAsync();
        booking.Status = BookingStatus.Approved;
        await fixture.Db.SaveChangesAsync();

        await fixture.Notifications.NotifyUserBookingCreated(booking);

        var sent = Assert.Single(fixture.Handler.Requests);
        Assert.Contains("Ваша заявка создана.", sent.Text);
        Assert.Contains("Статус: Одобрено", sent.Text);
        Assert.DoesNotContain("ожидает решения", sent.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitFailureRollsBackSavedCheckoutAndSendsNothing(bool fromCart)
    {
        var failure = new CommitFailureInterceptor();
        await using var fixture = await Fixture.CreateAsync(seedBooking: false, transactionInterceptor: failure);
        if (fromCart) await PrepareCartAsync(fixture);
        failure.Enabled = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => fromCart
            ? fixture.Carts.CreateBookingFromCartAsync(1)
            : fixture.Bookings.CreateBookingAsync(CreateInput(), 1));

        Assert.True(failure.Intercepted);
        Assert.Equal(0, await fixture.Db.Bookings.CountAsync());
        Assert.Equal(0, await fixture.Db.BookingItems.CountAsync());
        Assert.Empty(fixture.Handler.Requests);
        Assert.Null(fixture.Db.Database.CurrentTransaction);
        if (fromCart)
        {
            Assert.Single(await fixture.Db.CartItems.AsNoTracking().ToListAsync());
            Assert.Equal("Created reason", (await fixture.Db.Carts.AsNoTracking().SingleAsync()).Reason);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedDirectAndCartCheckoutDoNotSendNotificationsOrClearCart(bool fromCart)
    {
        await using var fixture = await Fixture.CreateAsync(seedBooking: false);
        if (fromCart)
        {
            await PrepareCartAsync(fixture, quantity: 2);
            await Assert.ThrowsAsync<GraphQLException>(() => fixture.Carts.CreateBookingFromCartAsync(1));
            Assert.Equal(0, (await fixture.Db.CartItems.AsNoTracking().SingleAsync()).Quantity);
            Assert.Equal("Created reason", (await fixture.Db.Carts.AsNoTracking().SingleAsync()).Reason);
        }
        else
        {
            var input = CreateInput() with { Equipment = [new CreateBookingEquipmentInput(1, 2)] };
            await Assert.ThrowsAsync<GraphQLException>(() => fixture.Bookings.CreateBookingAsync(input, 1));
        }

        Assert.Equal(0, await fixture.Db.Bookings.CountAsync());
        Assert.Empty(fixture.Handler.Requests);
        Assert.Null(fixture.Db.Database.CurrentTransaction);
    }

    [Theory]
    [InlineData("approve", "Заявка одобрена")]
    [InlineData("reject", "Заявка отклонена")]
    public async Task DecisionReachesTheOwnerAndTheOtherAdministratorButNotTheOneWhoDecided(string action, string outcome)
    {
        await using var fixture = await Fixture.CreateAsync();

        if (action == "approve") await fixture.Bookings.ApproveBookingAsync(1, 1, 2, "Admin: берите <аккуратно>");
        else await fixture.Bookings.CancelBookingAsync(1, 2, true, 1, "Admin: берите <аккуратно>");

        Assert.Equal(2, fixture.Handler.Requests.Count);
        Assert.Contains("Статус обновлен", Assert.Single(fixture.Handler.Requests, request => request.ChatId == OwnerChat).Text);
        var other = Assert.Single(fixture.Handler.Requests, request => request.ChatId == SecondAdminChat);
        Assert.Equal("Html", other.Payload.GetProperty("parse_mode").GetString());
        Assert.Contains("Бронирование #1", other.Text);
        Assert.Contains(outcome, other.Text);
        Assert.Contains("Решение принял:</b> Admin", other.Text);
        Assert.Contains("берите &lt;аккуратно&gt;", other.Text);
        // The outdated request carried buttons; its follow-up must not offer a decision again.
        Assert.False(other.Payload.TryGetProperty("reply_markup", out _));
        Assert.All(fixture.Handler.Requests, request => Assert.False(request.HadActiveTransaction));
    }

    [Fact]
    public async Task OwnerCancellingAPendingRequestTellsEveryAdministrator()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.Bookings.CancelBookingAsync(1, 1, false, 1);

        Assert.Equal(3, fixture.Handler.Requests.Count);
        foreach (var chat in new[] { AdminChat, SecondAdminChat })
        {
            var admin = Assert.Single(fixture.Handler.Requests, request => request.ChatId == chat);
            Assert.Contains("Заявка отменена заявителем", admin.Text);
            Assert.DoesNotContain("Решение принял", admin.Text);
        }
    }

    [Fact]
    public async Task AdministratorsAreOnlyToldWhenARequestStopsWaitingForADecision()
    {
        await using var fixture = await Fixture.CreateAsync(ownerRole: UserRole.Admin);

        // The owner is an administrator too: they get the status message, not a second notice.
        var approved = await fixture.Bookings.ApproveBookingAsync(1, 1, 2);
        Assert.Equal(new[] { OwnerChat, SecondAdminChat }, fixture.Handler.Requests.Select(request => request.ChatId).Order());

        // Completing an approved booking leaves no stale buttons behind, so only the owner hears of it.
        fixture.Handler.Requests.Clear();
        await fixture.Bookings.CompleteBookingAsync(1, approved.Revision, 2);
        Assert.Equal(OwnerChat, Assert.Single(fixture.Handler.Requests).ChatId);
    }

    [Fact]
    public async Task FeedbackNotifiesLinkedAdministratorsOnceAfterCommit()
    {
        await using var fixture = await Fixture.CreateAsync(seedBooking: false);
        fixture.Db.Users.AddRange(
            new User { Login = "blocked-admin", Role = UserRole.Admin, Banned = true, TelegramChatId = 401 },
            new User { Login = "unlinked-admin", Role = UserRole.Admin });
        await fixture.Db.SaveChangesAsync();
        fixture.Handler.BlockedChats.Add(AdminChat);

        await using var provider = fixture.CreateNotificationServices();
        using var queue = new TelegramNotificationQueue(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TelegramNotificationQueue>.Instance);
        using var rateLimiter = new RequestRateLimiter();
        var feedback = new FeedbackService(fixture.Db, new FeedbackPhotoEncoder(), rateLimiter, queue);
        var key = Guid.NewGuid();
        var created = await feedback.CreateAsync(1, key, FeedbackKind.Suggestion, "Private subject",
            "Private description of the suggestion", 0, CancellationToken.None);
        var retried = await feedback.CreateAsync(1, key, FeedbackKind.Suggestion, "Private subject",
            "Private description of the suggestion", 0, CancellationToken.None);
        Assert.Equal(created.Id, retried.Id);
        Assert.Empty(fixture.Handler.Requests);

        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue((_, _) => { drained.SetResult(); return Task.CompletedTask; });
        await queue.StartAsync(CancellationToken.None);
        try { await drained.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await queue.StopAsync(CancellationToken.None); }

        Assert.Equal(new[] { AdminChat, SecondAdminChat }, fixture.Handler.Requests.Select(request => request.ChatId).Order());
        Assert.True(Assert.Single(fixture.Handler.Requests, request => request.ChatId == SecondAdminChat).Succeeded);
        Assert.All(fixture.Handler.Requests, request =>
        {
            Assert.False(request.HadActiveTransaction);
            Assert.Equal($"Новое обращение №{created.Id}\nТип: Предложение", request.Text);
            var button = request.Payload.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0];
            Assert.Equal($"https://gutvbooker.ru/dashboard/feedback?id={created.Id}", button.GetProperty("url").GetString());
        });
    }

    [Fact]
    public async Task QueuedNotificationsLeaveTheRequestAndAFailedOneDoesNotStopTheRest()
    {
        await using var fixture = await Fixture.CreateAsync(seedBooking: false);
        await using var provider = fixture.CreateNotificationServices();
        var queue = new TelegramNotificationQueue(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TelegramNotificationQueue>.Instance);
        var bookings = new BookingService(fixture.Db, fixture.Notifications, queue);

        var booking = await bookings.CreateBookingAsync(CreateInput(), 1);

        // The booking is saved and returned while nothing has been sent yet.
        Assert.Equal(BookingStatus.Pending, booking.Status);
        Assert.Empty(fixture.Handler.Requests);

        queue.Enqueue((_, _) => throw new InvalidOperationException("Simulated failure of an earlier notification"));
        queue.Enqueue((notifications, cancellationToken) =>
            notifications.NotifyUserBookingStatusChanged(booking, BookingStatus.Approved, cancellationToken));
        await queue.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (fixture.Handler.Requests.Count < 4 && DateTime.UtcNow < deadline)
                await Task.Delay(20);
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
        }

        // Two administrators and the owner for the new booking, then the job queued after the failed one.
        Assert.Equal(new[] { OwnerChat, OwnerChat, AdminChat, SecondAdminChat },
            fixture.Handler.Requests.Select(request => request.ChatId).Order());
    }

    [Fact]
    public void BookingListForTelegramShowsWholeBookingsWithinTheMessageLimit()
    {
        var owner = new User { Id = 1, Name = "Owner" };
        var model = new EqModel { Id = 1, Name = "Camera <&> " + new string('"', 200) };
        var bookings = Enumerable.Range(1, 30).Select(id => new Booking
        {
            Id = id, User = owner, UserId = 1, Status = BookingStatus.Approved,
            Reason = "Reason <b>&</b> " + string.Concat(Enumerable.Repeat("😀<&>\"", 300)),
            Comment = "Comment <&> " + new string('&', 2000),
            AdminComment = "Admin <&> " + new string('<', 2000),
            StartTime = new DateTime(2030, 1, 10, 10, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2030, 1, 10, 12, 0, 0, DateTimeKind.Utc),
            BookingItems = Enumerable.Range(1, 12).Select(index => new BookingItem
            {
                Id = index, EqItem = new EqItem { Id = index, EqModel = model, InventoryNumber = $"CAM-{index}" }
            }).ToList()
        }).ToList();

        var text = BookingFilterCommand.BuildMessage("Все <бронирования>", bookings, totalCount: 120);

        Assert.InRange(text.Length, 1, 4096);
        AssertValidUtf16(text);
        // Telegram parses this markup strictly: every tag must be closed and every entity complete.
        var plainText = XElement.Parse($"<root>{text}</root>", LoadOptions.PreserveWhitespace).Value;
        var shown = System.Text.RegularExpressions.Regex.Matches(plainText, @"Бронирование #\d+").Count;
        Assert.InRange(shown, 1, 29);
        Assert.Contains($"показаны последние {shown} из 120", plainText);
        Assert.Contains("Все <бронирования>", plainText);
        Assert.Contains("… и ещё 7", plainText);
        // Every booking that was started is complete, down to its last line.
        Assert.Equal(shown, System.Text.RegularExpressions.Regex.Matches(plainText, "Админ: ").Count);

        var whole = BookingFilterCommand.BuildMessage("Одобренные", bookings.Take(1).ToList(), totalCount: 1);
        Assert.DoesNotContain("показаны последние", whole);
    }

    private static void AssertOwnerAndAdminNotifications(Fixture fixture, string ownerHeading)
    {
        Assert.Equal(3, fixture.Handler.Requests.Count);
        var owner = Assert.Single(fixture.Handler.Requests, request => request.ChatId == OwnerChat);
        Assert.Contains(ownerHeading, owner.Text);
        Assert.False(owner.HasParseMode);
        foreach (var adminChat in new[] { AdminChat, SecondAdminChat })
        {
            var admin = Assert.Single(fixture.Handler.Requests, request => request.ChatId == adminChat);
            Assert.Equal("Html", admin.Payload.GetProperty("parse_mode").GetString());
            var callbacks = admin.Payload.GetProperty("reply_markup").GetProperty("inline_keyboard")[0];
            Assert.StartsWith("booking:approve:", callbacks[0].GetProperty("callback_data").GetString());
            Assert.StartsWith("booking:reject:", callbacks[1].GetProperty("callback_data").GetString());
        }
    }

    private static async Task<Booking> CreateBookingAsync(Fixture fixture, bool fromCart)
    {
        if (!fromCart) return await fixture.Bookings.CreateBookingAsync(CreateInput(), 1);
        await PrepareCartAsync(fixture);
        return await fixture.Carts.CreateBookingFromCartAsync(1);
    }

    private static async Task PrepareCartAsync(Fixture fixture, int quantity = 1)
    {
        var input = CreateInput();
        await fixture.Carts.SetCartDetailsAsync(1, new UpdateCartDetailsInput(input.Reason, input.StartTime, input.EndTime, input.Comment));
        await fixture.Carts.AddCartItemAsync(1, 1);
        if (quantity == 1) await fixture.Carts.SetCartItemSelectionAsync(1, 1, [1]);
    }

    private static CreateBookingInput CreateInput(string reason = "Created reason") => new(
        reason, DateTime.UtcNow.AddDays(7), DateTime.UtcNow.AddDays(8), "Owner comment",
        [new CreateBookingEquipmentInput(1, 1, [1])]);

    private static void AssertValidUtf16(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]))
            {
                Assert.True(index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]));
                index++;
            }
            else Assert.False(char.IsLowSurrogate(text[index]));
        }
        Assert.DoesNotContain('\uFFFD', text);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly HttpClient _httpClient;
        private readonly TelegramBotClient _bot;
        public AppDbContext Db { get; }
        public RecordingHandler Handler { get; }
        public TelegramNotificationService Notifications { get; }
        public BookingService Bookings { get; }
        public CartService Carts { get; }

        private Fixture(SqliteConnection connection, AppDbContext db)
        {
            _connection = connection;
            Db = db;
            Handler = new RecordingHandler(db);
            _httpClient = new HttpClient(Handler);
            _bot = new TelegramBotClient("123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghi", _httpClient);
            Notifications = new TelegramNotificationService(_bot, db, NullLogger<TelegramNotificationService>.Instance);
            Bookings = new BookingService(db, Notifications);
            Carts = new CartService(db, Bookings);
        }

        public static async Task<Fixture> CreateAsync(bool seedBooking = true,
            UserRole ownerRole = UserRole.User, long? ownerChat = OwnerChat,
            DbTransactionInterceptor? transactionInterceptor = null)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            connection.CreateFunction("btrim", (string value) => value.Trim());
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection)
                .AddInterceptors(new AdvisoryLockInterceptor());
            if (transactionInterceptor is not null) options.AddInterceptors(transactionInterceptor);
            var db = new NotificationTestDbContext(options.Options);
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new User { Id = 1, Login = "owner", Name = "Owner", Role = ownerRole, TelegramChatId = ownerChat },
                new User { Id = 2, Login = "admin", Name = "Admin", Role = UserRole.Admin, TelegramChatId = AdminChat },
                new User { Id = 3, Login = "second-admin", Name = "Second admin", Role = UserRole.Admin, TelegramChatId = SecondAdminChat });
            db.EqModels.Add(new EqModel { Id = 1, Name = "Camera", Access = EqAccess.User });
            db.EqItems.Add(new EqItem { Id = 1, EqModelId = 1, InventoryNumber = "CAM-1", Operable = true });
            if (seedBooking)
            {
                var input = CreateInput();
                db.Bookings.Add(new Booking
                {
                    Id = 1, UserId = 1, Reason = input.Reason, StartTime = input.StartTime,
                    EndTime = input.EndTime, Comment = input.Comment, Status = BookingStatus.Pending,
                    BookingItems = [new BookingItem { EqItemId = 1, StartDate = input.StartTime, EndDate = input.EndTime }]
                });
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            return new Fixture(connection, db);
        }

        // What the queue resolves for each job: its own context on the same database.
        public ServiceProvider CreateNotificationServices()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<ITelegramBotClient>(_bot);
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<TelegramNotificationQueue>();
            services.AddSingleton<TelegramUpdateHandler>();
            services.AddScoped<PasswordService>();
            services.AddScoped<UserSessionService>();
            services.AddScoped<UserService>();
            services.AddScoped<AuthService>();
            services.AddScoped<AppDbContext>(_ => new NotificationTestDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options));
            services.AddScoped<TelegramNotificationService>();
            return services.BuildServiceProvider();
        }

        public async ValueTask DisposeAsync()
        {
            _httpClient.Dispose();
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class NotificationTestDbContext(DbContextOptions<AppDbContext> options) : AppDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            // Preserve login uniqueness while substituting SQLite's equivalent normalization.
            modelBuilder.Entity<User>().Property(user => user.NormalizedLogin)
                .HasComputedColumnSql("lower(trim(\"Login\"))", stored: true);
        }
    }

    private sealed class AdvisoryLockInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            // PostgreSQL advisory locks are orthogonal to notification timing; keep real SQLite transactions.
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
                return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CommitFailureInterceptor : DbTransactionInterceptor
    {
        public bool Enabled { get; set; }
        public bool Intercepted { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Enabled)
            {
                Intercepted = true;
                throw new InvalidOperationException("Simulated failure after saving changes, before commit");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed record SentRequest(long ChatId, string Text, JsonElement Payload,
        bool Succeeded, bool HadActiveTransaction)
    {
        public bool HasParseMode => Payload.TryGetProperty("parse_mode", out var mode)
            && mode.ValueKind != JsonValueKind.Null && !string.IsNullOrEmpty(mode.GetString());
    }

    private sealed class RecordingHandler(AppDbContext db) : HttpMessageHandler
    {
        private readonly Lock _sync = new();
        public List<SentRequest> Requests { get; } = [];
        public HashSet<long> BlockedChats { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/answerCallbackQuery"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"result\":true}", Encoding.UTF8, "application/json")
                };
            Assert.True(request.RequestUri.AbsolutePath.EndsWith("/sendMessage") ||
                        request.RequestUri.AbsolutePath.EndsWith("/editMessageText"));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var payload = body.RootElement.Clone();
            var chatIdValue = payload.GetProperty("chat_id");
            var chatId = chatIdValue.ValueKind == JsonValueKind.Number
                ? chatIdValue.GetInt64() : long.Parse(chatIdValue.GetString()!);
            var succeeded = !BlockedChats.Contains(chatId);
            int messageId;
            lock (_sync)
            {
                Requests.Add(new SentRequest(chatId, payload.GetProperty("text").GetString()!, payload,
                    succeeded, db.Database.CurrentTransaction is not null));
                messageId = Requests.Count;
            }
            var json = succeeded
                ? JsonSerializer.Serialize(new { ok = true, result = new { message_id = messageId, date = 0,
                    chat = new { id = chatId, type = "private" }, text = "sent" } })
                : "{\"ok\":false,\"error_code\":403,\"description\":\"Forbidden: bot was blocked by the user\"}";
            return new HttpResponseMessage(succeeded ? HttpStatusCode.OK : HttpStatusCode.Forbidden)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
