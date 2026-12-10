using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController]
public sealed class AccountOnboardingController(AccountOnboarding onboarding, Accounts accounts) : ControllerBase
{
    [Authorize(Roles = "ADMIN"), HttpPost("api/users/{id:guid}/resend-invitation"), EnableRateLimiting("password-recovery-request")]
    public async Task<UserView> Resend(Guid id, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        await onboarding.Resend(id, ct);
        return (await accounts.List(ct)).Single(x => x.UserId == id);
    }
    [AllowAnonymous, HttpPost("api/auth/first-password"), EnableRateLimiting("password-recovery-token")]
    public async Task<IActionResult> Complete(ResetPasswordRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        await onboarding.Complete(request, ct);
        return NoContent();
    }
}
