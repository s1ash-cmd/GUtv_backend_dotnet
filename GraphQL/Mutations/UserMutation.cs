using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;
using Microsoft.AspNetCore.Http;

namespace GUtv_backend_dotnet.GraphQL.Mutations;

[ExtendObjectType(typeof(Mutation))]
public class UserMutation
{
    public async Task<AuthPayload> Register(
        RegisterInput input,
        UserService userService,
        UserSessionService sessionService,
        IHttpContextAccessor httpContextAccessor,
        RequestRateLimiter rateLimiter)
    {
        rateLimiter.Acquire(RateLimitPolicy.RegistrationPerClient,
            RequestRateLimiter.ClientKey(httpContextAccessor.HttpContext));
        var role = UserRole.User;

        var user = await userService.CreateUser(
            input.Login,
            input.Password,
            input.Name,
            role,
            joinYear: null);

        var session = await sessionService.CreateAsync(user.Id,
            httpContextAccessor.HttpContext?.Request.Headers.UserAgent.ToString(), user.PasswordHash);
        return SignIn(httpContextAccessor.HttpContext, session);
    }

    public async Task<AuthPayload> Login(
        LoginInput input,
        UserService userService,
        UserSessionService sessionService,
        IHttpContextAccessor httpContextAccessor,
        RequestRateLimiter rateLimiter)
    {
        var client = RequestRateLimiter.ClientKey(httpContextAccessor.HttpContext);
        var account = RequestRateLimiter.AccountKey(input.Login);
        // An address never contains '|', so the two parts cannot run into each other.
        var accountAndClient = $"{client}|{account}";
        var user = await rateLimiter.LimitFailuresAsync(RateLimitPolicy.LoginFailuresPerClient, client, () =>
            rateLimiter.LimitFailuresAsync(RateLimitPolicy.LoginFailuresPerAccount, account, () =>
                rateLimiter.LimitFailuresAsync(RateLimitPolicy.LoginFailuresPerAccountAndClient, accountAndClient, async () =>
                    await userService.FindByCredentialsAsync(input.Login, input.Password)
                    ?? throw new GraphQLException("Неверный логин или пароль"))));

        var session = await sessionService.CreateAsync(user.Id,
            httpContextAccessor.HttpContext?.Request.Headers.UserAgent.ToString(), user.PasswordHash);
        return SignIn(httpContextAccessor.HttpContext, session);
    }

    public Task<PasswordResetTicket> RequestPasswordReset(string login, [Service] PasswordService passwords,
        IHttpContextAccessor context, RequestRateLimiter limiter)
    {
        limiter.Acquire(RateLimitPolicy.PasswordResetPerClient, RequestRateLimiter.ClientKey(context.HttpContext));
        limiter.Acquire(RateLimitPolicy.PasswordResetPerAccount, RequestRateLimiter.AccountKey(login));
        return passwords.RequestAsync(login);
    }

    public Task<bool> ResetPassword(string token, string newPassword, [Service] PasswordService passwords,
        IHttpContextAccessor context, RequestRateLimiter limiter)
    {
        limiter.Acquire(RateLimitPolicy.PasswordResetChecksPerClient, RequestRateLimiter.ClientKey(context.HttpContext));
        return passwords.ResetAsync(token, newPassword);
    }

    [Authorize]
    public Task<bool> ChangePassword(string currentPassword, string newPassword, [Service] PasswordService passwords,
        IHttpContextAccessor context, EquipmentService equipment, RequestRateLimiter limiter)
    {
        var principal = context.HttpContext?.User;
        var userId = equipment.GetRequiredUserId(principal);
        limiter.Acquire(RateLimitPolicy.PasswordChangesPerUser, userId.ToString());
        return passwords.ChangeAsync(userId, UserSessionService.GetRequiredSessionId(principal), currentPassword, newPassword);
    }

    // The site sends no argument: its refresh token is the HttpOnly cookie. Pages opened
    // before the cookie was introduced still pass the token they hold; that call moves
    // them to the cookie, and they keep receiving the rotated token until they reload.
    public async Task<AuthPayload> RefreshToken(
        UserSessionService sessionService,
        IHttpContextAccessor httpContextAccessor,
        RequestRateLimiter rateLimiter,
        string? refreshToken = null)
    {
        var context = httpContextAccessor.HttpContext;
        rateLimiter.Acquire(RateLimitPolicy.RefreshPerClient, RequestRateLimiter.ClientKey(context));

        var fromArgument = !string.IsNullOrWhiteSpace(refreshToken);
        var token = fromArgument ? refreshToken! : RefreshTokenCookie.Read(context);
        if (token is null)
            throw new GraphQLException("Недействительный refresh token");

        // A rejected token never clears the cookie: when two tabs refresh at once the loser's
        // response may arrive last and would wipe the cookie the winner has just received.
        var session = await sessionService.RotateAsync(token);
        RefreshTokenCookie.Set(context, session.RefreshToken, session.ExpiresAt);
        return new AuthPayload(session.User, session.AccessToken, fromArgument ? session.RefreshToken : null);
    }

    [Authorize]
    public async Task<bool> Logout(IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService, UserSessionService sessionService)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        var userId = equipmentService.GetRequiredUserId(principal);
        var revoked = await sessionService.RevokeAsync(userId, UserSessionService.GetRequiredSessionId(principal));
        RefreshTokenCookie.Clear(httpContextAccessor.HttpContext);
        return revoked;
    }

    [Authorize]
    public Task<bool> RevokeMySession(Guid sessionId, IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService, UserSessionService sessionService)
    {
        var userId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return sessionService.RevokeAsync(userId, sessionId);
    }

    [Authorize]
    public async Task<bool> LogoutAll(IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService, UserSessionService sessionService)
    {
        var userId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        var revoked = await sessionService.RevokeAllAsync(userId);
        RefreshTokenCookie.Clear(httpContextAccessor.HttpContext);
        return revoked;
    }

    private static AuthPayload SignIn(HttpContext? context, RefreshedSession session)
    {
        RefreshTokenCookie.Set(context, session.RefreshToken, session.ExpiresAt);
        return new AuthPayload(session.User, session.AccessToken, null);
    }

    [Authorize(Roles = ["Admin"])]
    public Task<User> SetUserRole(
        int userId,
        UserRole role,
        IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService,
        UserService userService)
    {
        var currentUserId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        if (currentUserId == userId)
            throw new GraphQLException("Нельзя изменять собственную роль через админскую операцию");

        return userService.SetRole(userId, role);
    }

    [Authorize(Roles = ["Admin"])]
    public Task<User> SetUserBanned(
        int userId,
        bool banned,
        IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService,
        UserService userService,
        string? reason = null)
    {
        var currentUserId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        if (currentUserId == userId)
            throw new GraphQLException("Нельзя изменять собственный статус через админскую операцию");

        return userService.SetBanned(userId, banned, reason);
    }

    [Authorize]
    public async Task<TelegramLinkPayload> GenerateMyTelegramLinkCode(
        IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService,
        UserService userService)
    {
        var userId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        var code = await userService.GenerateTelegramLinkCode(userId);
        return new TelegramLinkPayload(code);
    }

    [Authorize]
    public async Task<bool> UnlinkMyTelegram(
        IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService,
        UserService userService)
    {
        var userId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return await userService.UnlinkTelegram(userId);
    }

    [Authorize]
    public Task<User> UploadMyAvatar(
        string imageBase64,
        IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService,
        UserAvatarService avatarService,
        RequestRateLimiter rateLimiter,
        CancellationToken cancellationToken)
    {
        var userId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        rateLimiter.Acquire(RateLimitPolicy.AvatarUploadPerUser, userId.ToString());
        return avatarService.UploadAsync(userId, imageBase64, cancellationToken);
    }

    [Authorize]
    public Task<User> RemoveMyAvatar(
        IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService,
        UserAvatarService avatarService,
        CancellationToken cancellationToken)
    {
        var userId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return avatarService.RemoveAsync(userId, cancellationToken);
    }

    [Authorize]
    public async Task<User> RegenerateMyAvatar(
        IHttpContextAccessor httpContextAccessor,
        EquipmentService equipmentService,
        UserService userService)
    {
        var userId = equipmentService.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return await userService.RegenerateAvatarSeedAsync(userId);
    }
}

public record RegisterInput(
    string Login,
    string Password,
    string Name,
    int? JoinYear
);

public record LoginInput(
    string Login,
    string Password
);

// RefreshToken is null unless the caller supplied its own token: see UserMutation.RefreshToken.
public record AuthPayload(
    User User,
    string AccessToken,
    string? RefreshToken
);

public record TelegramLinkPayload(string Code);
