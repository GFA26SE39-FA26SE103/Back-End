namespace Supermarket.Application;

public sealed record ResponseTaskTypeView(Guid TaskTypeId, string Code, string Name, string? Description, Guid? RequiredSpecialtyId, string Status = "ACTIVE");

/// <summary>TargetRoleCode applies only to the WARNING notification (OPERATOR or MANAGER; null = Operator).</summary>
public sealed record AutomaticTaskPolicyRequest(bool IsEnabled, string? Title, string? Instructions, string? TaskTypeCode = null, string? TargetRoleCode = null);
public sealed record ResponsePolicySaveRequest(bool IsEnabled, int? ExpectedVersion, AutomaticTaskPolicyRequest? Action);
public sealed record ResponsePolicyDeleteRequest(int ExpectedVersion);

public sealed record AutomaticTaskPolicyView(
    Guid ActionId,
    bool IsEnabled,
    string ActionType,
    string ExecutionMode,
    string? Title,
    string? Instructions,
    string? TaskTypeCode,
    string? TargetRoleCode = null);

public sealed record ResponsePolicyView(
    Guid PolicyId,
    Guid RuleId,
    string EventPriority,
    bool IsEnabled,
    int Version,
    DateTime UpdatedAt,
    AutomaticTaskPolicyView? Action,
    bool ReadyForAutomaticTask,
    IReadOnlyList<string> Issues);
