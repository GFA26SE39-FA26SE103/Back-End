using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

/// <summary>Database objects required by the FALLEN_PERSON path (migration 20261203_01).</summary>
public interface IFallDetectionSchema
{
    Task<bool> Ready(CancellationToken ct);
}

/// <summary>
/// "FallDetection" section: the detection criteria (BR-49) and whether the switch starts on when the backend starts.
/// The AI service must have the pose model before the switch is turned on.
/// </summary>
public sealed class FallDetectionOptions
{
    public bool Enabled { get; set; }
    public double SustainSeconds { get; set; } = 5;
    public double ClearSeconds { get; set; } = 10;
    public double MinConfidence { get; set; } = 0.5;
    public bool Valid => SustainSeconds is >= 1 and <= 60 && ClearSeconds is >= 1 and <= 300 && MinConfidence is >= 0 and <= 1;
}

/// <summary>
/// One runtime switch for every monitored Zone. While off, the AI never loads or runs the pose model and no fall
/// Incident is created; turning it on reconfigures the running monitoring sessions on the next worker tick.
/// </summary>
public sealed class FallDetectionSwitch(bool enabled = false, FallDetectionParameters? defaults = null)
{
    private volatile bool enabled = enabled;
    private volatile FallDetectionParameters parameters = defaults ?? FallDetectionParameters.Default;
    private volatile bool loaded;
    public bool Enabled => enabled;
    /// <summary>Criteria sent to the AI service; loaded from SystemSetting once, then changed through the API.</summary>
    public FallDetectionParameters Parameters => parameters;
    public bool ParametersLoaded => loaded;
    public void Set(bool value) => enabled = value;
    public void Use(FallDetectionParameters value) { parameters = value; loaded = true; }
}

/// <summary>Fall criteria (BR-49): lying time before an episode opens, time up/out of view before it ends, minimum person confidence.</summary>
public sealed record FallDetectionParameters(int SustainSeconds, int ClearSeconds, int MinConfidencePercent)
{
    public static readonly FallDetectionParameters Default = new(5, 10, 50);
    public bool Valid => SustainSeconds is >= 1 and <= 60 && ClearSeconds is >= 1 and <= 300 && MinConfidencePercent is >= 0 and <= 100;
    /// <summary>Changes of this key reconfigure running AI sessions.</summary>
    public string Key => $"{SustainSeconds}/{ClearSeconds}/{MinConfidencePercent}";
    public static FallDetectionParameters From(FallDetectionOptions options) => new((int)Math.Round(options.SustainSeconds),
        (int)Math.Round(options.ClearSeconds), (int)Math.Round(options.MinConfidence * 100));
}

public static class FallDetectionSettingKeys
{
    public const string SustainSeconds = "fall_detection.sustain_seconds";
    public const string ClearSeconds = "fall_detection.clear_seconds";
    public const string MinConfidencePercent = "fall_detection.min_confidence_percent";
    public static readonly string[] All = [SustainSeconds, ClearSeconds, MinConfidencePercent];
}

/// <summary>Reads the saved criteria for the monitoring worker, which has no signed-in user.</summary>
public sealed class FallDetectionSettingsLoader(ISetupStore store, FallDetectionSwitch fallSwitch)
{
    public async Task EnsureLoaded(CancellationToken ct)
    {
        if (fallSwitch.ParametersLoaded) return;
        fallSwitch.Use(await Read(store, fallSwitch.Parameters, ct));
    }

    internal static async Task<FallDetectionParameters> Read(ISetupStore store, FallDetectionParameters fallback, CancellationToken ct)
    {
        var rows = await store.List<SystemSetting>(s => FallDetectionSettingKeys.All.Contains(s.SettingKey), ct);
        int Value(string key, int current) =>
            rows.SingleOrDefault(r => r.SettingKey == key) is { } row && int.TryParse(row.SettingValue, out var parsed) ? parsed : current;
        var saved = new FallDetectionParameters(Value(FallDetectionSettingKeys.SustainSeconds, fallback.SustainSeconds),
            Value(FallDetectionSettingKeys.ClearSeconds, fallback.ClearSeconds),
            Value(FallDetectionSettingKeys.MinConfidencePercent, fallback.MinConfidencePercent));
        return saved.Valid ? saved : fallback;
    }
}

public sealed record FallDetectionStatusView(bool Enabled, int SustainSeconds, int ClearSeconds, int MinConfidencePercent);
public sealed record FallDetectionUpdateRequest(bool Enabled);
public sealed record FallDetectionParametersRequest(int SustainSeconds, int ClearSeconds, int MinConfidencePercent);

/// <summary>The Admin runs the fall detector from the FALLEN_PERSON incident type (switch and criteria). Every change is audited.</summary>
public sealed class FallDetectionControl(FallDetectionSwitch fallSwitch, ISetupStore store, ICurrentUser current, IClock clock)
{
    public async Task<FallDetectionStatusView> Get(CancellationToken ct)
    {
        UseCase.LiveView(current);
        await new FallDetectionSettingsLoader(store, fallSwitch).EnsureLoaded(ct);
        return View();
    }

    public async Task<FallDetectionStatusView> Set(FallDetectionUpdateRequest request, CancellationToken ct)
    {
        UseCase.Admin(current);
        await new FallDetectionSettingsLoader(store, fallSwitch).EnsureLoaded(ct);
        var before = fallSwitch.Enabled;
        if (before == request.Enabled) return View();
        await store.Transaction(async () =>
        {
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = current.UserId, Action = "SET_FALL_DETECTION",
                EntityType = "FallDetection", CreatedAt = clock.UtcNow, ResultStatus = "SUCCESS",
                OldValuesJson = JsonSerializer.Serialize(new { enabled = before }), NewValuesJson = JsonSerializer.Serialize(new { enabled = request.Enabled }) }, ct);
            return true;
        }, ct);
        fallSwitch.Set(request.Enabled);
        return View();
    }

    /// <summary>Saved in SystemSetting so it survives a restart; running AI sessions pick it up on the next worker tick.</summary>
    public async Task<FallDetectionStatusView> SetParameters(FallDetectionParametersRequest request, CancellationToken ct)
    {
        UseCase.Admin(current);
        var requested = new FallDetectionParameters(request.SustainSeconds, request.ClearSeconds, request.MinConfidencePercent);
        if (!requested.Valid)
            throw new ApplicationException("FALL_PARAMETERS_INVALID",
                "Lying time must be 1-60 s, clear time 1-300 s and minimum confidence 0-100%.", 422);
        await store.Transaction(async () =>
        {
            var before = await FallDetectionSettingsLoader.Read(store, fallSwitch.Parameters, ct);
            var rows = await store.List<SystemSetting>(s => FallDetectionSettingKeys.All.Contains(s.SettingKey), ct);
            var now = clock.UtcNow;
            foreach (var (key, value) in new[] { (FallDetectionSettingKeys.SustainSeconds, requested.SustainSeconds),
                         (FallDetectionSettingKeys.ClearSeconds, requested.ClearSeconds),
                         (FallDetectionSettingKeys.MinConfidencePercent, requested.MinConfidencePercent) })
            {
                var row = rows.SingleOrDefault(r => r.SettingKey == key);
                var isNew = row is null;
                row ??= new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = key };
                row.SettingValue = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                row.ValueType = "INTEGER";
                row.UpdatedByUserId = current.UserId;
                row.UpdatedAt = now;
                if (isNew) await store.Add(row, ct);
                else await store.Update(row, ct);
            }
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = current.UserId, Action = "UPDATE_FALL_DETECTION_PARAMETERS",
                EntityType = "SystemSetting", CreatedAt = now, ResultStatus = "SUCCESS",
                OldValuesJson = JsonSerializer.Serialize(before), NewValuesJson = JsonSerializer.Serialize(requested) }, ct);
            return true;
        }, ct);
        fallSwitch.Use(requested);
        return View();
    }

    private FallDetectionStatusView View()
    {
        var p = fallSwitch.Parameters;
        return new(fallSwitch.Enabled, p.SustainSeconds, p.ClearSeconds, p.MinConfidencePercent);
    }
}

public enum FallIncidentOutcome { Created, Existing, Duplicate, Ended, Ignored, Unavailable }

public sealed record FallIncidentResult(FallIncidentOutcome Outcome, Guid? IncidentId = null, string? Reason = null);

/// <summary>Detail of an AI-originated Incident for the Operator board.</summary>
public sealed record IncidentDetectionView(Guid CameraId, string CameraName, DateTime DetectedAt, DateTime LastObservedAt, DateTime? EndedAt,
    decimal Confidence, string Method, bool HasEvidence);

/// <summary>
/// The sole approved AI Incident path (BR-19, BR-49–BR-53): a validated fall episode creates a FALLEN_PERSON Incident
/// directly, with its Camera/Zone source and evidence, and immediately dispatches TT-16 without human pre-confirmation.
/// No MonitoringRule, OperationalEvent or StaffReport is involved. While a FALLEN_PERSON Incident of the same Camera and
/// Zone is open, further episodes there do not create another Incident or Task.
/// </summary>
public sealed class FallenPersonIncidents(ISetupStore store, IClock clock, IncidentSlaPolicyService incidentSla, TaskDispatch dispatch,
    TaskNotifier notifier, IFallDetectionSchema schema)
{
    public const string IncidentTypeCode = "FALLEN_PERSON", ResponseTaskTypeCode = "TT-16", SourceType = "AI_DETECTION",
        DetectorCode = "FALLEN_PERSON_POSE_V1", DetectedNotice = "FALLEN_PERSON_DETECTED";
    private static readonly string[] EndedStatuses = ["CLOSED", "DISMISSED"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<FallIncidentResult> Observe(MonitoringCameraSnapshot camera, AiMeasurementBatch batch, AiFallObservation fall, CancellationToken ct)
    {
        if (!await schema.Ready(ct)) return new(FallIncidentOutcome.Unavailable, Reason: "FALL_SCHEMA_NOT_READY");
        var zone = camera.Zones.SingleOrDefault(z => z.ZoneId == fall.ZoneId && z.ConfigId == fall.ConfigId && z.ConfigVersion == fall.ConfigVersion);
        // Evidence from an older monitoring configuration is not validated for the current Zone.
        if (zone is null) return new(FallIncidentOutcome.Ignored, Reason: "CONFIGURATION_CHANGED");

        return await store.Transaction(async () =>
        {
            var observedAt = batch.CapturedAt;
            var known = (await store.List<IncidentDetection>(d => d.AiSessionId == batch.SessionId && d.EpisodeId == fall.EpisodeId, ct)).SingleOrDefault();
            if (known is not null)
            {
                if (observedAt > known.LastObservedAt) known.LastObservedAt = observedAt;
                var ended = fall.State == "CLEARED" && known.EndedAt is null;
                if (ended) known.EndedAt = known.LastObservedAt;
                await store.Update(known, ct);
                // The person getting up never closes the Incident: closure follows the verified TT-16 (BR-22).
                return new FallIncidentResult(ended ? FallIncidentOutcome.Ended : FallIncidentOutcome.Existing, known.IncidentId);
            }
            if (fall.State != "FALLEN") return new FallIncidentResult(FallIncidentOutcome.Ignored, Reason: "EPISODE_ALREADY_ENDED");

            var type = (await store.List<IncidentType>(t => t.Code == IncidentTypeCode, ct)).SingleOrDefault();
            if (type is null || type.Status != "ACTIVE") return new FallIncidentResult(FallIncidentOutcome.Ignored, Reason: "INCIDENT_TYPE_INACTIVE");

            var open = await OpenIncident(camera.CameraId, zone.ZoneId, ct);
            if (open is not null) return new FallIncidentResult(FallIncidentOutcome.Duplicate, open, "OPEN_INCIDENT_EXISTS");

            var cameraName = (await store.Find<Camera>(camera.CameraId, ct))?.Name ?? "Camera";
            var now = clock.UtcNow;
            var detectedAt = observedAt.AddMilliseconds(-Math.Clamp(batch.SourceElapsedMs - fall.StartedElapsedMs, 0, 3_600_000));
            var incident = new Incident { IncidentId = Guid.NewGuid(), IncidentTypeId = type.IncidentTypeId, ZoneId = zone.ZoneId,
                SourceType = SourceType, Status = "DETECTED", Title = Cut($"Fallen person — {zone.ZoneName}", 200),
                Description = Cut($"{cameraName} detected a person lying on the floor in {zone.ZoneName}.", 2000) };
            var policyError = await AssignSla(incident, ct);
            await store.Add(incident, ct);
            await store.Add(new IncidentDetection { IncidentId = incident.IncidentId, CameraId = camera.CameraId, ZoneId = zone.ZoneId,
                DetectorCode = DetectorCode, AiSessionId = batch.SessionId, EpisodeId = fall.EpisodeId, TrackId = fall.TrackId,
                DetectionMethod = fall.Method, Confidence = Math.Round((decimal)Math.Clamp(fall.Confidence, 0, 1), 4),
                DetectedAt = detectedAt, LastObservedAt = observedAt,
                MetadataJson = JsonSerializer.Serialize(new { batch.ContinuityId, batch.Sequence, batch.SourceElapsedMs, fall.StartedElapsedMs,
                    fall.Bbox, batch.ConfigurationFingerprint, zone.ConfigId, configurationVersion = zone.ConfigVersion,
                    videoSourceType = camera.Connection.SourceType }, Json) }, ct);
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), Action = "CREATE_AI_INCIDENT", EntityType = "Incident",
                EntityId = incident.IncidentId, Reason = DetectorCode, CreatedAt = now, ResultStatus = policyError is null ? "SUCCESS" : policyError,
                NewValuesJson = JsonSerializer.Serialize(new { entityName = incident.Title, cameraName, zone.ZoneName, incidentTypeCode = IncidentTypeCode, camera.CameraId, zone.ZoneId, fall.EpisodeId }, Json) }, ct);

            if (policyError is not null)
            {
                await notifier.IncidentPolicyException(incident, policyError, ct);
                return new FallIncidentResult(FallIncidentOutcome.Created, incident.IncidentId, policyError);
            }
            var task = await Respond(incident, ct);
            if (task is null)
            {
                await notifier.IncidentPolicyException(incident, "TASK_TYPE_MISSING_OR_AMBIGUOUS", ct);
                return new FallIncidentResult(FallIncidentOutcome.Created, incident.IncidentId, "TASK_TYPE_MISSING_OR_AMBIGUOUS");
            }
            await notifier.Send(DetectedNotice, "Fallen person detected",
                $"{zone.ZoneName}: {cameraName} detected a person lying on the floor. A Security Guard response has been dispatched.",
                task, await notifier.Operators(ct), "OPERATOR", ct, camera.CameraId);
            return new FallIncidentResult(FallIncidentOutcome.Created, incident.IncidentId);
        }, ct);
    }

    /// <summary>Stores the evidence token after the emergency response committed; evidence never delays dispatch.</summary>
    public Task AttachEvidence(Guid incidentId, string token, CancellationToken ct) => store.Transaction(async () =>
    {
        var detection = await store.Find<IncidentDetection>(incidentId, ct);
        if (detection is null || detection.EvidenceUrl is not null) return false;
        detection.EvidenceUrl = Cut(token, 1000);
        await store.Update(detection, ct);
        return true;
    }, ct);

    private async Task<Guid?> OpenIncident(Guid cameraId, Guid zoneId, CancellationToken ct)
    {
        var detections = await store.List<IncidentDetection>(d => d.CameraId == cameraId && d.ZoneId == zoneId, ct);
        if (detections.Count == 0) return null;
        var ids = detections.Select(d => d.IncidentId).ToList();
        return (await store.List<Incident>(i => ids.Contains(i.IncidentId) && i.ClosedAt == null && !EndedStatuses.Contains(i.Status), ct))
            .Select(i => (Guid?)i.IncidentId).FirstOrDefault();
    }

    private async Task<string?> AssignSla(Incident incident, CancellationToken ct)
    {
        try { await incidentSla.Assign(incident, ct); return null; }
        catch (ApplicationException error) when (error.Code is "INCIDENT_SLA_POLICY_MISSING" or "INCIDENT_SLA_POLICY_AMBIGUOUS" or "INCIDENT_SLA_POLICY_INVALID")
        {
            incident.StatusReason = error.Code;
            return error.Code;
        }
    }

    /// <summary>BR-52: one mandatory TT-16 Task, offered at once through the normal specialty/ring dispatch.</summary>
    private async Task<WorkTask?> Respond(Incident incident, CancellationToken ct)
    {
        var links = await store.List<IncidentTypeTaskType>(m => m.IncidentTypeId == incident.IncidentTypeId, ct);
        if (links.Count != 1) return null;
        var mappedId = links[0].TaskTypeId;
        var types = await store.List<TaskType>(t => t.TaskTypeId == mappedId && t.Code == ResponseTaskTypeCode, ct);
        if (types.Count != 1 || types[0].Status != "ACTIVE" || types[0].RequiredSpecialtyId == Guid.Empty) return null;
        var type = types[0];
        var snapshot = IncidentSlaPolicyService.ReadSnapshot(incident.SlaSnapshotJson)
            ?? throw new ApplicationException("INCIDENT_SLA_POLICY_INVALID", "Incident SLA snapshot is unavailable.", 503);
        var task = new WorkTask { TaskId = Guid.NewGuid(), IncidentId = incident.IncidentId, ZoneId = incident.ZoneId,
            OriginType = TaskOrigin.Incident, TaskTypeId = type.TaskTypeId, IsMandatory = true,
            Title = Cut(type.Name, 200), Description = type.Description is { Length: > 0 } d ? Cut(d, 4000) : incident.Description,
            Priority = snapshot.PriorityCode, Status = WorkTaskStatus.Offered,
            SlaPolicyId = snapshot.PolicyId, SlaSnapshotJson = JsonSerializer.Serialize(snapshot, IncidentSlaPolicyService.JsonOptions),
            ResponseDeadlineAt = snapshot.ResponseDeadlineAt, ResolutionDeadlineAt = snapshot.ResolutionDeadlineAt };
        // Incident-originated: always MANUAL Operator verification (§3.5.4).
        TaskVerificationRules.Initialize(task, type, snapshot.PriorityCode);
        await store.Add(task, ct);
        await dispatch.OfferIncidentTask(task, ct);
        return task;
    }

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];
}
