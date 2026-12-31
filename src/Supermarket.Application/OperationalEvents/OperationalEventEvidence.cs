using System.Text.Json;
using System.Text.Json.Nodes;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record EventEvidenceView(string Priority, Guid CameraId, DateTime CapturedAt);
public sealed record EventEvidenceRecord(string Priority, Guid CameraId, Guid SessionId, long Sequence, DateTime CapturedAt, string Token);

/// <summary>At most one opening frame and one escalation frame, in the existing Event metadata.</summary>
public sealed class OperationalEventEvidence(ISetupStore store, ICurrentUser user, ITaskEvidenceStorage files)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static EventEvidenceRecord[] Read(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata)) return [];
        try
        {
            var root = JsonNode.Parse(metadata) as JsonObject;
            return (root?["evidenceFrames"]?.Deserialize<EventEvidenceRecord[]>(Json) ?? [])
                .Where(e => e is not null && (e.Priority is "WARNING" or "CRITICAL") && e.CameraId != Guid.Empty
                    && e.SessionId != Guid.Empty && e.Sequence > 0 && !string.IsNullOrWhiteSpace(e.Token))
                .DistinctBy(e => e.Priority).Take(2).ToArray();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return []; }
    }

    /// <summary>Checkout readings when the Event opened. Later writes, including the clearing one, describe a queue that has already gone.</summary>
    public const string OpeningCheckout = "openingCheckout";

    public static string KeepOpeningCheckout(string? previous, string current)
    {
        var root = JsonNode.Parse(current)!.AsObject();
        if (root["checkout"] is not JsonObject checkout) return current;
        JsonNode? opening = null;
        if (previous is null)
            opening = new JsonObject { ["queueCount"] = checkout["queueCount"]?.DeepClone(), ["staffedCounterCount"] = checkout["staffedCounterCount"]?.DeepClone() };
        else
            try { opening = (JsonNode.Parse(previous) as JsonObject)?[OpeningCheckout]?.DeepClone(); }
            catch (JsonException) { }
        if (opening is null) return current;
        root[OpeningCheckout] = opening;
        return root.ToJsonString(Json);
    }

    public static string Preserve(string? previous, string current)
    {
        var frames = Read(previous);
        if (frames.Length == 0) return current;
        var root = JsonNode.Parse(current)!.AsObject();
        root["evidenceFrames"] = JsonSerializer.SerializeToNode(frames, Json);
        return root.ToJsonString(Json);
    }

    public static EventEvidenceView[] Views(string? metadata) => Read(metadata)
        .Select(e => new EventEvidenceView(e.Priority, e.CameraId, DateTime.SpecifyKind(e.CapturedAt, DateTimeKind.Utc))).ToArray();

    public Task<bool> Attach(Guid eventId, EventEvidenceRecord frame, CancellationToken ct) => store.Transaction(async () =>
    {
        var row = await store.Find<OperationalEvent>(eventId, ct);
        if (row is null || row.CameraId != frame.CameraId || frame.Priority is not ("WARNING" or "CRITICAL")) return false;
        var existing = Read(row.MetadataJson);
        if (existing.Any(e => e.Priority == frame.Priority)) return false;
        var root = string.IsNullOrWhiteSpace(row.MetadataJson) ? new JsonObject() : JsonNode.Parse(row.MetadataJson)!.AsObject();
        root["evidenceFrames"] = JsonSerializer.SerializeToNode(existing.Append(frame).Take(2).ToArray(), Json);
        row.MetadataJson = root.ToJsonString(Json);
        await store.Update(row, ct);
        return true;
    }, ct);

    public async Task<EvidenceFile> Open(Guid eventId, string priority, CancellationToken ct)
    {
        UseCase.Viewer(user);
        var row = UseCase.Found(await store.Find<OperationalEvent>(eventId, ct));
        var frame = Read(row.MetadataJson).SingleOrDefault(e => e.Priority == priority);
        if (frame is null) throw Missing();
        return await files.Open(eventId, frame.Token, ct) ?? throw Missing();
    }

    private static ApplicationException Missing() => new("NOT_FOUND", "Event evidence is unavailable.", 404);
}
