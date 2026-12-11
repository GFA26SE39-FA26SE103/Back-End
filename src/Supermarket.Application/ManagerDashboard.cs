using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record ManagerDashboardSummary(int ActiveEvents, int CriticalEvents, int OpenIncidents, int ActiveTasks,
    int AwaitingAcceptance, int AwaitingVerification, int OverdueTasks, int TasksNeedingAttention);
public sealed record DashboardCameraSummary(int Active, int Online, int Offline, int Degraded, int Unavailable, int Inactive);
public sealed record DashboardTask(Guid TaskId, string Title, string ZoneName, string Status, string? AssigneeName,
    DateTime CreatedAt, bool ResponseOverdue, bool ResolutionOverdue);
public sealed record DashboardIssue(Guid Id, string Kind, string Title, string ZoneName, string Status, string? AlertLevel, DateTime Since);
public sealed record DashboardCamera(Guid CameraId, string Code, string Name, Guid FloorId, string FloorName,
    string HealthStatus, DateTime? LastSeenAt, bool IsPlaced);
public sealed record ManagerDashboardView(DateTime AsOf, string TimeZone, ManagerDashboardSummary Summary,
    DashboardCameraSummary CameraSummary, DashboardTask[] AttentionTasks, DashboardIssue[] OpenIssues, DashboardCamera[] CameraAttention);

/// <summary>Current outstanding records, independent of creation date. This use case performs reads only.</summary>
public sealed class ManagerDashboard(ISetupStore store, ICurrentUser current, IClock clock, StoreCalendar calendar, ITaskSchema schema)
{
    public async Task<ManagerDashboardView> Get(CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        var markets = await store.List<Supermarket.Domain.Supermarket>(ct: ct);
        if (markets.Count != 1) throw new ApplicationException("NOT_FOUND", "The configured store was not found.", 404);
        var now = DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc);
        var floors = await store.List<Floor>(row => row.SupermarketId == markets[0].SupermarketId, ct);
        var floorIds = floors.Select(row => row.FloorId).ToList();
        var zones = await store.List<Zone>(row => floorIds.Contains(row.FloorId), ct);
        var zoneIds = zones.Select(row => row.ZoneId).ToList();
        var zoneNames = zones.ToDictionary(row => row.ZoneId, row => row.Name);
        var events = await store.List<OperationalEvent>(row => zoneIds.Contains(row.ZoneId) && row.Status == "ACTIVE" && row.DetectedAt <= now, ct);
        var incidents = await store.List<Incident>(row => zoneIds.Contains(row.ZoneId) && row.Status != "CLOSED"
            && row.Status != "DISMISSED" && row.ClosedAt == null && row.CreatedAt <= now, ct);
        string[] activeStatuses = ["OFFERED", "ACCEPTED", "IN_PROGRESS", "SUBMITTED"];
        var tasks = await store.List<WorkTask>(row => zoneIds.Contains(row.ZoneId) && activeStatuses.Contains(row.Status) && row.CreatedAt <= now, ct);
        var staffIds = tasks.Select(row => row.CurrentAssigneeUserId).OfType<Guid>().Distinct().ToList();
        var names = (await store.List<UserAccount>(row => staffIds.Contains(row.UserId), ct)).ToDictionary(row => row.UserId, row => row.FullName);
        var taskRows = tasks.Select(row => new DashboardTask(row.TaskId, row.Title, zoneNames[row.ZoneId], row.Status,
            row.CurrentAssigneeUserId is { } id ? names.GetValueOrDefault(id) : null, Utc(row.CreatedAt),
            row.Status == "OFFERED" && row.AcceptedAt == null && Due(row.ResponseDeadlineAt, row.CreatedAt, now),
            Due(row.ResolutionDeadlineAt, row.CreatedAt, now))).ToArray();
        var attention = taskRows.Where(row => row.ResponseOverdue || row.ResolutionOverdue || row.Status is "OFFERED" or "SUBMITTED")
            .OrderByDescending(row => row.ResponseOverdue || row.ResolutionOverdue).ThenBy(row => row.CreatedAt).ThenBy(row => row.TaskId).ToArray();
        var types = (await store.List<OperationalEventType>(ct: ct)).ToDictionary(row => row.EventTypeId, row => row.Name);
        var issues = events.Select(row => new DashboardIssue(row.EventId, "EVENT", types.GetValueOrDefault(row.EventTypeId, "Operational event"),
                zoneNames[row.ZoneId], row.Status, row.Priority, Utc(row.DetectedAt)))
            .Concat(incidents.Select(row => new DashboardIssue(row.IncidentId, "INCIDENT", row.Title, zoneNames[row.ZoneId], row.Status, null, Utc(row.CreatedAt))))
            .OrderByDescending(row => row.Since).ThenBy(row => row.Id).Take(6).ToArray();

        var cameras = await store.List<Camera>(row => floorIds.Contains(row.FloorId), ct);
        var cameraIds = cameras.Select(row => row.CameraId).ToList();
        var connections = (await store.List<CameraConnection>(row => cameraIds.Contains(row.CameraId), ct)).ToDictionary(row => row.CameraId);
        // Recorded sources are for test/demo playback, not the store's camera-health overview.
        // Keep cameras without a configured source visible as unavailable instead of manufacturing healthy coverage.
        var storeCameras = cameras.Where(row => connections.GetValueOrDefault(row.CameraId)?.SourceType != "RECORDED").ToArray();
        var floorNames = floors.ToDictionary(row => row.FloorId, row => row.Name);
        var cameraRows = storeCameras.Where(row => row.Status == "ACTIVE").Select(row => new DashboardCamera(row.CameraId, row.Code, row.Name,
            row.FloorId, floorNames[row.FloorId], CameraState(row, connections.GetValueOrDefault(row.CameraId)),
            row.LastSeenAt is { } seen ? Utc(seen) : null, row.MapX is not null && row.MapY is not null)).ToArray();
        return new(now, calendar.TimeZone.Id,
            new(events.Count, events.Count(row => row.Priority == "CRITICAL"), incidents.Count, tasks.Count,
                tasks.Count(row => row.Status == "OFFERED"), tasks.Count(row => row.Status == "SUBMITTED"),
                taskRows.Count(row => row.ResponseOverdue || row.ResolutionOverdue), attention.Length),
            new(cameraRows.Length, cameraRows.Count(row => row.HealthStatus == "ONLINE"), cameraRows.Count(row => row.HealthStatus == "OFFLINE"),
                cameraRows.Count(row => row.HealthStatus == "DEGRADED"), cameraRows.Count(row => row.HealthStatus == "UNAVAILABLE"), storeCameras.Length - cameraRows.Length),
            attention.Take(6).ToArray(), issues,
            cameraRows.Where(row => row.HealthStatus != "ONLINE").OrderBy(row => row.HealthStatus == "OFFLINE" ? 0 : 1)
                .ThenBy(row => row.Code).ThenBy(row => row.CameraId).Take(6).ToArray());
    }

    private static bool Due(DateTime? deadline, DateTime created, DateTime now) => deadline is { } due && due >= created && due < now;
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static string CameraState(Camera camera, CameraConnection? connection)
        => connection?.IsEnabled != true ? "UNAVAILABLE"
            : camera.HealthStatus == "ONLINE" && camera.LastSeenAt is not null ? "ONLINE"
            : camera.HealthStatus is "OFFLINE" or "DEGRADED" ? camera.HealthStatus : "UNAVAILABLE";
}
