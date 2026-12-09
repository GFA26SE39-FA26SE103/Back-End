using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

/// <summary>Runtime on/off switch and criteria of the Fallen Person AI, managed with the FALLEN_PERSON incident type.</summary>
[ApiController, Route("api/monitoring/fall-detection")]
public sealed class FallDetectionController(FallDetectionControl control) : ControllerBase
{
    [HttpGet, Authorize(Roles = AccessRoles.LiveView)]
    public Task<FallDetectionStatusView> Get(CancellationToken ct) => control.Get(ct);

    [HttpPut, Authorize(Roles = AccessRoles.Admin)]
    public Task<FallDetectionStatusView> Set(FallDetectionUpdateRequest request, CancellationToken ct) => control.Set(request, ct);

    /// <summary>Lying time, clear time and minimum confidence; saved, and applied to running sessions on the next tick.</summary>
    [HttpPut("parameters"), Authorize(Roles = AccessRoles.Admin)]
    public Task<FallDetectionStatusView> SetParameters(FallDetectionParametersRequest request, CancellationToken ct) => control.SetParameters(request, ct);
}
