# Operational Event evidence

An Event requests an annotated camera JPEG after its opening transaction commits. A WARNING → CRITICAL escalation requests one additional JPEG. Normal observations, retries of the same observation and Event clearance do not request more pictures. Event, notification and Task decisions remain independent of capture success.

The private AI endpoint requires camera ID, monitoring owner ID, AI session ID and the exact measured frame sequence. It never substitutes a newer frame or another session. Capture is limited to three seconds and a 4 MiB JPEG. AI buffers are bounded to 128 frames and 16 MiB per camera; an expired frame means unavailable evidence, not a replacement photograph.

Checkout aggregation uses a frame from the Event's originating camera and its actual AI batch; the aggregate's synthetic session/sequence are never used to fetch a picture. The image represents that camera, while checkout metrics may combine multiple sources.

The existing `OperationalEvent.MetadataJson.evidenceFrames` stores up to two protected storage references and their priority, camera, session, sequence and UTC capture time. Measurement updates and clearance preserve those references. Image bytes use the existing `ITaskEvidenceStorage` provider. No SQL migration, new table or scaffold change is required. Images follow the configured evidence provider's storage lifecycle; this feature does not introduce automatic image deletion or video archival.

`GET /api/operational-events/{eventId}` adds `evidence: [{ priority, cameraId, capturedAt }]` without storage tokens. `GET /api/operational-events/{eventId}/evidence/{WARNING|CRITICAL}` returns the protected JPEG with `Cache-Control: private, no-store`. Both controller and application enforce the existing Event viewer roles (ADMIN, OPERATOR, MANAGER); Staff is denied. Missing Event/image returns 404. Older Events return an empty evidence list; historical pictures are not fabricated.

Operator and Manager Event detail show capture times and View evidence buttons. The dialog supports loading, unavailable/retry and close, with object URLs released after use.

Rollout order: AI service, Backend, Frontend. An older AI service returns no evidence; an older Frontend ignores the additive response field. Deploying source alone does not prove live RTSP capture; verify a new Event and escalation after all services are updated. Keep existing SQL data and camera configuration intact.

## Staff mobile

Offer and Task responses add `detectionEvidence: [{ priority, capturedAt, imageUrl }]`, containing only the linked OperationalEvent's snapshots. Non-Event Tasks and older Events return an empty list. The existing storage image is read in place; it is not duplicated or treated as Staff completion evidence.

`GET /api/task-offers/{offerId}/detection-evidence/{priority}` requires that Staff member's unexpired pending offer for an open Task (including a pending manual reassignment), or that they are now the current assignee. Cancelled, expired, foreign and taken offers do not grant access. `GET /api/tasks/{taskId}/detection-evidence/{priority}` permits the current Staff assignee and the existing operational viewer roles. Image requests recheck access and return `private, no-store`; the general Event image endpoint still denies Staff.

Android shows detection snapshots with the Event alert level and capture time in the offer sheet and Task detail. Tap to zoom; loading, missing or corrupt images allow retry without disabling Task actions. Mobile accepts only same-API image paths belonging to that offer/Task. The push notification payload is unchanged. No APK or iOS build is required for the source change; release verification needs the updated Backend and an Android build with these changes.
