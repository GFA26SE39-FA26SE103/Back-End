using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

/// <summary>Runtime on/off switch for the Fallen Person AI across every monitored Zone.</summary>
[ApiController, Route("api/monitoring/fall-detection")]
public sealed class FallDetectionController(FallDetectionControl control) : ControllerBase
{
    [HttpGet, Authorize(Roles = AccessRoles.LiveView)]
    public FallDetectionStatusView Get() => control.Get();

    [HttpPut, Authorize(Roles = AccessRoles.Operator)]
    public Task<FallDetectionStatusView> Set(FallDetectionUpdateRequest request, CancellationToken ct) => control.Set(request, ct);
}
