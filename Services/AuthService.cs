using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GUtv_backend_dotnet.Models;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using JwtRegisteredClaimNames = System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames;

namespace GUtv_backend_dotnet.Services;

public class AuthService(IConfiguration config)
{
    private static readonly JsonWebTokenHandler TokenHandler = new();

    private sealed record JwtSettings(SigningCredentials Credentials, string? Issuer, string? Audience, int ExpireMinutes);
    private volatile JwtSettings? _settings;

    public string GenerateAccessToken(User user, Guid sessionId)
    {
        var settings = _settings ?? InitializeSettings();

        var claims = new Dictionary<string, object>(7)
        {
            [JwtRegisteredClaimNames.Sub] = user.Id.ToString(),
            [ClaimTypes.NameIdentifier] = user.Id.ToString(),
            ["sid"] = sessionId.ToString(),
            [JwtRegisteredClaimNames.UniqueName] = user.Login,
            [ClaimTypes.Name] = user.Name,
            [ClaimTypes.Role] = user.Role.ToString()
        };

        if (!string.IsNullOrWhiteSpace(user.AvatarSeed))
            claims["avatarSeed"] = user.AvatarSeed;

        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = settings.Audience,
            Claims = claims,
            NotBefore = now,
            IssuedAt = now,
            Expires = now.AddMinutes(settings.ExpireMinutes),
            SigningCredentials = settings.Credentials
        };

        return TokenHandler.CreateToken(descriptor);
    }

    public string GenerateRefreshToken()
    {
        Span<byte> randomBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(randomBytes);
        return Convert.ToBase64String(randomBytes);
    }

    private JwtSettings InitializeSettings()
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Key"]!));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var settings = new JwtSettings(
            credentials,
            config["Jwt:Issuer"],
            config["Jwt:Audience"],
            int.Parse(config["Jwt:ExpireMinutes"] ?? "15"));
        _settings = settings;
        return settings;
    }
}
