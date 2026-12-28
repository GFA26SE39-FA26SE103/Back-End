using System.Text.Json;
using Supermarket.Domain;
namespace Supermarket.Application;

// The same Incident/detection/SLA/dispatch path as Fallen Person; no candidate table or approval step.
public sealed partial class FallenPersonIncidents
{
    public async Task<FallIncidentResult> Observe(MonitoringCameraSnapshot camera, AiMeasurementBatch batch, AiHazardObservation hazard, CancellationToken ct)
    {
        if (!await schema.Ready(ct)) return new(FallIncidentOutcome.Unavailable, Reason: "HAZARD_SCHEMA_NOT_READY");
        var code = hazard.Kind switch { "OBSTRUCTION" => "PATHWAY_OBSTRUCTION", "SPILL" => "SPILL_BROKEN_EQUIPMENT", _ => null };
        if (code is null || hazard.Kind == "SPILL" && hazard.AiVerdict != "SPILL") return new(FallIncidentOutcome.Ignored, Reason: "HAZARD_UNVERIFIED");
        var zone = camera.Zones.SingleOrDefault(z => z.ZoneId == hazard.ZoneId && z.ConfigId == hazard.ConfigId && z.ConfigVersion == hazard.ConfigVersion);
        var rule = zone?.Rules.SingleOrDefault(r => r.OutcomeType == "INCIDENT" && r.Code == code);
        if (zone is null || rule?.IncidentTypeId is null) return new(FallIncidentOutcome.Ignored, Reason: "CONFIGURATION_CHANGED");
        return await store.Transaction(async () =>
        {
            if (snapshots is not null && !await snapshots.IsCurrent(camera, zone.ZoneId, ct))
                return new FallIncidentResult(FallIncidentOutcome.Ignored, Reason: "CONFIGURATION_CHANGED");
            var known = (await store.List<IncidentDetection>(d => d.AiSessionId == batch.SessionId && d.EpisodeId == hazard.EpisodeId, ct)).SingleOrDefault();
            if (known is not null)
            {
                if (known.CameraId != camera.CameraId || known.ZoneId != zone.ZoneId) return new FallIncidentResult(FallIncidentOutcome.Ignored, Reason: "HAZARD_SOURCE_MISMATCH");
                if (batch.CapturedAt > known.LastObservedAt) known.LastObservedAt = batch.CapturedAt;
                var ended = hazard.State == "CLEARED" && known.EndedAt is null;
                if (ended && hazard.EndReason == "RECOVERED") known.EndedAt = known.LastObservedAt;
                if (ended) known.MetadataJson = Metadata(hazard, batch, camera, zone);
                await store.Update(known, ct);
                return new FallIncidentResult(ended ? FallIncidentOutcome.Ended : FallIncidentOutcome.Existing, known.IncidentId, known.EvidenceUrl is null && !ended ? "EVIDENCE_PENDING" : null);
            }
            using var settings = JsonDocument.Parse(rule.ParametersJson ?? "{}");
            var requiredConfidence = settings.RootElement.TryGetProperty("minConfidence", out var min) ? min.GetDouble() : (double)zone.Confidence;
            if (!double.IsFinite(hazard.Confidence) || hazard.Confidence < requiredConfidence || hazard.Confidence > 1)
                return new FallIncidentResult(FallIncidentOutcome.Ignored, Reason: "CONFIDENCE_TOO_LOW");
            if (hazard.State != "ACTIVE") return new FallIncidentResult(FallIncidentOutcome.Ignored, Reason: "EPISODE_ALREADY_ENDED");
            var type = await store.Find<IncidentType>(rule.IncidentTypeId.Value, ct);
            if (type is null || type.Status != "ACTIVE" || type.Code != code) return new FallIncidentResult(FallIncidentOutcome.Ignored, Reason: "INCIDENT_TYPE_INACTIVE");
            // Reuse the open Incident, including staff-reported incidents and detections from another camera in this Zone.
            var open = (await store.List<Incident>(i => i.ZoneId == zone.ZoneId && i.IncidentTypeId == type.IncidentTypeId
                && i.ClosedAt == null && i.Status != "CLOSED" && i.Status != "DISMISSED", ct)).FirstOrDefault();
            if (open is not null) return new FallIncidentResult(FallIncidentOutcome.Duplicate, open.IncidentId, "OPEN_INCIDENT_EXISTS");
            if (rule.CooldownSec > 0)
            {
                var last = (await store.List<Incident>(i => i.ZoneId == zone.ZoneId && i.IncidentTypeId == type.IncidentTypeId && i.ClosedAt != null, ct))
                    .MaxBy(i => i.ClosedAt);
                if (last?.ClosedAt is { } closed && (clock.UtcNow - closed).TotalSeconds < rule.CooldownSec)
                    return new FallIncidentResult(FallIncidentOutcome.Ignored, Reason: "COOLDOWN");
            }
            var cameraName = (await store.Find<Camera>(camera.CameraId, ct))?.Name ?? "Camera";
            var incident = new Incident { IncidentId = Guid.NewGuid(), IncidentTypeId = type.IncidentTypeId, ZoneId = zone.ZoneId,
                SourceType = SourceType, Status = "DETECTED", Title = Cut($"{type.Name} — {zone.ZoneName}", 200),
                Description = Cut($"{cameraName} detected {type.Name.ToLowerInvariant()} in {zone.ZoneName}.", 2000) };
            var policyError = await AssignSla(incident, ct);
            await store.Add(incident, ct);
            await store.Add(new IncidentDetection { IncidentId = incident.IncidentId, CameraId = camera.CameraId, ZoneId = zone.ZoneId,
                AiSessionId = batch.SessionId, EpisodeId = hazard.EpisodeId, TrackId = null, DetectionMethod = hazard.Kind,
                Confidence = Math.Round((decimal)hazard.Confidence, 4),
                DetectedAt = batch.CapturedAt.AddMilliseconds(-Math.Clamp(batch.SourceElapsedMs - hazard.StartedElapsedMs, 0, 3_600_000)),
                LastObservedAt = batch.CapturedAt, MetadataJson = Metadata(hazard, batch, camera, zone) }, ct);
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), Action = "CREATE_AI_INCIDENT", EntityType = "Incident", EntityId = incident.IncidentId,
                Reason = code, CreatedAt = clock.UtcNow, ResultStatus = policyError is null ? "SUCCESS" : policyError,
                NewValuesJson = JsonSerializer.Serialize(new { entityName = incident.Title, camera.CameraId, zone.ZoneId, hazard.EpisodeId, incidentTypeCode = code }, Json) }, ct);
            if (policyError is not null)
            {
                await notifier.IncidentPolicyException(incident, policyError, ct);
                return new FallIncidentResult(FallIncidentOutcome.Created, incident.IncidentId, policyError);
            }
            var links = await store.List<IncidentTypeTaskType>(m => m.IncidentTypeId == type.IncidentTypeId, ct);
            var ids = links.Select(m => m.TaskTypeId).Distinct().ToArray();
            var types = await store.List<TaskType>(t => ids.Contains(t.TaskTypeId), ct);
            if (ids.Length is 0 or >8 || types.Count != ids.Length || types.Any(t => t.Status != "ACTIVE" || t.RequiredSpecialtyId == Guid.Empty))
            {
                incident.StatusReason = "TASK_TYPE_MISSING_OR_AMBIGUOUS";
                await store.Update(incident, ct);
                await notifier.IncidentPolicyException(incident, incident.StatusReason, ct);
                return new FallIncidentResult(FallIncidentOutcome.Created, incident.IncidentId, incident.StatusReason);
            }
            foreach (var taskType in types.OrderBy(t => t.Code))
                await DispatchResponse(incident, taskType, ct, notifyCreated: true);
            return new FallIncidentResult(FallIncidentOutcome.Created, incident.IncidentId);
        }, ct);
    }
    private static string Metadata(AiHazardObservation h, AiMeasurementBatch b, MonitoringCameraSnapshot camera, MonitoringZoneSnapshot zone) =>
        JsonSerializer.Serialize(new { b.ContinuityId, b.Sequence, b.ConfigurationFingerprint, zone.ConfigId, configurationVersion = zone.ConfigVersion,
            h.Kind, h.Label, h.Bbox, h.BlockRatio, h.Texture, h.AiVerdict, h.VerificationReason, h.EndReason,
            h.StartedElapsedMs, h.OpenedElapsedMs, videoSourceType = camera.Connection.SourceType }, Json);
}
