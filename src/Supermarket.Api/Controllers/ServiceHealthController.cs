using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = AccessRoles.Admin), Route("api/admin/service-health")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ServiceHealthController(ServiceHealth health) : ControllerBase
{
    [HttpGet]
    public Task<ServiceHealthView> Read(CancellationToken ct) => health.Read(ct);

    [HttpPost("check")]
    public async Task<ServiceHealthView> Check(CancellationToken ct)
    {
        await health.Check(Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"), ct);
        return await health.Read(ct);
    }
}
