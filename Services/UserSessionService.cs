using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Services;

public class UserSessionService(AppDbContext db, UserService userService, AuthService authService)
{
    public static string HashRefreshToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static Guid GetRequiredSessionId(ClaimsPrincipal? principal) =>
        Guid.TryParse(principal?.FindFirstValue("sid"), out var id) && id != Guid.Empty
            ? id : throw new GraphQLException("Недействительная сессия");

    public async Task<RefreshedSession> CreateAsync(int userId, string? userAgent, string? verifiedPasswordHash = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var user = await LockUserAsync(userId);
            // A concurrent reset may have committed between credential verification and this lock.
            if (verifiedPasswordHash != null && verifiedPasswordHash != user.PasswordHash)
                throw new GraphQLException("Неверный логин или пароль");
            user = await userService.EnsureRoleUpgradeOnAuthorizationAsync(user);
            var now = DateTime.UtcNow;
            var token = authService.GenerateRefreshToken();
            var session = new UserSession
            {
                Id = Guid.NewGuid(), UserId = userId, RefreshTokenHash = HashRefreshToken(token),
                CreatedAt = now, LastUsedAt = now, ExpiresAt = now.AddDays(7),
                UserAgent = NormalizeUserAgent(userAgent)
            };
            var accessToken = authService.GenerateAccessToken(user, session.Id);
            db.UserSessions.Add(session);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return new RefreshedSession(user, accessToken, token, session.ExpiresAt);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<RefreshedSession> RotateAsync(string refreshToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken) || refreshToken.Length > 256)
            throw new GraphQLException("Недействительный refresh token");
        var hash = HashRefreshToken(refreshToken);
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var now = DateTime.UtcNow;
            Guid sessionId;
            User user;
            if (db.Database.IsNpgsql())
            {
                // Join UserSessions with Users and lock ONLY the Users row (matching LogoutAll lock order)
                // so lookup + row lock happen in one roundtrip instead of two.
                var locked = await LockUserForActiveRefreshNpgsqlAsync(hash, now);
                if (locked is null)
                    throw new GraphQLException("Недействительный refresh token");
                (sessionId, user) = locked.Value;
            }
            else
            {
                var session = await db.UserSessions.AsNoTracking().SingleOrDefaultAsync(s => s.RefreshTokenHash == hash)
                    ?? throw new GraphQLException("Недействительный refresh token");
                if (session.RevokedAt != null || session.ExpiresAt <= now)
                    throw new GraphQLException("Недействительный refresh token");
                // Lock the account before its sessions, matching logout-all.
                // This also serializes role upgrades with administrative role changes.
                user = await LockUserAsync(session.UserId);
                sessionId = session.Id;
            }
            now = DateTime.UtcNow;
            var expiresAt = now.AddDays(7);
            var token = authService.GenerateRefreshToken();
            var updated = await db.UserSessions
                .Where(s => s.Id == sessionId && s.RefreshTokenHash == hash && s.RevokedAt == null && s.ExpiresAt > now)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.RefreshTokenHash, HashRefreshToken(token))
                    .SetProperty(s => s.LastUsedAt, now)
                    .SetProperty(s => s.ExpiresAt, expiresAt));
            if (updated != 1) throw new GraphQLException("Недействительный refresh token");
            user = await userService.EnsureRoleUpgradeOnAuthorizationAsync(user);
            var accessToken = authService.GenerateAccessToken(user, sessionId);
            await transaction.CommitAsync();
            return new RefreshedSession(user, accessToken, token, expiresAt);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public Task<List<UserSessionPayload>> GetActiveAsync(int userId, Guid currentSessionId)
    {
        var now = DateTime.UtcNow;
        return db.UserSessions.AsNoTracking()
            .Where(s => s.UserId == userId && s.RevokedAt == null && s.ExpiresAt > now)
            .OrderByDescending(s => s.LastUsedAt).ThenBy(s => s.Id)
            .Select(s => new UserSessionPayload(s.Id, s.CreatedAt, s.LastUsedAt, s.ExpiresAt,
                s.UserAgent, s.Id == currentSessionId)).ToListAsync();
    }

    public async Task<bool> RevokeAsync(int userId, Guid sessionId)
    {
        var now = DateTime.UtcNow;
        return await db.UserSessions.Where(s => s.UserId == userId && s.Id == sessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAt, now)) == 1;
    }

    public async Task<bool> RevokeAllAsync(int userId)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockUserAsync(userId);
        var now = DateTime.UtcNow;
        await db.UserSessions.Where(s => s.UserId == userId && s.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAt, now));
        await transaction.CommitAsync();
        return true;
    }

    private async Task<(Guid SessionId, User User)?> LockUserForActiveRefreshNpgsqlAsync(string tokenHash, DateTime now)
    {
        var result = await PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            await using var cmd = new Npgsql.NpgsqlCommand("""
                SELECT s."Id",
                       u."Id", u."Login", u."PasswordHash", u."Name", u."AvatarSeed", u."AvatarUrl",
                       u."TelegramChatId", u."TelegramUsername", u."TelegramLinkCode", u."TelegramLinkCodeExpiry",
                       u."Role", u."SkipAutoOsnovaUpgrade", u."Banned", u."BanReason", u."JoinYear"
                FROM "UserSessions" s
                INNER JOIN "Users" u ON u."Id" = s."UserId"
                WHERE s."RefreshTokenHash" = @hash AND s."RevokedAt" IS NULL AND s."ExpiresAt" > @now
                FOR UPDATE OF u
                """, connection, transaction);
            cmd.WithParam("hash", tokenHash).WithParam("now", now);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return ((Guid SessionId, User User)?)null;

            var sessionId = reader.GetGuid(0);
            var user = new User
            {
                Id = reader.GetInt32(1),
                Login = reader.GetString(2),
                PasswordHash = reader.GetString(3),
                Name = reader.GetString(4),
                AvatarSeed = reader.GetNullableString(5),
                AvatarUrl = reader.GetNullableString(6),
                TelegramChatId = reader.IsDBNull(7) ? null : reader.GetInt64(7),
                TelegramUsername = reader.GetNullableString(8),
                TelegramLinkCode = reader.GetNullableString(9),
                TelegramLinkCodeExpiry = reader.IsDBNull(10) ? null : reader.GetUtcDateTime(10),
                Role = (UserRole)reader.GetInt32(11),
                SkipAutoOsnovaUpgrade = reader.GetBoolean(12),
                Banned = reader.GetBoolean(13),
                BanReason = reader.GetNullableString(14),
                JoinYear = reader.GetInt32(15)
            };
            return (sessionId, user);
        });

        if (result is null)
            return null;

        // Track user cleanly so EnsureRoleUpgradeOnAuthorizationAsync persists role upgrades if eligible.
        foreach (var entry in db.ChangeTracker.Entries<User>())
        {
            if (entry.Entity.Id == result.Value.User.Id)
            {
                entry.State = EntityState.Detached;
                break;
            }
        }
        db.Attach(result.Value.User);
        return result;
    }

    internal async Task<User> LockUserAsync(int userId)
    {
        // Detach any previously tracked instance so the locked read always loads fresh values in one roundtrip.
        foreach (var entry in db.ChangeTracker.Entries<User>())
        {
            if (entry.Entity.Id == userId)
            {
                entry.State = EntityState.Detached;
                break;
            }
        }

        // SQLite regression tests serialize writes in their database transaction.
        var query = db.Database.IsNpgsql()
            ? db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\" = {userId} FOR UPDATE")
            : db.Users.Where(u => u.Id == userId);
        return await query.SingleOrDefaultAsync()
            ?? throw new GraphQLException("Пользователь не найден");
    }

    private static string? NormalizeUserAgent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var sanitized = new string(value.Where(c => !char.IsControl(c)).Take(500).ToArray()).Trim();
        return sanitized.Length == 0 ? null : sanitized;
    }
}

public record UserSessionPayload(Guid Id, DateTime CreatedAt, DateTime LastUsedAt,
    DateTime ExpiresAt, string? UserAgent, bool IsCurrent);

public record RefreshedSession(User User, string AccessToken, string RefreshToken, DateTime ExpiresAt);
