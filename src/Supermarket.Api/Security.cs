using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Supermarket.Application;
namespace Supermarket.Api;

/// <summary>Role lists for [Authorize(Roles = ...)]. Mutations stay Admin-only; use cases enforce the same rules.</summary>
public static class AccessRoles
{
    public const string Admin = "ADMIN";
    public const string Viewer = "ADMIN,OPERATOR,MANAGER";
    public const string LiveView = "ADMIN,OPERATOR";
    public const string Staff = "STAFF";
    public const string Operator = "OPERATOR";
    /// <summary>A task can be read by its Staff participants (checked in the use case) and by operational roles.</summary>
    public const string TaskReader = "ADMIN,OPERATOR,MANAGER,STAFF";
    public const string Manager = "MANAGER";
    public const string NotificationRecipient = "ADMIN,STAFF,OPERATOR,MANAGER";
    /// <summary>A swap request can be read by its two Staff participants (checked in the use case) and by Managers.</summary>
    public const string SwapReader = "MANAGER,STAFF";
}
public sealed class JwtOptions
{
    public string Issuer { get; set; } = "FA26SE103";
    public string Audience { get; set; } = "FA26SE103.Client";
    public string Key { get; set; } = "";
    public int LifetimeMinutes { get; set; } = 60;
}
public sealed class CurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public Guid UserId => Guid.TryParse(accessor.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : Guid.Empty;
    public string Role => accessor.HttpContext?.User.FindFirstValue(ClaimTypes.Role) ?? "";
}
public sealed class TokenIssuer(IOptions<JwtOptions> options, IClock clock) : ITokenIssuer
{
    public LoginResponse Issue(UserView user, string passwordHash)
    {
        var o = options.Value;
        var expires = clock.UtcNow.AddMinutes(o.LifetimeMinutes);
        var token = new JwtSecurityToken(o.Issuer, o.Audience,
            [new Claim(ClaimTypes.NameIdentifier, user.UserId.ToString()), new Claim(ClaimTypes.Role, user.Role),
             new Claim("credential_stamp", PasswordCredentialStamp.FromHash(passwordHash))],
            clock.UtcNow, expires, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(o.Key)), SecurityAlgorithms.HmacSha256));
        return new(new JwtSecurityTokenHandler().WriteToken(token), expires, user);
    }
}
