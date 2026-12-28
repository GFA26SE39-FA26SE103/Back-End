using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = AccessRoles.Admin), Route("api/obstruction-objects")]
public sealed class ObstructionObjectsController(ObstructionObjectCatalog catalog) : ControllerBase
{
    [HttpGet]
    public Task<ObstructionObjectView[]> List(CancellationToken ct) => catalog.List(ct);

    [HttpPost]
    public Task<ObstructionObjectView> Create(ObstructionObjectWrite request, CancellationToken ct) => catalog.Create(request, ct);

    [HttpPut("{id:guid}")]
    public Task<ObstructionObjectView> Update(Guid id, ObstructionObjectWrite request, CancellationToken ct) => catalog.Update(id, request, ct);
}
