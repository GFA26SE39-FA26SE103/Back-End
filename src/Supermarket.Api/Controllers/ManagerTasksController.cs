using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = AccessRoles.Manager), Route("api/manager/tasks")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ManagerTasksController(ManagerTasks tasks) : ControllerBase
{
    [HttpGet]
    public Task<ManagerTaskPage> List([FromQuery] string? status, [FromQuery] Guid? zoneId, [FromQuery] string? search,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, CancellationToken ct = default) =>
        tasks.List(status, zoneId, search, page, pageSize, ct);

    [HttpGet("{taskId:guid}")]
    public Task<ManagerTaskView> Get(Guid taskId, CancellationToken ct) => tasks.Get(taskId, ct);
}
