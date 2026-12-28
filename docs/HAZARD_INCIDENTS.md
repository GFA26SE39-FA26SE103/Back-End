# Spill and obstruction monitoring

Spill and Pathway Obstruction use the existing Zone monitoring configuration, camera ROI,
monitoring session, Incident SLA, catalog Task mappings, dispatch and Operator verification.
There is no candidate approval screen and no intermediate Operational Event.

## Configuration contract

Use the existing monitoring save/review/activate endpoints. An incident rule has
`outcomeType: "INCIDENT"`, `incidentTypeId`, `enabled`, `sustainSec`, `clearDurationSec`,
`cooldownSec` and optional `parametersJson`. Omit `eventTypeId`; scalar thresholds and unit
must be null. Supported incident codes are `SPILL_BROKEN_EQUIPMENT` (display name Spill)
and `PATHWAY_OBSTRUCTION`. Catalog activation still permits Staff reports; AI activation
is the monitoring rule's separate enabled flag.

Hazard parameters are bounded, validated JSON: `minConfidence` (0–1, at least 0.05 for
obstruction; otherwise config confidence), `minBlockRatio` (0–1; obstruction), `diffThreshold` (integer 5–100; spill),
`referenceVersion` (non-negative integer; spill). Increasing referenceVersion requests a
new clean-floor baseline after save/reactivation. Keep the floor clear during capture.
Sustain/clear are performed by the AI episode tracker, not repeated by the scalar Event evaluator.

### Obstruction objects

The objects the AI looks for are data, not code: Admin maintains them in Web
(Event, incident & task types → Obstruction objects), stored in `dbo.ObstructionObject`.
Backend sends the active prompts as `hazard_detection.obstruction.prompts`, shared by all
Zones because the AI runs one obstruction model per camera session. Changing the list changes
the monitoring fingerprint, so running cameras are reconfigured without a restart. A rule
cannot be activated while the list is empty (`OBSTRUCTION_OBJECTS_MISSING`), and the last
active object cannot be deactivated while obstruction monitoring is active.

## Activation / deployment

1. Back up the intended database and coordinate a worker maintenance window.
2. Apply Database repository migration `FA26SE103_Database_V30_Hazard_Incident_Rules.sql`
   before starting this Backend. It removes detector_code; old Backend binaries must not run
   against the migrated schema. No hazard rules are enabled automatically.
   Then apply `FA26SE103_Database_V31_Obstruction_Objects.sql` (obstruction object list).
3. Deploy the matching AI-Service. Obstruction needs its existing YOLOE and text encoder
   checkpoints/dependencies. Spill verification requires OPENAI_API_KEY and an explicitly
   selected AI_HAZARD_VLM_MODEL in the AI-Service environment, not just in Backend settings.
   See AI-Service `.env.example` and `docs/HAZARD_DETECTION.md`.
4. Deploy Backend/Frontend, configure existing Incident SLA/Task mappings and monitoring ROI,
   review and activate. Initially keep hazard rules disabled until the AI capability is ready.

Only OBSTRUCTION and AI-confirmed SPILL can create an Incident. FLOOR_CHANGE, failed or
uncertain vision checks cannot. A repeated episode updates the existing detection. An open
Incident of the same Zone and type, including a Staff-reported one, prevents another response.
This coarse Zone/type matching does not distinguish two simultaneous same-type hazards in
one Zone; there is no new cross-camera geometry/fusion subsystem.

A failed hazard write never stops queue, crowd or fall monitoring of the camera: the rule shows the
error code, ACTIVE is retried with the next observation and a failed CLEARED is retried until saved.

RECOVERED ends the observation, never the Incident. SOURCE_RESET/RECONFIGURED do not
prove recovery. Incident closure still requires verification of mandatory Tasks; Dismiss keeps
its existing cancellation/audit behavior. Missing SLA/mapping uses existing exception notifications.

Rollback requires stopping workers and a coordinated schema-compatible release. Do not
reintroduce the removed column or narrow constraints after hazard rows exist without a reviewed
migration/backup plan. This document does not authorize deployment or live SQL execution.
