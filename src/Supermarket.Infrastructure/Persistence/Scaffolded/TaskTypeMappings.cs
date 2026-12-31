namespace Supermarket.Infrastructure.Persistence.Scaffolded;

public sealed class IncidentTypeTaskType
{
    public Guid IncidentTypeId { get; set; }
    public Guid TaskTypeId { get; set; }
}

public sealed class StaffReportTaskType
{
    public Guid ReportId { get; set; }
    public Guid TaskTypeId { get; set; }
}

public sealed class OperationalEventTypeTaskType
{
    public Guid EventTypeId { get; set; }
    public Guid TaskTypeId { get; set; }
}
