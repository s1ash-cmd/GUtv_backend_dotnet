using System.Security.Claims;
using GUtv_backend_dotnet.Models;
using HotChocolate;

namespace GUtv_backend_dotnet.Services;

public static class CurrentUserClaims
{
    public static int GetRequiredUserId(ClaimsPrincipal? user)
    {
        var value = user?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user?.FindFirstValue("sub");

        if (!int.TryParse(value, out var userId))
            throw new GraphQLException("Не удалось получить идентификатор пользователя из токена");

        return userId;
    }

    public static bool IsAdmin(ClaimsPrincipal? user) => user?.IsInRole("Admin") == true;

    public static void SetRole(ClaimsPrincipal principal, UserRole role)
    {
        var roleName = role switch
        {
            UserRole.User => nameof(UserRole.User),
            UserRole.Osnova => nameof(UserRole.Osnova),
            UserRole.Ronin => nameof(UserRole.Ronin),
            UserRole.Admin => nameof(UserRole.Admin),
            _ => role.ToString()
        };

        ClaimsIdentity? authenticatedIdentity = null;
        var exactMatch = true;
        var foundRoleOnPrimary = false;

        foreach (var identity in principal.Identities)
        {
            var isPrimary = authenticatedIdentity is null && identity.IsAuthenticated;
            if (isPrimary)
                authenticatedIdentity = identity;

            var roleType = identity.RoleClaimType;
            foreach (var claim in identity.Claims)
            {
                if (!string.Equals(claim.Type, roleType, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (isPrimary && !foundRoleOnPrimary && string.Equals(claim.Value, roleName, StringComparison.Ordinal))
                {
                    foundRoleOnPrimary = true;
                }
                else
                {
                    exactMatch = false;
                    break;
                }
            }

            if (!exactMatch)
                break;
        }

        if (exactMatch && foundRoleOnPrimary)
            return;

        authenticatedIdentity ??= principal.Identities.First(identity => identity.IsAuthenticated);

        // IsInRole checks every identity, so no stale role claim may remain.
        foreach (var identity in principal.Identities)
        {
            foreach (var claim in identity.FindAll(identity.RoleClaimType).ToArray())
                identity.RemoveClaim(claim);
        }

        authenticatedIdentity.AddClaim(new Claim(authenticatedIdentity.RoleClaimType, roleName));
    }
}
