using System.Text.Json;
using Supermarket.Domain;
namespace Supermarket.Application;

public sealed partial class MonitoringSetup
{
    private async Task<MonitoringReviewView> BuildReview(Guid zoneId, CancellationToken ct)
    {
        if(runtimeQueries is not null) await runtimeQueries.EnsureSchema(ct);
        var zone = UseCase.Found(await store.Find<Zone>(zoneId, ct));
        var configuration = await Configuration(zoneId, ct);
        var rules = (await store.List<MonitoringRule>(r => r.ConfigId == configuration.ConfigId, ct)).ToArray();
        if (rules.Length > 32) throw new ApplicationException("TOO_MANY_RULES", "A configuration supports at most 32 rules.");
        var eventTypes = (await store.List<OperationalEventType>(ct: ct)).ToDictionary(t => t.EventTypeId);
        var incidentTypes = rules.Any(r => r.OutcomeType == "INCIDENT")
            ? (await store.List<IncidentType>(ct: ct)).ToDictionary(t => t.IncidentTypeId) : new Dictionary<Guid, IncidentType>();
        var hazardIssues = await HazardDependencies(rules, incidentTypes, ct);
        var checkoutRules = rules.Where(r => r.Enabled && r.OutcomeType == "OPERATIONAL_EVENT"
            && r.EventTypeId is { } id && MonitoringPolicy.UsesCheckoutRuntime(eventTypes.GetValueOrDefault(id)?.Code, zone.ZoneType)).ToArray();
        var genericRules = rules.Except(checkoutRules).ToArray();
        var hasGenericRules = genericRules.Any(r => r.Enabled);
        var mappings = checkoutRules.Length == 0 || hasGenericRules
            ? await store.List<CameraZoneMapping>(m => m.ZoneId == zoneId && m.Status == "ACTIVE", ct) : [];
        var cameras = new Dictionary<Guid, Camera>();
        var connections = new Dictionary<Guid, CameraConnection>();
        foreach (var cameraId in mappings.Select(m => m.CameraId).Distinct())
        {
            cameras[cameraId] = UseCase.Found(await store.Find<Camera>(cameraId, ct));
            var connection = (await store.List<CameraConnection>(c => c.CameraId == cameraId, ct)).SingleOrDefault();
            if (connection is not null) connections[cameraId] = connection;
        }
        var view = ConfigurationView(configuration, rules, eventTypes, incidentTypes);
        if (checkoutRules.Length == 0)
            return EvaluateReview(zone, view, rules, eventTypes, mappings, cameras, connections, incidentTypes, hazardIssues);

        var issues = new List<MonitoringIssue>();
        var snapshots = new List<MonitoringRuleSnapshot>();
        foreach (var rule in checkoutRules.OrderBy(r => r.RuleId))
        {
            var type = eventTypes[rule.EventTypeId!.Value];
            try { MonitoringPolicy.ValidateForActivation(rule, type, requireDualThresholds: configuration.Status != "ACTIVE"); }
            catch (DomainException e) { issues.Add(new(e.Code, $"{type.Name}: {e.Message}")); }
            var definition = MonitoringPolicy.CheckoutRuntimeDefinition(rule, type);
            snapshots.Add(new(rule.RuleId, null, type.Code, type.Name, definition.Mode, definition.Unit,
                rule.WarningThreshold??0, rule.CriticalThreshold??0, rule.SustainSec, rule.CooldownSec,
                type.EventTypeId, type.Code, rule.ClearDurationSec, rule.OutcomeType, rule.ParametersJson));
        }
        CheckoutSnapshotPreparation.Prepared checkoutReview;
        try
        {
            checkoutReview = await CheckoutSnapshotPreparation.Read(store, checkout, zone, configuration, checkoutRules, snapshots.ToArray(), checkoutSchema, checkoutQueries, ct);
        }
        catch (ApplicationException e) when (e.Code is "CHECKOUT_SCHEMA_NOT_READY" or "CHECKOUT_LIMIT_EXCEEDED")
        {
            checkoutReview = new([], [], new Dictionary<Guid, CameraConnection>(), [new(e.Code, e.Message)], "");
        }
        issues.AddRange(checkoutReview.Issues);
        var generic = hasGenericRules ? EvaluateReview(zone, view, genericRules, eventTypes, mappings, cameras, connections, incidentTypes, hazardIssues) : null;
        if (generic is not null) issues.AddRange(generic.Issues);
        var cameraViews = (generic?.Cameras ?? []).Concat(checkoutReview.Cameras).GroupBy(c => c.CameraId).Select(g =>
        {
            var first = g.First();
            return first with { Ready = g.All(c => c.Ready), Issues = g.SelectMany(c => c.Issues).Distinct().ToArray() };
        }).OrderBy(c => c.CameraId).ToArray();
        var blockers = issues.Distinct().ToArray();
        var warnings = (generic?.Warnings ?? ["Activation requests backend-owned monitoring; verify runtime separately."])
            .Concat(new[] { "Checkout camera lane ROIs are display previews only; checkout evaluation uses the independent lane/staff/service mapping." }).ToList();
        if (checkoutReview.Cameras.Any(c => c.SourceType == "RECORDED"))
            warnings.Add("Recorded video is a controlled test source, not live operational CCTV.");
        return new(view, StoreSetup.View(zone), cameraViews, blockers, warnings.Distinct().ToArray(), blockers.Length == 0);
    }

    // Dashboard and activation share saved-data readiness. Operational health is reported separately.
    internal static MonitoringReviewView EvaluateReview(Zone zone, MonitoringConfigurationView configuration,
        MonitoringRule[] rules, IReadOnlyDictionary<Guid, OperationalEventType> eventTypes, IEnumerable<CameraZoneMapping> mappings,
        IReadOnlyDictionary<Guid, Camera> cameraRecords, IReadOnlyDictionary<Guid, CameraConnection> connections,
        IReadOnlyDictionary<Guid, IncidentType>? incidentTypes = null, IEnumerable<MonitoringIssue>? hazardIssues = null)
    {
        var issues = new List<MonitoringIssue>();
        if (hazardIssues is not null) issues.AddRange(hazardIssues);
        if (zone.Status != "ACTIVE") issues.Add(new("ZONE_INACTIVE", "Activate the zone before monitoring."));
        try { MonitoringPolicy.Confidence(configuration.ConfidenceThreshold); }
        catch (DomainException e) { issues.Add(new(e.Code, e.Message)); }
        var enabled = rules.Where(r => r.Enabled).ToArray();
        var densityEnabled = false;
        if (enabled.Length == 0) issues.Add(new("NO_ENABLED_RULES", "Enable at least one supported AI rule."));
        foreach (var rule in enabled)
        {
            if (rule.OutcomeType == "INCIDENT")
            {
                var incident = rule.IncidentTypeId is { } incidentId ? incidentTypes?.GetValueOrDefault(incidentId) : null;
                if (incident is null) { issues.Add(new("INCIDENT_TYPE_MISSING", "A rule's incident type no longer exists.")); continue; }
                try { HazardRulePolicy.Validate(rule, incident, configuration.ConfidenceThreshold); }
                catch (DomainException e) { issues.Add(new(e.Code, $"{incident.Name}: {e.Message}")); }
                continue;
            }
            if(rule.OutcomeType!="OPERATIONAL_EVENT") { issues.Add(new("MONITORING_OUTCOME_INVALID", "Monitoring rules must target operational events.")); continue; }
            var type = rule.EventTypeId is { } eventTypeId ? eventTypes.GetValueOrDefault(eventTypeId) : null;
            if (type is null) { issues.Add(new("OPERATIONAL_EVENT_TYPE_MISSING", "A rule's operational event type no longer exists.")); continue; }
            if (type.Code == "EXCESSIVE_WAIT" && zone.ZoneType != "CHECKOUT")
                issues.Add(new("CHECKOUT_ZONE_REQUIRED", "Waiting-time monitoring requires a checkout zone and Service ROI."));
            if (type.Code == "LONG_QUEUE" && zone.ZoneType != "CHECKOUT")
                issues.Add(new("CHECKOUT_ZONE_REQUIRED", "Long Queue monitoring requires a checkout zone; use Overcrowding / Congestion for other areas."));
            try { MonitoringPolicy.ValidateForActivation(rule, type, requireDualThresholds: configuration.Status != "ACTIVE"); }
            catch (DomainException e) { issues.Add(new(e.Code, $"{type.Name}: {e.Message}")); }
            densityEnabled |= MonitoringPolicy.RuntimeDefinition(rule, type).Mode == MonitoringPolicy.DensityMode;
        }
        var cameras = MappedCameras(zone, mappings, cameraRecords, connections);
        if (cameras.Select(c => c.CameraId).Distinct().Count() > 1)
            issues.Add(new("MEASUREMENT_SOURCE_AMBIGUOUS", "Keep exactly one active camera source for this zone; multiple ROIs on that camera are allowed."));
        if (cameras.Length == 0 || cameras.Any(c => !c.Ready))
            issues.Add(new("CAMERA_NOT_READY", "Every active ROI needs a valid polygon and a tested, enabled AI-compatible camera source."));
        if (densityEnabled && !MonitoringPolicy.ValidDensityArea(zone.AreaM2))
            issues.Add(new("DENSITY_AREA_REQUIRED", "Enter the zone area in Store layout before activating Congestion."));
        // The AI reports the busiest ROI, not a sum, so one ROI must cover the measured area.
        if (densityEnabled && cameras.Length > 1)
            issues.Add(new("DENSITY_SINGLE_ROI_REQUIRED", "Congestion needs exactly one active ROI covering the zone area."));
        var warnings = new List<string>();
        if (cameras.Any(c => c.SourceType == "RECORDED")) warnings.Add("Recorded video is a controlled test source, not live operational CCTV.");
        warnings.Add("Activation requests backend-owned monitoring. Check runtime separately; an ACTIVE configuration does not guarantee usable measurements.");
        return new(configuration, StoreSetup.View(zone), cameras, issues.ToArray(), warnings.ToArray(), issues.Count == 0);
    }

    private async Task<MonitoringIssue[]> HazardDependencies(MonitoringRule[] rules, IReadOnlyDictionary<Guid, IncidentType> incidentTypes, CancellationToken ct)
    {
        var issues = new List<MonitoringIssue>();
        if (rules.Any(r => r.Enabled && r.OutcomeType == "INCIDENT" && r.IncidentTypeId is { } typeId
                && HazardRulePolicy.Mode(incidentTypes.GetValueOrDefault(typeId)?.Code) == HazardRulePolicy.Obstruction)
            && (await ObstructionObjectCatalog.ActivePrompts(store, ct)).Length == 0)
            issues.Add(new("OBSTRUCTION_OBJECTS_MISSING", "Add at least one active obstruction object before enabling pathway obstruction."));
        foreach (var id in rules.Where(r => r.Enabled && r.OutcomeType == "INCIDENT" && r.IncidentTypeId is not null)
            .Select(r => r.IncidentTypeId!.Value).Distinct())
        {
            var policies = await store.List<SlaPolicy>(p => p.IsEnabled && p.ProblemDomain == "INCIDENT" && p.IncidentTypeId == id, ct);
            if (policies.Count != 1)
                issues.Add(new(policies.Count == 0 ? "INCIDENT_SLA_POLICY_MISSING" : "INCIDENT_SLA_POLICY_AMBIGUOUS",
                    "Each enabled hazard rule requires exactly one enabled incident SLA policy."));
            else
            {
                var p = policies[0];
                if (p.PolicyId == Guid.Empty || p.Version <= 0 || p.PriorityCode is not ("LOW" or "MEDIUM" or "HIGH" or "CRITICAL")
                    || p.ResponseTargetSec <= 0 || p.ResolutionTargetSec < p.ResponseTargetSec
                    || p.OfferTimeoutSec <= 0 || p.WarningPercent is <= 0 or >= 100)
                    issues.Add(new("INCIDENT_SLA_POLICY_INVALID", "The hazard incident SLA policy is invalid."));
            }
            var links = await store.List<IncidentTypeTaskType>(m => m.IncidentTypeId == id, ct);
            var ids = links.Select(m => m.TaskTypeId).Distinct().ToArray();
            if (ids.Length is 0 or > 8)
            {
                issues.Add(new("TASK_TYPE_MISSING_OR_AMBIGUOUS", "A hazard incident requires 1–8 mapped active response task types."));
                continue;
            }
            var types = await store.List<TaskType>(t => ids.Contains(t.TaskTypeId), ct);
            if (types.Count != ids.Length || types.Any(t => t.Status != "ACTIVE" || t.RequiredSpecialtyId == Guid.Empty))
                issues.Add(new("TASK_TYPE_MISSING_OR_AMBIGUOUS", "Activate every mapped hazard response task type and correct its specialty."));
        }
        return issues.ToArray();
    }

    internal static MonitoringCameraView[] MappedCameras(Zone zone, IEnumerable<CameraZoneMapping> mappings,
        IReadOnlyDictionary<Guid, Camera> cameraRecords, IReadOnlyDictionary<Guid, CameraConnection> connections)
    {
        var cameras = new List<MonitoringCameraView>();
        foreach (var mapping in mappings.Where(m => m.ZoneId == zone.ZoneId && m.Status == "ACTIVE"))
        {
            var camera = UseCase.Found(cameraRecords.GetValueOrDefault(mapping.CameraId));
            var connection = connections.GetValueOrDefault(camera.CameraId);
            var problems = new List<MonitoringIssue>();
            Point[] roi = [];
            try
            {
                Rules.SameFloor(camera, zone);
                var points = JsonSerializer.Deserialize<Point[]>(mapping.RoiPolygon) ?? [];
                Rules.Polygon(points);
                roi = points;
            }
            catch (JsonException) { problems.Add(new("ROI_INVALID", "Save a valid camera-frame ROI.")); }
            catch (DomainException e) { problems.Add(new(e.Code, e.Message)); }
            if (camera.Status != "ACTIVE") problems.Add(new("CAMERA_NOT_ACTIVE", "Activate the camera."));
            if (connection is null) problems.Add(new("CONNECTION_MISSING", "Configure a video source."));
            else
            {
                try { Rules.Connection(connection); }
                catch (DomainException e) { problems.Add(new(e.Code, "Fix the video source configuration.")); }
                if (!connection.IsEnabled || connection.LastTestResult != "SUCCESS" || connection.LastTestedAt is null)
                    problems.Add(new("CONNECTION_NOT_READY", "Test and enable the current video source."));
                if (!(connection.SourceType == "LIVE" && connection.Protocol is "HTTP" or "RTSP" or "HLS")
                    && !(connection.SourceType == "RECORDED" && connection.Protocol == "FILE"))
                    problems.Add(new("AI_SOURCE_UNSUPPORTED", "AI requires live HTTP/RTSP/HLS or uploaded recorded video."));
            }
            cameras.Add(new(camera.CameraId, camera.Code, camera.Name, camera.Status, mapping.Status, roi, connection?.SourceType, connection?.Protocol,
                connection?.IsEnabled ?? false, connection?.LastTestResult, connection?.LastTestedAt, problems.Count == 0, problems.ToArray()));
        }
        return cameras.ToArray();
    }
}
