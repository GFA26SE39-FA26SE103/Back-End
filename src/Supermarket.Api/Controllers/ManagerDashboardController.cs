using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = AccessRoles.Manager), Route("api/manager/dashboard")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ManagerDashboardController(ManagerDashboard dashboard) : ControllerBase
{
    [HttpGet]
    public Task<ManagerDashboardView> Get(CancellationToken ct) => dashboard.Get(ct);
}
