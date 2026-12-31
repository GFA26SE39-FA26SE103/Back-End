# Manager recommendations: review rules

Current rule (`historical-pattern-v5`, code: `OperationalRules.Assess`). Records are grouped by kind (Event or Incident), type and Zone. A group gets a suggestion when **any one** of three reasons applies. The thresholds are project decisions, not an industry standard or proof of a cause.

| Reason | Condition | Priority |
|---|---|---|
| `SERIOUS` | At least one critical record, **or** one Event that lasted 15 minutes or more. One record is enough | `HIGH` |
| `REPEATED` | Same local clock hour on at least 3 different days, each no more than 7 days after the one before | `MEDIUM` |
| `INCREASING` | The last 7 days have at least 3 records and at least twice the previous 7 days, which must not be empty. Needs a period of 14 days or more | `MEDIUM` |
| `MONITOR` | None of the above: shown in the summary only, no AI call | `LOW` |

When several apply, the first in this order is saved as the reason. Critical means a CRITICAL Event, or an Incident whose saved SLA priority is CRITICAL. An Event keeps its highest level after it eases.

Events cleared in under 60 seconds stay in the evidence and can be `SERIOUS`, but do not count toward `REPEATED` or `INCREASING`. Incident duration is not measured. Staffing can be planned only from Event groups with a repeated hour.

An occurrence is a distinct, non-empty persisted Event ID or Incident ID. Repeated frames, measurements, WARNING/CRITICAL updates or repeated reads of one ID count once. Events and Incidents are analyzed separately; different types or Zones never combine.

| Selected activity | Result |
|---|---|
| No records, or no reason applies | Summary only; no AI call |
| One short WARNING Event | `MONITOR`; summary only |
| One CRITICAL Event, or one WARNING Event lasting 15 minutes | Qualifies |
| Two short WARNING Events, 40 minutes apart or on two days | `MONITOR`; does not qualify |
| Short WARNING Events at 18:00 on three days in a week | Qualifies (`REPEATED`) |
| One short WARNING Event in each of two Zones or types | Two separate groups; neither qualifies |

The selected period is 1–93 inclusive store-local calendar days, through today. Eligible Events are cleared Long Queue, Excessive Wait, Checkout Capacity or Congestion records in an active Zone. Eligible Incidents exclude dismissed records. Store activity uses identified live-camera records and Staff-reported/manual Incidents; recorded demo video and unknown sources are excluded. The compatibility API retains a separate recorded-video scope. Existing source, store and authorization checks remain in force.

Groups rank by qualification, `HIGH` priority, critical count, record count, then affected-day count. Counts remain complete while supporting-record previews are limited to 100 per group. The summary shows up to 20 groups; AI reviews up to eight qualifying groups. Qualification permits review, but does not guarantee useful AI advice. Provider failure or unsupported advice keeps the factual summary and uses standard wording.

## Action, decision and follow-up

`RecommendationPlaybook` chooses one action from saved facts. AI only writes the title and description for that action.

| Problem | Action |
|---|---|
| Checkout, counter empty in at least half of the Events with a reading, mostly nobody scheduled | `ADD_CASHIER` |
| Checkout, counter empty although staff were scheduled, or attendance unknown | `CHECK_COUNTER` |
| Checkout, Floor Staff already improved the same problem | `ADD_FLOOR_STAFF` |
| Checkout attended, paired neighbouring queue at least 2 people shorter | `REDIRECT_QUEUE` |
| Checkout attended, no better neighbour, repeated hour | `ADD_FLOOR_STAFF` |
| Congestion | `CHANGE_LAYOUT`, or `ADD_FLOOR_STAFF` if that already worked |
| Incident | Equipment: `ARRANGE_MAINTENANCE`. Obstruction: `CHANGE_LAYOUT`. Others: `CHECK_MORE_OFTEN` |

Attendance comes from `openingCheckout` in the Event metadata: the counter reading when the Event opened. The most common Incident title is shown to the Manager and used in standard wording, but is not sent to AI. If AI fails or omits a candidate, standard wording is saved and AI rewrites it on a later analysis.

Accept saves `actionPlan` with the action (the Manager may pick another; `OTHER` needs a note) and a review day after 7–60 complete days, 14 by default. The follow-up counts eligible records of the same type and Zone (and hour, if repeated) over equal numbers of complete days before and after the accept day.

| Status | Meaning |
|---|---|
| `WAITING` | Review day not reached. The problem is not suggested again |
| `IMPROVED` | At least 20% fewer records |
| `STILL_HAPPENING` | Otherwise. Suggested again with the previous action and counts |
| `INSUFFICIENT` | Events only: live camera data on fewer than 80% of the days in either period |

It is a comparison, not proof that the action caused the change. A staffing plan uses its own roster and queue comparison instead. A declined problem stays hidden in every period until it has its first critical record, or at least 3 records in the last 7 days and twice the weekly rate at the time of the decision.

The Manager reads the problem, counts and original records, then accepts, defers or declines the proposed improvement. Evidence supports severity, duration or repetition; causes remain hypotheses to verify. Acceptance records the decision, action, review day and audit only. It creates no Task, sends no Operator handoff and changes no shift or SLA policy. Accept rechecks the saved evidence; missing or changed evidence returns a conflict without an acceptance audit.

New analyses save evidence version `historical-pattern-v5` and advice version `manager-prevention-v10` in the existing Recommendation JSON. Old v1–v4 snapshots remain readable and are revalidated using their saved rule, including their historical date/hour grouping. They are not reused as current advice. No database migration, backfill, shared-data reset or release tag is required.

Automated proof: `ManagerRecommendationTests` covers single critical, prolonged and short Events, repeated hours, surges, same-day and mixed-hour groups, duplicate/missing IDs, type/Zone/source separation, eligibility exclusions, ranking, acceptance, archived evidence and uncapped counts. `RecommendationModelTests` checks the prompt contract. Frontend tests cover same-day analysis and review links. Run results are recorded in [VALIDATION.md](VALIDATION.md) and the authorized RP5 Unit Test matrix; these isolated checks do not call the live AI provider or modify the shared database.

## AI timeout and diagnostics

The provider call has a default **60-second** deadline, configurable through `OperationalRecommendationAi__TimeoutSeconds` (1–120). A linked cancellation token applies the budget across sending, headers and body reading. This client disables the separate HttpClient timeout so it cannot shorten a configured 120-second budget. Caller cancellation propagates and is logged separately; there is no automatic retry. The factual summary and generic user-facing unavailable message remain unchanged when AI fails.

`OpenAiRecommendationModel` writes structured diagnostics without credentials, authorization headers, input aggregates, prompt text, raw provider bodies, generated advice or exception messages. Failure logs include request kind, model, send/read/parse/validation phase, configured timeout, elapsed milliseconds, HTTP status when available and a validated `req_...` provider request ID. Provider response status and incomplete reason are restricted to known values; for example `incomplete` / `max_output_tokens` identifies an unfinished response rather than a timeout.

| Event ID | Meaning / fields to check |
|---|---|
| 6100 | NotConfigured: required provider settings are missing |
| 6101 | Timeout: the configured linked deadline elapsed; check phase and elapsed time |
| 6102 | HttpError: provider returned non-success HTTP; 401/403 concerns access, 429 concerns limits/quota, 5xx concerns provider availability |
| 6103 | TransportError, TransportCancellation or ResponseReadError: failure sending or reading, without exposing exception details |
| 6104 | Invalid/incomplete/refused response, malformed JSON, schema or draft-value rejection; check FailureKind, ResponseStatus and IncompleteReason |
| 6105 | Caller cancelled (Information): not logged or returned as a provider failure |

For Main, inspect only this category's safe messages with `docker logs --since 15m capstone-backend-main 2>&1 | grep 'Recommendation AI'`. Do not copy raw request/provider payloads into diagnostics. A timeout increase gives the provider longer to respond; it does not guarantee a useful suggestion. Live-provider acceptance is separate from the isolated tests.

## Admin settings

Global settings exposes model and API key controls. Reasoning uses the model default unless overridden via the Admin API. This affects new recommendation model calls only. Existing results, camera processing and staff report drafting are unchanged.

The model picker requests OpenAI's model list via the backend. Successful lists are cached in memory per credential digest for 15 minutes. The ID filter selects GPT-4 and newer GPT families and o-series text candidates, excluding specialized models such as audio, image and realtime. Model IDs alone cannot verify structured response support. Keep the current selection if listing fails. Use Load models after entering a replacement key to avoid submitting incomplete credentials on each keystroke.

Both test and save accept `revision` from GET, `model` and `reasoningEffort` (nullable), optional `apiKey` for replacement or `useDefaultKey: true` to remove the override. Omit both key fields to keep the current credential. Each operation sends a small, potentially billable structured-output probe without store data. Save checks the revision again inside the transaction.

Null model and effort remove their respective overrides. The server uses OperationalRecommendationAi__Model and OperationalRecommendationAi__ApiKey when the corresponding row is absent. Without an effort override the request omits reasoning and uses provider defaults. Timeout remains server-managed. No environment files are written.

The three optional SystemSetting keys are Recommendation.Model, Recommendation.ReasoningEffort and Recommendation.ApiKey. Preserve the ASP.NET Data Protection key ring across restarts and restrict access to its volume. If the saved credential cannot be decrypted, replace it or select the default key. Do not silently switch billing accounts. Never log request bodies for these routes. UPDATE_RECOMMENDATION_SETTINGS records the actor, time, model, effort and credential change metadata only.
