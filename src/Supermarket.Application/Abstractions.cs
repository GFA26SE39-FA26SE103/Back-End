using System.Linq.Expressions;
using Supermarket.Domain;
namespace Supermarket.Application;

public interface ISetupStore
{
    Task<bool> StaffingReady(CancellationToken ct) => Task.FromResult(true);
    Task<T?> Find<T>(Guid id, CancellationToken ct = default) where T : Entity, new();
    Task<List<T>> List<T>(Expression<Func<T, bool>>? filter = null, CancellationToken ct = default) where T : Entity, new();
    async Task<int> Count<T>(Expression<Func<T, bool>> filter, CancellationToken ct = default) where T : Entity, new()
        => (await List(filter, ct)).Count;
    Task Add<T>(T entity, CancellationToken ct = default) where T : Entity, new();
    Task Update<T>(T entity, CancellationToken ct = default) where T : Entity, new();
    Task Remove<T>(T entity, CancellationToken ct = default) where T : Entity, new();
    Task<TResult> Transaction<TResult>(Func<Task<TResult>> work, CancellationToken ct = default);
}
public interface IClock
{
    DateTime UtcNow
    {
        get;
    }
}
public interface ICurrentUser
{
    Guid UserId
    {
        get;
    }
    string Role
    {
        get;
    }
}
public interface IPasswordService
{
    string Hash(string password); bool Verify(string hash, string password);
}
public interface ITokenIssuer
{
    LoginResponse Issue(UserView user, string passwordHash);
}
public interface ICredentialProtector
{
    string Protect(string secret); string Unprotect(string secret);
}
public sealed record ProbeResult(bool Success, string Code, bool? ProcessingAvailable = null, IReadOnlyCollection<string>? VisualIssues = null);
public sealed record PreviewFrame(byte[] Bytes, string ContentType);
public sealed record FrameAnalysisResult(bool ProcessingAvailable, IReadOnlyCollection<string> Issues);
public interface ICameraStream
{
    Task<ProbeResult> Test(CameraConnection connection, CancellationToken ct);
    /// <summary>Checks source connectivity independently of AI frame analysis.</summary>
    Task<ProbeResult> TestConnection(CameraConnection connection, CancellationToken ct) => Test(connection, ct);
    Task<PreviewFrame> Preview(CameraConnection connection, CancellationToken ct);
}
public interface IMediaGateway
{
    Task<PlaybackEndpoint> EnsurePlayback(CameraConnection connection, CancellationToken ct);
}
public sealed record PlaybackEndpoint(string Transport, string Url);
public interface IFrameHealthAnalyzer
{
    Task<FrameAnalysisResult> Analyze(PreviewFrame frame, CancellationToken ct);
}
public sealed class ApplicationException(string code, string message, int status = 409) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}
public static class UseCase
{
    public static void Admin(ICurrentUser user)
    {
        if (user.Role != "ADMIN")
            throw new ApplicationException("FORBIDDEN", "Admin permission is required.", 403);
    }
    /// <summary>Read-only store, floor, zone and camera data used by operational screens.</summary>
    public static void Viewer(ICurrentUser user)
    {
        if (user.Role is not ("ADMIN" or "OPERATOR" or "MANAGER"))
            throw new ApplicationException("FORBIDDEN", "Operational read access is required.", 403);
    }
    /// <summary>Live AI camera view; it uses a limited AI-service session, so only Admin and Operator.</summary>
    public static void LiveView(ICurrentUser user)
    {
        if (user.Role is not ("ADMIN" or "OPERATOR"))
            throw new ApplicationException("FORBIDDEN", "Live camera access is required.", 403);
    }
    /// <summary>Staff mobile routes; they only return the caller's own shifts, offers, tasks and notifications.</summary>
    public static void Staff(ICurrentUser user)
    {
        if (user.Role != "STAFF")
            throw new ApplicationException("FORBIDDEN", "Staff access is required.", 403);
    }
    /// <summary>Manual task assignment after escalation belongs to the Operator.</summary>
    public static void Operator(ICurrentUser user)
    {
        if (user.Role != "OPERATOR")
            throw new ApplicationException("FORBIDDEN", "Operator access is required.", 403);
    }
    /// <summary>Shift planning and SWAP/COVER approval belong to the Manager.</summary>
    public static void Manager(ICurrentUser user)
    {
        if (user.Role != "MANAGER")
            throw new ApplicationException("FORBIDDEN", "Manager access is required.", 403);
    }
    public static T Found<T>(T? entity) where T : class => entity ?? throw new ApplicationException("NOT_FOUND", "The resource was not found.", 404);
    public static void Unique(bool duplicate)
    {
        if (duplicate)
            throw new ApplicationException("DUPLICATE", "A resource with these identifiers already exists.");
    }
}
