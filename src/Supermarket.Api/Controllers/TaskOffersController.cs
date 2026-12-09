using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;
namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = AccessRoles.Staff), Route("api/task-offers")]
public sealed class TaskOffersController(StaffTasks staff, TaskDetectionEvidence detection) : ControllerBase
{
    [HttpGet("{offerId:guid}")] public Task<TaskOfferView> Get(Guid offerId, CancellationToken ct) => staff.Offer(offerId, ct);
    [HttpPost("{offerId:guid}/respond")] public Task<TaskResponseResult> Respond(Guid offerId, TaskResponseRequest request, CancellationToken ct) => staff.Respond(offerId, request, ct);
    [HttpGet("{offerId:guid}/detection-evidence/{priority}")]
    public async Task<IActionResult> DetectionEvidence(Guid offerId, string priority, CancellationToken ct)
    {
        var file = await detection.ForOffer(offerId, priority.ToUpperInvariant(), ct);
        Response.Headers.CacheControl = "private, no-store";
        return File(file.Content, file.ContentType);
    }
}
