# Admin-issued accounts and initial password — 10/12/2026

This is a real backend/web/Android implementation. SQL Main/Dev application, deployment, Android packaging, and live invitation-mail acceptance are separate from the local verification below.

## Approved behavior

Admin supplies full name, email, role, and Staff specialty; no password input. The server generates a random 96-bit credential plus required special/letter characters, stores only its salted hash, creates the account as `PENDING_ACTIVATION`, then sends its temporary password through the existing Gmail OAuth sender. It expires exactly 24 hours after issuance. Both email formats name the recipient's role: Admin, Manager and Operator receive the fixed web login link; Staff receive instructions to sign in using the Supermarket Ops Android app on their phone. Resending uses the account's current role.

Temporary login returns HTTP 200 with `passwordChangeRequired=true`, `passwordChangeToken`, and a ten-minute `expiresAt` capped at the temporary-password deadline. **`accessToken` is empty**. The proof is purpose-isolated, encrypted/authenticated with Data Protection, bound to user/email/current credential hash, and is not a bearer token. Clients keep it only in memory and cannot enter work screens or persist an authenticated session. Reloading/restarting requires signing in again with the latest temporary password.

`POST /api/auth/first-password` takes `{token,password,confirmPassword}`. A valid, different private password (8–128 characters with a non-whitespace special character) atomically replaces the hash, clears temporary fields, changes status to `ACTIVE`, and writes a sanitized audit row. The proof and temporary password then fail. The user signs in normally; no auto-login is performed. Real bearer validation rejects pending accounts and temporary hashes independently of UI routing or the creation feature flag.

Only Admin may `POST /api/users/{id}/resend-invitation`. It applies only to pending, enabled accounts and has a 60-second per-account cooldown rechecked in the SQL compare-and-replace. Each resend generates a fresh credential and a fresh 24-hour deadline; earlier credentials/setup proofs stop working immediately. It cannot reset an already activated legacy account. Disabling and re-enabling a pending account preserves pending activation and the original expiry; enabling alone does not activate it. Active-account/last-Admin protections stay in place.

Invitation delivery happens after the account transaction commits. `SENT` means Gmail accepted the send request, not proof that the recipient read the message. Timeout/failure is `UNCONFIRMED`; process cancellation can leave `PENDING`. Admin sees that state and can reissue after the cooldown. Delivery is not automatically retried, and there is no outbox or plaintext-password persistence. A response lost after creation requires refreshing the account list, not creating another account. Mail messages/errors and passwords must never be logged or returned to Admin. The existing best-effort password-change notification is queued after successful setup.

Forgot password remains available to eligible pending accounts, including expired temporary credentials. Proof of email ownership can complete a recovery reset and atomically activate the account. Disabled accounts remain ineligible. Existing active accounts have null temporary fields and retain their normal login/reset behavior.

## Database V23 — UserAccount only

Canonical script: `Project/Database/FA26SE103_Database_V23_UserAccount_Activation.sql`.

No table is added. The existing status check gains `PENDING_ACTIVATION`, plus three nullable columns:

| Column | Purpose |
| --- | --- |
| `temporary_password_issued_at datetime2(3)` | Issuance time and resend cooldown |
| `temporary_password_expires_at datetime2(3)` | Exact 24-hour deadline |
| `invitation_email_status varchar(16)` | `PENDING`, `SENT`, `UNCONFIRMED`; null for normal accounts |

The script changes no existing account values or passwords. It is transactional and repeatable, rejects unexpected statuses/constraints, and checks temporary-field consistency. The repository uses an explicit parameterized SQL adapter for these additions; generated EF files are not hand-edited. Temporary hashes carry a recognizable prefix so an older hasher cannot silently authenticate a pending credential during a mixed deployment. New private and legacy passwords retain their existing hash format. ERD attributes still need the team's corresponding update; no official diagram/report is edited by this increment.

## Coordinated rollout

The Database repository's full Demo reset and empty Setup schema include the same
V23 additions. Use the updated Demo script for repeated practice resets: seeded
accounts remain ACTIVE with their existing demo passwords and null activation
metadata, so resets do not require invitation emails or first-password setup.
New accounts created through Admin use the invitation flow and, like other new
runtime data, disappear on the next reset. Do not use a destructive reset as an
upgrade on a database whose data must be retained; apply V23 instead. The reset
script is not executed against Main/Dev as part of source verification.

1. Confirm target **Main database `FA26SE103`** and obtain a restorable backup through the existing SQL/server backup process. Check available disk space, backup success and the real current status constraint. Do not point this script at an inferred database.
2. Apply V23 on that explicitly selected database and verify all three columns and the new status check. Existing account counts/statuses/hashes must be unchanged. On 10/12/2026, V23 was applied to explicitly authorized Main `FA26SE103`, without backup at the user's request. A surrounding transaction compared all original account columns before/after: all 36 accounts were unchanged. All three new constraints are enabled/trusted. No reset was run and Dev was not changed.
3. Deploy the new Backend with the feature disabled initially. Existing login/recovery continues working. Keep the persistent Data Protection key volume and existing Gmail OAuth secrets.
4. Set these private server values and recreate only the API service:

```dotenv
AccountOnboarding__Enabled=true
AccountOnboarding__LoginPageUrl=https://supermarketops.kitsuracloud.com/login
```

5. Release matching Frontend and Android source/build. Do not release the new create-account UI while the Backend flag is disabled; it intentionally has no manual-password fallback. The source increment does not build APK or iOS packages.
6. With an explicitly designated test account/email, verify creation → actual invitation → restricted web/Android login → password change → normal sign-in. Check resend invalidates old credentials, disabled accounts stay blocked, normal legacy accounts work, and no operational screen opens before activation. Do not create/reset real users for evidence without authorization.

To stop new issuance, disable the feature; existing pending logins still require setup. Do not drop temporary columns or force pending accounts to ACTIVE to roll back. Keep a Backend version that enforces the gate. Scripts and key volumes must be retained while pending credentials/proofs exist.

## Verification

Evidence is in workspace `tmp/account-onboarding-20261210`, `tmp/onboarding-frontend-*.log`, and `tmp/onboarding-mobile-*.log`. These are local tests, not Main acceptance. The SQL tests opt into disposable `OnboardingTest_<GUID>` databases on Windows LocalDB, apply V23 twice, and drop only their own generated databases. They do not use shared data. Run them with `ONBOARDING_LOCALDB_TEST=1` and filter `FullyQualifiedName~AccountActivationSqlTests`; the normal non-SQL suite excludes them.

The focused Frontend run covers account creation without a password field, resend eligibility, restricted proof kept out of browser storage, confirmation validation, successful setup and superseded-proof rejection. Browser review uses local mock HTTP responses solely for layout and navigation. Flutter checks cover restricted login, no `/auth/me`/work calls before activation, no persisted session, setup failure/success and password-field visibility.

Verified on 10/12/2026:

- Final Backend Release test run after reset-script compatibility changes: **1,292 Passed, 0 Failed, 0 Skipped**, comprising 1,287 non-SQL checks and the five isolated SQL fixtures below. Test process disables Windows Event Log output because the sandbox denies that Windows log; production logging is unchanged. Release publish passed before these SQL/test-only additions. Final combined evidence: `tmp/account-onboarding-20261210/demo-reset-regression.trx`.
- Real SQL Server LocalDB fixtures: **5 Passed, 0 Failed**, each with its own temporary database. Covers repeated V23 application and legacy preservation, stale credential rejection, resend rotation, exact expiry, one-winner concurrent activation, and recovery/audit rollback. Additional checks execute the complete Demo reset (including real seed hashing) twice, verify every seeded password and ACTIVE/null-metadata state, remove a newly invited account on reset, activate a new account after reset, and verify enabled/trusted constraints on Demo and empty Setup schemas before/after repeat V23 application.
- Frontend focused auth/account/recovery/access checks: **68 Passed, 0 Failed**. After incorporating the team's newer main-branch test fixes, the **whole Frontend suite passed 538 tests across 55 files** with two workers. Production build passed. Lint passes with six existing warnings outside the changed files. Full-suite evidence: `tmp/onboarding-frontend-regression.log`.
- Flutter whole suite: **119 Passed, 0 Failed**; analyzer is clean. Includes a router test proving that requesting `/tasks` while pending remains on password setup. No APK or iOS build.
- Browser review at 1440×1000 and 390×844: password-setup form keeps Login's white/gray layout, eye control and readable inline instructions. Uses only local mock responses, not live users/mail.

CI follow-up on 10/12/2026: the legacy in-memory HTTP harness was accidentally
resolving activation's real SQL/mail dependency graph, which failed on a clean
GitHub runner without local settings. The harness now explicitly clears its SQL
connection and leaves activation unregistered; the activation HTTP test opts in
with its own fake store/sender. No production behavior or expected result was
changed. All 1,287 non-SQL tests pass with this isolation fix; evidence:
`tmp/account-onboarding-20261210/activation-ci-isolation.trx`.

Role-specific invitation follow-up: **1,295 non-SQL tests passed**, including
plain-text/HTML MIME assertions for all four roles, correct role delivery during
creation/resend, and resend after a role change. Gmail HTTP is mocked; these tests
send no real email. Evidence: `tmp/account-onboarding-20261210/invitation-role-platform.trx`.
