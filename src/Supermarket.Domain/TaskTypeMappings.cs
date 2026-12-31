namespace Supermarket.Domain;

public sealed class IncidentTypeTaskType : Entity
{
    public Guid IncidentTypeId { get; set; }
    public Guid TaskTypeId { get; set; }
}

/// <summary>Task types the Staff member confirmed. The report's OriginalInputJson only records what was sent.</summary>
public sealed class StaffReportTaskType : Entity
{
    public Guid ReportId { get; set; }
    public Guid TaskTypeId { get; set; }
}

public sealed class OperationalEventTypeTaskType : Entity
{
    public Guid EventTypeId { get; set; }
    public Guid TaskTypeId { get; set; }
}
