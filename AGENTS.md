# AGENTS.md — FA26SE103 Backend

> Requirements baseline: **2026-11-19**, Report 3 SRS BR-01–BR-165. Target repository: `GFA26SE39-FA26SE103/Back-End`. This document guides coding agents; **it does not assert that planned features are implemented**. Read current branch/source and dated evidence before editing.

## Project state and team decisions (keep current)

Updated: **2026-12-31**. Update this section with every feature or decision, in the same push; replace outdated lines instead of adding a log.

**Dates and workflow**

- Documents are due 2027-01-09; the council starts 2027-01-17. The result is judged against the original registration form.
- Work directly on `main` and push it. Back-End `main` deploys through GitHub Actions and Front-End `main` through Vercel. When both change, push Back-End first and wait until it is live. Database has no automatic deployment.
- Commit as the user only, with no AI attribution lines.
- Web UI stays clean: plain wording, no small explanatory notes under features.
- A web page that fails to render shows "Something went wrong" with Reload and keeps the sidebar (`ErrorBoundary.tsx`). React effects must not return the result of `scrollIntoView`: new Chrome returns a promise, which crashes the page.
- Incident details (Operator and Manager share `IncidentSections`): title and Dismiss on top, the uncropped evidence picture or staff report on the left, timeline and linked tasks on the right. Without evidence the right-hand cards use the full width.

**Manager flow (WF-05)**

- Form scope: dashboards and KPIs; customer traffic, queues and staff performance; AI recommendations; report export. Do not grow it into HR: no scores, rankings or reviews of people.
- Analytics: customers by hour, daily activity, team performance, staff performance by name, zones, and csv/xlsx/pdf export. See [MANAGER_ANALYTICS_API.md](docs/MANAGER_ANALYTICS_API.md).
- Congestion Events are triggered by people per m² (people in the Zone ROI / Zone area), never by a people count. Activation needs the Zone area and exactly one ROI covering it; a rule saved in `PEOPLE` must get new thresholds first. The area cannot change while the rule is active.
- Heatmap: Issues, Customers, Density, Queue or Wait tabs; period Day, 7 days, Month or Custom (no Week); View by Zone, Day (Issues only) or Floor map. Hours show 08–21 and widen when data exists outside. The grid is small colored squares without numbers; pointing at one shows its figure beside it. The legend sits above the grid; under Issues, Zones without issues fold behind "Show N more zones".
- Customer figures are average people present, never visitor counts. The web shows them as whole numbers ("Under 1" below 0.5); queue, wait and density keep decimals, and exported reports keep the exact average. Density is those people per m² of the Zone area the Admin enters in Store layout; Zones without an area have no density. Longest wait is the longest checkout wait (Database V33); average wait is total finished wait time / finished waits, Lane to Service (Database V35, `CheckoutMetricBucket`). People who left the queue and people the camera lost are counted apart and never enter the average. The Zone comes from the counter, so a counter with saved history can be disabled but not deleted. Two cameras on one counter: the one with more observed seconds in each 5-minute interval is used, never both. The average triggers no Event; Excessive Wait still uses the longest current wait. Recorded video is a backup for demos: shown separately, never mixed with live data and never used for recommendations.
- Recommendations: three reasons only (`historical-pattern-v5`, `OperationalRules.cs`, [RECOMMENDATIONS.md](docs/RECOMMENDATIONS.md)). Serious: one critical record or an Event of 15 minutes. Repeated: same hour on 3 days. Increasing: last 7 days at least 3 records and twice the 7 before. Do not add more reasons without asking. Only cleared Events count. Accepting changes no shift or Task by itself.
- Recommendation loop: problem → action → Manager decision → follow-up → result. The system picks the action from data (`RecommendationPlaybook.cs`); AI only words it, and standard wording is used when AI is down. Accept saves an action and a review day, then record counts before and after are compared. Not reduced: it is suggested again with "Last time". Declined: hidden until it gets worse.
- Surveillance video (web): streams keep running for 5 minutes in a hidden tab, then stop; a dropped one restarts when the tab is shown again. LIVE appears only once a picture is decoded. AI workers read cameras on their own, so this never affects detection.
- Checkout attendance: a counter is attended when a person stays in its Staff ROI. Queue with nobody there is Critical (`noStaffedAlertLevel`). With one attended counter only Long Queue alerts, not Checkout Capacity. Events keep the first reading in `openingCheckout`; older Events have none, so attendance is unknown.

**Demo data on `FA26SE103` (production)**

- The team resets it often with `Database/Demo/FA26SE103_Database_Initial_Schema.sql`, which deletes everything. Pull Database first: a copy from before V33 removes `max_wait_seconds`, and the customer figures then show no data; one from before V35 stops this Backend from creating Tasks and saving Staff Reports, and average wait shows no data. This one file is enough: it includes the Manager top-up and the V34 heatmap settings. Run `FA26SE103_Manager_TopUp.sql` alone only to fill later days without a reset; keep both copies equal. The seed gives every monitored Zone a sample area scaled from the map, not measured, and Congestion thresholds 0.5/1.0 people per m² (exits 0.4/0.8), still in draft; set the real camera floor area before activating. Last reset on `FA26SE103`: 2026-12-31.
- Seeded history is synthetic; say so in the demo. `FA26SE103_Dev` was behind V17–V33 when checked on 2026-12-31.

**Open before the defense**

- Full run with a real camera on production: detection → Event cleared → Task → Analyze → suggestion. Measured AI accuracy and latency are still needed.

## Read first and establish scope

1. Read this file and any workspace-root `AGENTS.md` that applies.
2. Read [README.md](README.md), relevant current source/tests and [docs/API.md](docs/API.md).
3. Review [docs/PROJECT_CONTEXT.md](docs/PROJECT_CONTEXT.md) for the current SRS target and separately dated implementation history; do not treat historical snapshots as current requirements.
4. Use [docs/VALIDATION.md](docs/VALIDATION.md) as **dated evidence only**, not proof of the current commit or environment.
5. If changing persistence, inspect the **canonical Database repository SQL scripts**, approved ERD and the target environment before editing.
6. For deployments, follow [docs/DEPLOY_DEV.md](docs/DEPLOY_DEV.md).

Decision priority: latest explicit approved user/team decision and current Report 3 SRS (BR-01–BR-165) → applicable frozen BM-04 commitment → approved database/schema → current source/code contracts → historical notes. If these conflict, report the discrepancy and ask for a decision rather than silently inventing a rule. BM-04 mainly commits scope, test coverage and outcomes; it does not mandate a particular checkout table layout.

**Do not equate:** approved design, feature branch, merged `dev` implementation, deployed SQL schema, successful automated tests, and end-to-end staging acceptance.

## Current workflow names and boundaries

- **WF-01 Configure and Activate Store Monitoring**.
- **WF-02 Detect and Route Operational Issues**.
- **WF-03 Execute and Verify Operational Tasks**.
- **WF-04 Plan Staff Shifts and Resolve Coverage Changes**.
- **WF-05 Review Operational Performance and Generate Reports**.

Avoid obsolete four-mainflow labels as the current business workflow model; older docs may retain them as implementation history.

### Operational monitoring versus Incident qualification

- Valid AI measurements are evaluated through `MonitoringRule` and create/update **OperationalEvents only**, not Incidents directly. A rule must not target an IncidentType.
- Event alert level (`WARNING`/`CRITICAL`) is **not** SLA response priority (`CRITICAL`/`HIGH`/`MEDIUM`/`LOW`). Never map these by matching strings.
- Event episodes update/clear under the configured lifecycle; no silent Event-to-Incident conversion.
- Current post-cutover response policy persistence is **`SLAPolicy` and `SLAPolicyAction`**. Legacy `/response-policies` endpoints may remain as compatibility facades; **do not recreate the removed legacy response-policy tables**.
- Task types are real references (Database V35): `SLAPolicyAction.task_type_id` and the `StaffReportTaskType` table. Never read them from `action_parameters_json` or `StaffReport.original_input_json`. This Backend needs V35 before it is deployed.
- WARNING may notify without Task creation; CRITICAL may create an operational Task only when the approved enabled policy/action applies. No arbitrary fallback if missing, ambiguous or invalid.
- Camera/service health events remain technical health records, not automatically operational Incidents.
- Staff Reports require Staff confirmation and appropriate report type/duplicate/qualification handling before Incident/Task actions. AI draft suggestions do not create a persisted Incident or Task by themselves.
- **Sole approved direct AI Incident exception:** validated, evidence-backed Fallen Person detection may create a deduplicated `FALLEN_PERSON` Incident and dispatch TT-16 without a fabricated StaffReport or OperationalEvent intermediary. This is an approved target, not proof of implementation. Do not generalize it to other safety scenarios or reuse obsolete `MonitoringRule → Incident` behavior; reconcile provenance and SQL constraints through Database-first review.

### Dispatch, SLA, task verification

- Select exactly one valid approved SLA policy for the applicable EventType/IncidentType/standalone TaskType path; capture policy identity/version, priority, deadlines and provenance where required.
- SLA response clock: Task creation to first valid acceptance; resolution clock: Task creation to Verified. Deadlines use continuous wall-clock time; retries, reassignment and shift changes do not reset them.
- Eligibility considers specialty, published active shift, availability/check-in, zone and workload. Ring progression: same Zone → adjacent same-Floor Zones → remaining same-Floor Zones → adjacent Floors → other Floors → Operator exception. Follow current implementation and policy; no magic global retry count.
- `Handle Now`, `Handle Later`, `Cannot Handle` remain distinct. First valid offer acceptance wins atomically; competing offers are cancelled; expired offers are not declines.
- Task origin is exactly one of `OPERATIONAL_EVENT`, `INCIDENT`, `STAFF_REPORT`, `MANUAL`, respecting exclusive origin FKs.
- For Incident corrective Tasks, valid After Photo **or** Completion Note can satisfy the submission requirement subject to the precise current task contract; Before Photo is optional. Do not weaken task-type-specific mandatory checks.
- Mandatory MANUAL verification includes snapshotted CRITICAL SLA response priority and configured safety task types. Do not substitute an OperationalEvent CRITICAL alert level.
- MANUAL rejection #1 returns to work; #2 requires an eligible replacement/reassignment path without SLA reset, with Operator handling when no eligible replacement is available.
- Close an Incident only after its mandatory Tasks are verified and blockers are cleared. Do not close merely because an Event cleared.

### Workforce, analytics, recommendations

- SWAP/COVER: Staff request → peer response → Manager decision. Recheck specialty, shift, availability, overlap, weekly-hour cap and check-in rules at the relevant decision points.
- Both participants must satisfy the current same non-null primary specialty requirement for eligible transfers; do not silently bypass it.
- Keep OperationalEvent and Incident analytics separate. Missing observations are unavailable, **never zero**.
- Recommendations are advisory; accepting/viewing them does not directly modify shifts, policies or Tasks.

## Backend architecture

```text
src/Supermarket.Api/             Controllers, authentication, validation and DI
src/Supermarket.Application/     Application use cases, orchestration and contracts
src/Supermarket.Domain/          Domain models and business invariants
src/Supermarket.Infrastructure/  EF persistence, adapters, secrets and workers
tests/Supermarket.Tests/        Domain, application, API and integration checks
```

- Controllers are thin; never use `DbContext` directly from API controllers.
- Domain remains independent of ASP.NET/EF.
- Do not expose scaffolded EF entities as HTTP DTOs.
- SQL Server is persistent source of truth; Redis is not a second authoritative database.
- Python AI provides detections/measurements; backend owns operational policy, lifecycle and security.
- Use ProblemDetails and typed domain/application errors; do not expose stack traces, connection strings, credentials or raw internal SQL.

## Database-first: mandatory

**Do not use EF code-first migrations** for this repository's team schema changes.

Approved design/ERD → reviewed **versioned SQL script in Database repository** → approved environment preflight/backup/application → regenerate EF scaffold → inspect generated diff → update custom mappings/contracts/use cases/tests/docs.

- No business logic inside generated scaffold files; don't hand-edit them to simulate a deployed schema.
- Do not infer the database's applied version from docs or a branch alone. ERD V7 and later SQL versions are dated design artifacts; inspect the actual target environment and reconcile it with the current SRS before schema work.
- Preserve independent OperationalEvent/Incident/StaffReport provenance and exclusive Task origin references.
- Coordinate all new tables/FKs/constraints with the Database repo and other services.
- Never apply SQL to a shared or production database without an explicit instruction identifying the target and an agreed safety plan.

## Checkout counters / checkout-specific ROI — Backend implemented

Status (2026-11-11): V17 applied and metadata verified on `FA26SE103_Dev`; the two tables are scaffolded. Backend CRUD/HTTP, readiness/version guards, shared-camera coordinator, private AI v2 adapter, counter aggregation, OE-04 writer integration and runtime API are implemented. `Checkout:Monitoring:AiContractEnabled=false` gates checkout activation until AI-Service v2 is implemented and validated; CRUD does not require this flag. Frontend, AI-Service implementation and real-footage end-to-end acceptance remain pending. See `docs/CHECKOUT_API.md` and `docs/CHECKOUT_AI_PROTOCOL.md`. Do not infer deployed readiness from branch tests; reconcile with Report 3/Task plan before further schema changes.

- `CheckoutCounter` is a logical lane identity tied to a Checkout Zone (`zone_id`, `code`, `name`, `is_enabled`). Floor-plan geometry is not in the current K9 data-model scope; add it only after separate ERD/Database approval.
- `CameraCheckoutMapping` associates a camera and counter and stores `lane_roi`, `staff_roi`, `is_enabled`, plus an explicit queue-measurement-source selection. A counter may have multiple camera mappings, but exactly one enabled mapping is selected as its queue-count source. Camera and counter must be on the same Floor. Keep generic `CameraZoneMapping` behavior and API unchanged.
- Lane ROI and Staff ROI are independent polygons in normalized camera-frame coordinates. Both are required for an enabled checkout mapping; do not require adjacency, overlap or containment.
- Aggregate staff-presence state by `counterId`: `PRESENT` after at least one enabled, healthy, fresh and sufficiently observable mapping confirms presence for about 15 seconds; `ABSENT` only after every enabled mapping is healthy/fresh/sufficiently observable and confirms absence for about 15 seconds; otherwise `UNKNOWN`/`UNAVAILABLE`. Unknown time does not count toward either persistence period. When valid sources disagree, a persisted `PRESENT` wins and disagreement is observable for diagnosis. Validate both 15-second values with footage.
- Queue count comes only from the selected queue-source mapping for each counter; never sum overlapping camera detections or use cross-camera ReID. Existing queue logic is continuous track dwell in ROI ≥5 seconds, not a motion-based standing classifier or proof of checkout waiting. Validate it against footage. Do not automatically switch queue sources when the selected source fails.
- `Observed Staffed Checkout Ratio` describes observed staff presence, not an active transaction or POS-level utilization. For OE-04, define demand `Q` from valid queue measurements and staffed supply `S` as distinct counters in `PRESENT`; configure the queue minimum, demand-to-staffed-capacity threshold and persistence through MonitoringRule, not hardcoded constants. `Q > 0` with `S = 0` indicates pressure only when coverage is sufficient; otherwise report unavailable, never zero.
- OE-01 Long Queue and OE-04 Checkout Capacity Issue may coexist. K9.8 audit confirms TaskDispatch idempotency is per EventId, not across event types: two distinct events may create separate Tasks, even with the same TaskType. Dispatch was not changed; do not silently add global Zone/TaskType suppression. Any cross-event action coordination requires an explicit decision.
- Waiting time is a separate metric requiring validated queue-entry and service-start signals/tracking. A lane polygon alone does not establish waiting time. Finished waits (AI-Service `CheckoutRoiMeasurements`) follow one camera track from Lane to Service; their accuracy is not yet validated on store footage.

## Spatial, security and runtime invariants
## Spatial, security and runtime invariants

- Supermarket → Floors → Zones; Cameras belong to Floors, and camera/zone mappings must not cross Floors.
- No face recognition, cross-camera person ReID or persistent customer identity.
- Only authorized admins change configuration and accounts; preserve last-active-Admin protections.
- Hash passwords with approved hasher; store camera credentials as encrypted recoverable secrets or protected references, never plain text in source/logs.
- Do not assume waiting-time/checkout-capacity model accuracy, camera availability or operational actions from an unvalidated demo.
- Missing, stale or unreliable measurements must not create spurious Events, qualify Incidents, produce successful AUTO verification or drive recommendations.

## Implementation and verification protocol

**Before edits**

1. Confirm repository, branch, current SHA and scope; preserve unrelated changes.
2. Read relevant contracts/controllers/use cases/entities/adapters/tests and any Database scripts involved.
3. Separate *required behavior*, *current implementation*, *known gap*, and *proposed change* in the task plan.
4. Flag schema/API/official-document contradictions rather than asserting one stale document as truth.

**After behavior edits**

1. Add focused domain/application/API regression tests.
2. Run targeted tests, then relevant non-SQL suite; run SQL integration only with approved isolation or rollback.
3. Update API/OpenAPI and affected integration docs; note cross-repository changes needed (Frontend, Mobile, AI Service, Database).
4. Report exact commands/outcomes, commit/branch, changed files, unrun tests and remaining gaps. Do not copy old pass counts into current results.

```powershell
dotnet restore --configfile NuGet.Config
dotnet test --no-restore --filter "Category!=SqlIntegration"
dotnet publish src/Supermarket.Api -c Release --no-restore
```

For docs-only changes: inspect links/context and use `git diff --check`; avoid claiming runtime validation.

## Completion gates and honest reporting

Do not claim full Review 2/end-to-end completion until evidence covers StaffReport qualification and routine flow, approved SLA policy matching and escalation, multi-ring dispatch and operator fallbacks, AUTO/MANUAL verification/rework, mandatory Incident closure, analytics/export and unavailable-metric handling, and cross-role staging scenarios. Check current BM-04/Report 5 commitments for exact minimum tests and thresholds; do not fabricate them here.

The newest dated `docs/VALIDATION.md` entries are useful history, but a passed test on an earlier branch or schema is not proof for later changes.

## Git and agent conduct

- Respect the user's branch instructions; do not create worktrees/branches unless asked.
- Never commit secrets, real camera URLs/passwords, unredacted media, local appsettings, key rings, generated build/test data or production dumps.
- Request explicit approval before destructive changes, shared DB writes, deploys or irreversible migration steps.
- Make narrow, reviewable commits and preserve unrelated files.
- Report what was **actually changed**, what was **only planned**, and what remains unverified.
