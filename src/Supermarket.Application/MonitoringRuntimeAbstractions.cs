namespace Supermarket.Application;
public interface IAiMonitoringClient
{
    Task<AiPreviewStatusView> Start(MonitoringCameraSnapshot snapshot,Guid ownerId,CancellationToken ct);
    Task<AiMeasurementPage> Read(Guid cameraId,Guid ownerId,Guid? afterSessionId,long afterSequence,int limit,CancellationToken ct);
    Task Stop(Guid cameraId,Guid ownerId,CancellationToken ct);
    /// <summary>JPEG captured when a fall episode opened; null when the AI no longer holds it.</summary>
    Task<byte[]?> FallEvidence(Guid cameraId,Guid ownerId,Guid episodeId,CancellationToken ct)=>Task.FromResult<byte[]?>(null);
    Task<byte[]?> HazardEvidence(Guid cameraId,Guid ownerId,Guid episodeId,CancellationToken ct)=>Task.FromResult<byte[]?>(null);
    Task<byte[]?> EventEvidence(Guid cameraId,Guid ownerId,Guid sessionId,long sequence,CancellationToken ct)=>Task.FromResult<byte[]?>(null);
}
public interface IMonitoringSessionOwnership { bool IsMonitoringOwned(Guid cameraId); }
public interface IMonitoringRuntimeState { MonitoringCameraRuntimeView? Get(Guid cameraId); }
public interface IRecordedMonitoringReplay { Task Replay(Guid cameraId, Guid completedSessionId, CancellationToken ct); }
public interface IMonitoringSnapshotReader
{
    Task<MonitoringCameraSnapshot[]> ReadAll(CancellationToken ct);
    Task<bool> IsCurrent(MonitoringCameraSnapshot snapshot,Guid zoneId,CancellationToken ct);
    async Task<bool> IsCurrentAggregate(MonitoringCameraSnapshot[] snapshots,Guid zoneId,CancellationToken ct)
    {
        foreach(var snapshot in snapshots)
            if(!await IsCurrent(snapshot,zoneId,ct)) return false;
        return snapshots.Length>0;
    }
}
public interface IMonitoringIncidentQueries
{
    Task EnsureSchema(CancellationToken ct);
    Task<IncidentFeedView> PageForCamera(Guid cameraId,IncidentFeedQuery query,CancellationToken ct);
}
