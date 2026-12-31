using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using AppError=Supermarket.Application.ApplicationException;
namespace Supermarket.Infrastructure.Ai;

public sealed class AiMonitoringClient(HttpClient http,IOptions<AiPreviewOptions> configured,ICredentialProtector secrets,
    FallDetectionSwitch? fallSwitch=null):IAiMonitoringClient
{
    private const int MaxFallEvidenceBytes=4*1024*1024;
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web) { PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower };
    private static readonly HashSet<string> Codes=["AI_SESSION_CAPACITY","AI_SESSION_OWNER_MISMATCH","AI_SESSION_MONITORING_OWNED","AI_SERVICE_UNAUTHORIZED","AI_REQUEST_INVALID","AI_PREVIEW_NOT_RUNNING","AI_PREVIEW_FAILED","AI_SOURCE_TIME_INVALID","AI_RECORDED_VIDEO_INVALID","AI_RECORDED_VIDEO_DOWNLOAD_FAILED","CAMERA_STREAM_UNAVAILABLE","AI_HAZARD_DETECTION_UNAVAILABLE","AI_HAZARD_VERIFICATION_UNAVAILABLE"];
    private readonly AiPreviewOptions options=configured.Value;
    public Task<AiPreviewStatusView> Start(MonitoringCameraSnapshot snapshot,Guid ownerId,CancellationToken ct)
    {
        var connection=snapshot.Connection;
        var checkouts=snapshot.CheckoutMappings??[];
        if(snapshot.Zones.Length>128 || snapshot.Zones.Sum(z=>1+(z.AdditionalRois?.Length??0))>128
            || checkouts.Length>128 || snapshot.Zones.Length+checkouts.Length==0) throw Invalid();
        var body=new Dictionary<string,object?> {
            ["protocol_version"]=checkouts.Length==0?1:2,["owner_id"]=ownerId,["configuration_fingerprint"]=snapshot.Fingerprint,
            ["stream_url"]=options.SourceUrl(connection),["source_type"]=connection.SourceType,["username"]=connection.Username,
            ["password"]=connection.CredentialSecretRef is null?null:secrets.Unprotect(connection.CredentialSecretRef),
            ["model"]=options.Model,["tracker"]=options.Tracker,["classes"]=options.Classes,["device"]=options.Device,["half"]=options.Half,
            ["confidence"]=snapshot.Zones.Select(z=>z.Confidence).Concat(checkouts.Select(m=>m.Confidence)).Min(),
            ["zones"]=snapshot.Zones.Select(z=> {
                var item=new Dictionary<string,object> { ["zone_id"]=z.ZoneId,["config_id"]=z.ConfigId,
                    ["config_version"]=z.ConfigVersion,["roi_polygon"]=z.Roi,["confidence"]=z.Confidence,
                    ["queue_enabled"]=z.Rules.Any(r=>r.Mode=="QUEUE_LENGTH") };
                if(z.AdditionalRois is { Length: > 0 }) item["additional_roi_polygons"]=z.AdditionalRois;
                return item;
            }).ToArray()
        };
        // Sent only while the switch is on: the AI then loads the pose model; an AI without fall detection rejects the field.
        if(fallSwitch is { Enabled: true })
        {
            var falls=fallSwitch.Parameters;
            body["fall_detection"]=new { sustain_seconds=falls.SustainSeconds,clear_seconds=falls.ClearSeconds,min_confidence=falls.MinConfidencePercent/100.0 };
        }
        AddHazards(body,snapshot);
        // Do not add new fields to legacy v1 requests: the existing AI contract is strict.
        if(checkouts.Length>0) body["checkout_mappings"]=checkouts.Select(m=>new { mapping_id=m.MappingId,counter_id=m.CounterId,
            zone_id=m.ZoneId,config_id=m.ConfigId,config_version=m.ConfigVersion,mapping_version=m.MappingVersion,
            lane_roi=m.LaneRoi,staff_roi=m.StaffRoi,service_roi=m.ServiceRoi,
            is_queue_source=m.IsQueueSource,confidence=m.Confidence }).ToArray();
        return Send<AiPreviewStatusView>(HttpMethod.Post,$"/monitoring/sessions/{snapshot.CameraId}/start",body,null,ct);
    }
    private static void AddHazards(Dictionary<string,object?> body,MonitoringCameraSnapshot snapshot)
    {
        var zones=new List<object>();
        object? firstObstruction=null, firstSpill=null;
        string[] prompts=[];
        var obstructionConfidence=1.0;
        foreach(var zone in snapshot.Zones)
        {
            object? obstruction=null,spill=null;
            foreach(var rule in zone.Rules.Where(r=>r.OutcomeType=="INCIDENT"))
            {
                using var json=JsonDocument.Parse(rule.ParametersJson??"{}");
                var root=json.RootElement;
                double Number(string key,double fallback)=>root.TryGetProperty(key,out var v)&&v.TryGetDouble(out var n)?n:fallback;
                var confidence=Number("minConfidence",(double)zone.Confidence);
                if(rule.Code=="PATHWAY_OBSTRUCTION") { prompts=rule.ObstructionPrompts??[]; obstructionConfidence=Math.Min(obstructionConfidence,confidence); obstruction=new { min_confidence=confidence,min_block_ratio=Number("minBlockRatio",.3),
                    sustain_seconds=rule.SustainSec,clear_seconds=rule.ClearDurationSec??10 }; }
                if(rule.Code=="SPILL_BROKEN_EQUIPMENT") spill=new { min_confidence=confidence,sustain_seconds=rule.SustainSec,clear_seconds=rule.ClearDurationSec??10,
                    diff_threshold=(int)Number("diffThreshold",22),reference_version=(int)Number("referenceVersion",0) };
            }
            if(obstruction is null && spill is null) continue;
            firstObstruction??=obstruction; firstSpill??=spill;
            zones.Add(new { zone_id=zone.ZoneId,obstruction,floor_change=spill });
        }
        if(zones.Count>0) body["hazard_detection"]=new { obstruction=firstObstruction is null?null:new { prompts,min_confidence=obstructionConfidence },floor_change=firstSpill,zone_settings=zones };
    }
    public async Task<AiMeasurementPage> Read(Guid cameraId,Guid ownerId,Guid? afterSessionId,long afterSequence,int limit,CancellationToken ct)
    {
        if(limit is <1 or >64 || afterSequence<0) throw Invalid();
        var query=$"after_sequence={afterSequence}&limit={limit}"+(afterSessionId is null?"":$"&after_session_id={afterSessionId}");
        var page=await Send<AiMeasurementPage>(HttpMethod.Get,$"/monitoring/sessions/{cameraId}/measurements?{query}",null,ownerId,ct);
        if(page.ProtocolVersion is not (1 or 2) || page.SessionId==Guid.Empty || page.Batches is null || page.Batches.Length>limit
            || page.NewestSequence<0 || page.OldestSequence<1 || page.OldestSequence-1>page.NewestSequence || page.State is not ("STARTING" or "LIVE" or "RECONNECTING" or "ERROR" or "COMPLETED" or "STOPPED")) throw Invalid();
        long previous=0;
        foreach(var batch in page.Batches)
        {
            if(batch is null || batch.ProtocolVersion!=page.ProtocolVersion || batch.SessionId!=page.SessionId || batch.ContinuityId==Guid.Empty || batch.Sequence<=previous
               || batch.Sequence<page.OldestSequence || batch.Sequence>page.NewestSequence || batch.SourceElapsedMs<0 || batch.CapturedAt.Kind!=DateTimeKind.Utc
               || string.IsNullOrWhiteSpace(batch.ConfigurationFingerprint) || batch.Zones is null || batch.Zones.Length>128
               || batch.Zones.Any(z=>z is null) || batch.Zones.Select(z=>z.ZoneId).Distinct().Count()!=batch.Zones.Length
               || batch.Zones.Any(z=>z is null || z.ZoneId==Guid.Empty || z.ConfigId==Guid.Empty || z.ConfigVersion.Kind!=DateTimeKind.Utc || z.PeopleCount<0 || z.QueueCount<0 || z.QueueCount>z.PeopleCount)) throw Invalid();
            var checkouts=batch.Checkouts??[];
            if(checkouts.Length>128 || batch.ProtocolVersion==1 && checkouts.Length>0
                || batch.ProtocolVersion==2 && batch.Checkouts is null
                || checkouts.Select(m=>m?.MappingId).Distinct().Count()!=checkouts.Length
                || checkouts.Any(m=>m is null || m.MappingId==Guid.Empty || m.CounterId==Guid.Empty || m.ConfigId==Guid.Empty
                    || m.ConfigVersion.Kind!=DateTimeKind.Utc || m.MappingVersion.Kind!=DateTimeKind.Utc || m.QueueCount is <0
                    || m.LanePeopleCount is <0 || m.QueueCount > m.LanePeopleCount
                    || m.MaxWaitSeconds is < 0 || m.MaxWaitSeconds is { } seconds && !double.IsFinite(seconds)
                    || m.FinishedWaits is { } waits && (waits.Length>128 || waits.Length>(m.ServedCount??0) || waits.Any(w=>!double.IsFinite(w) || w<0))
                    || m.ServedCount is <0 || m.LeftCount is <0 || m.LostCount is <0)) throw Invalid();
            var observed=batch.Falls??[];
            if(observed.Length>64 || observed.Any(f=>f is null || f.ZoneId==Guid.Empty || f.ConfigId==Guid.Empty || f.EpisodeId==Guid.Empty
                || f.ConfigVersion.Kind!=DateTimeKind.Utc || f.TrackId<1 || f.State is not ("FALLEN" or "CLEARED") || f.Method is not ("POSE" or "BOX")
                || f.StartedElapsedMs<0 || !double.IsFinite(f.Confidence) || f.Confidence is <0 or >1
                || f.Bbox is not { Length: 4 } || f.Bbox.Any(v=>!double.IsFinite(v) || v is <0 or >1))) throw Invalid();
            var hazards=batch.Hazards??[];
            if(hazards.Length>64 || hazards.Any(h=>h is null || h.ZoneId==Guid.Empty || h.ConfigId==Guid.Empty || h.EpisodeId==Guid.Empty
                || h.ConfigVersion.Kind!=DateTimeKind.Utc || h.Kind is not ("OBSTRUCTION" or "FLOOR_CHANGE" or "SPILL") || h.State is not ("ACTIVE" or "CLEARED")
                || h.StartedElapsedMs<0 || h.OpenedElapsedMs<h.StartedElapsedMs || h.State=="ACTIVE" && h.OpenedElapsedMs>batch.SourceElapsedMs
                || !double.IsFinite(h.Confidence) || h.Confidence is <0 or >1 || h.Label is null || h.Label.Length is <1 or >60
                || h.Bbox is not { Length:4 } || h.Bbox.Any(v=>!double.IsFinite(v) || v is <0 or >1) || h.Bbox[0]>=h.Bbox[2] || h.Bbox[1]>=h.Bbox[3]
                || h.BlockRatio is {} ratio && (!double.IsFinite(ratio) || ratio is <0 or >1)
                || h.EndReason?.Length>40 || h.VerificationReason?.Length>300)) throw Invalid();
            previous=batch.Sequence;
        }
        return page with { ErrorCode=page.ErrorCode is null?null:Codes.Contains(page.ErrorCode)?page.ErrorCode:"AI_MEASUREMENT_INVALID" };
    }
    public async Task<byte[]?> EventEvidence(Guid cameraId,Guid ownerId,Guid sessionId,long sequence,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,$"/monitoring/sessions/{cameraId}/events/evidence?session_id={sessionId}&sequence={sequence}");
        request.Headers.TryAddWithoutValidation("X-AI-Monitoring-Owner",ownerId.ToString());
        if(!string.IsNullOrEmpty(options.InternalServiceKey)) request.Headers.TryAddWithoutValidation("X-AI-Service-Key",options.InternalServiceKey);
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType!="image/jpeg"
                || response.Content.Headers.ContentLength is > MaxFallEvidenceBytes) return null;
            await using var stream=await response.Content.ReadAsStreamAsync(ct);
            using var output=new MemoryStream();
            var buffer=new byte[8192];
            int count;
            while((count=await stream.ReadAsync(buffer,ct))>0)
            {
                if(output.Length+count>MaxFallEvidenceBytes) return null;
                output.Write(buffer,0,count);
            }
            var bytes=output.ToArray();
            return bytes.Length>3 && bytes[0]==0xFF && bytes[1]==0xD8 ? bytes : null;
        }
        catch(HttpRequestException) { return null; }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) { return null; }
    }

    public async Task<byte[]?> FallEvidence(Guid cameraId,Guid ownerId,Guid episodeId,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,$"/monitoring/sessions/{cameraId}/falls/{episodeId}/evidence");
        request.Headers.TryAddWithoutValidation("X-AI-Monitoring-Owner",ownerId.ToString());
        if(!string.IsNullOrEmpty(options.InternalServiceKey)) request.Headers.TryAddWithoutValidation("X-AI-Service-Key",options.InternalServiceKey);
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType!="image/jpeg"
               || response.Content.Headers.ContentLength is > MaxFallEvidenceBytes) return null;
            var bytes=await response.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length is > 3 and <= MaxFallEvidenceBytes && bytes[0]==0xFF && bytes[1]==0xD8 ? bytes : null;
        }
        catch(HttpRequestException) { return null; }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) { return null; }
    }
    public async Task<byte[]?> HazardEvidence(Guid cameraId,Guid ownerId,Guid episodeId,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,$"/monitoring/sessions/{cameraId}/hazards/{episodeId}/evidence");
        request.Headers.TryAddWithoutValidation("X-AI-Monitoring-Owner",ownerId.ToString());
        if(!string.IsNullOrEmpty(options.InternalServiceKey)) request.Headers.TryAddWithoutValidation("X-AI-Service-Key",options.InternalServiceKey);
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType!="image/jpeg"
                || response.Content.Headers.ContentLength is > MaxFallEvidenceBytes) return null;
            await using var stream=await response.Content.ReadAsStreamAsync(ct);
            using var output=new MemoryStream();
            var buffer=new byte[8192];
            int count;
            while((count=await stream.ReadAsync(buffer,ct))>0)
            {
                if(output.Length+count>MaxFallEvidenceBytes) return null;
                output.Write(buffer,0,count);
            }
            var bytes=output.ToArray();
            return bytes.Length>3 && bytes[0]==0xFF && bytes[1]==0xD8 ? bytes : null;
        }
        catch(HttpRequestException) { return null; }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) { return null; }
    }
    public async Task Stop(Guid cameraId,Guid ownerId,CancellationToken ct)
        => _=await Send<AiPreviewStatusView>(HttpMethod.Delete,$"/monitoring/sessions/{cameraId}",null,ownerId,ct);

    private async Task<T> Send<T>(HttpMethod method,string path,object? body,Guid? owner,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(method,path);
        if(body is not null) request.Content=JsonContent.Create(body,options:Json);
        if(owner is not null) request.Headers.TryAddWithoutValidation("X-AI-Monitoring-Owner",owner.ToString());
        if(!string.IsNullOrEmpty(options.InternalServiceKey)) request.Headers.TryAddWithoutValidation("X-AI-Service-Key",options.InternalServiceKey);
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(!response.IsSuccessStatusCode)
            {
                var code="AI_SERVICE_UNAVAILABLE";
                try { var error=await ReadBounded<JsonElement>(response.Content,ct);
                    if(error.ValueKind==JsonValueKind.Object && error.TryGetProperty("code",out var supplied) && supplied.ValueKind==JsonValueKind.String && Codes.Contains(supplied.GetString()!)) code=supplied.GetString()!;
                } catch(JsonException) { }
                throw new AppError(code,"AI monitoring is unavailable or the session cannot be used.",response.StatusCode==System.Net.HttpStatusCode.Conflict?409:503);
            }
            return await ReadBounded<T>(response.Content,ct);
        }
        catch(JsonException) { throw Invalid(); }
        catch(HttpRequestException) { throw new AppError("AI_SERVICE_UNAVAILABLE","AI monitoring service is unavailable.",503); }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) { throw new AppError("AI_SERVICE_UNAVAILABLE","AI monitoring service timed out.",503); }
    }
    private async Task<T> ReadBounded<T>(HttpContent content,CancellationToken ct)
    {
        var maximum=options.MaxMonitoringResponseBytes;
        if(maximum is <1024 or >67108864 || content.Headers.ContentLength is { } length && length>maximum) throw Invalid();
        await using var input=await content.ReadAsStreamAsync(ct);
        using var buffer=new MemoryStream();
        var chunk=new byte[8192];
        while(true)
        {
            var read=await input.ReadAsync(chunk.AsMemory(0,Math.Min(chunk.Length,maximum-(int)buffer.Length+1)),ct);
            if(read==0) break;
            if(buffer.Length+read>maximum) throw Invalid();
            buffer.Write(chunk,0,read);
        }
        buffer.Position=0;
        return await JsonSerializer.DeserializeAsync<T>(buffer,Json,ct) ?? throw Invalid();
    }
    private static AppError Invalid()=>new("AI_MEASUREMENT_INVALID","AI monitoring returned an invalid measurement response.",503);
}
