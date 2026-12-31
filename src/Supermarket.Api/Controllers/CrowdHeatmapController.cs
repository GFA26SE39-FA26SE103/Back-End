using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController]
public sealed class CrowdHeatmapController(CrowdHeatmap heatmap, CrowdHeatmapSettings settings) : ControllerBase
{
    [HttpGet("api/floors/{floorId:guid}/crowd-heatmap"), Authorize(Roles = AccessRoles.LiveView)]
    [ProducesResponseType<CrowdHeatmapView>(200)]
    [ProducesResponseType<ProblemDetails>(401), ProducesResponseType<ProblemDetails>(403), ProducesResponseType<ProblemDetails>(404)]
    public Task<CrowdHeatmapView> Floor(Guid floorId, CancellationToken ct) => heatmap.Floor(floorId, ct);

    [HttpGet("api/admin/settings/crowd-heatmap"), Authorize(Roles = AccessRoles.Admin)]
    public Task<CrowdHeatmapSettingsView> Settings(CancellationToken ct) => settings.Get(ct);

    [HttpPut("api/admin/settings/crowd-heatmap"), Authorize(Roles = AccessRoles.Admin)]
    [ProducesResponseType<CrowdHeatmapSettingsView>(200)]
    [ProducesResponseType<ProblemDetails>(409), ProducesResponseType<ProblemDetails>(422)]
    public Task<CrowdHeatmapSettingsView> Update(UpdateCrowdHeatmapSettingsRequest request, CancellationToken ct) => settings.Update(request, ct);
}
