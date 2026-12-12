# Manager recommendations: independent episodes

Approved business rule, 2026-12-10: **two or more independent occurrences of the same problem in the same Zone** qualify for an improvement review. They may occur on the same day and at different hours. This threshold is a project decision, not an industry standard or proof of a cause.

An occurrence is a distinct, non-empty persisted Event ID or Incident ID. Repeated frames, measurements, WARNING/CRITICAL updates or repeated reads of one ID count once. Events and Incidents are analyzed separately; different types or Zones never combine to meet the threshold.

| Selected activity | Result |
|---|---|
| No eligible records | Summary only; no AI call |
| One eligible occurrence | Summary only; no AI call |
| Two occurrences, same type and Zone, same day | Eligible for a suggestion |
| Seven occurrences, same type and Zone, same day | Eligible; count is seven, days affected is one |
| Two occurrences at different hours | Eligible; no shared hour is asserted |
| One occurrence in each of two Zones or types | Two separate groups; neither qualifies |
| Seven updates of one Event ID | One occurrence; does not qualify |

The selected period is 1–93 inclusive store-local calendar days, through today. Eligible Events are cleared Long Queue, Excessive Wait, Checkout Capacity or Congestion records in an active Zone. Eligible Incidents exclude dismissed records. Store activity uses identified live-camera records and Staff-reported/manual Incidents; recorded demo video and unknown sources are excluded. The compatibility API retains a separate recorded-video scope. Existing source, store and authorization checks remain in force.

Groups rank by occurrence count, then affected-day count. Days and a shared local hour describe the evidence; neither is a qualification requirement. Counts remain complete while supporting-record previews are limited to 100 per group. The summary shows up to 20 groups; AI reviews up to eight qualifying groups. Qualification permits review, but does not guarantee useful AI advice. Provider failure or unsupported advice retains the factual summary.

The Manager reads the problem, counts and original records, then accepts, defers or declines the proposed improvement. Evidence supports repetition; causes remain hypotheses to verify. Acceptance records the decision and audit only. It creates no Task, sends no Operator handoff and changes no shift or SLA policy. Accept rechecks the saved evidence; missing or changed evidence returns a conflict without an acceptance audit.

New analyses save evidence version `historical-pattern-v3` and advice version `manager-prevention-v4` in the existing Recommendation JSON. Old v1/v2 snapshots remain readable and are revalidated using their saved rule, including their historical date/hour grouping. They are not reused as current advice. No database migration, backfill, shared-data reset or release tag is required.

Automated proof: `ManagerRecommendationTests` covers zero/one/two/seven occurrences, same-day and mixed-hour groups, duplicate/missing IDs, type/Zone/source separation, eligibility exclusions, ranking, acceptance, archived evidence and uncapped counts. `RecommendationModelTests` checks the prompt contract. Frontend tests cover same-day analysis and review links. Run results are recorded in [VALIDATION.md](VALIDATION.md) and the authorized RP5 Unit Test matrix; these isolated checks do not call the live AI provider or modify the shared database.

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
