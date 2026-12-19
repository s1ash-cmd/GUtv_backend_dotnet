using System.Collections.Concurrent;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services.Telegram.Commands;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace GUtv_backend_dotnet.Services.Telegram;

public class TelegramUpdateHandler
{
    private sealed record PendingComment(
        string Action,
        int BookingId,
        int ExpectedRevision,
        int PromptMessageId,
        DateTimeOffset ExpiresAt);

    private static readonly TimeSpan UnknownVideoCooldown = TimeSpan.FromSeconds(30);

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<TelegramUpdateHandler> _logger;
    private readonly Dictionary<string, Type> _commands;
    private readonly ConcurrentDictionary<long, PendingComment> _pendingComments = new();
    private readonly ConcurrentDictionary<long, DateTimeOffset> _lastUnknownVideoAt = new();
    private readonly string? _unknownCommandVideo;
    private volatile string? _cachedUnknownVideoFileId;

    public TelegramUpdateHandler(
        IServiceProvider serviceProvider,
        ILogger<TelegramUpdateHandler> logger,
        IConfiguration configuration)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _commands = RegisterCommands();
        _unknownCommandVideo = configuration["BotConfiguration:UnknownCommandVideoUrl"];
    }

    public async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken cancellationToken)
    {
        if (update.CallbackQuery is { } callbackQuery)
        {
            await HandleCallbackQuery(botClient, callbackQuery, cancellationToken);
            return;
        }

        if (update.Message is not { } message ||
            message.Chat.Type != ChatType.Private ||
            message.From?.Id != message.Chat.Id)
            return;

        var chatId = message.Chat.Id;
        var username = message.From?.Username;
        var messageText = message.Text;

        // Message text is private (comments, announcement drafts, link codes), so only its kind is logged.
        _logger.LogInformation("Telegram {Kind} from chat {ChatId}", DescribeForLog(message), chatId);
        await UpdateUsername(chatId, username);

        var announcements = _serviceProvider.GetRequiredService<AnnouncementBotHandler>();
        if (await announcements.HandleMessageAsync(botClient, message, cancellationToken, IsMenuButtonOrCommand))
        {
            _pendingComments.TryRemove(chatId, out _);
            return;
        }

        if (_pendingComments.TryGetValue(chatId, out var pendingComment))
        {
            if (pendingComment.ExpiresAt <= DateTimeOffset.UtcNow ||
                IsMenuButtonOrCommand(messageText))
            {
                _pendingComments.TryRemove(chatId, out _);
            }
            else if (message.ReplyToMessage?.MessageId != pendingComment.PromptMessageId)
            {
                await botClient.SendMessage(
                    chatId: chatId,
                    text: "Ответьте на сообщение с запросом комментария или нажмите кнопку бронирования заново.",
                    cancellationToken: cancellationToken);
                return;
            }
            else
            {
                if (messageText is null)
                {
                    await botClient.SendMessage(
                        chatId: chatId,
                        text: "💬 Напишите текстовый комментарий или <code>-</code>, чтобы пропустить.",
                        parseMode: ParseMode.Html,
                        cancellationToken: cancellationToken);
                    return;
                }

                await HandleCommentReply(botClient, message, cancellationToken);
                return;
            }
        }

        if (messageText is null)
        {
            await SendUnknownCommandResponse(botClient, chatId, cancellationToken);
            return;
        }

        var commandKey = messageText.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if ((commandKey is not null && _commands.TryGetValue(commandKey, out var commandType)) ||
            _commands.TryGetValue(messageText, out commandType))
        {
            await ExecuteCommand(commandType, botClient, message, cancellationToken);
            return;
        }

        await SendUnknownCommandResponse(botClient, chatId, cancellationToken);
    }

    private bool IsMenuButtonOrCommand(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.StartsWith('/')) return true;
        if (AnnouncementBotHandler.IsStartTrigger(text)) return true;
        var key = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return (key is not null && _commands.ContainsKey(key)) || _commands.ContainsKey(text);
    }

    private static string DescribeForLog(Message message)
    {
        var text = message.Text;
        if (text is null) return message.Type.ToString();
        if (!text.StartsWith('/')) return "text";

        // The command name only: arguments such as a link code stay out of the log.
        var command = text.Split([' ', '\n', '@'], 2)[0];
        return command.Length <= 32 && command.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? command
            : "command";
    }

    private Dictionary<string, Type> RegisterCommands()
    {
        var commands = new Dictionary<string, Type>
        {
            ["/start"] = typeof(StartCommand),
            ["/link"] = typeof(LinkCommand),
            ["👤 Профиль"] = typeof(ProfileCommand),
            ["📆 Мои бронирования"] = typeof(BookingCommand),
            ["ℹ️ Помощь"] = typeof(HelpCommand),
            ["« Назад в меню"] = typeof(BackCommand)
        };

        foreach (var button in BookingFilterCommand.FilterButtons)
            commands[button] = typeof(BookingFilterCommand);

        return commands;
    }

    private async Task HandleCallbackQuery(ITelegramBotClient botClient, CallbackQuery callbackQuery, CancellationToken cancellationToken)
    {
        try
        {
            if (callbackQuery.Message is not { } message ||
                message.Chat.Type != ChatType.Private ||
                callbackQuery.From.Id != message.Chat.Id)
                return;

            var data = callbackQuery.Data;
            if (data?.StartsWith("reset:", StringComparison.Ordinal) == true)
            {
                var fields = data.Split(':');
                using var resetScope = _serviceProvider.CreateScope();
                var approved = fields[1] == "approve";
                var handled = fields.Length == 3 && fields[1] is "approve" or "reject" &&
                    Guid.TryParseExact(fields[2], "N", out var id) &&
                    await resetScope.ServiceProvider.GetRequiredService<PasswordService>()
                        .DecideAsync(id, message.Chat.Id, approved);
                var result = !handled ? "Заявка уже обработана, истекла или у вас нет прав."
                    : approved ? "Сброс подтверждён. Пользователь может задать пароль на сайте." : "Заявка отклонена.";
                await botClient.AnswerCallbackQuery(callbackQuery.Id, result, showAlert: true,
                    cancellationToken: cancellationToken);
                if (handled)
                    await botClient.EditMessageText(message.Chat.Id, message.MessageId,
                        $"{message.Text}\n\n{result}", cancellationToken: cancellationToken);
                return;
            }
            if (data?.StartsWith("announce:", StringComparison.Ordinal) == true)
            {
                await _serviceProvider.GetRequiredService<AnnouncementBotHandler>()
                    .HandleCallbackAsync(botClient, callbackQuery, cancellationToken);
                return;
            }
            var chatId = callbackQuery.Message?.Chat.Id;
            if (chatId is null || data?.StartsWith("booking:", StringComparison.Ordinal) != true)
                return;

            var parts = data.Split(':');
            if (parts.Length != 4 || !int.TryParse(parts[2], out var bookingId) ||
                !int.TryParse(parts[3], out var expectedRevision) || expectedRevision < 1 ||
                parts[1] is not ("approve" or "reject"))
            {
                await botClient.AnswerCallbackQuery(callbackQuery.Id,
                    "Это старая кнопка. Откройте актуальную заявку на сайте или используйте её новое уведомление.",
                    showAlert: true, cancellationToken: cancellationToken);
                return;
            }

            using var scope = _serviceProvider.CreateScope();
            var userService = scope.ServiceProvider.GetRequiredService<UserService>();
            var admin = await userService.GetByTelegramChatIdAsync(chatId.Value);

            if (admin is null || admin.Banned || admin.Role != UserRole.Admin)
            {
                await botClient.AnswerCallbackQuery(
                    callbackQuery.Id,
                    "У вас нет прав для этого действия",
                    showAlert: true,
                    cancellationToken: cancellationToken);
                return;
            }

            var bookingService = scope.ServiceProvider.GetRequiredService<BookingService>();
            var booking = await bookingService.GetBookingByIdAsync(bookingId, admin.Id, true);
            if (booking.Revision != expectedRevision || booking.Status != BookingStatus.Pending)
            {
                await botClient.AnswerCallbackQuery(callbackQuery.Id,
                    "Заявка уже изменилась. Откройте её актуальное уведомление или карточку на сайте.",
                    showAlert: true, cancellationToken: cancellationToken);
                return;
            }

            var action = parts[1];
            _serviceProvider.GetRequiredService<AnnouncementBotHandler>().CancelDraft(chatId.Value);
            var actionText = action == "approve" ? "одобрения" : "отклонения";

            var promptMessage = await botClient.SendMessage(
                chatId: chatId.Value,
                text: $"💬 <b>Комментарий для {actionText}</b>\n\n{TelegramText.BookingTitle(bookingId)}\nНапишите текст или <code>-</code>, чтобы пропустить.",
                parseMode: ParseMode.Html,
                replyMarkup: new ForceReplyMarkup { Selective = true },
                cancellationToken: cancellationToken);

            _pendingComments[chatId.Value] = new PendingComment(
                action,
                bookingId,
                expectedRevision,
                promptMessage.MessageId,
                DateTimeOffset.UtcNow.AddMinutes(10));

            await botClient.AnswerCallbackQuery(callbackQuery.Id, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Telegram callback handling failed");
            await botClient.AnswerCallbackQuery(
                callbackQuery.Id,
                "Произошла ошибка",
                showAlert: true,
                cancellationToken: cancellationToken);
        }
    }

    private async Task SendUnknownCommandResponse(
        ITelegramBotClient botClient,
        long chatId,
        CancellationToken cancellationToken)
    {
        const string caption = "🤔 <b>Неизвестная команда</b>\n\nДля вызова меню используйте /start";

        var now = DateTimeOffset.UtcNow;
        var canSendVideo = !string.IsNullOrWhiteSpace(_unknownCommandVideo) &&
            (!_lastUnknownVideoAt.TryGetValue(chatId, out var lastSentAt) ||
             now - lastSentAt >= UnknownVideoCooldown);

        if (!canSendVideo)
        {
            await botClient.SendMessage(
                chatId: chatId,
                text: caption,
                parseMode: ParseMode.Html,
                cancellationToken: cancellationToken);
            return;
        }

        _lastUnknownVideoAt[chatId] = now;
        if (_lastUnknownVideoAt.Count > 1000)
        {
            foreach (var stale in _lastUnknownVideoAt.Where(entry => now - entry.Value >= UnknownVideoCooldown))
                _lastUnknownVideoAt.TryRemove(stale);
        }

        try
        {
            var cachedFileId = _cachedUnknownVideoFileId;
            if (!string.IsNullOrWhiteSpace(cachedFileId))
            {
                try
                {
                    await botClient.SendVideo(
                        chatId: chatId,
                        video: InputFile.FromFileId(cachedFileId),
                        caption: caption,
                        parseMode: ParseMode.Html,
                        supportsStreaming: true,
                        cancellationToken: cancellationToken);
                    return;
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 400)
                {
                    _cachedUnknownVideoFileId = null;
                }
            }

            if (File.Exists(_unknownCommandVideo))
            {
                await using var video = File.OpenRead(_unknownCommandVideo);
                var sent = await botClient.SendVideo(
                    chatId: chatId,
                    video: InputFile.FromStream(video, System.IO.Path.GetFileName(_unknownCommandVideo)),
                    caption: caption,
                    parseMode: ParseMode.Html,
                    supportsStreaming: true,
                    cancellationToken: cancellationToken);
                if (!string.IsNullOrWhiteSpace(sent.Video?.FileId))
                    _cachedUnknownVideoFileId = sent.Video.FileId;
                return;
            }

            InputFile inputFile = Uri.TryCreate(_unknownCommandVideo, UriKind.Absolute, out var videoUri)
                ? InputFile.FromUri(videoUri)
                : InputFile.FromFileId(_unknownCommandVideo!);

            var sentRemote = await botClient.SendVideo(
                chatId: chatId,
                video: inputFile,
                caption: caption,
                parseMode: ParseMode.Html,
                supportsStreaming: true,
                cancellationToken: cancellationToken);
            if (!string.IsNullOrWhiteSpace(sentRemote.Video?.FileId))
                _cachedUnknownVideoFileId = sentRemote.Video.FileId;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unknown command video sending failed");
            await botClient.SendMessage(
                chatId: chatId,
                text: caption,
                parseMode: ParseMode.Html,
                cancellationToken: cancellationToken);
        }
    }

    private async Task HandleCommentReply(ITelegramBotClient botClient, Message message, CancellationToken cancellationToken)
    {
        var chatId = message.Chat.Id;
        if (!_pendingComments.TryGetValue(chatId, out var pendingData))
            return;

        string successMessage;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var bookingService = scope.ServiceProvider.GetRequiredService<BookingService>();
            var userService = scope.ServiceProvider.GetRequiredService<UserService>();

            var admin = await userService.GetByTelegramChatIdAsync(chatId);
            if (admin is null || admin.Banned || admin.Role != UserRole.Admin)
                throw new GraphQLException("У вас нет прав для этого действия");

            var adminComment = BookingAdminCommentFormatter.Format(admin, message.Text);

            if (pendingData.Action == "approve")
            {
                await bookingService.ApproveBookingAsync(pendingData.BookingId, pendingData.ExpectedRevision, admin.Id, adminComment);
                successMessage = $"✅ {TelegramText.BookingTitle(pendingData.BookingId)}\nОдобрено";
            }
            else
            {
                await bookingService.CancelBookingAsync(pendingData.BookingId, admin.Id, true, pendingData.ExpectedRevision, adminComment);
                successMessage = $"❌ {TelegramText.BookingTitle(pendingData.BookingId)}\nОтклонено";
            }

            _pendingComments.TryRemove(chatId, out _);
        }
        catch (GraphQLException ex)
        {
            _pendingComments.TryRemove(chatId, out _);
            _logger.LogWarning(ex, "Telegram booking comment rejected");
            await botClient.SendMessage(
                chatId,
                $"❌ {TelegramText.Escape(ex.Message)}",
                parseMode: ParseMode.Html,
                cancellationToken: cancellationToken);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Telegram booking comment handling failed");
            await botClient.SendMessage(
                chatId,
                "❌ Не удалось обработать бронирование. Попробуйте отправить комментарий еще раз.",
                cancellationToken: cancellationToken);
            return;
        }

        try
        {
            await botClient.SendMessage(
                chatId,
                successMessage,
                parseMode: ParseMode.Html,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Telegram booking confirmation message failed");
        }
    }

    private async Task UpdateUsername(long chatId, string? username)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var userService = scope.ServiceProvider.GetRequiredService<UserService>();
            await userService.UpdateTelegramUsernameAsync(chatId, username);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Telegram username update failed for ChatId {ChatId}", chatId);
        }
    }

    private async Task ExecuteCommand(Type commandType, ITelegramBotClient botClient, Message message, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            ICommand command = commandType == typeof(BookingFilterCommand)
                ? BookingFilterCommand.Create(scope.ServiceProvider, message.Text)
                : (ICommand)ActivatorUtilities.CreateInstance(scope.ServiceProvider, commandType);

            await command.ExecuteAsync(botClient, message, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Telegram command {Command} failed", commandType.Name);
            await botClient.SendMessage(
                chatId: message.Chat.Id,
                text: "❌ Произошла ошибка при выполнении команды",
                cancellationToken: cancellationToken);
        }
    }
}
