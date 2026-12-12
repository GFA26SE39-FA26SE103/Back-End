using System.Text.Json;
using System.Text.Json.Serialization;
using Supermarket.Domain;

namespace Supermarket.Application;

/// <summary>
/// Version history of an SLA policy. dbo.SLAPolicy keeps only the current values, so every version bump appends one AuditLog row
/// (entity type SLAPolicy) with the values before and after. Admins read it through GET /api/admin/audit-logs?entityType=SLAPolicy&amp;entityId=….
/// </summary>
internal static class SlaPolicyHistory
{
    public const string EntityType = "SLAPolicy";
    public const string Created = "CREATE_SLA_POLICY";
    public const string TimingUpdated = "UPDATE_SLA_POLICY";
    public const string EscalationUpdated = "UPDATE_SLA_ESCALATION";
    public const string AlertActionUpdated = "UPDATE_SLA_ALERT_ACTION";
    public const string AlertActionDeleted = "DELETE_SLA_ALERT_ACTION";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public sealed record Snapshot(int Version, bool IsEnabled, string PriorityCode, int ResponseTargetSec, int ResolutionTargetSec,
        int OfferTimeoutSec, int WarningPercent)
    {
        public string? EntityName { get; init; }
        public string? AlertLevel { get; init; }
        public IReadOnlyList<string>? WarningRoles { get; init; }
        public IReadOnlyList<string>? BreachRoles { get; init; }
    }

    public static Snapshot Of(SlaPolicy p) => new(p.Version, p.IsEnabled, p.PriorityCode, p.ResponseTargetSec, p.ResolutionTargetSec,
        p.OfferTimeoutSec, p.WarningPercent);

    /// <summary>Call inside the transaction that changed the policy, so a version never exists without its history row.</summary>
    public static async Task Record(ISetupStore store, ICurrentUser user, string action, SlaPolicy policy, Snapshot? before, Snapshot after,
        CancellationToken ct)
        => await store.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(), UserId = user.UserId, Action = action, EntityType = EntityType, EntityId = policy.PolicyId,
            OldValuesJson = before is null ? null : JsonSerializer.Serialize(before, Json),
            NewValuesJson = JsonSerializer.Serialize(after with { EntityName = await Name(store, policy, ct) }, Json),
            CreatedAt = DateTime.UtcNow, ResultStatus = "SUCCESS"
        }, ct);

    private static async Task<string?> Name(ISetupStore store, SlaPolicy policy, CancellationToken ct)
        => policy.EventTypeId is { } eventTypeId ? (await store.Find<OperationalEventType>(eventTypeId, ct))?.Name
            : policy.TaskTypeId is { } taskTypeId ? (await store.Find<TaskType>(taskTypeId, ct))?.Name
            : policy.IncidentTypeId is { } incidentTypeId ? (await store.Find<IncidentType>(incidentTypeId, ct))?.Name : null;
}
