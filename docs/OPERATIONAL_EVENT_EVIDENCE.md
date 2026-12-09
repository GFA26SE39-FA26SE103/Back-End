# Operational Event evidence

An Event requests an annotated camera JPEG after its opening transaction commits. A WARNING → CRITICAL escalation requests one additional JPEG. Normal observations, retries of the same observation and Event clearance do not request more pictures. Event, notification and Task decisions remain independent of capture success.

The private AI endpoint requires camera ID, monitoring owner ID, AI session ID and the exact measured frame sequence. It never substitutes a newer frame or another session. Capture is limited to three seconds and a 4 MiB JPEG. AI buffers are bounded to 128 frames and 16 MiB per camera; an expired frame means unavailable evidence, not a replacement photograph.

Checkout aggregation uses a frame from the Event's originating camera and its actual AI batch; the aggregate's synthetic session/sequence are never used to fetch a picture. The image represents that camera, while checkout metrics may combine multiple sources.

The existing `OperationalEvent.MetadataJson.evidenceFrames` stores up to two protected storage references and their priority, camera, session, sequence and UTC capture time. Measurement updates and clearance preserve those references. Image bytes use the existing `ITaskEvidenceStorage` provider. No SQL migration, new table or scaffold change is required. Images follow the configured evidence provider's storage lifecycle; this feature does not introduce automatic image deletion or video archival.

`GET /api/operational-events/{eventId}` adds `evidence: [{ priority, cameraId, capturedAt }]` without storage tokens. `GET /api/operational-events/{eventId}/evidence/{WARNING|CRITICAL}` returns the protected JPEG with `Cache-Control: private, no-store`. Both controller and application enforce the existing Event viewer roles (ADMIN, OPERATOR, MANAGER); Staff is denied. Missing Event/image returns 404. Older Events return an empty evidence list; historical pictures are not fabricated.

Operator and Manager Event detail show capture times and View evidence buttons. The dialog supports loading, unavailable/retry and close, with object URLs released after use.

Rollout order: AI service, Backend, Frontend. An older AI service returns no evidence; an older Frontend ignores the additive response field. Deploying source alone does not prove live RTSP capture; verify a new Event and escalation after all services are updated. Keep existing SQL data and camera configuration intact.
