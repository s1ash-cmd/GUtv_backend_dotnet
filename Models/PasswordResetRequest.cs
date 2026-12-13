namespace GUtv_backend_dotnet.Models;

public class PasswordResetRequest
{
    public Guid Id { get; set; }
    // Unknown logins follow the same public flow, but cannot be approved.
    public int? UserId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public bool? Approved { get; set; }

    public string Reference => Id.ToString("N")[..8].ToUpperInvariant();
}
