using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = AccessRoles.Admin), Route("api/task-types")]
public sealed class TaskTypesController(TaskTypeCatalog catalog) : ControllerBase
{
    [HttpPost]
    public Task<ResponseTaskTypeView> Create(TaskTypeWrite request, CancellationToken ct) => catalog.Create(request, ct);

    [HttpPut("{id:guid}")]
    public Task<ResponseTaskTypeView> Update(Guid id, TaskTypeWrite request, CancellationToken ct) => catalog.Update(id, request, ct);
}
