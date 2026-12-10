using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController, AllowAnonymous, Route("api/auth"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PasswordRecoveryController(PasswordRecovery recovery) : ControllerBase
{
    [HttpPost("forgot-password"), EnableRateLimiting("password-recovery-request")]
    public IActionResult Forgot(ForgotPasswordRequest request)
    {
        recovery.Request(request);
        return Accepted(new { message = "If the account is eligible, a password reset email will be sent. Check your inbox and spam folder." });
    }
    [HttpPost("reset-password/validate"), EnableRateLimiting("password-recovery-token")]
    public Task<ResetTokenView> Validate(ResetTokenRequest request, CancellationToken ct) => recovery.Validate(request.Token, ct);
    [HttpPost("reset-password"), EnableRateLimiting("password-recovery-token")]
    public async Task<IActionResult> Reset(ResetPasswordRequest request, CancellationToken ct)
    {
        await recovery.Reset(request, ct);
        return NoContent();
    }
}
