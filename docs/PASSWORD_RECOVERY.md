# Gmail password recovery

Implemented source increment: 10/12/2026. This document does not assert deployment or live Gmail delivery.

## Prepare Google Cloud OAuth

The sender uses **Gmail API with OAuth 2.0**, not an App Password. Authorize only `https://www.googleapis.com/auth/gmail.send`. Gmail's SMTP OAuth scope grants full mailbox access; the send-only API scope is sufficient here. See [Gmail send scopes](https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/send) and [SMTP OAuth scope](https://developers.google.com/workspace/gmail/imap/xoauth2-protocol).

1. Use a team-controlled Gmail mailbox. In [Google Cloud Console](https://console.cloud.google.com/), select the team's project (for example `KitsuraCloud`) and enable **Gmail API** under APIs & Services → Library.
2. In **Google Auth Platform** (or OAuth consent screen), configure Branding/contact information. For a personal Gmail account use **External** audience. While publishing status is **Testing**, add the sending Gmail address under Test users. Under Data Access, add only the `gmail.send` scope above. Recipient application users do not sign into Google or authorize Gmail; only this sender mailbox does.
3. Create an OAuth client of type **Web application**, preferably a separate client named `Supermarket Ops Mail` so existing login clients/redirects are untouched. Under Authorized redirect URIs add exactly `https://developers.google.com/oauthplayground` (no trailing slash). No Frontend JavaScript origin or public application callback endpoint is needed for this one-time setup.
4. Open [OAuth Playground](https://developers.google.com/oauthplayground/). In its gear/settings select **Use your own OAuth credentials**, and enter this client's Client ID and Client Secret. Keep Google endpoints, Server-side flow, Access type **Offline**, and prompt **Consent Screen**. The Playground processes these credentials through Google's service; use it only if the team accepts that setup method. Do not include credentials/tokens in a shareable Playground link.
5. In Step 1 enter `https://www.googleapis.com/auth/gmail.send`, choose Authorize APIs, and personally sign in/consent as the **sending Gmail mailbox**. Verify the requested scope. In Step 2 choose **Exchange authorization code for tokens**. Save the resulting **Refresh token**, alongside that same Client ID and Client Secret, in the private server env. The short-lived Access token is not a server setting; Google's .NET library refreshes it automatically in memory.
6. Set `Username` to the exact mailbox that granted access. This implementation does not select a different sender alias. Do not use a service account for an ordinary personal Gmail mailbox, or expose Client Secret/Refresh Token in Frontend, `VITE_`, Git, screenshots, chat or logs.

**Testing lifetime:** an External consent app in Testing issues Gmail refresh tokens that expire after **7 days**. This is independent of the reset link's 15-minute lifetime. For an ongoing demo/deployment, follow Google's requirements to move the consent app to In production and issue a fresh offline grant afterwards. Publishing status is not the same as Google verification; sensitive-scope warnings/verification and organization policies may still apply. Do not promise a permanent token. The default Playground client also revokes tokens after 24 hours, which is why step 4 uses the team's own client. See [Google refresh-token expiration](https://developers.google.com/identity/protocols/oauth2#expiration) and [Playground configuration](https://developers.google.com/oauthplayground/).

Gmail remains quota-limited. A revoked grant, sender Google password change, invalid client, or expired refresh token requires fixing the grant/configuration and retrying a fresh recovery request; there is no App Password fallback.

## Configure the backend

The non-secret template is [password-recovery.env.example](../deploy/password-recovery.env.example). For Main, append its settings to the existing `/opt/capstone/backend-main/api.env`; keep all existing SQL, JWT, camera and other settings.

```bash
sudo -u shiori nano /opt/capstone/backend-main/api.env
chmod 600 /opt/capstone/backend-main/api.env
```

Set the four sender values: `PasswordRecovery__Gmail__Username`, `PasswordRecovery__Gmail__ClientId`, `PasswordRecovery__Gmail__ClientSecret`, and `PasswordRecovery__Gmail__RefreshToken`. Remove any old `PasswordRecovery__Gmail__AppPassword` line; it is no longer read. Keep values literal, one per line, following the existing Compose `format: raw` convention. Do not run commands that print the complete env file.

Keep `PasswordRecovery__Enabled=false` until both this API increment and the matching Frontend recovery screens are deployed. Then set it to `true` and recreate the existing API service through the team's deployment process. Startup validates Gmail settings when enabled. Merely restarting a container does not reload changed Compose environment values; a recreation/deployment is required. No deployment or shared-database change is performed by preparing these source files.

After the OAuth backend image is deployed and the private env is ready, recreate only the API service (do not recreate the database or remove volumes):

```bash
cd /opt/capstone/backend-main
docker compose up -d --no-deps --force-recreate api
docker compose ps api
```

OAuth refresh and Gmail send use fixed Google HTTPS endpoints, normal certificate validation and a shared 20-second per-email deadline. Google's library caches/refreshes the access token; the application serializes token acquisition across jobs and never writes tokens to a local file. Sends are not automatically retried after an ambiguous failure, to avoid duplicate mail. The worker logs only the failure type. A `202` from forgot-password acknowledges the queue, not delivery.

Main's reset page is `https://supermarketops.kitsuracloud.com/reset-password`. For a local web/API pair, set a fixed loopback page such as `http://localhost:5173/reset-password`. Arbitrary HTTP pages, credentials, query strings and fragments are rejected in this configuration. The server never builds links from a request Host or client-supplied redirect.

Reuse the persistent `DataProtection__KeyPath` already configured for the backend. Do not delete the key volume during deployment; losing it invalidates outstanding links and existing encrypted camera secrets. Keep Main and Dev key rings isolated. No SQL schema change, EF migration, ERD edit or account seed is required.

## Public API

| Method | Path | Behavior |
| --- | --- | --- |
| POST | `/api/auth/forgot-password` | `{email}` → generic `202`. No HTTP-path account lookup or mail call. Unknown and disabled accounts get the same response. |
| POST | `/api/auth/reset-password/validate` | `{token}` → `200 {expiresAt, serverTime}` for a currently valid link; otherwise `400 RESET_LINK_INVALID`. Does not consume a link. |
| POST | `/api/auth/reset-password` | `{token,password,confirmPassword}` → `204` only after password replacement and audit commit. Invalid/used/expired link → the same `400` error. |

Disabled feature returns `503 PASSWORD_RECOVERY_UNAVAILABLE`; a full mail queue returns `503 PASSWORD_RECOVERY_BUSY`. IP limits are 5 request-email calls per 5 minutes and 20 validation/reset calls per minute. A 60-second per-email cooldown is enforced independently of account existence. These limits use each API process's memory; coordinate them externally before horizontally scaling. Continue to trust only the configured reverse proxy so forwarded-IP headers cannot bypass rate limiting.

The bounded in-memory queue holds at most 256 jobs. A worker looks up eligibility and sends the email outside the HTTP request. OAuth/Gmail/SQL failures log only an error type, never the address, reset link, password, OAuth secrets or SQL connection text. The user can request another link after the cooldown. Pending jobs are not durable across process restarts; the generic request acknowledgment is not a Gmail delivery receipt.

## Link, password and session rules

- Links expire 15 minutes after issuance. ASP.NET Data Protection authenticates and encrypts a randomized ticket bound to the account ID, email and a one-way fingerprint of its current salted password hash. The password hash itself is never placed in a ticket or JWT.
- The token is in the URL fragment, not its query string. The browser removes it from the address bar and keeps it only in component memory, sending it in POST bodies. Refreshing that cleaned reset page requires reopening the email link.
- There can be multiple outstanding links from requests made after the cooldown. Completing any one changes the password hash and invalidates **all** earlier links. Resending alone does not revoke the previous link.
- Reset uses the existing domain password rule: 8–128 characters with at least one non-whitespace special character; confirmation must match. Frontend recovery checks follow that rule. Other account-creation contracts are unchanged.
- The SQL adapter atomically compares the exact old hash, exact email and ACTIVE status before replacing only password_hash/updated_at. Binary SQL Server collation avoids case-insensitive hash comparisons. The existing AuditLog receives `RESET_PASSWORD/SUCCESS` in the same transaction, without credential values. Concurrent use of the same link can succeed only once. Audit failure rolls back the password change.
- New login JWTs carry a one-way credential fingerprint. Each authenticated request compares it with the current account hash in addition to the existing active-account/role checks. Reset invalidates old sessions on every device; the user signs in normally with the new password.
- Enabling recovery also rejects legacy JWTs issued before credential binding existed. Existing users may need to sign in once when the feature is enabled. While recovery is disabled, legacy JWTs retain the previous compatibility behavior; credential-bound JWTs are always checked.
- A separate password-changed notice is queued after a successful reset. A full notice queue cannot undo or falsely report failure of an already committed password change.

These choices follow the [OWASP Forgot Password guidance](https://cheatsheetseries.owasp.org/cheatsheets/Forgot_Password_Cheat_Sheet.html).

## Acceptance after configuration and deployment

Use a dedicated test account whose registered email is actually received by the team, not an unowned seed address such as `admin@gmail.com`. Request a link, inspect inbox/spam, follow it and set a new password. Confirm that the old password, already-issued session and used link fail; the new password works. Also check a fresh request, an expired/tampered link, mismatched password confirmation, throttling and a disabled account.

Automated fixtures use fake Google HTTP responses/mail delivery and disposable in-memory SQLite for atomic persistence/rollback. They do not establish successful live Gmail delivery or SQL Server staging acceptance. Never reset a real user's account merely to produce test evidence.

## Initial recovery verification — 10/12/2026 (before OAuth transport correction)

Source: Backend baseline `8bf041e` plus this recovery increment; Frontend `main` plus its recovery increment.

- Recovery-focused backend run: 40 Passed, 0 Failed. Includes real JWT validation for all four roles, token expiry/replay/tampering, queue limits, and disposable SQLite compare-and-replace/audit rollback checks.
- Backend regression excluding `Category=SqlIntegration`: 1,233 Passed, 0 Failed, 0 Skipped. Release publish passed. Evidence: `tmp/password-recovery-20261210/password-recovery-regression.trx` in the workspace.
- New Frontend API/component tests: 8 Passed, 0 Failed. Frontend production build passed. Lint has existing warnings in unrelated files; recovery adds none.
- Full Frontend run found failures outside recovery. Re-running the four affected files with one worker produced 47 Passed and the same 4 failures on both the current tree and an untouched `git archive HEAD` baseline. They concern CheckoutCoverageEditor (2), UsersRoles (1), and TaskVerification (1). Two additional timeouts from the concurrent full run did not reproduce in those focused runs. This increment does not repair or mark those unrelated checks as passed.
- Browser review on localhost used mocked API responses, covering request, reset, confirmation and expired-link screens at desktop and narrow viewport widths. All five recovery screens now share Login's white illustration panel and background-colored form panel.
- At verification time Gmail credentials had not been supplied and no real email or account reset was performed. Live Gmail acceptance remains a separate check after deployment and private server configuration.

## OAuth transport verification — 10/12/2026

Replaces the App Password sender from Backend `1d1fefb` with Gmail API OAuth; Frontend `102e3f0` requires no further changes.

- Recovery/OAuth-focused run: **57 Passed, 0 Failed, 0 Skipped**. Includes 20 OAuth configuration/refresh/cache/concurrency/cancellation, MIME delivery, revoked grant and API failure checks with fake Google HTTP responses.
- Release regression excluding `Category=SqlIntegration`: **1,250 Passed, 0 Failed, 0 Skipped**. On this Windows sandbox the first run had 22 failures caused by denied access to the Windows Event Log. The successful rerun set only the test process environment `Logging__EventLog__LogLevel__Default=None`; product logging configuration is unchanged. Release publish passed.
- Evidence: workspace `tmp/password-recovery-oauth-20261210/gmail-oauth-targeted.trx`, `gmail-oauth-regression.trx`, and `regression-console.log`.
- No real Google credentials, mailbox send, shared database write or account reset was used. Live delivery still requires the sender's consent, private server configuration and post-deployment acceptance above.
