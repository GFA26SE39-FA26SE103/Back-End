using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using AppError=Supermarket.Application.ApplicationException;
namespace Supermarket.Infrastructure.Monitoring;

public sealed class MonitoringCameraCoordinator(IServiceScopeFactory scopes,IOptions<MonitoringWorkerOptions> configured,IClock clock,
    CheckoutMonitoringRuntime? checkout=null,ICameraRuntimeUpdates? realtime=null,ZoneCrowdHistory? crowd=null):IMonitoringRuntimeState,IMonitoringSessionOwnership,IRecordedMonitoringReplay
{
    private readonly MonitoringWorkerOptions options=configured.Value;
    private readonly Dictionary<Guid,Job> jobs=[];
    private readonly ConcurrentDictionary<Guid,MonitoringCameraRuntimeView> views=new();
    private readonly SemaphoreSlim gate=new(1,1);
    public MonitoringCameraRuntimeView? Get(Guid cameraId)
    {
        var view = views.GetValueOrDefault(cameraId);
        if (view is not { State: "RUNNING", ObservedAt: { } observed } || !ObservationExpired(observed))
            return view;
        return view with
        {
            IsStale = true, Reason = "MEASUREMENT_STALE",
            Zones = view.Zones.Select(zone => zone with
            {
                PeopleCount = null, QueueCount = null, LanePeopleCount = null,
                Rules = zone.Rules.Select(rule => rule with { MetricValue = null, CurrentLevel = null }).ToArray()
            }).ToArray()
        };
    }

    private bool ObservationExpired(DateTime observed) =>
        clock.UtcNow - observed > TimeSpan.FromMilliseconds(options.MaxObservationGapMs);
    public bool IsMonitoringOwned(Guid cameraId)=>views.TryGetValue(cameraId,out var view) && (view.HasCheckoutMonitoring || view.Zones.Any(z=>z.ConfigurationStatus=="ACTIVE"));

    public async Task Replay(Guid cameraId, Guid completedSessionId, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            // A recorded session can be restarted while it is still playing or after it finished, so the Operator
            // does not have to wait for the whole video. STARTING is excluded: a restart is already in flight.
            if (completedSessionId == Guid.Empty || !jobs.TryGetValue(cameraId, out var completed) || !completed.Started
                || Get(cameraId) is not { State: "RUNNING" or "COMPLETED", VideoSourceType: "RECORDED" } view || view.SessionId != completedSessionId)
                throw new AppError("MONITORING_REPLAY_NOT_READY", "Replay requires a running or completed recorded monitoring session.", 409);

            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var current = (await services.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(ct)).SingleOrDefault(s => s.CameraId == cameraId);
            if (current is not { IssueCode: null, Connection: { SourceType: "RECORDED", Protocol: "FILE" } }
                || current.Fingerprint != completed.AppliedFingerprint)
                throw new AppError("MONITORING_REPLAY_CONFIGURATION_CHANGED", "The recorded monitoring configuration changed. Refresh the camera before replaying.", 409);

            var ai = services.GetRequiredService<IAiMonitoringClient>();
            if (services.GetService<FallDetectionSettingsLoader>() is { } loader)
                await loader.EnsureLoaded(ct);
            await ai.Stop(cameraId, completed.OwnerId, ct);
            await SaveHistory(services, completed, ct);
            checkout?.Unavailable(cameraId);
            var restart = new Job(current);
            jobs[cameraId] = restart;
            Publish(restart, "STARTING", "STARTING");
            try
            {
                await Start(restart, current, ai, ct);
                if (services.GetService<FallDetectionSwitch>() is { Enabled: true } falls)
                    restart.AppliedFallDetection = falls.Parameters.Key;
                Publish(restart, "STARTING", "STARTING");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Error(restart, Code(error));
                throw new AppError(Code(error), "Could not start the recorded monitoring replay.", 503);
            }
        }
        finally { gate.Release(); }
    }

    public async Task Tick(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            using var scope=scopes.CreateScope(); var services=scope.ServiceProvider;
            MonitoringCameraSnapshot[] snapshots;
            try { snapshots=await services.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(ct); checkout?.Reconcile(snapshots); }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
            catch(Exception error) { foreach(var job in jobs.Values) { checkout?.Unavailable(job.Snapshot.CameraId); Error(job,Code(error)); } return; }
            var ai=services.GetRequiredService<IAiMonitoringClient>();
            var drainedCheckoutSources=new HashSet<Guid>(); // Bounded by this tick's camera snapshot set.
            foreach(var id in jobs.Keys.Where(id=>!snapshots.Any(s=>s.CameraId==id)).ToArray())
            {
                var removed=jobs[id];
                await SaveHistory(services,removed,ct);
                if(removed.Started) try { await ai.Stop(id,removed.OwnerId,ct); } catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; } catch(Exception) { /* Lease expires if service is down. */ }
                jobs.Remove(id); views.TryRemove(id,out _); realtime?.Changed(id);
            }
            foreach(var snapshot in snapshots)
            {
                if(!jobs.TryGetValue(snapshot.CameraId,out var job)) { job=new(snapshot); jobs.Add(snapshot.CameraId,job); }
                var changed=job.Snapshot.Fingerprint!=snapshot.Fingerprint;
                if(changed) { job.Snapshot=snapshot; job.RuleStates.Clear(); job.Samples.Clear(); job.Measurements.Clear(); job.RuleViews.Clear(); job.RetryAt=DateTime.MinValue; job.SourceMs=null; job.ObservedAt=null; }
                if(snapshot.IssueCode is { } issue)
                {
                    checkout?.Unavailable(snapshot.CameraId);
                    if(job.Started) try { await ai.Stop(snapshot.CameraId,job.OwnerId,ct); job.Started=false; } catch(Exception) when(!ct.IsCancellationRequested) { }
                    Error(job,issue); continue;
                }
                if(clock.UtcNow<job.RetryAt) continue;
                try
                {
                    await services.GetRequiredService<IMonitoringIncidentQueries>().EnsureSchema(ct);
                    var source=Source(snapshot.Connection);
                    if(job.Started && job.AppliedSource!=source)
                    {
                        // A changed source/credential is a new reader, not an ROI-only
                        // reconfigure. Release the owner first; never retry forever on
                        // AI_SESSION_MONITORING_OWNED after a rapid edit/reactivate.
                        await ai.Stop(snapshot.CameraId,job.OwnerId,ct);
                        job.Started=false; job.AppliedFingerprint=null; job.SessionId=null; job.Sequence=0;
                    }
                    // The fall switch is part of the AI request: a change reconfigures the running session.
                    // Saved criteria are part of it too: a changed criterion restarts the session with the new values.
                    var fallSwitch=services.GetService<FallDetectionSwitch>();
                    if(fallSwitch is { ParametersLoaded: false } && services.GetService<FallDetectionSettingsLoader>() is { } loader)
                        await loader.EnsureLoaded(ct);
                    var fallKey=fallSwitch is { Enabled: true }?fallSwitch.Parameters.Key:"";
                    if(!job.Started || job.AppliedFingerprint!=snapshot.Fingerprint || job.AppliedFallDetection!=fallKey)
                    {
                        Publish(job,"STARTING","STARTING");
                        await Start(job,snapshot,ai,ct);
                        job.AppliedFallDetection=fallKey;
                    }
                    var page=await ai.Read(snapshot.CameraId,job.OwnerId,job.SessionId,job.Sequence,Math.Clamp(options.MaxBatch,1,64),ct);
                    var hasCheckout=(snapshot.CheckoutMappings?.Length??0)>0;
                    if(hasCheckout && page.ProtocolVersion!=2) throw new AppError("CHECKOUT_PROTOCOL_UNSUPPORTED","Checkout monitoring requires AI protocol v2.",503);
                    var checkoutUsable=!hasCheckout || services.GetService<ICheckoutCameraUsability>() is { } usability
                        && await usability.Ready(snapshot.CameraId,ct);
                    if(hasCheckout && !checkoutUsable) checkout?.Unavailable(snapshot.CameraId);
                    if(page.SessionId!=job.SessionId || page.Gap)
                    {
                        checkout?.Unavailable(snapshot.CameraId);
                        job.SessionId=page.SessionId; job.Sequence=Math.Max(0,page.OldestSequence-1);
                        job.RuleStates.Clear(); job.Samples.Clear(); job.SourceMs=null;
                    }
                    foreach(var batch in page.Batches)
                    {
                        if(batch.Sequence<=job.Sequence) continue;
                        if(batch.ConfigurationFingerprint!=snapshot.Fingerprint) { job.Sequence=batch.Sequence; continue; }
                        if (snapshot.Connection.SourceType == "LIVE" && ObservationExpired(batch.CapturedAt))
                        {
                            job.Sequence = batch.Sequence;
                            job.SourceMs = null;
                            job.RuleStates.Clear();
                            job.Samples.Clear();
                            checkout?.Unavailable(snapshot.CameraId);
                            continue;
                        }
                        var gap=job.SourceMs is { } ms && (batch.SourceElapsedMs<ms || snapshot.Connection.SourceType=="LIVE" && batch.SourceElapsedMs-ms>options.MaxObservationGapMs);
                        foreach(var zone in snapshot.Zones)
                        {
                            var measurement=batch.Zones.SingleOrDefault(z=>z.ZoneId==zone.ZoneId && z.ConfigId==zone.ConfigId && z.ConfigVersion==zone.ConfigVersion)
                                ?? throw new AppError("AI_MEASUREMENT_INVALID","AI returned an incomplete configuration measurement.",503);
                            foreach(var rule in zone.Rules.Where(r=>r.OutcomeType=="OPERATIONAL_EVENT"))
                            {
                                var state=job.RuleStates.GetValueOrDefault(rule.RuleId)??new RuleEvaluationState();
                                // A partially committed frame is replayed at the global cursor.
                                // Preserve successful rules and retry only the failed rule.
                                if(state.SessionId==batch.SessionId && state.ConfigFingerprint==snapshot.Fingerprint && state.Sequence>=batch.Sequence) continue;
                                var metric=rule.CameraMetric(zone,measurement);
                                var evaluation=MonitoringRuleEvaluator.Evaluate(rule.Settings(),state,new(batch.SessionId,batch.ContinuityId,batch.Sequence,batch.SourceElapsedMs,metric,snapshot.Fingerprint,gap));
                                var second=batch.SourceElapsedMs/1000;
                                var sample=!job.Samples.TryGetValue(rule.RuleId,out var sampled) || sampled!=second;
                                var continuous=!gap && state.SessionId==batch.SessionId && state.ContinuityId==batch.ContinuityId
                                    && state.ConfigFingerprint==snapshot.Fingerprint && state.Sequence+1==batch.Sequence
                                    && batch.SourceElapsedMs>=state.SourceElapsedMs;
                                var sustain=rule.SustainSec*1000L;
                                var priorSeverity=!continuous?null:state.CriticalStartMs is { } critical && state.SourceElapsedMs-critical>=sustain?"CRITICAL"
                                    :state.WarningStartMs is { } warning && state.SourceElapsedMs-warning>=sustain?"WARNING":null;
                                var milestone=evaluation.EligibleSeverity is not null && evaluation.EligibleSeverity!=priorSeverity;
                                var prior=job.RuleViews.GetValueOrDefault(rule.RuleId);
                                // Evaluate every ordered frame, but query SQL only for a source-second
                                // sample or a newly sustained severity. Keep the last observed open
                                // incident between samples; a lower count never closes it.
                                var written=sample || milestone || evaluation.ShouldClear
                                    ?await services.GetRequiredService<MonitoringIncidentWriter>().Apply(new(snapshot,zone,rule,batch,measurement,evaluation,sample),ct)
                                    :new IncidentWriteResult(evaluation.Accepted,false,false,prior?.IncidentId,evaluation.Reason,prior?.CooldownRemainingSec??0,
                                        OperationalEventPriority:prior?.OperationalEventPriority);
                                if(written.Stale) { job.RuleStates.Remove(rule.RuleId); continue; }
                                await EventEvidenceCapture.Save(services,written,snapshot.CameraId,job.OwnerId,batch,ct);
                                job.RuleStates[rule.RuleId]=evaluation.NextState;
                                if(sample && written.Applied) job.Samples[rule.RuleId]=second;
                                var reason=written.CooldownRemainingSec>0?"COOLDOWN":written.Reason;
                                if(rule.Mode=="QUEUE_LENGTH" && measurement.PeopleCount>0 && measurement.QueueCount==0 && reason is "NORMAL" or "SUSTAIN_PENDING") reason="QUEUE_DWELL_PENDING";
                                job.RuleViews[rule.RuleId]=new MonitoringRuleRuntimeView(rule.RuleId,rule.Code,rule.Name,rule.Mode,rule.Unit,rule.WarningThreshold,rule.CriticalThreshold,rule.SustainSec,rule.CooldownSec,rule.ClearDurationSec??rule.SustainSec,metric,
                                    evaluation.WarningProgressMs,evaluation.CriticalProgressMs,written.CooldownRemainingSec,reason,written.IncidentId,written.OperationalEventPriority).WithExits(rule) with { CurrentLevel=evaluation.EligibleSeverity };
                            }
                            job.Measurements[zone.ZoneId]=measurement;
                            // Checkout lanes are counted per counter below, after the lane readings are combined.
                            if(!(snapshot.CheckoutMappings??[]).Any(m=>m.ZoneId==zone.ZoneId)) crowd?.Record(zone.ZoneId,zone.ConfigVersion,batch.CapturedAt,measurement.PeopleCount);
                        }
                        if(hasCheckout) checkout?.Observe(snapshot,batch,checkoutUsable);
                        if(batch.Falls is { Length: >0 } falls) await ObserveFalls(services,ai,job,snapshot,batch,falls,ct);
                        if(batch.Hazards is { Length: >0 } || job.PendingHazardEnds.Count>0) await ObserveHazards(services,ai,job,snapshot,batch,batch.Hazards??[],ct);
                        await TrafficAccumulator.Save(services, job.Traffic.Observe(snapshot, batch), ct);
                        if(hasCheckout) await CheckoutWaitAccumulator.Save(services, job.Waits.Observe(snapshot, batch, checkoutUsable), ct);
                        job.Sequence=batch.Sequence; job.SourceMs=batch.SourceElapsedMs; job.ObservedAt=batch.CapturedAt; job.LastBatch=batch;
                    }
                    if(page.State is "ERROR" or "RECONNECTING" or "STOPPED")
                    {
                        checkout?.Unavailable(snapshot.CameraId);
                        await SaveHistory(services,job,ct);
                        Error(job,page.ErrorCode??(page.State=="STOPPED"?"AI_PREVIEW_NOT_RUNNING":"CAMERA_STREAM_UNAVAILABLE"));
                        job.Started=page.State=="RECONNECTING"; continue;
                    }
                    job.Failures=0; job.RetryAt=DateTime.MinValue;
                    var completed=page.State=="COMPLETED" && job.Sequence>=page.NewestSequence;
                    if(completed) await SaveHistory(services,job,ct);
                    if(hasCheckout && completed) drainedCheckoutSources.Add(snapshot.CameraId);
                    var stateName=completed?"COMPLETED":job.ObservedAt is null?"STARTING":"RUNNING";
                    Publish(job,stateName,stateName=="RUNNING"?"MEASUREMENTS_AVAILABLE":stateName);
                }
                catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
                catch(Exception error)
                {
                    checkout?.Unavailable(snapshot.CameraId);
                    var code=Code(error);
                    // SQL retry keeps committed per-rule state and the frame cursor.
                    // Transport session loss requests a new owner-controlled start.
                    if(code is "AI_PREVIEW_NOT_RUNNING" or "AI_SESSION_OWNER_MISMATCH") job.Started=false;
                    Error(job,code,resetContinuity:false);
                }
            }
            if(checkout is not null)
            {
                // Final buffered observations may complete sustain and must reach the writer before coverage retires.
                await checkout.Evaluate(services,ct,CaptureCheckout);
                foreach(var zoneId in snapshots.SelectMany(s=>s.CheckoutMappings??[]).Select(m=>m.ZoneId).Distinct())
                    if(checkout.Get(zoneId) is { LanePeopleCount: { } people } lanes) crowd?.Record(zoneId,lanes.ConfigVersion,lanes.GeneratedAt,people);
                if(drainedCheckoutSources.Count>0)
                {
                    foreach(var cameraId in drainedCheckoutSources) checkout.Unavailable(cameraId);
                    await checkout.Evaluate(services,ct,CaptureCheckout); // Publish unavailable coverage without losing the final evaluation.
                }
            }
        }
        finally { gate.Release(); }
    }
    /// <summary>Saves the unfinished interval of a recorded video when its session ends.</summary>
    private static async Task SaveHistory(IServiceProvider services,Job job,CancellationToken ct)
    {
        await TrafficAccumulator.Save(services,job.Traffic.Flush(),ct);
        await CheckoutWaitAccumulator.Save(services,job.Waits.Flush(),ct);
    }
    private async Task CaptureCheckout(IServiceProvider services,IncidentWriteResult result,Guid cameraId,CancellationToken ct)
    {
        if(jobs.TryGetValue(cameraId,out var source) && source.LastBatch is { } batch && batch.SessionId==source.SessionId)
            await EventEvidenceCapture.Save(services,result,cameraId,source.OwnerId,batch,ct);
    }

    /// <summary>
    /// A hazard failure never stops queue/crowd monitoring of the camera. The AI repeats ACTIVE observations, so the next
    /// one retries by itself; it reports CLEARED only once, so a failed end is kept and retried with the following batches.
    /// </summary>
    private static async Task ObserveHazards(IServiceProvider services,IAiMonitoringClient ai,Job job,MonitoringCameraSnapshot snapshot,
        AiMeasurementBatch batch,AiHazardObservation[] hazards,CancellationToken ct)
    {
        var pending=job.PendingHazardEnds.Values.ToArray();
        foreach(var (source,hazard) in pending.Concat(hazards.Select(h=>(batch,h))))
        {
            try
            {
                await ObserveHazard(services,ai,job,snapshot,source,hazard,ct);
                if(hazard.State=="CLEARED") job.PendingHazardEnds.Remove(hazard.EpisodeId);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
            catch(Exception error)
            {
                if(hazard.State=="CLEARED" && job.PendingHazardEnds.Count<MaxPendingHazardEnds) job.PendingHazardEnds[hazard.EpisodeId]=(source,hazard);
                var reason=Code(error);
                var rule=HazardRule(snapshot,hazard);
                // Observations repeat many times per second: log when the failure starts, not on every sample.
                if(rule is null || job.RuleViews.GetValueOrDefault(rule.RuleId)?.Reason!=reason)
                    services.GetService<ILogger<MonitoringCameraCoordinator>>()?.LogWarning(error,"Hazard observation failed for camera {CameraId}, episode {EpisodeId}: {Reason}",
                        snapshot.CameraId,hazard.EpisodeId,reason);
                if(rule is not null) HazardView(job,rule,reason,job.RuleViews.GetValueOrDefault(rule.RuleId)?.IncidentId);
            }
        }
    }
    private static async Task ObserveHazard(IServiceProvider services,IAiMonitoringClient ai,Job job,MonitoringCameraSnapshot snapshot,
        AiMeasurementBatch batch,AiHazardObservation hazard,CancellationToken ct)
    {
        var rule=HazardRule(snapshot,hazard);
        if(hazard.Kind=="FLOOR_CHANGE")
        {
            if(rule is not null) HazardView(job,rule,hazard.State=="CLEARED"?"OBSERVATION_ENDED":"HAZARD_UNVERIFIED");
            return;
        }
        var writer=services.GetRequiredService<FallenPersonIncidents>();
        var result=await writer.Observe(snapshot,batch,hazard,ct);
        if(result.Outcome==FallIncidentOutcome.Unavailable)
            throw new AppError(result.Reason??"HAZARD_UNAVAILABLE","Hazard monitoring is unavailable; check the schema and configuration.",503);
        var evidenceUnavailable=false;
        if(result.IncidentId is {} incidentId && (result.Outcome==FallIncidentOutcome.Created || result.Reason=="EVIDENCE_PENDING"))
        {
            try
            {
                if(services.GetService<ITaskEvidenceStorage>() is {} storage && await ai.HazardEvidence(snapshot.CameraId,job.OwnerId,hazard.EpisodeId,ct) is {} jpeg)
                {
                    using var content=new MemoryStream(jpeg,writable:false);
                    var stored=await storage.Save(incidentId,content,"hazard-evidence.jpg","image/jpeg",jpeg.Length,ct);
                    await writer.AttachEvidence(incidentId,stored.Token,ct);
                }
                else evidenceUnavailable=true;
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
            catch(Exception) { evidenceUnavailable=true; } // Retry on the next active sample; never undo a dispatched response.
        }
        if(rule is not null) HazardView(job,rule,evidenceUnavailable?"HAZARD_EVIDENCE_UNAVAILABLE"
            :result.Reason??(hazard.State=="ACTIVE"?"HAZARD_DETECTED":"OBSERVATION_ENDED"),result.IncidentId);
    }
    private static MonitoringRuleSnapshot? HazardRule(MonitoringCameraSnapshot snapshot,AiHazardObservation hazard)
    {
        var mode=hazard.Kind=="FLOOR_CHANGE"?"SPILL":hazard.Kind; // An unverified floor change belongs to the spill rule.
        return snapshot.Zones.SingleOrDefault(z=>z.ZoneId==hazard.ZoneId)?.Rules.SingleOrDefault(r=>r.OutcomeType=="INCIDENT" && r.Mode==mode);
    }
    private static void HazardView(Job job,MonitoringRuleSnapshot rule,string reason,Guid? incidentId=null)
        =>job.RuleViews[rule.RuleId]=new(rule.RuleId,rule.Code,rule.Name,rule.Mode,rule.Unit,0,0,rule.SustainSec,rule.CooldownSec,
            rule.ClearDurationSec??10,null,0,0,0,reason,incidentId);

    /// <summary>
    /// A fall episode (BR-49–BR-53) is sent to the writer when first seen and when it ends; repeated FALLEN frames of a
    /// handled episode are skipped. A failure never stops queue/crowd monitoring: the episode stays unhandled and the
    /// next FALLEN frame retries it.
    /// </summary>
    private static async Task ObserveFalls(IServiceProvider services,IAiMonitoringClient ai,Job job,MonitoringCameraSnapshot snapshot,
        AiMeasurementBatch batch,AiFallObservation[] falls,CancellationToken ct)
    {
        if(services.GetService<FallDetectionSwitch>() is not { Enabled: true }
           || services.GetService<FallenPersonIncidents>() is not { } writer) return;
        foreach(var fall in falls)
        {
            if(job.FallEpisodes.TryGetValue(fall.EpisodeId,out var handled) && (handled=="CLEARED" || handled==fall.State)) continue;
            try
            {
                var result=await writer.Observe(snapshot,batch,fall,ct);
                if(result.Outcome==FallIncidentOutcome.Unavailable) return;
                if(job.FallEpisodes.Count>=256) job.FallEpisodes.Clear();
                job.FallEpisodes[fall.EpisodeId]=fall.State;
                if(result is { Outcome: FallIncidentOutcome.Created, IncidentId: { } incidentId })
                    await SaveFallEvidence(services,ai,writer,job,snapshot.CameraId,fall.EpisodeId,incidentId,ct);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
            catch(Exception) { /* Retried with the next FALLEN observation of this episode. */ }
        }
    }
    private static async Task SaveFallEvidence(IServiceProvider services,IAiMonitoringClient ai,FallenPersonIncidents writer,Job job,
        Guid cameraId,Guid episodeId,Guid incidentId,CancellationToken ct)
    {
        try
        {
            if(services.GetService<ITaskEvidenceStorage>() is not { } storage
               || await ai.FallEvidence(cameraId,job.OwnerId,episodeId,ct) is not { } jpeg) return;
            using var content=new MemoryStream(jpeg,writable:false);
            var stored=await storage.Save(incidentId,content,"fall-evidence.jpg","image/jpeg",jpeg.Length,ct);
            await writer.AttachEvidence(incidentId,stored.Token,ct);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        // The Incident and its response task are already committed; missing evidence must not undo the emergency response.
        catch(Exception) { }
    }
    private static async Task Start(Job job,MonitoringCameraSnapshot snapshot,IAiMonitoringClient ai,CancellationToken ct)
    {
        var started=await ai.Start(snapshot,job.OwnerId,ct);
        job.Started=true; job.AppliedFingerprint=snapshot.Fingerprint; job.AppliedSource=Source(snapshot.Connection); job.AnnotationContext=started.AnnotationContext;
        if(job.SessionId!=started.SessionId)
        {
            job.SessionId=started.SessionId; job.Sequence=0; job.RuleStates.Clear(); job.Samples.Clear();
            job.ObservedAt=null; job.SourceMs=null; job.Measurements.Clear(); job.RuleViews.Clear(); job.LastBatch=null;
        }
    }
    private void Error(Job job,string code,bool resetContinuity=true)
    {
        if(resetContinuity) job.RuleStates.Clear();
        job.Failures++;
        job.RetryAt=clock.UtcNow.AddSeconds(Math.Min(30,Math.Pow(2,Math.Min(5,job.Failures-1))));
        Publish(job,"ERROR",code,code,true);
    }
    private void Publish(Job job,string state,string reason,string? code=null,bool stale=false)
    {
        var zones=job.Snapshot.Zones.Select(z=> {
            var measured=job.Measurements.GetValueOrDefault(z.ZoneId);
            var rules=z.Rules.Select(r=>job.RuleViews.GetValueOrDefault(r.RuleId)??new MonitoringRuleRuntimeView(r.RuleId,r.Code,r.Name,r.Mode,r.Unit,r.WarningThreshold,r.CriticalThreshold,r.SustainSec,r.CooldownSec,r.ClearDurationSec??r.SustainSec,null,0,0,0,code??state).WithExits(r)).ToArray();
            return new MonitoringZoneRuntimeView(z.ZoneId,z.ZoneName,z.ConfigId,z.ConfigVersion,"ACTIVE",z.Confidence,measured?.PeopleCount,measured?.QueueCount,rules,z.IssueCode,z.AreaM2);
        }).ToArray();
        views[job.Snapshot.CameraId]=new(job.Snapshot.CameraId,state,reason,code,job.Snapshot.Connection.SourceType,job.SessionId,job.SourceMs,job.ObservedAt,stale,job.AnnotationContext,zones,
            (job.Snapshot.CheckoutMappings?.Length??0)>0);
        realtime?.Changed(job.Snapshot.CameraId);
    }
    public async Task Shutdown(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try {
            if(jobs.Count==0) { checkout?.Clear(); return; } // Also permits the host's repeated stop/dispose.
            using var scope=scopes.CreateScope(); var ai=scope.ServiceProvider.GetRequiredService<IAiMonitoringClient>();
            foreach(var job in jobs.Values) await SaveHistory(scope.ServiceProvider,job,ct);
            foreach(var job in jobs.Values.Where(j=>j.Started)) try { await ai.Stop(job.Snapshot.CameraId,job.OwnerId,ct); } catch(Exception) when(!ct.IsCancellationRequested) { }
            jobs.Clear(); views.Clear(); checkout?.Clear(); crowd?.Clear();
        } finally { gate.Release(); }
    }
    private static string Code(Exception error)=>error switch { AppError e=>e.Code,DomainException e=>e.Code,_=>"MONITORING_UNAVAILABLE" };
    private static (string,string,string,string?,string?) Source(CameraConnection c)=>(c.SourceType,c.Protocol,c.StreamUri,c.Username,c.CredentialSecretRef);
    private const int MaxPendingHazardEnds=256; // Memory bound while the database stays unavailable.
    private sealed class Job(MonitoringCameraSnapshot snapshot)
    {
        public readonly TrafficAccumulator Traffic = new();
        public readonly CheckoutWaitAccumulator Waits = new();
        public MonitoringCameraSnapshot Snapshot=snapshot;
        public readonly Guid OwnerId=Guid.NewGuid();
        public bool Started; public Guid? SessionId; public long Sequence; public long? SourceMs; public DateTime? ObservedAt;
        public AiMeasurementBatch? LastBatch;
        public string? AnnotationContext; public string? AppliedFingerprint; public DateTime RetryAt; public int Failures;
        public (string,string,string,string?,string?)? AppliedSource;
        public readonly Dictionary<Guid,RuleEvaluationState> RuleStates=[];
        public readonly Dictionary<Guid,long> Samples=[];
        public readonly Dictionary<Guid,AiZoneMeasurement> Measurements=[];
        public readonly Dictionary<Guid,MonitoringRuleRuntimeView> RuleViews=[];
        public string AppliedFallDetection="";
        /// <summary>Fall episode → last state sent to the Incident writer.</summary>
        public readonly Dictionary<Guid,string> FallEpisodes=[];
        public readonly Dictionary<Guid,(AiMeasurementBatch Batch,AiHazardObservation Hazard)> PendingHazardEnds=[];
    }
}
