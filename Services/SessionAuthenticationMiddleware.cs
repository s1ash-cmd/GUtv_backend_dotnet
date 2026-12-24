using System.Security.Claims;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GUtv_backend_dotnet.Services;

public class SessionAuthenticationMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, AppDbContext db)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            if (!int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
                !Guid.TryParse(context.User.FindFirstValue("sid"), out var sessionId))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var now = DateTime.UtcNow;
            var currentRole = db.Database.IsNpgsql()
                ? await GetActiveSessionRoleNpgsqlAsync(db, sessionId, userId, now, context.RequestAborted)
                : await db.UserSessions.AsNoTracking()
                    .Where(s => s.Id == sessionId && s.UserId == userId && s.RevokedAt == null &&
                        s.ExpiresAt > now)
                    .Select(s => (UserRole?)s.User.Role)
                    .FirstOrDefaultAsync(context.RequestAborted);
            if (!currentRole.HasValue)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            CurrentUserClaims.SetRole(context.User, currentRole.Value);
        }
        await next(context);
    }

    private static Task<UserRole?> GetActiveSessionRoleNpgsqlAsync(
        AppDbContext db, Guid sessionId, int userId, DateTime now, CancellationToken cancellationToken) =>
        PostgresBatchHelper.ExecuteConnectionAsync(db, async (connection, transaction, ct) =>
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT u."Role"
                FROM "UserSessions" s
                INNER JOIN "Users" u ON u."Id" = s."UserId"
                WHERE s."Id" = @sid AND s."UserId" = @uid AND s."RevokedAt" IS NULL AND s."ExpiresAt" > @now
                LIMIT 1
                """, connection, transaction);
            cmd.WithParam("sid", sessionId)
               .WithParam("uid", userId)
               .WithParam("now", now);

            var value = await cmd.ExecuteScalarAsync(ct);
            return value is int role ? (UserRole)role : (UserRole?)null;
        }, cancellationToken);
}
