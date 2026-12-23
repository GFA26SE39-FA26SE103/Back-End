using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;
namespace Supermarket.Api.Controllers;

/// <summary>Weekly Work Shifts: operational roles read them, the Manager maintains them.</summary>
[ApiController, Authorize, Route("api/shifts")]
public sealed class WorkShiftsController(ShiftPlanning planning) : ControllerBase
{
    [HttpGet, Authorize(Roles = AccessRoles.Viewer)] public Task<WorkShiftView[]> List([FromQuery] DateOnly? weekStart, CancellationToken ct) => planning.WorkShifts(weekStart, ct);
    [HttpPost, Authorize(Roles = AccessRoles.Manager)]
    [ProducesResponseType<WorkShiftView>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json")]
    public Task<WorkShiftView> Create(CreateWorkShiftRequest request, CancellationToken ct) => planning.CreateWorkShift(request, ct);

    [HttpPost("copy-week"), Authorize(Roles = AccessRoles.Manager)]
    [ProducesResponseType<WorkShiftView[]>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json")]
    public Task<WorkShiftView[]> CopyWeek(CopyWorkShiftWeekRequest request, CancellationToken ct) => planning.CopyWorkShiftWeek(request, ct);

    [HttpPost("period/preview"), Authorize(Roles = AccessRoles.Manager)]
    public Task<WorkShiftPeriodPreview> PreviewPeriod(WorkShiftPeriodRequest request, CancellationToken ct) => planning.PreviewWorkShiftPeriod(request, ct);

    [HttpPost("period/apply"), Authorize(Roles = AccessRoles.Manager)]
    public Task<WorkShiftPeriodResult> ApplyPeriod(ApplyWorkShiftPeriodRequest request, CancellationToken ct) => planning.ApplyWorkShiftPeriod(request, ct);

    [HttpPatch("{id:guid}"), Authorize(Roles = AccessRoles.Manager)]
    [ProducesResponseType<WorkShiftView>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json")]
    public Task<WorkShiftView> Update(Guid id, UpdateWorkShiftRequest request, CancellationToken ct) => planning.UpdateWorkShift(id, request, ct);
}

/// <summary>Manager schedule: DRAFT assignments, publishing with Zone coverage, edits and cancellation before a shift starts.</summary>
[ApiController, Authorize, Route("api/schedule")]
public sealed class ScheduleController(ShiftPlanning planning) : ControllerBase
{
    [HttpPatch("requirements/{id:guid}"), Authorize(Roles = AccessRoles.Manager)]
    public Task<bool> UpdateRequirement(Guid id, StaffingChange request, CancellationToken ct) => planning.UpdateStaffing(id, request, ct);

    [HttpDelete("requirements/{id:guid}"), Authorize(Roles = AccessRoles.Manager)]
    public Task<bool> CancelRequirement(Guid id, CancellationToken ct) => planning.CancelStaffing(id, ct);

    [HttpPost("suggestions"), Authorize(Roles = AccessRoles.Manager)]
    public Task<AssignmentSuggestions> Suggest(SuggestAssignmentsRequest request, CancellationToken ct) => planning.SuggestAssignments(request, ct);
    [HttpPost("suggestions/apply"), Authorize(Roles = AccessRoles.Manager)]
    public Task<ApplyAssignmentSuggestionsResult> ApplySuggestions(ApplyAssignmentSuggestionsRequest request, CancellationToken ct)
        => planning.ApplyAssignmentSuggestions(request, ct);

    /// <summary>Defaults to the current local Monday–Sunday week; at most 31 days.</summary>
    [HttpGet, Authorize(Roles = AccessRoles.Viewer)] public Task<ScheduleView> Get([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken ct) => planning.Schedule(from, to, ct);
    [HttpGet("staff-options"), Authorize(Roles = AccessRoles.Manager)]
    public Task<StaffOptionView[]> StaffOptions([FromQuery] Guid shiftId, [FromQuery] DateOnly workDate, [FromQuery] Guid? replacingAssignmentId, CancellationToken ct)
        => planning.StaffOptions(shiftId, workDate, replacingAssignmentId, ct);
    [HttpPost("assignments"), Authorize(Roles = AccessRoles.Manager)] public Task<ScheduledShiftView> Assign(AssignShiftRequest request, CancellationToken ct) => planning.Assign(request, ct);
    [HttpPatch("assignments/{id:guid}"), Authorize(Roles = AccessRoles.Manager)] public Task<ScheduledShiftView> Update(Guid id, UpdateAssignmentRequest request, CancellationToken ct) => planning.Update(id, request, ct);
    [HttpPost("assignments/{id:guid}/cancel"), Authorize(Roles = AccessRoles.Manager)] public Task<ScheduledShiftView> Cancel(Guid id, CancelAssignmentRequest request, CancellationToken ct) => planning.Cancel(id, request, ct);
    [HttpPost("publish"), Authorize(Roles = AccessRoles.Manager)] public Task<PublishScheduleResult> Publish(PublishScheduleRequest request, CancellationToken ct) => planning.Publish(request, ct);
}

/// <summary>Manager-owned Zone staffing baselines used by weekly schedule coverage.</summary>
[ApiController, Authorize(Roles = AccessRoles.Manager), Route("api/zones")]
public sealed class ZoneStaffingController(ShiftPlanning planning) : ControllerBase
{
    [HttpPatch("{id:guid}/minimum-staff")]
    public Task<ZoneView> SetMinimumStaff(Guid id, ZoneMinimumStaffRequest request, CancellationToken ct)
        => planning.SetZoneMinimumStaff(id, request, ct);
}

/// <summary>Approved Staff leave (StaffUnavailability), maintained by the Manager.</summary>
[ApiController, Authorize(Roles = AccessRoles.Manager), Route("api/staff-unavailability")]
public sealed class StaffUnavailabilityController(ShiftPlanning planning) : ControllerBase
{
    [HttpGet] public Task<UnavailabilityView[]> List([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? userId, CancellationToken ct) => planning.Unavailability(from, to, userId, ct);
    [HttpPost] public Task<UnavailabilityView> Add(UnavailabilityRequest request, CancellationToken ct) => planning.AddUnavailability(request, ct);
    [HttpDelete("{id:guid}"), ProducesResponseType(StatusCodes.Status204NoContent)] public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        await planning.RemoveUnavailability(id, ct);
        return NoContent();
    }
}
