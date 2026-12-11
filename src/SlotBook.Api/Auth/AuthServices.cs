using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SlotBook.Api.Data;
using SlotBook.Api.Infrastructure;

namespace SlotBook.Api.Auth;

public static class Policies
{
    public const string Staff = "staff";   // staff or admin
    public const string Admin = "admin";
}

public sealed class JwtOptions
{
    public const string Section = "Jwt";
    [Required] public string Issuer { get; set; } = "slotbook";
    [Required] public string Audience { get; set; } = "slotbook";
    /// <summary>HMAC-SHA256 signing key. At least 32 characters.</summary>
    [Required, MinLength(32)] public string Key { get; set; } = "";
    [Range(1, 720)] public int LifetimeHours { get; set; } = 12;

    public SymmetricSecurityKey SigningKey => new(Encoding.UTF8.GetBytes(Key));
}

public sealed class TokenService(IOptions<JwtOptions> options, TimeProvider clock)
{
    public (string Token, DateTime ExpiresAt) Issue(User user)
    {
        var o = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var expires = now.AddHours(o.LifetimeHours);
        var token = new JwtSecurityToken(
            issuer: o.Issuer,
            audience: o.Audience,
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email),
                new Claim("name", user.Name),
                new Claim("role", user.Role.ToString()),
            ],
            notBefore: now,
            expires: expires,
            signingCredentials: new SigningCredentials(o.SigningKey, SecurityAlgorithms.HmacSha256));
        return (new JwtSecurityTokenHandler().WriteToken(token), expires);
    }
}

/// <summary>The signed-in caller, read from the JWT.</summary>
public sealed record CurrentUser(Guid Id, UserRole Role)
{
    public bool IsAdmin => Role == UserRole.Admin;
    public bool IsStaffOrAdmin => Role is UserRole.Staff or UserRole.Admin;

    public static CurrentUser From(ClaimsPrincipal principal)
    {
        var sub = principal.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var role = principal.FindFirstValue("role") ?? principal.FindFirstValue(ClaimTypes.Role);
        if (!Guid.TryParse(sub, out var id) || !Enum.TryParse<UserRole>(role, out var r))
            throw new ApiException(StatusCodes.Status401Unauthorized, "Unauthorized");
        return new CurrentUser(id, r);
    }
}
