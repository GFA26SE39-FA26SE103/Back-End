using System;

namespace Supermarket.Infrastructure.Persistence.Scaffolded;

/// <summary>dbo.IncidentDetection (migration 20261203_01). Mapping lives in AppDbContext.Extensions.cs until the next scaffold.</summary>
public partial class IncidentDetection
{
    public Guid IncidentId { get; set; }

    public Guid CameraId { get; set; }

    public Guid ZoneId { get; set; }

    public string DetectorCode { get; set; } = null!;

    public Guid AiSessionId { get; set; }

    public Guid EpisodeId { get; set; }

    public int TrackId { get; set; }

    public string DetectionMethod { get; set; } = null!;

    public decimal Confidence { get; set; }

    public DateTime DetectedAt { get; set; }

    public DateTime LastObservedAt { get; set; }

    public DateTime? EndedAt { get; set; }

    public string? EvidenceUrl { get; set; }

    public string? MetadataJson { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public virtual Incident Incident { get; set; } = null!;

    public virtual Camera Camera { get; set; } = null!;

    public virtual Zone Zone { get; set; } = null!;
}
