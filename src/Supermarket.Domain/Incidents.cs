namespace Supermarket.Domain;

public sealed class Incident : TrackedEntity
{
    public Guid IncidentId { get; set; }
    public Guid IncidentTypeId { get; set; }
    public Guid ZoneId { get; set; }
    public Guid? StaffReportId { get; set; }
    public Guid? ReportedByUserId { get; set; }
    public string SourceType { get; set; } = "STAFF_REPORT";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string Status { get; set; } = "DETECTED";
    public string? StatusReason { get; set; }
    public DateTime? ClosedAt { get; set; }
    public Guid? SlaPolicyId { get; set; }
    public string? SlaSnapshotJson { get; set; }
    public DateTime? ResolutionDeadlineAt { get; set; }
    public DateTime? MitigatedAt { get; set; }
}

/// <summary>Source and evidence of an AI-originated FALLEN_PERSON Incident (BR-51). One row per Incident.</summary>
public sealed class IncidentDetection : TrackedEntity
{
    public Guid IncidentId { get; set; }
    public Guid CameraId { get; set; }
    public Guid ZoneId { get; set; }
    public string DetectorCode { get; set; } = "";
    public Guid AiSessionId { get; set; }
    public Guid EpisodeId { get; set; }
    public int TrackId { get; set; }
    public string DetectionMethod { get; set; } = "";
    public decimal Confidence { get; set; }
    public DateTime DetectedAt { get; set; }
    public DateTime LastObservedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public string? EvidenceUrl { get; set; }
    public string? MetadataJson { get; set; }
}

public sealed class OperationalEvent : Entity
{
    public Guid EventId { get; set; }
    public Guid CameraId { get; set; }
    public Guid ZoneId { get; set; }
    public Guid? RuleId { get; set; }
    public Guid EventTypeId { get; set; }
    public decimal MetricValue { get; set; }
    public string Priority { get; set; } = "INFO";
    public DateTime DetectedAt { get; set; }
    public DateTime LastObservedAt { get; set; }
    public DateTime? ClearedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? MetadataJson { get; set; }
    public string Status { get; set; } = "OBSERVED";
    public DateTime CreatedAt { get; set; }
}

public sealed class OperationalEventType : TrackedEntity
{
    public Guid EventTypeId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string MeasurementType { get; set; } = "";
    public string Status { get; set; } = "ACTIVE";
}
