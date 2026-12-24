using System.Text;
using System.Text.Json;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services.Telegram.Commands;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace GUtv_backend_dotnet.Services.Telegram;

public class TelegramNotificationService(
    ITelegramBotClient botClient,
    AppDbContext db,
    ILogger<TelegramNotificationService> logger)
{
    public async Task NotifyAdminsPasswordReset(Guid id, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var request = await db.PasswordResetRequests.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == id && r.Approved == null && r.ExpiresAt > now, cancellationToken);
        if (request?.UserId == null) return;
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == request.UserId, cancellationToken);
        var text = $"<b>Сброс пароля №{request.Reference}</b>\n" +
            $"Аккаунт #{user.Id} · логин <code>{LimitHtmlText(user.Login.ReplaceLineEndings(" "), 200)}</code>\n" +
            $"{LimitHtmlText(user.Name.ReplaceLineEndings(" "), 200)}\n\n" +
            "Свяжитесь с владельцем по знакомому каналу и попросите назвать номер заявки с экрана. " +
            "Подтвердите только при совпадении. Заявка действует 30 минут.";
        var keyboard = new InlineKeyboardMarkup(new[]
        {
            new[]
            {
                InlineKeyboardButton.WithCallbackData("Подтвердить", $"reset:approve:{id:N}"),
                InlineKeyboardButton.WithCallbackData("Отклонить", $"reset:reject:{id:N}")
            }
        });
        var chats = await db.Users.AsNoTracking()
            .Where(u => u.Role == UserRole.Admin && !u.Banned && u.TelegramChatId > 0)
            .Select(u => u.TelegramChatId!.Value).Distinct().ToListAsync(cancellationToken);
        await SendToChatsInParallelAsync(chats, async (chat, ct) =>
        {
            try
            {
                await botClient.SendMessage(chat, text, parseMode: ParseMode.Html,
                    replyMarkup: keyboard, cancellationToken: ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning("Password reset notification failed for chat {ChatId}: {ErrorType}",
                    chat, ex.GetType().Name);
            }
        }, cancellationToken);
    }

    public async Task NotifyAdminsNewFeedback(int id, CancellationToken cancellationToken)
    {
        var kind = await db.Feedbacks.AsNoTracking().Where(item => item.Id == id)
            .Select(item => (FeedbackKind?)item.Kind).SingleOrDefaultAsync(cancellationToken);
        if (kind is null) return;

        var chatIds = await db.Users.AsNoTracking()
            .Where(user => user.Role == UserRole.Admin && !user.Banned && user.TelegramChatId > 0)
            .Select(user => user.TelegramChatId!.Value).Distinct().ToListAsync(cancellationToken);
        var type = kind == FeedbackKind.Problem ? "Проблема" : "Предложение";
        var keyboard = new InlineKeyboardMarkup(InlineKeyboardButton.WithUrl(
            "Открыть обращение", $"https://gutvbooker.ru/dashboard/feedback?id={id}"));

        await SendToChatsInParallelAsync(chatIds, async (chatId, ct) =>
        {
            try
            {
                await botClient.SendMessage(chatId, $"Новое обращение №{id}\nТип: {type}",
                    replyMarkup: keyboard, cancellationToken: ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                logger.LogWarning("Telegram feedback notification {FeedbackId} failed for chat {ChatId}: {ErrorType}",
                    id, chatId, exception.GetType().Name);
            }
        }, cancellationToken);
    }

    public async Task NotifyBookingSubmittedAsync(
        Booking booking, bool isUpdated, int? actorUserId, CancellationToken cancellationToken = default)
    {
        Booking loadedBooking;
        try
        {
            loadedBooking = await LoadBooking(booking.Id, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not load booking {BookingId} for Telegram notifications", booking.Id);
            return;
        }

        await NotifyAdminsBookingSubmittedCoreAsync(loadedBooking, isUpdated, cancellationToken);
        await NotifyUserBookingSubmittedCoreAsync(loadedBooking, isUpdated, actorUserId, cancellationToken);
    }

    public async Task NotifyBookingDecisionAsync(
        Booking booking, BookingStatus oldStatus, int actorUserId, CancellationToken cancellationToken = default)
    {
        Booking loadedBooking;
        try
        {
            loadedBooking = await LoadBooking(booking.Id, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not load booking {BookingId} for Telegram decision notifications", booking.Id);
            return;
        }

        await NotifyUserBookingStatusChangedCoreAsync(loadedBooking, oldStatus, cancellationToken);
        await NotifyAdminsBookingDecidedCoreAsync(loadedBooking, oldStatus, actorUserId, cancellationToken);
    }

    public Task NotifyAdminsNewBooking(Booking booking, CancellationToken cancellationToken = default) =>
        NotifyAdminsBookingSubmitted(booking, isUpdated: false, cancellationToken);

    public Task NotifyAdminsBookingUpdated(Booking booking, CancellationToken cancellationToken = default) =>
        NotifyAdminsBookingSubmitted(booking, isUpdated: true, cancellationToken);

    private async Task NotifyAdminsBookingSubmitted(Booking booking, bool isUpdated, CancellationToken cancellationToken)
    {
        try
        {
            var loadedBooking = await LoadBooking(booking.Id, cancellationToken);
            await NotifyAdminsBookingSubmittedCoreAsync(loadedBooking, isUpdated, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram admin notification failed for booking {BookingId}", booking.Id);
        }
    }

    private async Task NotifyAdminsBookingSubmittedCoreAsync(Booking loadedBooking, bool isUpdated, CancellationToken cancellationToken)
    {
        try
        {
            var admins = await db.Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Admin && !u.Banned && u.TelegramChatId > 0)
                .Select(u => new { u.Id, ChatId = u.TelegramChatId!.Value })
                .ToListAsync(cancellationToken);

            if (admins.Count == 0)
                return;

            var message = BuildBookingSubmittedMessage(loadedBooking, isUpdated);
            var keyboard = new InlineKeyboardMarkup(new[]
            {
                new[]
                {
                    InlineKeyboardButton.WithCallbackData("✅ Подтвердить", $"booking:approve:{loadedBooking.Id}:{loadedBooking.Revision}"),
                    InlineKeyboardButton.WithCallbackData("❌ Отклонить", $"booking:reject:{loadedBooking.Id}:{loadedBooking.Revision}")
                }
            });

            await SendToChatsInParallelAsync(admins, async (admin, ct) =>
            {
                try
                {
                    await botClient.SendMessage(
                        chatId: admin.ChatId,
                        text: message,
                        parseMode: ParseMode.Html,
                        replyMarkup: keyboard,
                        cancellationToken: ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Telegram notification failed for admin {UserId}, booking {BookingId}",
                        admin.Id, loadedBooking.Id);
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram admin notification failed for booking {BookingId}", loadedBooking.Id);
        }
    }

    public Task NotifyUserBookingCreated(Booking booking, CancellationToken cancellationToken = default) =>
        NotifyUserBookingSubmitted(booking, isUpdated: false, actorUserId: null, cancellationToken);

    public Task NotifyUserBookingUpdated(Booking booking, int actorUserId, CancellationToken cancellationToken = default) =>
        NotifyUserBookingSubmitted(booking, isUpdated: true, actorUserId, cancellationToken);

    private async Task NotifyUserBookingSubmitted(
        Booking booking, bool isUpdated, int? actorUserId, CancellationToken cancellationToken)
    {
        try
        {
            var loadedBooking = await LoadBooking(booking.Id, cancellationToken);
            await NotifyUserBookingSubmittedCoreAsync(loadedBooking, isUpdated, actorUserId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram user submission notification failed for booking {BookingId}", booking.Id);
        }
    }

    private async Task NotifyUserBookingSubmittedCoreAsync(
        Booking loadedBooking, bool isUpdated, int? actorUserId, CancellationToken cancellationToken)
    {
        try
        {
            if (loadedBooking.User.TelegramChatId is null or <= 0)
                return;

            // Always notify the persisted owner, including when an admin edits their booking.
            // Plain text makes bounded summaries safe for arbitrary HTML-like user input.
            await botClient.SendMessage(
                chatId: loadedBooking.User.TelegramChatId.Value,
                text: BuildUserBookingSubmittedMessage(loadedBooking, isUpdated, actorUserId),
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram user submission notification failed for booking {BookingId}", loadedBooking.Id);
        }
    }

    public async Task NotifyUserBookingStatusChanged(
        Booking booking, BookingStatus oldStatus, CancellationToken cancellationToken = default)
    {
        try
        {
            var loadedBooking = await LoadBooking(booking.Id, cancellationToken);
            await NotifyUserBookingStatusChangedCoreAsync(loadedBooking, oldStatus, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram user notification failed for booking {BookingId}", booking.Id);
        }
    }

    private async Task NotifyUserBookingStatusChangedCoreAsync(
        Booking loadedBooking, BookingStatus oldStatus, CancellationToken cancellationToken)
    {
        try
        {
            if (loadedBooking.User.TelegramChatId is null or <= 0)
                return;

            var message = BuildStatusChangedMessage(loadedBooking, oldStatus);
            await botClient.SendMessage(
                chatId: loadedBooking.User.TelegramChatId.Value,
                text: message,
                parseMode: ParseMode.Html,
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram user notification failed for booking {BookingId}", loadedBooking.Id);
        }
    }

    // Every administrator received the request with "approve / reject" buttons. Once the
    // request stops waiting for a decision, the others are told who settled it, so nobody
    // keeps working on a message that is already out of date.
    public async Task NotifyAdminsBookingDecided(
        Booking booking, BookingStatus oldStatus, int actorUserId, CancellationToken cancellationToken = default)
    {
        if (oldStatus != BookingStatus.Pending)
            return;

        try
        {
            var loadedBooking = await LoadBooking(booking.Id, cancellationToken);
            await NotifyAdminsBookingDecidedCoreAsync(loadedBooking, oldStatus, actorUserId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram decision notification failed for booking {BookingId}", booking.Id);
        }
    }

    private async Task NotifyAdminsBookingDecidedCoreAsync(
        Booking loadedBooking, BookingStatus oldStatus, int actorUserId, CancellationToken cancellationToken)
    {
        if (oldStatus != BookingStatus.Pending)
            return;

        try
        {
            if (loadedBooking.Status == BookingStatus.Pending)
                return;

            // The actor knows what they did; the owner gets the status notification instead.
            var admins = await db.Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Admin && !u.Banned && u.TelegramChatId > 0 &&
                            u.Id != actorUserId && u.Id != loadedBooking.UserId)
                .Select(u => new { u.Id, ChatId = u.TelegramChatId!.Value })
                .ToListAsync(cancellationToken);
            if (admins.Count == 0)
                return;

            var actor = await db.Users.AsNoTracking()
                .SingleOrDefaultAsync(u => u.Id == actorUserId, cancellationToken);
            var message = BuildDecidedMessage(loadedBooking, actor);

            await SendToChatsInParallelAsync(admins, async (admin, ct) =>
            {
                try
                {
                    await botClient.SendMessage(
                        chatId: admin.ChatId,
                        text: message,
                        parseMode: ParseMode.Html,
                        cancellationToken: ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Telegram decision notification failed for admin {UserId}, booking {BookingId}",
                        admin.Id, loadedBooking.Id);
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram decision notification failed for booking {BookingId}", loadedBooking.Id);
        }
    }

    private static Task SendToChatsInParallelAsync<T>(
        IReadOnlyList<T> recipients,
        Func<T, CancellationToken, Task> send,
        CancellationToken cancellationToken)
    {
        if (recipients.Count == 0)
            return Task.CompletedTask;
        if (recipients.Count == 1)
            return send(recipients[0], cancellationToken);

        return Parallel.ForEachAsync(
            recipients,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken },
            async (recipient, ct) => await send(recipient, ct));
    }

    private async Task<Booking> LoadBooking(int bookingId, CancellationToken cancellationToken = default)
    {
        return await db.Bookings
            .AsNoTracking()
            .Include(b => b.User)
            .Include(b => b.BookingItems)
            .ThenInclude(bi => bi.EqItem)
            .ThenInclude(i => i.EqModel)
            .FirstAsync(b => b.Id == bookingId, cancellationToken);
    }

    private static string BuildDecidedMessage(Booking booking, User? actor)
    {
        var byOwner = actor?.Id == booking.UserId;
        var outcome = booking.Status switch
        {
            BookingStatus.Approved => "одобрена",
            BookingStatus.Cancelled when byOwner => "отменена заявителем",
            BookingStatus.Cancelled => "отклонена",
            _ => TelegramText.GetStatusName(booking.Status).ToLowerInvariant()
        };

        var message = new StringBuilder();
        message.AppendLine($"{TelegramText.GetStatusEmoji(booking.Status)} {TelegramText.BookingTitle(booking.Id)}");
        message.AppendLine($"<b>Заявка {outcome}</b> — решение больше не требуется");
        message.AppendLine();
        message.AppendLine($"👤 <b>Пользователь:</b> {LimitHtmlText(booking.User.Name, 120)}");
        message.AppendLine($"📅 <b>Период:</b> {TelegramText.Period(booking.StartTime, booking.EndTime)}");
        if (!byOwner && actor is not null)
            message.AppendLine($"🛡 <b>Решение принял:</b> {LimitHtmlText(actor.Name, 120)}");
        if (!string.IsNullOrWhiteSpace(booking.AdminComment))
            message.AppendLine($"💬 <b>Комментарий:</b> {LimitHtmlText(booking.AdminComment, 600)}");
        return message.ToString();
    }

    private static string BuildBookingSubmittedMessage(Booking booking, bool isUpdated)
    {
        var message = new StringBuilder();
        message.AppendLine($"{(isUpdated ? "✏️" : "🆕")} {TelegramText.BookingTitle(booking.Id)}");
        message.AppendLine(isUpdated
            ? "<b>Заявка изменена и снова ожидает решения</b>"
            : "<b>Новая заявка ожидает решения</b>");
        message.AppendLine();
        message.AppendLine($"👤 <b>Пользователь:</b> {LimitHtmlText(booking.User.Name, 120)} (@{LimitHtmlText(booking.User.TelegramUsername, 80)})");
        message.AppendLine($"📝 <b>Причина:</b> {LimitHtmlText(booking.Reason, 800)}");
        message.AppendLine($"📅 <b>Период:</b> {TelegramText.Period(booking.StartTime, booking.EndTime)}");
        message.AppendLine();
        message.AppendLine("📦 <b>Оборудование:</b>");

        AppendEquipmentSummary(message, booking);

        if (!string.IsNullOrWhiteSpace(booking.Comment))
            message.AppendLine($"\n💬 <b>Комментарий:</b> {LimitHtmlText(booking.Comment, 600)}");

        var warnings = ReadWarnings(booking.WarningsJson);
        if (warnings.Count > 0)
            message.AppendLine($"\n⚠️ <b>Предупреждения:</b> {LimitHtmlText(string.Join(", ", warnings), 500)}");

        message.AppendLine($"\n{TelegramText.GetStatusEmoji(booking.Status)} <b>Статус:</b> {TelegramText.GetStatusName(booking.Status)}");
        return message.ToString();
    }

    private static string BuildStatusChangedMessage(Booking booking, BookingStatus oldStatus)
    {
        var message = new StringBuilder();
        message.AppendLine($"{TelegramText.GetStatusEmoji(booking.Status)} {TelegramText.BookingTitle(booking.Id)}");
        message.AppendLine("<b>Статус обновлен</b>");
        message.AppendLine();
        message.AppendLine($"<s>{TelegramText.GetStatusName(oldStatus)}</s> → <b>{TelegramText.GetStatusName(booking.Status)}</b>");
        message.AppendLine();
        message.AppendLine($"📝 <b>Причина:</b> {LimitHtmlText(booking.Reason, 800)}");
        message.AppendLine($"📅 <b>Период:</b> {TelegramText.Period(booking.StartTime, booking.EndTime)}");
        message.AppendLine();
        message.AppendLine("📦 <b>Оборудование:</b>");

        AppendEquipmentSummary(message, booking);

        if (!string.IsNullOrWhiteSpace(booking.AdminComment))
            message.AppendLine($"\n💬 <b>Комментарий администратора:</b> {LimitHtmlText(booking.AdminComment, 600)}");

        return message.ToString();
    }

    private static void AppendEquipmentSummary(StringBuilder message, Booking booking)
    {
        const int visibleCount = 10;
        foreach (var item in booking.BookingItems.OrderBy(item => item.Id).Take(visibleCount))
            message.AppendLine($"• {LimitHtmlText(item.EqItem.EqModel.Name, 64)} ({LimitHtmlText(item.EqItem.InventoryNumber, 32)})");
        if (booking.BookingItems.Count > visibleCount)
            message.AppendLine($"… и ещё {booking.BookingItems.Count - visibleCount} экземпляров.");
    }

    internal static string LimitHtmlText(string? value, int maxLength)
    {
        var text = string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();
        var escaped = TelegramText.Escape(text);
        if (escaped.Length <= maxLength) return escaped;

        // Bound the escaped field, leaving whole HTML entities and UTF-16 pairs intact.
        // The fixed field budgets and ten equipment rows keep the complete message below 4096.
        var low = 2;
        var high = Math.Min(text.Length, maxLength);
        var best = "…";
        while (low <= high)
        {
            var length = low + (high - low) / 2;
            var candidate = TelegramText.Escape(LimitPlainText(text, length));
            if (candidate.Length <= maxLength)
            {
                best = candidate;
                low = length + 1;
            }
            else high = length - 1;
        }
        return best;
    }

    private static string BuildUserBookingSubmittedMessage(Booking booking, bool isUpdated, int? actorUserId)
    {
        var message = new StringBuilder();
        message.AppendLine($"{(isUpdated ? "✏️" : "🆕")} Бронирование #{booking.Id}");
        message.AppendLine(isUpdated
            ? "Ваша заявка изменена."
            : "Ваша заявка создана.");
        if (isUpdated && actorUserId != booking.UserId)
            message.AppendLine("Изменения внесены администратором.");
        message.AppendLine();
        message.AppendLine($"📝 Причина: {LimitPlainText(booking.Reason.Trim(), 1000)}");
        message.AppendLine($"📅 Период: {TelegramText.Period(booking.StartTime, booking.EndTime)}");
        message.AppendLine($"{TelegramText.GetStatusEmoji(booking.Status)} Статус: {TelegramText.GetStatusName(booking.Status)}");
        message.AppendLine();
        message.AppendLine("📦 Оборудование:");
        foreach (var item in booking.BookingItems.OrderBy(item => item.Id).Take(10))
            message.AppendLine($"• {LimitPlainText(item.EqItem.EqModel.Name.Trim(), 64)} ({LimitPlainText(item.EqItem.InventoryNumber.Trim(), 32)})");
        if (booking.BookingItems.Count > 10)
            message.AppendLine($"… и ещё {booking.BookingItems.Count - 10} экземпляров.");
        if (!string.IsNullOrWhiteSpace(booking.Comment))
            message.AppendLine($"\n💬 Комментарий: {LimitPlainText(booking.Comment.Trim(), 500)}");
        return LimitPlainText(message.ToString(), 4000);
    }

    private static string LimitPlainText(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        var length = maxLength - 1;
        if (char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length] + "…";
    }

    private static List<string> ReadWarnings(string warningsJson)
    {
        if (string.IsNullOrWhiteSpace(warningsJson))
            return [];

        try
        {
            var warnings = JsonSerializer.Deserialize<Dictionary<string, object>>(warningsJson);
            return warnings?.Values.Select(v => v.ToString()).Where(v => !string.IsNullOrWhiteSpace(v)).Cast<string>().ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }
}
