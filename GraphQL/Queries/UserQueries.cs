using System.Security.Claims;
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
    public Task<PasswordResetStatus> GetPasswordResetStatus(string token, [Service] PasswordService passwords,
        IHttpContextAccessor context, RequestRateLimiter limiter)
    {
        limiter.Acquire(RateLimitPolicy.PasswordResetChecksPerClient, RequestRateLimiter.ClientKey(context.HttpContext));
        return passwords.StatusAsync(token);
    }

    [Authorize]
    public Task<List<UserSessionPayload>> GetMySessions(IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService, UserSessionService sessionService)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        var userId = equipmentService.GetRequiredUserId(principal);
        return sessionService.GetActiveAsync(userId, UserSessionService.GetRequiredSessionId(principal));
    }

    [Authorize(Roles = ["Admin"])]
    [UseProjection]
    [UseFiltering]
    [UseSorting]
    [GraphQLDeprecated("Возвращает всех пользователей сразу. Используйте usersPage.")]
    public IQueryable<User> GetUsers(AppDbContext db) => db.Users;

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
        EquipmentService equipmentService,
        AppDbContext db)
    {
        var userId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);

        return await db.Users.FirstOrDefaultAsync(u => u.Id == userId)
            ?? throw new GraphQLException("Пользователь не найден");
    }

    [Authorize(Roles = ["Admin"])]
    public async Task<User> GetUserById(int id, AppDbContext db)
    {
        if (id <= 0)
            throw new GraphQLException("Некорректный ID");

        return await db.Users.FirstOrDefaultAsync(u => u.Id == id)
            ?? throw new GraphQLException("Пользователь не найден");
    }
}
