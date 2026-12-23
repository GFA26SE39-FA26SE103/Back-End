using System.ComponentModel.DataAnnotations;
using Supermarket.Domain;
namespace Supermarket.Application;

public sealed record LoginRequest([Required, EmailAddress, MaxLength(255)] string Email, [Required, MaxLength(128)] string Password);
public sealed record LoginResponse(string AccessToken, DateTime ExpiresAt, UserView User,
    bool PasswordChangeRequired = false, string? PasswordChangeToken = null);
public sealed record UserView(Guid UserId, string Email, string FullName, Guid RoleId, string Role, string Status,
    Guid? SpecialtyId = null, string? SpecialtyCode = null, string? SpecialtyName = null,
    bool MustChangePassword = false, DateTime? TemporaryPasswordExpiresAt = null, string? InvitationEmailStatus = null);
public sealed record CreateUserRequest([Required, EmailAddress, MaxLength(255)] string Email,
    [MinLength(8, ErrorMessage = Rules.PasswordRequirement),
     MaxLength(128, ErrorMessage = "Password is too long. Please use a shorter password.")] string? Password,
    [Required, MaxLength(150)] string FullName, Guid RoleId, Guid? SpecialtyId = null);
public sealed record UpdateUserRequest([Required, MaxLength(150)] string FullName, Guid RoleId, Guid? SpecialtyId = null);
public sealed record StaffSpecialtyView(Guid SpecialtyId, string Code, string Name, string? Description);
public sealed record StoreRequest([Required, MaxLength(50)] string Code, [Required, MaxLength(150)] string Name, [MaxLength(500)] string? Address, string Status = "ACTIVE");
public sealed record FloorRequest(int FloorNumber, [Required, MaxLength(100)] string Name, [MaxLength(1000)] string? MapAssetUrl, int? MapWidth, int? MapHeight);
public sealed record FloorDetailsRequest(int FloorNumber, [Required, MaxLength(100)] string Name);
public sealed record ZoneRequest([Required, MaxLength(50)] string Code, [Required, MaxLength(100)] string Name, [MaxLength(50)] string? ZoneType, [Required] Point[] MapPolygon, string Status = "ACTIVE", [MaxLength(7)] string? ColorHex = null)
{
    [MaxLength(ZoneAdjacencies.MaxAdjacentZones)]
    public Guid[]? AdjacentZoneIds { get; init; }

    private decimal? areaM2;

    public decimal? AreaM2
    {
        get => areaM2;
        init
        {
            areaM2 = value;
            AreaM2Specified = true;
        }
    }

    internal bool AreaM2Specified { get; private init; }
}
public sealed record CameraRequest([Required, MaxLength(50)] string Code, [Required, MaxLength(100)] string Name, [MaxLength(100)] string? Manufacturer, [MaxLength(100)] string? Model, [MaxLength(150)] string? SerialNumber, DateTime InstalledAt, DateTime WarrantyExpiresAt, decimal? MapX, decimal? MapY, decimal? MapRotationDeg, string Status = "INACTIVE", Guid? FloorId = null, bool ClearFloorMappings = false);
public sealed record ConnectionRequest([Required] string SourceType, [Required] string Protocol, [Required, MaxLength(1000)] string StreamUri, [MaxLength(1000)] string? SnapshotUri = null, [MaxLength(150)] string? Username = null, [MaxLength(128)] string? Password = null, bool PreservePassword = false);
public sealed record ConnectionView(Guid ConnectionId, Guid CameraId, string SourceType, string Protocol, string StreamUri, string? SnapshotUri, string? Username, bool HasCredentials, bool IsEnabled, DateTime? LastTestedAt, string? LastTestResult, string? LastTestMessage, DateTime UpdatedAt);
public sealed record CameraPlaybackView(Guid CameraId, string Transport, string Url);
public sealed record MappingRequest([Required] Point[] RoiPolygon, string Status = "ACTIVE");
public sealed record MappingView(Guid CameraZoneId, Guid CameraId, Guid ZoneId, Point[] RoiPolygon, string Status);
public sealed record ZoneView(Guid ZoneId, Guid FloorId, string Code, string Name, string? ZoneType, Point[] MapPolygon, string? ColorHex, int MinStaff, string Status, DateTime UpdatedAt, decimal? AreaM2 = null);
public sealed record ZoneDependencyView(string Kind, string Label, int Count);
public sealed record ZoneRuleUsageView(Guid RuleId, string Name, bool Enabled);
public sealed record ZoneMonitoringUsageView(string Name, string Status, ZoneRuleUsageView[] Rules);
public sealed record ZoneUsageView(ZoneDependencyView[] Dependencies, ZoneMonitoringUsageView? Monitoring, string[] RecentStaffNames);
public sealed record MonitoringRequest([Required, MaxLength(100)] string Name, decimal ConfidenceThreshold = .5m,
    [Required] MonitoringRuleRequest[]? Rules = null, DateTime? ExpectedUpdatedAt = null);
public sealed record ResolveRequest([Required, MaxLength(1000)] string ResolutionNote);
