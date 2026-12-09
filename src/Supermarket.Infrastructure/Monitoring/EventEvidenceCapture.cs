using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Supermarket.Application;

namespace Supermarket.Infrastructure.Monitoring;

public static class EventEvidenceCapture
{
    // Event/Task changes have already committed. Capture is best effort and time-bounded.
    public static async Task Save(IServiceProvider services, IncidentWriteResult result, Guid cameraId,
        Guid ownerId, AiMeasurementBatch batch, CancellationToken ct)
    {
        if (result.OperationalEventId is not { } eventId || result.EvidencePriority is not { } priority
            || result.EvidenceCameraId is { } sourceCamera && sourceCamera != cameraId
            || services.GetService<ITaskEvidenceStorage>() is not { } storage
            || services.GetService<OperationalEventEvidence>() is not { } evidence) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var jpeg = await services.GetRequiredService<IAiMonitoringClient>()
                .EventEvidence(cameraId, ownerId, batch.SessionId, batch.Sequence, timeout.Token);
            if (jpeg is null) return;
            using var content = new MemoryStream(jpeg, writable: false);
            var stored = await storage.Save(eventId, content, "event-evidence.jpg", "image/jpeg", jpeg.Length, timeout.Token);
            var attached = await evidence.Attach(eventId,
                new(priority, cameraId, batch.SessionId, batch.Sequence, batch.CapturedAt, stored.Token), timeout.Token);
            if (!attached) await storage.Delete(eventId, stored.Token, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            // Do not log provider URLs, credentials, or tokens.
            services.GetService<ILoggerFactory>()?.CreateLogger("EventEvidence")
                .LogWarning("Evidence capture unavailable for event {EventId} ({ErrorType}).", eventId, error.GetType().Name);
        }
    }
}
