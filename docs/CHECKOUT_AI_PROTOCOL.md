# Checkout AI monitoring protocol v2

This is the Backend-side contract for the AI-Service work that follows. It is not a claim that the current AI deployment supports it. Keep `Checkout:Monitoring:AiContractEnabled=false` until that deployment is validated.

## Session lifecycle

Reuse the private monitoring endpoints and owner lease:

- POST `/monitoring/sessions/{cameraId}/start`;
- GET `/monitoring/sessions/{cameraId}/measurements?after_sequence=...&limit=...&after_session_id=...` with `X-AI-Monitoring-Owner`;
- DELETE `/monitoring/sessions/{cameraId}` with the same ownership mechanism.

Existing internal service-key/credential handling remains unchanged. Credentials are private request fields, never measurement output or logs.

Generic-only snapshots send protocol_version=1 with the existing zones payload, without any checkout_mappings field. A camera containing checkout mappings sends protocol_version=2 and shares ONE session/inference pipeline for zones plus checkout mappings. A checkout-only camera may have an empty zones array.

## Added start fields

`checkout_mappings` is an array of at most 128 entries/camera. Each entry includes:

| Field | Meaning |
| --- | --- |
| mapping_id, counter_id, zone_id | Saved UUID identities |
| config_id, config_version | Zone monitoring identity and exact UTC timestamp version |
| mapping_version | Exact saved mapping updated_at, UTC |
| lane_roi, staff_roi | Independent normalized point arrays, existing `{x,y}` convention |
| service_roi | Required normalized polygon on the designated queue source; null on other mappings. |
| is_queue_source | Whether this mapping provides the counter queue count |
| confidence | Saved detection confidence for this configuration |

The common start confidence is the minimum required across that camera's generic and checkout entries. Use existing per-confidence tracker behavior where applicable; do not spawn a worker per mapping. The existing configuration_fingerprint identifies the complete private camera snapshot and must be echoed exactly.

## Added measurement fields

Measurement pages and their batches use protocol_version=2. Existing batch fields remain: session_id, continuity_id, sequence, captured_at (UTC), source_elapsed_ms, configuration_fingerprint and zones. Each batch must also contain a checkouts array with exactly one entry for every configured mapping on that camera:

| Field | Type/meaning |
| --- | --- |
| mapping_id, counter_id, config_id | Exact saved UUIDs |
| config_version, mapping_version | Exact UTC versions from start |
| person_present | boolean or null: raw person-presence evidence in Staff ROI; no employee ReID |
| queue_count | nonnegative integer or null; designated queue source supplies Lane ROI dwell count |
| lane_people_count | Optional nonnegative integer. The queue source supplies confirmed tracks in Lane ROI, excluding Service ROI, before the 5-second dwell. Null for other mappings or unavailable evidence. |
| max_wait_seconds | Nonnegative finite number or null; queue source supplies the longest currently tracked Lane-to-Service duration. Null for other mappings. |
| finished_waits | Optional list of nonnegative seconds (max 128): Lane-to-Service waits that finished in this batch. Queue source only; null means not measured, `[]` means none. |
| served_count, left_count, lost_count | Optional nonnegative integers for this batch: customers served (including straight to Service, so at least the number of finished waits), people who left the queue, people the camera lost while queueing. |
| usable | false when the frame/source observation cannot be trusted |

Null person_present can coexist with valid lane evidence; it is not a negative detection. A non-queue camera should return null queue_count; Backend never uses its count as a fallback. A camera-wide health failure invalidates all its observations, independently of payload claims.

Outcome rules in the AI-Service: a track missing for up to 2 seconds keeps its wait and place. Service is confirmed after 3 seconds, but the wait ends at the moment of entry. Seen outside Lane, Service and Staff for 10 seconds counts as left; disappearing in Lane counts as lost. Both need at least 5 seconds in Lane first. Anyone in Staff ROI is never in the queue. A continuity change drops unfinished waits without counting them.

Older v2 producers may omit `lane_people_count` and the outcome fields. When both counts are available, `queue_count` must be at most `lane_people_count`.

The Backend applies the configured 15-second source hysteresis and counter fusion. AI must not apply another 15-second delay on top or merge observations from different cameras. Track dwell within Lane ROI reuses the existing queue-count semantics (>=5 seconds in ROI). A track leaves the waiting set when it enters Service ROI. `max_wait_seconds` is the longest current time to reach that boundary, not proof that a transaction started; track loss and source discontinuity must not be interpreted as service completion. Transaction utilization remains out of scope.

## Ordering, limits and invalidation

- Pages contain at most the requested limit (1–64) ordered batches; valid buffer bounds and session/continuity IDs are required.
- Each batch permits at most 128 generic zones and 128 checkout observations. Duplicate mapping IDs, empty IDs, negative counts, invalid UTC timestamps or mismatched versions/fingerprints are rejected.
- Session ownership/version checks happen before data advances source state; replay is not counted again.
- captured_at must be fresh on the Backend clock (default max age 3 seconds, future tolerance 1 second). Source timing is local to its continuity; gap threshold defaults to 2000 ms. Deployments must synchronize clocks.
- Stalled/error/reconnecting/stopped/completed sources become unavailable rather than clearing an operational episode or emitting zero measurements. A new valid continuity must rebuild presence evidence.
- HTTP monitoring responses, including error bodies, are bounded by `AiPreview:MaxMonitoringResponseBytes` (default 4 MiB; supported 1 KiB–64 MiB). Both declared and streamed lengths are checked before JSON deserialization. Oversized data is rejected as AI_MEASUREMENT_INVALID.
- Recorded video is controlled test input. Do not present unrelated recording timelines as synchronized live multi-camera evidence.

The existing generic v1 contract and raw preview endpoints are unchanged. Backend rejects a v1 measurement page for a checkout-configured session with CHECKOUT_PROTOCOL_UNSUPPORTED.
