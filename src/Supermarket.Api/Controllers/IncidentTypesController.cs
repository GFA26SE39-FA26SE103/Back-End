using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;
namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = "ADMIN"), Route("api/incident-types")]
public sealed class IncidentTypesController(MonitoringSetup setup, IncidentTypeCatalog catalog) : ControllerBase
{
    [HttpGet] public Task<IncidentTypeView[]> List(CancellationToken ct) => setup.IncidentTypes(ct);
    [HttpPost] public Task<IncidentTypeAdminView> Create(IncidentTypeCreateRequest request, CancellationToken ct) => catalog.Create(request, ct);
    [HttpPut("{incidentTypeId:guid}")] public Task<IncidentTypeAdminView> Update(Guid incidentTypeId, IncidentTypeUpdateRequest request, CancellationToken ct)
        => catalog.Update(incidentTypeId, request, ct);
    [HttpDelete("{incidentTypeId:guid}"), ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid incidentTypeId, CancellationToken ct)
    {
        await catalog.Delete(incidentTypeId, ct);
        return NoContent();
    }

    [HttpGet("{id:guid}/task-types")]
    public Task<TaskTypeSelection> GetTaskTypes(Guid id, [FromServices] TaskTypeMappings mappings, CancellationToken ct)
        => mappings.Get(id, true, ct);

    [HttpPut("{id:guid}/task-types")]
    public Task<TaskTypeSelection> SetTaskTypes(Guid id, TaskTypeSelection body, [FromServices] TaskTypeMappings mappings, CancellationToken ct)
        => mappings.Replace(id, true, body, ct);
}
