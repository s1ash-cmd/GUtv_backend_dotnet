using System.Security.Cryptography;
using System.Text;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services.Telegram;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Services;

public record PasswordResetTicket(string Token, string Reference, DateTime ExpiresAt);
public enum PasswordResetStatus { Pending, Approved, Rejected, Expired }

public sealed class PasswordService(AppDbContext db, UserService users, UserSessionService sessions,
    TelegramNotificationQueue notifications, IConfiguration configuration)
{
    public async Task<PasswordResetTicket> RequestAsync(string login)
    {
        if (string.IsNullOrWhiteSpace(login))
            throw new GraphQLException("Введите логин");
        if (!configuration.GetValue("BotConfiguration:Enabled", true) ||
            !await db.Users.AnyAsync(u => u.Role == UserRole.Admin && !u.Banned && u.TelegramChatId > 0))
            throw new GraphQLException("Сброс пароля временно недоступен. Свяжитесь с администратором.");

        var now = DateTime.UtcNow;
        await db.PasswordResetRequests.Where(r => r.ExpiresAt <= now).ExecuteDeleteAsync();
        var user = await users.GetByLoginAsync(login);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var request = new PasswordResetRequest
        {
            Id = Guid.NewGuid(), UserId = user?.Id,
            TokenHash = HashToken(token), ExpiresAt = now.AddMinutes(30)
        };
        db.PasswordResetRequests.Add(request);
        await db.SaveChangesAsync();

        // Only the requesting tab receives the secret. Telegram gets an independent identifier.
        var id = request.Id;
        if (user != null)
            notifications.Enqueue((sender, ct) => sender.NotifyAdminsPasswordReset(id, ct));
        return new PasswordResetTicket(token, request.Reference, request.ExpiresAt);
    }

    public async Task<PasswordResetStatus> StatusAsync(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 64)
            return PasswordResetStatus.Expired;
        var hash = HashToken(token);
        var request = await db.PasswordResetRequests.AsNoTracking().SingleOrDefaultAsync(r => r.TokenHash == hash);
        if (request == null || request.ExpiresAt <= DateTime.UtcNow) return PasswordResetStatus.Expired;
        return request.Approved switch
        {
            true => PasswordResetStatus.Approved,
            false => PasswordResetStatus.Rejected,
            null => PasswordResetStatus.Pending
        };
    }

    public async Task<bool> DecideAsync(Guid id, long chatId, bool approve)
    {
        if (chatId <= 0) return false;
        var now = DateTime.UtcNow;
        return await db.PasswordResetRequests.Where(r =>
                r.Id == id && r.UserId != null && r.Approved == null && r.ExpiresAt > now &&
                db.Users.Any(u => u.TelegramChatId == chatId && !u.Banned && u.Role == UserRole.Admin))
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.Approved, approve)) == 1;
    }

    public async Task<bool> ResetAsync(string token, string newPassword)
    {
        ValidatePassword(newPassword);
        const string invalid = "Заявка не подтверждена или срок её действия истёк";
        if (string.IsNullOrEmpty(token) || token.Length != 64)
            throw new GraphQLException(invalid);
        var hash = HashToken(token);
        var approved = db.PasswordResetRequests.Where(r => r.TokenHash == hash && r.Approved == true);
        var userId = await approved.Select(r => r.UserId).SingleOrDefaultAsync();
        if (userId == null) throw new GraphQLException(invalid);

        // Hash outside the FOR UPDATE row lock so BCrypt never holds a DB connection/lock.
        var passwordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var user = await sessions.LockUserAsync(userId.Value);
            // Recheck under the account lock. A competing reset or change consumes all tickets.
            var now = DateTime.UtcNow;
            if (!await approved.AnyAsync(r => r.UserId == user.Id && r.ExpiresAt > now))
                throw new GraphQLException(invalid);
            await SavePasswordHashAsync(user, passwordHash, null);
            await transaction.CommitAsync();
            return true;
        }
        catch
        {
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<bool> ChangeAsync(int userId, Guid sessionId, string currentPassword, string newPassword)
    {
        ValidatePassword(newPassword);
        if (currentPassword == newPassword)
            throw new GraphQLException("Новый пароль должен отличаться от текущего");
        var passwordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var user = await sessions.LockUserAsync(userId);
            if (!users.VerifyPassword(currentPassword, user.PasswordHash))
                throw new GraphQLException("Неверный текущий пароль");
            await SavePasswordHashAsync(user, passwordHash, sessionId);
            await transaction.CommitAsync();
            return true;
        }
        catch
        {
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task SavePasswordHashAsync(User user, string passwordHash, Guid? keepSession)
    {
        user.PasswordHash = passwordHash;
        user.TelegramLinkCode = null;
        user.TelegramLinkCodeExpiry = null;
        await db.PasswordResetRequests.Where(r => r.UserId == user.Id).ExecuteDeleteAsync();
        var now = DateTime.UtcNow;
        await db.UserSessions.Where(s => s.UserId == user.Id && s.RevokedAt == null && s.Id != keepSession)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAt, now));
        await db.SaveChangesAsync();
    }

    internal static void ValidatePassword(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8 || password.Any(char.IsWhiteSpace))
            throw new GraphQLException("Введите не менее 8 символов без пробелов");
        if (Encoding.UTF8.GetByteCount(password) > 72)
            throw new GraphQLException("Пароль слишком длинный. Используйте до 72 байт в UTF-8.");
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
