using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Supermarket.Application;
namespace Supermarket.Api.Controllers;

[ApiController, Route("api/auth")]
public sealed class AuthController(Accounts accounts) : ControllerBase
{
    [AllowAnonymous, HttpPost("login"), EnableRateLimiting("login")]
    public Task<LoginResponse> Login(LoginRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return accounts.Login(request, ct);
    }
    [Authorize, HttpGet("me")]
    public Task<UserView> Me(CancellationToken ct) => accounts.Me(ct);

    [Authorize, HttpPost("renew")]
    public async Task<ActionResult<LoginResponse>> Renew([FromServices] IClock clock, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        // Bearer validation allows clock skew for in-flight requests. Renewal ends at actual expiry.
        if (!long.TryParse(User.FindFirst("exp")?.Value, out var expiresAt)
            || expiresAt <= new DateTimeOffset(clock.UtcNow).ToUnixTimeSeconds())
            return Unauthorized();
        return await accounts.Renew(User.FindFirst("credential_stamp")?.Value, ct);
    }
}
[ApiController, Authorize(Roles = "ADMIN"), Route("api/users")]
public sealed class UsersController(Accounts accounts) : ControllerBase
{
    [HttpGet] public Task<List<UserView>> List(CancellationToken ct) => accounts.List(ct);
    [HttpPost]
    public async Task<IActionResult> Create(CreateUserRequest r, CancellationToken ct)
    {
        var user = await accounts.Create(r, ct);
        return Created($"/api/users/{user.UserId}", user);
    }
    [HttpPatch("{id:guid}")] public Task<UserView> Update(Guid id, UpdateUserRequest r, CancellationToken ct) => accounts.Update(id, r, ct);
    [HttpPost("{id:guid}/disable")] public Task<UserView> Disable(Guid id, CancellationToken ct) => accounts.Status(id, false, ct);
    [HttpPost("{id:guid}/enable")] public Task<UserView> Enable(Guid id, CancellationToken ct) => accounts.Status(id, true, ct);
    [HttpGet("/api/roles")] public Task<List<Supermarket.Domain.Role>> Roles(CancellationToken ct) => accounts.Roles(ct);
    [HttpGet("/api/staff-specialties")] public Task<StaffSpecialtyView[]> Specialties(CancellationToken ct) => accounts.Specialties(ct);
}
