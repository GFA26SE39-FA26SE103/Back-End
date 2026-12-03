using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController, Authorize, Route("api/incidents")]
public sealed class IncidentsController(IncidentActions incidents) : ControllerBase
{
    /// <summary>L3: Operator Incident board; state = open (default) | ended | all.</summary>
    [HttpGet, Authorize(Roles = AccessRoles.Operator + "," + AccessRoles.Manager)]
    public Task<IncidentListView[]> List([FromQuery] string? state, CancellationToken ct) => incidents.List(state, ct);

    [HttpGet("{incidentId:guid}"), Authorize(Roles = AccessRoles.Operator + "," + AccessRoles.Manager)]
    public Task<IncidentListView> Get(Guid incidentId, CancellationToken ct) => incidents.Get(incidentId, ct);

    /// <summary>Frame captured by the Fallen Person AI for an AI-originated Incident.</summary>
    [HttpGet("{incidentId:guid}/evidence"), Authorize(Roles = AccessRoles.Operator + "," + AccessRoles.Manager)]
    public async Task<IActionResult> Evidence(Guid incidentId, CancellationToken ct)
    {
        var file = await incidents.Evidence(incidentId, ct);
        Response.Headers.CacheControl = "private, no-store";
        return File(file.Content, file.ContentType);
    }

    [HttpPost("{incidentId:guid}/dismiss"), Authorize(Roles = AccessRoles.Operator)]
    public Task<IncidentActionView> Dismiss(Guid incidentId, IncidentDismissRequest request, CancellationToken ct)
        => incidents.Dismiss(incidentId, request, ct);
}
