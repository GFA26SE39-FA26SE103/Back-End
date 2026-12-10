# Gmail password recovery

Implemented source increment: 10/12/2026. This document does not assert deployment or live Gmail delivery.

## Prepare Gmail

1. Use a Gmail mailbox controlled by the team. Enable Google 2-Step Verification.
2. Open https://myaccount.google.com/apppasswords and create an App Password named `Supermarket Ops`.
3. Enter that generated password into the backend's private configuration. Do not use the regular Google password, commit it, put it in a `VITE_` variable, or paste it into chat/logs.
4. Use the same Gmail address for `Username` and the sender. SMTP uses `smtp.gmail.com`, port `587`, mandatory STARTTLS, certificate validation and a 20-second operation timeout. No less-secure-app toggle or IMAP setup is needed for SMTP sending.

Google may hide App Passwords for organization-managed, security-key-only or Advanced Protection accounts. A Google password change revokes existing App Passwords. See [Google App Passwords](https://support.google.com/accounts/answer/185833) and [Gmail account connection help](https://support.google.com/mail/answer/7126229). Gmail is a quota-limited mailbox; this setup is for the team's low-volume application/demo, not bulk email.

## Configure the backend

The non-secret template is [password-recovery.env.example](../deploy/password-recovery.env.example). For Main, append its settings to the existing `/opt/capstone/backend-main/api.env`; keep all existing SQL, JWT, camera and other settings.

```bash
sudo -u shiori nano /opt/capstone/backend-main/api.env
chmod 600 /opt/capstone/backend-main/api.env
```

Set `PasswordRecovery__Gmail__Username` to the team Gmail address and `PasswordRecovery__Gmail__AppPassword` to its generated App Password. Spaces in Google's displayed App Password are removed by the sender. Keep values literal, one per line, following the existing Compose `format: raw` convention. Do not run commands that print the complete env file.

Keep `PasswordRecovery__Enabled=false` until both this API increment and the matching Frontend recovery screens are deployed. Then set it to `true` and recreate the existing API service through the team's deployment process. Startup validates Gmail settings when enabled. Merely restarting a container does not reload changed Compose environment values; a recreation/deployment is required. No deployment or shared-database change is performed by preparing these source files.

Main's reset page is `https://supermarketops.kitsuracloud.com/reset-password`. For a local web/API pair, set a fixed loopback page such as `http://localhost:5173/reset-password`. Arbitrary HTTP pages, credentials, query strings and fragments are rejected in this configuration. The server never builds links from a request Host or client-supplied redirect.

Reuse the persistent `DataProtection__KeyPath` already configured for the backend. Do not delete the key volume during deployment; losing it invalidates outstanding links and existing encrypted camera secrets. Keep Main and Dev key rings isolated. No SQL schema change, EF migration, ERD edit or account seed is required.

## Public API

| Method | Path | Behavior |
| --- | --- | --- |
| POST | `/api/auth/forgot-password` | `{email}` → generic `202`. No HTTP-path account lookup or SMTP call. Unknown and disabled accounts get the same response. |
| POST | `/api/auth/reset-password/validate` | `{token}` → `200 {expiresAt, serverTime}` for a currently valid link; otherwise `400 RESET_LINK_INVALID`. Does not consume a link. |
| POST | `/api/auth/reset-password` | `{token,password,confirmPassword}` → `204` only after password replacement and audit commit. Invalid/used/expired link → the same `400` error. |

Disabled feature returns `503 PASSWORD_RECOVERY_UNAVAILABLE`; a full mail queue returns `503 PASSWORD_RECOVERY_BUSY`. IP limits are 5 request-email calls per 5 minutes and 20 validation/reset calls per minute. A 60-second per-email cooldown is enforced independently of account existence. These limits use each API process's memory; coordinate them externally before horizontally scaling. Continue to trust only the configured reverse proxy so forwarded-IP headers cannot bypass rate limiting.

The bounded in-memory queue holds at most 256 jobs. A worker looks up eligibility and sends the email outside the HTTP request. SMTP/SQL failures log only an error type, never the address, reset link, password, App Password or SQL connection text. The user can request another link after the cooldown. Pending jobs are not durable across process restarts; the generic request acknowledgment is not a Gmail delivery receipt.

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

Automated fixtures use fake mail delivery and disposable in-memory SQLite for atomic persistence/rollback. They do not establish successful Gmail SMTP delivery or SQL Server staging acceptance. Never reset a real user's account merely to produce test evidence.

## Verification — 10/12/2026

Source: Backend baseline `8bf041e` plus this recovery increment; Frontend `main` plus its recovery increment.

- Recovery-focused backend run: 40 Passed, 0 Failed. Includes real JWT validation for all four roles, token expiry/replay/tampering, queue limits, and disposable SQLite compare-and-replace/audit rollback checks.
- Backend regression excluding `Category=SqlIntegration`: 1,233 Passed, 0 Failed, 0 Skipped. Release publish passed. Evidence: `tmp/password-recovery-20261210/password-recovery-regression.trx` in the workspace.
- New Frontend API/component tests: 8 Passed, 0 Failed. Frontend production build passed. Lint has existing warnings in unrelated files; recovery adds none.
- Full Frontend run found failures outside recovery. Re-running the four affected files with one worker produced 47 Passed and the same 4 failures on both the current tree and an untouched `git archive HEAD` baseline. They concern CheckoutCoverageEditor (2), UsersRoles (1), and TaskVerification (1). Two additional timeouts from the concurrent full run did not reproduce in those focused runs. This increment does not repair or mark those unrelated checks as passed.
- Browser review on localhost used mocked API responses, covering request, reset, confirmation and expired-link screens at desktop and narrow viewport widths. All five recovery screens now share Login's white illustration panel and background-colored form panel.
- At verification time Gmail credentials had not been supplied and no real email or account reset was performed. Live Gmail acceptance remains a separate check after deployment and private server configuration.
