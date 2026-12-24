using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.GraphQL.Queries;

[ExtendObjectType(typeof(Query))]
public class UserQueries
{
    private static readonly Func<AppDbContext, int, Task<User?>> UserByIdNoTrackingQuery =
        EF.CompileAsyncQuery((AppDbContext ctx, int id) =>
            ctx.Users.AsNoTracking().FirstOrDefault(u => u.Id == id));

    public Task<PasswordResetStatus> GetPasswordResetStatus(string token, [Service] PasswordService passwords,
        IHttpContextAccessor context, RequestRateLimiter limiter)
    {
        limiter.Acquire(RateLimitPolicy.PasswordResetChecksPerClient, RequestRateLimiter.ClientKey(context.HttpContext));
        return passwords.StatusAsync(token);
    }

    [Authorize]
    public Task<List<UserSessionPayload>> GetMySessions(IHttpContextAccessor httpContextAccessor,
        UserSessionService sessionService)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        var userId = CurrentUserClaims.GetRequiredUserId(principal);
        return sessionService.GetActiveAsync(userId, UserSessionService.GetRequiredSessionId(principal));
    }

    [Authorize(Roles = ["Admin"])]
    [UseProjection]
    [UseFiltering]
    [UseSorting]
    [GraphQLDeprecated("Возвращает всех пользователей сразу. Используйте usersPage.")]
    public IQueryable<User> GetUsers(AppDbContext db) => db.Users.AsNoTracking();

    [Authorize(Roles = ["Admin"])]
    public Task<UserPagePayload> GetUsersPage(
        UserService userService,
        int page = 1,
        string? search = null,
        UserListGroup group = UserListGroup.All,
        bool descending = false) =>
        userService.GetUsersPageAsync(page, search, group, descending);

    [Authorize]
    public async Task<User> Me(
        IHttpContextAccessor httpContextAccessor,
        AppDbContext db)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);

        var user = PostgresBatchHelper.IsStandardNpgsql(db)
            ? await UserByIdNoTrackingQuery(db, userId)
            : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        return user ?? throw new GraphQLException("Пользователь не найден");
    }

    [Authorize(Roles = ["Admin"])]
    public async Task<User> GetUserById(int id, AppDbContext db)
    {
        if (id <= 0)
            throw new GraphQLException("Некорректный ID");

        var user = PostgresBatchHelper.IsStandardNpgsql(db)
            ? await UserByIdNoTrackingQuery(db, id)
            : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        return user ?? throw new GraphQLException("Пользователь не найден");
    }
}
