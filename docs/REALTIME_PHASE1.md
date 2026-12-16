# SignalR Phase 1 — Tasks and notifications

## Contract and boundaries

`/hubs/operations` is an authenticated ASP.NET Core SignalR endpoint for ADMIN,
OPERATOR and MANAGER. Browser access tokens are accepted in the query string only
under this hub path; normal REST endpoints still require a bearer header.

Server-owned subscriptions:

* `TasksChanged` (no payload): OPERATOR and MANAGER only, matching current desktop
  task-read roles. Covers Task, offer, assignment-history and evidence mutations
  made through the EF business transaction. The client reloads authorized REST data.
* `NotificationsChanged` (no payload): only the authenticated notification recipient,
  across that user's connections. Includes new inbox items and read/read-all changes.

Clients cannot choose groups or receive raw Task/notification data from the hub.
`Ping` revalidates account status, role and credential stamp. An independent,
server-owned guard also rechecks every 30 seconds without client cooperation.
Its default connection ceiling is 512. Configure these with
`Realtime:RevalidateSeconds` (5–300) and `Realtime:MaxConnections` (1–10000).
Token expiry closes
the connection; the Web client reconnects on renewed credentials and tears down on
logout/account change. Revocation is rechecked at connection and on the 30-second
heartbeat/server guard; REST independently checks authorization on every data request.

REST commands, snapshots, evidence/video delivery, background workers and Mobile
FCM are unchanged. Event/Incident/health/telemetry push and multi-instance inference
ownership are not implemented by this phase.

## Consistency and fallback

The EF store captures invalidations, saves and commits, then publishes. Rollback
does not publish. Read/read-all use their own post-write publication. Socket failure
is logged and must not fail an already committed REST command. Publication has a
two-second budget. Notifications remain persisted in SQL; socket receipt never
marks an inbox item read and does not consume FCM delivery status.

This phase deliberately has **no durable SignalR outbox or event replay** and needs
no schema migration. Invalidations are hints, not exactly-once events. Initial
connection/reconnection and page visibility recovery resync existing REST loaders.
Covered Task feeds reconcile every 30 seconds even when connected; disconnected
feeds retain their original 4-second/backoff polling. Notifications use 5-second
fallback and 30-second connected reconciliation. A commit immediately before a
process crash can therefore be recovered without making business state depend on
socket delivery. The inbox's existing latest-100 limit still applies.

The client shares one reference-counted connection per signed-in Web application
instance (not one per page). Initial-start retry is bounded to a 30-second backoff;
automatic reconnect is separate. Bursts coalesce into REST refreshes and loaders
remain single-flight. Open assignment dialogs remain paused until closed; telemetry
does not use this hub. Polling for uncovered domains is deliberately unchanged.

## Server deployment checklist

1. Deploy Backend, then Frontend; old deployments/blocked sockets fall back to REST.
2. Use the same Backend origin already configured through `VITE_API_URL`.
3. Ensure the reverse proxy forwards `/hubs/operations`, including `/negotiate`, to
   the API, permits WebSocket upgrades, and does not buffer streaming transports.
   Idle timeout must permit SignalR heartbeats; verify the deployed proxy rather
   than assuming the app's media/WebRTC proxy configuration covers the hub.
4. HTTPS and explicit `Cors:Origins` must include the real Web origin; never use a
   wildcard with credentials. Browser client uses bearer auth, not auth cookies.
5. Do not log `access_token` query values at Nginx/CDN/application boundaries.
   The app's existing Microsoft.AspNetCore log level is Warning; check overrides.
6. Phase 1 assumes one API instance. Multiple instances require a reviewed SignalR
   backplane/service and cross-instance invalidation. Redis cache alone is not it.
7. Confirm a Staff acceptance updates both desktop task views without waiting for
   polling; disconnect/reconnect and repeat. Verify notifications stay private.

Rollback switches: `Realtime__Enabled=false` on Backend stops mapping the hub;
`VITE_REALTIME_ENABLED=false` at Web build time disables the connection. REST
fallback remains usable. No Mobile/AI/FCM/DB changes are required.

## Verification

Focused tests cover post-commit publication, rollback, socket failure after commit,
recipient read-state isolation, task/offer/evidence invalidation, server-owned role
groups, account/credential revocation, shared client connection, initial retry,
reconnect/resync, logout and polling fallback. Existing Task/inbox/evidence/SLA
tests remain regression anchors. Production WebSocket routing and multi-instance
behavior require deployment validation; a local test pass is not that validation.


## Phase 2: event/incident and camera runtime invalidation

- `EventsChanged`: Admin/Operator/Manager viewers; event create/delete, priority/status/clear transitions and evidence changes. Metric-only updates do not broadcast global event changes.
- `IncidentsChanged`: Admin/Operator/Manager invalidation hints (Admin camera feed; global incident REST stays Operator/Manager-only); incident/detection writes. Existing task and personal notification channels are unchanged.
- Admin/Operator clients call `WatchCamera(cameraId)` for an existing camera, at most 16 subscriptions per connection, and `UnwatchCamera(cameraId)` when leaving. No arbitrary group names are accepted. Manager camera watches are rejected.
- `CameraRuntimeChanged(cameraId)` contains only an ID. Runtime snapshots, incident feeds, evidence and all business mutations remain authorized REST operations. Camera updates coalesce in a bounded queue (default 256 entries, drop oldest on overflow), flush every 1000 ms, and never transport frames or alter AI owner leases.
- Configuration: `Realtime:RuntimeIntervalMs` (250-10000, default 1000), `Realtime:RuntimeQueueCapacity` (16-2048, default 256). Existing connection/session limits apply.
- FE rejoins watched cameras after reconnect; rejected watches retain normal runtime polling. Connected camera runtime reconciles every 5 seconds; disconnected/unsubscribed cameras retain the existing 1-second default polling. Domain lists retain 30-second safety reconciliation and existing disconnected fallback. Requests remain single-flight with coalesced refresh hints.
- This phase does not migrate camera health, scheduling, mobile, heatmaps or Python transport. No database/schema or deployment changes are required by these additions. Existing reverse-proxy WebSocket/timeout requirements still apply. No production deployment verified.

Observation timestamps and metric-only changes on Event lists use the 30-second reconciliation rather than per-frame global invalidations. Camera-scoped runtime hints provide the faster live measurement path.

## Phase 3: health and workforce (desktop web)

- `HealthChanged` is an Admin-only, empty invalidation hint. Camera/connection/health-event writes queue it after commit. Completed service checks also queue it after updating their readable live snapshot, even if issue-history persistence is unavailable. Existing hysteresis, probes, notification creation and recovery rules are unchanged.
- Health bursts share one atomic dirty bit, flushed by the existing runtime broadcaster at `Realtime:RuntimeIntervalMs` (default 1000 ms). This is constant-memory regardless of camera/probe count. A failed send is recovered by REST reconciliation; no new durable outbox or retry queue is introduced.
- `WorkforceChanged` is a Manager-only, empty post-commit hint for shift templates, assignments/check-in/out, zone assignments, swap/cover requests and leave. Zone staffing/status and account eligibility changes also invalidate workforce views. No user roster, leave details or recipient identities are broadcast.
- Web System health, Service health and Setup overview resnapshot on health hints/reconnect. Successful connected safety reads run every 30 seconds; disconnected System/Service health retains the existing 5-second default, Setup overview 30 seconds. Health probe schedules do not change.
- Weekly Schedule, Work shifts, Shift changes and Leave use workforce hints, reconnect/resume snapshots and 30-second fallback/safety reads. Current filters/week/page remain intact. Editable dialogs pause background refresh and resnapshot when closed; mutation commands and server validation remain REST-owned. Local clocks/countdowns are not converted to SignalR.
- No server configuration, deployment, SQL, FCM or Mobile changes are part of Phase 3. Phase 4 below extends the foreground/Manager/config contracts. Production proxy/reconnect validation remains separate; future heatmap/detector transport depends on their upstream contracts first.

## Phase 4: Staff foreground and Manager/config freshness

- Staff hub access is now allowed, but Staff receives no desktop groups and cannot watch cameras. `StaffChanged` targets affected user IDs for task assignment/previous assignment, offers, evidence authors, shift assignment, leave and swap/cover changes. Shared shift/zone eligibility changes invalidate currently connected Staff, using the bounded session registry rather than an unbounded roster query. Notification arrival/read remains the existing per-user `NotificationsChanged` contract.
- Mobile owns one foreground authenticated transport, rejects old-session callbacks, serializes physical shutdown/replacement across user changes, resnapshots on resume/reconnect, and retains polling/FCM. See Mobile `docs/FOREGROUND_REALTIME.md`. No evidence bytes or business objects are pushed.
- `ManagerChanged` is Manager-only and invalidates the current dashboard/analytics loaders. The post-commit publisher advances the singleton analytics cache generation before sending hints. Cache keys include a random process epoch and generation to avoid reusing pre-commit or pre-restart cache entries; superseded entries expire at the existing TTL. Historical exports remain request-driven and uncached. This generation policy assumes the documented single-API-instance rollout, not a multi-node distributed invalidation scheme.
- Recommendation persistence emits Manager-only `RecommendationsChanged`. Web history refreshes via GET only; invalidation never re-runs AI analysis/generation or exports. An open review warns about a changed saved status without replacing local input.
- `ConfigChanged` is Admin-only and carries no setting values or secrets. It covers monitoring/config/rules, response/SLA policies/actions, catalogue/specialty/task mappings, settings and camera configuration. Camera observation/last-seen-only updates are excluded. Relevant web editors compare read-only saved snapshots on hints/reconnect and 30-second safety reads, display a changed-settings notice, and require confirmation before a whole-page reload. They never hydrate an unsaved form automatically. Existing server version/concurrency checks still own save safety.
- No schema, seed, live DB, FCM worker, inference/owner lease, media transport or server/proxy configuration was changed. No production/device deployment is claimed. Existing feature switches and REST reconciliation remain the rollback/recovery path; there is still no durable SignalR outbox or multi-instance backplane.
