namespace Supermarket.Domain;

public sealed class IncidentTypeTaskType : Entity
{
    public Guid IncidentTypeId { get; set; }
    public Guid TaskTypeId { get; set; }
}

public sealed class OperationalEventTypeTaskType : Entity
{
    public Guid EventTypeId { get; set; }
    public Guid TaskTypeId { get; set; }
}
