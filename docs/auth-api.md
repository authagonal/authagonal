---
layout: default
title: Auth API
---

# Auth API

These endpoints power the login SPA. They use cookie authentication (`SameSite=Lax`, `HttpOnly`).

If you're building a custom login UI, these are the endpoints you need to implement against.

## Endpoints

### Login

```
POST /api/auth/login
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "password123"
}
```

**Success (200):** Sets an auth cookie and returns:

```json
{
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe",
  "mfaAvailable": false
}
```

`mfaAvailable` is `true` when the client's `MfaPolicy` is `Enabled` but the user hasn't enrolled yet (the UI can offer setup); in that case a `clientId` field is also included.

**MFA required (200):** If the user has MFA enrolled, they are **always** challenged, regardless of the requesting client's `MfaPolicy` (MFA is a property of the user/session, not of the client):

```json
{
  "mfaRequired": true,
  "challengeId": "a1b2c3...",
  "methods": ["totp", "webauthn", "recoverycode"],
  "webAuthn": { /* PublicKeyCredentialRequestOptions */ }
}
```

The client should redirect to an MFA challenge page and call `POST /api/auth/mfa/verify`.

**MFA setup required (200):** If `MfaPolicy` is `Required` and the user has no MFA enrolled, or, under any policy, if the account has MFA enabled and no confirmed factor:

```json
{
  "mfaSetupRequired": true,
  "setupToken": "abc123..."
}
```

The client should redirect to an MFA setup page. The setup token authenticates the user to the MFA setup endpoints via the `X-MFA-Setup-Token` header. A set-up token no longer changes sign-in methods once the account has a factor: the setup and confirm calls then answer `403 mfa_required`.

**Error responses:**

| `error` | Status | Description |
|---|---|---|
| `invalid_credentials` | 401 | Wrong email or password. Deliberately identical for unknown emails (anti-enumeration). |
| `locked_out` | 423 | Too many failed attempts. `retryAfter` (seconds) is included. |
| `account_disabled` | 403 | Account is deactivated (only surfaced after a correct password) |
| `address_changed` | 403 | A directory [changed the account's address](scim#a-change-of-address) and nobody has proven the new one (only surfaced after a correct password). `message` says to reset the password |
| `email_not_confirmed` | 403 | Email not yet verified (only surfaced after a correct password) |
| `password_change_required` | 403 | The password was right, but the user must change it before they get a session (only surfaced after a correct password and any MFA step). The body carries `resetToken`, a single-use reset token. See below. |
| `sso_required` | 409 | Domain requires SSO. `redirectUrl` points to the SSO login. |
| `sign_in_method_not_allowed` | 403 | The user's organization does not allow a password sign-in for this email address. The answer also carries `allowedMethods` (see [Sign-in Rule Refusals](#sign-in-rule-refusals)). Checked before the password, so a wrong password gets it too. |
| `captcha_failed` | 400 | Turnstile verification failed (only when Turnstile is configured; requests then need a `turnstileToken` field) |
| `email_required` | 400 | Email field is empty |
| `password_required` | 400 | Password field is empty |

**Password change required (403):** A user flagged to change their password (a user migrated from a Duende source whose `ChangePassword` flag was set, see [Migration](migration)) is issued no session by a password sign-in. Once the password, and any MFA step the user has or must enrol, are passed, the answer is:

```json
{
  "error": "password_change_required",
  "resetToken": "base64url-token"
}
```

`resetToken` is minted the way a forgot-password email's token is: redeem it at `POST /api/auth/reset-password` as `token`. The default login UI sends the user to `/reset-password?p={resetToken}&reason=password_change_required`, where the reset page says why they are there. A successful reset sets the new password and clears the requirement; the next sign-in is an ordinary one. The same answer comes from `POST /api/auth/mfa/verify` (see below) and from the TOTP and WebAuthn setup confirms when they finish a password sign-in. SAML, OIDC and passkey sign-ins are not gated.

### Register

```
POST /api/auth/register
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Creates a new user account and sends a verification email. Returns `201 { "success": true, "userId": "..." }`. Optional fields: `locale` (BCP-47 tag persisted on the user) and `customAttributes` (a string map).

Registration is deliberately **enumeration-neutral**: if the email is already registered, the response is the same neutral `201` (with a throwaway `userId`) and the real owner is emailed a sign-in/reset notice instead. Registration is also rate-limited per IP, `429 rate_limited` when exceeded (window and cap configurable via `Auth:MaxRegistrationsPerIp` / `Auth:RegistrationWindowMinutes`).

An email under an organization's [sign-in rule](organizations#sign-in-rules), or in a connection's `registrationDomains`, is answered before anything is created: `409 sso_required` with a `redirectUrl` that carries the address as `loginHint` when the rule leaves out password and allows exactly one external method, or when no rule holds the address and a connection lists its domain, and the `403` of [Sign-in Rule Refusals](#sign-in-rule-refusals) when the rule leaves out password and allows none or several. It depends on the address's domain alone, so it says nothing about whether the account exists.

### Confirm Email

```
GET  /api/auth/confirm-email?token={token}
POST /api/auth/confirm-email?token={token}
```

Confirms the user's email address using the token from the verification email. `GET` is the clickable email link: it shows a one-click page and changes nothing. The page's button `POST`s the token, and the browser is redirected to `/login?email_confirmed=1`. A program that calls `POST` gets JSON (the token may also be supplied in a JSON body as `{ "token": "..." }`); the response includes an optional `appLink` ("continue to app" target). A confirmation that completes a [passwordless-account claim](user-upgrade) leads to choosing a password instead: the browser is redirected to `/login/reset-password?p={token}`, and the JSON response carries that page's full address as `setPasswordUrl` (`null` otherwise). On an account already confirmed, pressing the button does not use the link up, unless that press completes a passwordless-account claim: until the link expires, the account's address changes, or something else changes the account's security stamp (a password reset, for one), pressing it again accepts whatever invitation is open then.

When the registration came from a sign-in, every `/login` address the browser is led to keeps it: `continue_client` names the client and `returnUrl` holds the request to return to, each when the registration had one. A `returnUrl` over 2048 characters is left out. That covers the success redirect, the `error=` redirects and the sign-in link on the one-click page's expired and already-confirmed answers.

### Providers

```
GET /api/auth/providers
```

Returns the list of configured external identity providers (for rendering SSO buttons):

```json
{
  "providers": [
    { "connectionId": "google", "name": "Google", "type": "oidc", "iconUrl": null, "loginUrl": "/oidc/google/login" }
  ],
  "turnstileSiteKey": null
}
```

Connections with `AllowedDomains` configured are **excluded**: those are reached email-first via `/api/auth/sso-check` instead of a button. `turnstileSiteKey` is set when Cloudflare Turnstile is configured (the login UI must then send a `turnstileToken` with login/register/password requests).

### Logout

```
POST /api/auth/logout
```

Ends the caller's session the same way `/connect/endsession` does: back-channel logout tokens are sent to the relying parties that have a registered URI, the grants minted for that session are revoked, and the auth cookie is cleared. Requires cookie auth and a same-origin request. Returns `200`:

```json
{
  "success": true,
  "frontchannel_logout_uris": ["https://myapp.example.com/oidc/frontchannel"]
}
```

`frontchannel_logout_uris` lists the front-channel logout URLs the caller should load (hidden iframes) to finish sign-out in the browser; it is empty when no client registered one. See [Front-Channel Logout](front-channel-logout).

With server-side sessions, if the session cannot be read (a storage or at-rest cipher failure) nothing is signed out: the answer is `503 temporarily_unavailable` with `Retry-After: 30`, and the cookie is kept. `/connect/endsession` and the SAML logout endpoints answer the same way.

### Forgot Password

```
POST /api/auth/forgot-password
Content-Type: application/json

{
  "email": "user@example.com"
}
```

Returns `200` whether or not the account exists (anti-enumeration), unless the request is refused: too many requests from one address (`429`), a failed bot check where one is configured (`400`), or the sign-in rule below (`403`). None of these depends on the account. If the user exists and has a password, or a directory [changed the account's address](scim#a-change-of-address) and nobody has proven it, or a [claim of a passwordless account](user-upgrade) was confirmed and no password chosen, sends a reset email. Such an account is mailed nothing where a password reset is [no way in](scim#how-the-person-gets-back-in).

The optional `returnUrl` query parameter (`POST /api/auth/forgot-password?returnUrl=...`) is the sign-in the person is leaving. The default login UI sends it. The reset link carries it on:

| The `returnUrl` sent | The reset link adds |
|---|---|
| A path on this server, or an absolute URL of the issuer's origin, at most 2048 characters, with no `request_uri` (a pushed request expires in minutes) | `&returnUrl=...` |
| Any other that names a `client_id` | `&continue_client=...` |
| Anything else, or none | Nothing |

If the address's organization [sign-in rule](organizations#sign-in-rules) leaves out password, the request is refused instead with the `403` of [Sign-in Rule Refusals](#sign-in-rule-refusals), and no email is sent. The refusal is the domain's, so it still says nothing about whether the account exists.

### Reset Password

```
POST /api/auth/reset-password
Content-Type: application/json

{
  "token": "base64-encoded-token",
  "newPassword": "NewSecurePass1!"
}
```

| `error` | Description |
|---|---|
| `weak_password` | Doesn't meet strength requirements |
| `invalid_token` | Token is malformed or no longer good. That includes a deactivated account, and an account whose password, address or second factors somebody else changed while the reset ran: their change stands and a new link is needed. A link followed for an account that is already deactivated is not spent: it works if the account is made active again within the link's lifetime. |
| `token_expired` | Token has expired (default 60-minute validity, configurable via `Auth:PasswordResetExpiryMinutes`) |
| `concurrent_update` | The account kept changing while the password was being written (`409`). Nothing was changed and the link can still be used. |
| `sign_in_method_not_allowed` | The stored user's organization does not allow a password (`403`, with `allowedMethods`). Asked when the token is redeemed, so a link sent before the rule existed is held too, and the token is not spent. |
| `address_changed_contact_admin` | The domain of the address is [routed to a connection](scim#how-the-person-gets-back-in), and the account, whose [address a directory changed](scim#a-change-of-address) and nobody has proven, still has a company sign-in, a passkey or a second factor (`403`). Nothing is removed and the token is not spent. Only an account that still has one of these three is refused. So the link of an invitation that was sent again before the domain was routed still works, because sending the invitation again had already removed all of them. |

On an account whose [address a directory changed](scim#a-change-of-address) and nobody has proven, only a link mailed to the new address works; any other token is `invalid_token`. Redeeming it first removes the earlier password, second factors, passkeys, company sign-ins and sessions, then sets the password and confirms the address.

A successful reset also clears a `password_change_required` flag on the user.

A mailed link, for a password reset or an invitation, is redeemed only while the account still has the address it was sent to: once the address has changed the answer is `400 invalid_token`. Links mailed by an earlier release do not say where they went and work as before.

### Session

```
GET /api/auth/session
```

Returns current session info if authenticated:

```json
{
  "authenticated": true,
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe"
}
```

Returns `401` if not authenticated.

### Apps

```
GET /api/auth/apps
```

Returns the tenant's application links for the account page's "back to app" launcher: enabled clients that have a home URI (`initiateLoginUri` preferred over `clientUri`). Each entry is `{ clientId, clientName, homeUri, logoUri, isDefault }`; exactly one app is marked default (the flagged client, or the only client with a home URI). Requires cookie auth.

### Profile (self-service)

```
GET   /api/auth/profile
PATCH /api/auth/profile
```

The authenticated user reads/updates their own non-sensitive profile fields: `firstName`, `lastName`, `companyName`, `phone`, `locale`. Null fields are unchanged; email, password, roles, active state and organization are **not** editable here. Both return the profile `{ email, emailConfirmed, firstName, lastName, companyName, phone, locale }`. `GET` also returns `accountExport` and `accountErasure`, which say whether the account page offers the data export and account deletion (see [`Auth:ShowAccountExport` / `Auth:ShowAccountErasure`](configuration#authentication)). A `PATCH` that meets another change to the account is applied again on top of it; if the account keeps changing, the answer is `409 concurrent_update` and nothing is written. A field sent with the value the account had when the request read it is left as that other change made it.

### Sessions (self-service)

```
GET    /api/auth/sessions
DELETE /api/auth/sessions/{sessionId}
POST   /api/auth/sessions/revoke-others
```

List and end the authenticated user's own SSO sessions. These need server-side sessions, which are opt-in: call `AddAuthagonalServerSideSessions(configuration)` after `AddAuthagonal` (Azure Table Storage, reading `Storage:ConnectionString` or `Storage:TableServiceUri`), or register your own `ITicketStore` and `IUserSessionRegistry`. Without a registry `GET` returns an empty list, `revoke-others` returns `{ "revoked": 0 }` and `DELETE` returns `404 not_supported`. The `DELETE` and `POST` routes require a same-origin request. A sign-in by a browser whose cookie names a session that cannot be read or decoded removes that session, so a copy of the old cookie opens nothing afterwards. The sign-in does not read the old session, and waits at most 2 seconds for the removal. It succeeds even where the removal fails or takes longer: a warning is logged, and the old cookie opens the old session once it can be read, until it expires. Where the old session was another user's, its entry stays in that user's list until it expires or is revoked. Removing the old session takes its entry out of the list but leaves its grants: they last until they expire, and `POST /revoke-others` or removing the application's consent ends them. A sign-in over a session that can be read removes it too, and a removal that fails fails the sign-in. One still running after 2 seconds is left to finish and the sign-in goes ahead: until it is done the old cookie still opens the old session, and where it fails, it does so until the session expires or is revoked.

`GET` returns the sessions, newest activity first:

```json
{
  "sessions": [
    {
      "sessionId": "...",
      "current": true,
      "createdAt": "2026-10-01T02:11:40+00:00",
      "lastSeenAt": "2026-10-04T05:30:12+00:00",
      "expiresAt": "2026-10-08T02:11:40+00:00",
      "ip": "203.0.113.7",
      "userAgent": "Mozilla/5.0 ..."
    }
  ]
}
```

`DELETE` ends one session and returns `{ "revoked": 1 }`, or `404 session_not_found`. `POST /revoke-others` ends every session except the caller's and returns `{ "revoked": <count> }`. Both also notify the relying parties of each ended session (back-channel and front-channel logout) and revoke the grants bound to it, so refresh tokens held on that device stop working. The account page in the login UI shows this list when a registry is registered.

`POST /revoke-others` also ends the devices approved from this browser through the [device flow](#device-authorization-rfc-8628). Such a device holds this browser's `sid`, and its refresh grants record that they came from the device flow, across rotations; they are revoked, with the access tokens issued under them. A refresh grant of the current session that does not record how it was issued, one written by an earlier release, is ended too, because it may be a device's: a relying party signed in from this browser before the upgrade signs in again. No back-channel logout is sent for the current session, and a device approved but not yet given its tokens still receives them.

The grants are matched on the `sid` they carry. The grants of a session whose `sid` cannot be known (an entry written by an earlier release whose ticket this node cannot read, or a sign-in with no `sid` claim) are left in place. A registry of your own whose `SessionId` is not that `sid` sets `SessionDescriptor.GrantSessionId`. The library has no admin route that ends a single session: a host that ends one through `IUserSessionRegistry.RevokeAsync` removes its grants with `GrantRevocation.RevokeSessionGrantsAsync` and that value.

### SSO Check

```
GET /api/auth/sso-check?email=user@acme.com
```

Checks if the email domain requires SSO:

```json
{
  "ssoRequired": true,
  "providerType": "saml",
  "connectionId": "acme-azure",
  "redirectUrl": "/saml/acme-azure/login"
}
```

If SSO is not required:

```json
{
  "ssoRequired": false
}
```

### Sign-in Methods

```
GET /api/auth/sign-in-methods?email=user@acme.com
```

Anonymous like SSO Check, and read from the email's domain alone, so it never says whether an account exists. It answers which methods an organization's [sign-in rule](organizations#sign-in-rules) lets that address use, so the login app can show only those, with a notice that the organization limits how its people sign in:

```json
{
  "restricted": true,
  "methods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" }
  ]
}
```

`type` is `password`, `passkey`, `oidc` or `saml`; `id` is `password`, `passkey` or the connection id, and `name` the connection's display name. Nothing else about the rule is returned: no tenant ids, no pins, no organization. An address under no rule, a malformed one and a missing one answer `{ "restricted": false, "methods": [] }`, and the login app shows every method as before. The lookup is advice for a login UI. Enforcement does not depend on it, because every way in asks the rule itself.

### Sign-in Rule Refusals

When an organization's [sign-in rule](organizations#sign-in-rules) refuses a sign-in, password login, passwordless completion, registration, forgot password and reset password answer `403`:

```json
{
  "error": "sign_in_method_not_allowed",
  "error_description": "Your organization requires you to sign in with Acme Entra, a passkey or your email and password.",
  "allowedMethods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" },
    { "id": "password", "type": "password", "name": "Email and password" }
  ]
}
```

| `error` | Meaning |
|---|---|
| `sign_in_method_not_allowed` | The method is not one the rule allows. `error_description` names the allowed ones. |
| `sign_in_account_not_managed` | The connection is allowed, but its token is not from the pinned Entra tenant (`tid`) or the organization's hosted domain (`hd`), or carries no such claim. `error_description` names the account to use instead. |

`allowedMethods` lists what the rule allows in the shape of the lookup above: connections first, then the passkey, then password. `error_description` is English, so a login UI should show its own translation of `error`.

The OIDC callback and the SAML ACS refuse by redirect, before any user is created, to the sign-in's own return address. In the ordinary flow that is `/connect/authorize`, which sends the login app `?error=<code>` without the description, so a login UI of your own should show its own sentence for the code. A sign-in started with `idp_hint`, or routed to an organization's connection before anyone signed in, returns the error to the application instead, on its `redirect_uri`.

A company sign-in that an account already has, and that does not prove its [changed address](scim#a-change-of-address), comes back the same way, with `error=address_changed`: to the login app as `?error=address_changed`, or to the application on its `redirect_uri`, with an `error_description`. Where a password reset is [no way in](scim#how-the-person-gets-back-in), the code is `address_changed_contact_admin` in both places.

An existing session is checked against the rule again. At `/connect/authorize` a session whose method is no longer allowed is signed out and sent to sign in (`login_required` under `prompt=none`), and a refresh is refused with `invalid_grant` while the grant is kept, so the session returns when the rule allows the session's method again. A token minted by `POST /api/v1/token` is exempt. See [A session is checked again](organizations#a-session-is-checked-again).

### Password Policy

```
GET /api/auth/password-policy
```

Returns the server's password requirements (configured via `PasswordPolicy` in settings):

```json
{
  "rules": [
    { "rule": "minLength", "value": 8, "label": "At least 8 characters" },
    { "rule": "uppercase", "value": null, "label": "Uppercase letter" },
    { "rule": "lowercase", "value": null, "label": "Lowercase letter" },
    { "rule": "digit", "value": null, "label": "Number" },
    { "rule": "specialChar", "value": null, "label": "Special character" }
  ]
}
```

The default login UI fetches this endpoint on the reset-password page to display requirements dynamically.

## Default Password Requirements

With default configuration, passwords must meet all of these:

- At least 8 characters
- At least one uppercase letter
- At least one lowercase letter
- At least one digit
- At least one non-alphanumeric character
- At least 2 unique characters

These can be customized via the `PasswordPolicy` configuration section, see [Configuration](configuration).

## MFA Endpoints

### MFA Verify

```
POST /api/auth/mfa/verify
Content-Type: application/json

{
  "challengeId": "a1b2c3...",
  "method": "totp",
  "code": "123456"
}
```

Verifies an MFA challenge. On success, sets the auth cookie and returns user info. If the challenge came from a password sign-in by a user flagged to change their password, a correct code is answered with `403 password_change_required` and a `resetToken` instead (the challenge is consumed and no cookie is set; see [Login](#login)). An account deactivated since the first step of the sign-in is answered `403 account_disabled`, before any code is checked or spent.

**Methods:**

| `method` | Required fields | Description |
|---|---|---|
| `totp` | `code` (6 digits) | Time-based one-time password from authenticator app |
| `webauthn` | `assertion` (JSON string) | WebAuthn assertion response from `navigator.credentials.get()` |
| `recovery` | `code` (`XXXX-XXXX`) | One-time recovery code (consumed on use) |

**Retry semantics:** a wrong code does **not** burn the challenge, the code is validated first and the challenge is consumed only on success, so the user can retry the same `challengeId` after a mistyped digit (`401 invalid_code` / `assertion_failed`). Each challenge tolerates **5 failed attempts**; the 5th failure consumes it and returns `401 too_many_attempts`, forcing a fresh login (this bounds TOTP brute-force to 5 guesses per challenge). Challenges also expire (default 5 minutes, `Auth:MfaChallengeExpiryMinutes`); an expired, unknown, or already-consumed `challengeId` returns `invalid_challenge`. TOTP codes are additionally replay-protected, a code from an already-used time step is rejected.

Wrong factors count towards the same account lockout as wrong passwords (`Auth:MaxFailedAttempts`), and a locked account is refused here with `423 locked_out`. For an account with a second factor, the password step leaves the count as it is; it is cleared when the sign-in completes.

### Changing factors

With an active second factor on the account, `totp/setup`, `totp/confirm`, `webauthn/setup`, `webauthn/confirm`, `recovery/generate` and `DELETE credentials/{credentialId}` need a session that completed multi-factor authentication and otherwise return `403`:

```json
{ "error": "mfa_required", "message": "Sign in again with your second factor to change your sign-in methods." }
```

The first factor can be enrolled from a password-only session. The security stamp is rotated before the factor becomes active, so other sessions end, and the current one is re-issued. These endpoints answer `401` to a session issued under an earlier stamp. A setup token issued under an earlier stamp is answered `401` while the account has no active second factor, and `403` `mfa_required` once it has one. `/api/auth/mfa/verify` answers `invalid_challenge` to a challenge issued under an earlier stamp. An email verification link sent before the enrolment stops working as well. A user with a password confirms the address through a password reset; for an account without one, an administrator sends a new verification email (`POST /api/v1/profile/{userId}/send-verification-email`, see the [Admin API](admin-api#send-verification-email)).

### MFA Status

```
GET /api/auth/mfa/status
```

Returns the user's enrolled MFA methods. Requires cookie auth or `X-MFA-Setup-Token` header.

```json
{
  "enabled": true,
  "offered": true,
  "methods": [
    { "id": "cred-id", "type": "totp", "name": "Authenticator app", "createdAt": "...", "lastUsedAt": "..." }
  ]
}
```

`offered` is `false` when every client's `MfaPolicy` is `Disabled`, the tenant has MFA off, so the setup UI can hide itself. Recovery-code entries additionally carry `isConsumed`.

### TOTP Setup

```
POST /api/auth/mfa/totp/setup
→ { "setupToken": "...", "qrCodeDataUri": "data:image/png;base64,...", "manualKey": "BASE32..." }

POST /api/auth/mfa/totp/confirm
{ "setupToken": "...", "code": "123456" }
→ { "success": true }
```

When the confirm is the last step of a password sign-in by a user flagged to change their password (it was made with a setup token), the enrolment stands, the setup token is spent, and the answer is `403 password_change_required` with a `resetToken` (see [Login](#login)). The WebAuthn confirm below does the same.

With a setup token, confirming completes a sign-in, so a locked account is refused with `423 locked_out`, as `/api/auth/mfa/verify` refuses it. This holds for the WebAuthn confirm below too.

Confirming a first factor also turns multi-factor on for the account. Where that cannot be written because the account keeps changing, the factor is removed again and the answer is `409 concurrent_update`: nothing was enrolled. Start the set-up again from the same session, or with the same setup token, which expires when it would have; where somebody else ended the account's sessions meanwhile, sign in again. This holds for the WebAuthn confirm below too.

### WebAuthn / Passkey Setup

```
POST /api/auth/mfa/webauthn/setup
→ { "setupToken": "...", "options": { /* PublicKeyCredentialCreationOptions */ } }

POST /api/auth/mfa/webauthn/confirm
{ "setupToken": "...", "attestationResponse": "..." }
→ { "success": true, "credentialId": "..." }
```

Passkey enrolment requires a **confirmed TOTP credential first** (`400 totp_required_first`), passkeys are a per-device convenience layered on a portable base factor, so an account can never end up passkey-only and locked to a device. Users whose email domain is SSO-routed cannot enrol a local passkey (`400 sso_managed`), it would bypass the tenant's IdP. A credential ID already registered to **any** account, including the enrolling user's own, is rejected with `409 credential_already_registered`, because a duplicate would restart that credential's signature counter and share one lookup entry between two rows.

### Recovery Codes

```
POST /api/auth/mfa/recovery/generate
→ { "codes": ["ABCD-1234", "EFGH-5678", ...] }
```

Generates 10 one-time recovery codes. Requires at least one primary method (TOTP or WebAuthn) to be enrolled. Regenerating replaces all existing recovery codes.

### Remove MFA Credential

```
DELETE /api/auth/mfa/credentials/{credentialId}
→ { "success": true }
```

Removes a specific MFA credential. If the last primary method is removed, MFA is disabled for the user. Requires a real cookie session, a setup token is rejected with `403 session_required` (setup tokens exist only to add a first factor, never to downgrade MFA).

### Passwordless Passkey Login

```
POST /api/auth/mfa/passwordless/begin
→ { "challengeId": "...", "options": { /* PublicKeyCredentialRequestOptions */ } }

POST /api/auth/mfa/passwordless/complete
{ "challengeId": "...", "assertion": "..." }
→ { "userId": "...", "email": "...", "name": "..." }
```

Discoverable-credential (resident passkey) login with no prior user context: `begin` issues an assertion challenge with an empty `allowCredentials` list, and `complete` resolves the user **from** the chosen passkey, verifies the assertion, and signs them in (the session carries the MFA marker, a passkey is phishing-resistant strong auth). Because no user was identified before the ceremony, WebAuthn §7.2 step 6 makes the authenticator's user handle mandatory here: an assertion without one is refused with `401 user_handle_required`, and one naming an account other than the credential's owner with `401 credential_not_found`. If the resolved user's email domain is SSO-routed, the login is refused with `409 sso_required` + `redirectUrl` so a local passkey can't sidestep a forced IdP.

If the user's organization [sign-in rule](organizations#sign-in-rules) leaves out the passkey, `complete` is refused with the `403` of [Sign-in Rule Refusals](#sign-in-rule-refusals), after the `sso_required` check. A passkey sign-in counts as `passkey`.

While a directory's [change of address](scim#a-change-of-address) is unproven, a passkey that passes these checks is answered `403 address_changed`, or `403 address_changed_contact_admin` where a [sign-in rule](organizations#sign-in-rules) leaves out password.

## Device Authorization (RFC 8628)

### Request Device Code

```
POST /connect/deviceauthorization
Content-Type: application/x-www-form-urlencoded

client_id=my-cli&scope=openid+profile
```

Returns a device code, user code, and verification URI:

```json
{
  "device_code": "abc123...",
  "user_code": "ABCD-EFGH",
  "verification_uri": "https://auth.example.com/device",
  "verification_uri_complete": "https://auth.example.com/device?user_code=ABCD-EFGH",
  "expires_in": 300,
  "interval": 5
}
```

When the client names a [branding set](branding#branding-sets), `verification_uri_complete` also ends in `&client_id=...`, so the login pages can wear that set. `GET /device` passes `user_code` and `client_id` on to the login app's `/device` page. `verification_uri` never carries a client.

`expires_in` comes from the client's `DeviceCodeLifetimeSeconds` (default 300). The device displays the `verification_uri` and `user_code` to the user, then polls the token endpoint with the `device_code`, no faster than `interval` seconds apart, or the token endpoint answers `slow_down` (RFC 8628 §3.5). While the user hasn't approved yet the token endpoint returns `authorization_pending`. The user visits the verification URI, logs in, and enters the user code to approve.

### Show the Request Before Approving

```
GET /api/auth/device/info?user_code=ABCD-EFGH
```

Requires cookie authentication. Describes what the code would grant, so the approval screen can show the user which application is asking before they approve (a device flow started by an attacker and approved on an opaque prompt is the illicit-consent pattern RFC 8628 §5.4 warns about):

```json
{
  "clientId": "my-cli",
  "clientName": "My CLI",
  "clientUri": "https://example.com",
  "logoUri": null,
  "scopes": ["openid", "profile"]
}
```

`scopes` is what would actually be granted, after the per-user role gate on role-restricted scopes, not the raw request. Errors: `401 not_authenticated`, `400 user_code_required`, `400 invalid_user_code` (unknown, consumed or expired), `400 expired`. It shares the approval's rate-limit bucket (below).

### Approve Device

```
POST /api/auth/device/approve
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH&scopes=openid+profile
```

Requires cookie authentication and a same-origin request. `scopes` is optional (space-separated): it can only narrow what the user is entitled to, never widen it, and omitting it grants everything entitled. Approves the device code for the current user and returns `200 { "approved": true }`. The device can then exchange the device code for tokens via the token endpoint using grant type `urn:ietf:params:oauth:grant-type:device_code`.

The submitted code is normalised per RFC 8628 §6.1 before lookup: it is uppercased and every character outside the 31-character code alphabet is dropped. `ABCD-EFGH`, `abcd-efgh`, `ABCDEFGH`, `ABCD EFGH` and a copy-paste that turned the dash into an em dash are all the same code. The dash exists only so the code is easier to read aloud.

| Status | `error` | Meaning |
|---|---|---|
| 400 | `user_code_required`, `invalid_user_code`, `expired` | As for `info` |
| 401 | `not_authenticated` | The account's security stamp has changed since this session signed in, or the user is deactivated or deleted. The session is signed out |
| 400 | `invalid_scope` | `scopes` was given but none of it is a scope the user is entitled to |
| 403 | `access_denied` | The user is entitled to none of the requested scopes (`Scope.AllowedRoles`) |
| 403 | `mfa_enrolment_required` | The client's effective MFA policy is `Required` and the user has no second factor; enrol, then approve again |

Entry is rate limited to ten attempts per minute per subject (RFC 8628 §5.1), shared across `info`, `approve` and `deny`; the eleventh returns `429`. That counter is per node under the default in-process rate limiter, so a multi-replica deployment should also enforce the limit at the edge.

### Deny Device

```
POST /api/auth/device/deny
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH
```

Requires cookie authentication and a same-origin request. Records the user's refusal and returns `200 { "success": true }`. The device's next poll of the token endpoint gets `access_denied` (RFC 8628 §3.5) instead of `authorization_pending` until the code expires. Same errors and rate-limit bucket as `info`.

## Token Introspection (RFC 7662)

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded
Authorization: Basic base64(client_id:client_secret)

token=eyJhbGci...
```

Or with form-encoded credentials:

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded

token=eyJhbGci...&client_id=my-app&client_secret=secret
```

Returns token metadata:

```json
{
  "active": true,
  "sub": "user-id",
  "client_id": "my-app",
  "scope": "openid profile",
  "iss": "https://auth.example.com",
  "exp": 1234567890,
  "iat": 1234567890,
  "token_type": "Bearer"
}
```

Inactive or invalid tokens return `{ "active": false }`. Supports both JWT access tokens and opaque refresh tokens.

Where a directory has given the token's account another email address, the answer is `{ "active": false }` until the new address is proven, and stays so afterwards for a token from before the proof (see [A change of address](scim#a-change-of-address)).

A server that has read no signing key cannot judge a JWT and answers `503` `temporarily_unavailable` with `Retry-After: 30`, not `{ "active": false }`; a refresh token, which needs no key, is still introspected.

A store that cannot be read while the token is judged fails the request with `500` `server_error`, so that `{ "active": false }` is never the answer for a token nobody could check. Ask again.

## Consent Endpoints

### Consent Info

```
GET /consent/info?client_id=my-app
```

Requires cookie authentication. Returns client details and the requested scopes for the consent page. The scopes are not taken from the query string: they are the offer the authorize endpoint recorded for this user and client (after role entitlement filtering), so a crafted link cannot put a trusted client's name above a permission list of the caller's choosing.

```json
{
  "clientId": "my-app",
  "clientName": "My Application",
  "description": null,
  "clientUri": null,
  "logoUri": null,
  "scopes": ["openid", "profile", "email"],
  "scopeDetails": [
    { "name": "openid", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "profile", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "email", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null }
  ]
}
```

`scopeDetails` runs parallel to `scopes` (same order, one entry per scope), so a login app that only reads `scopes` keeps working. Each entry carries the presentation registered for that scope:

| Field | Meaning |
|---|---|
| `name` | The scope name, as in `scopes`. |
| `displayName` | The registered display name, or `null` when the scope is not registered. |
| `description` | The registered description, or `null`. |
| `emphasize` | `true` when the scope is registered as consequential, so the screen may draw attention to it. Defaults to `false`. |
| `required` | `true` when the scope is registered as not declinable: the screen shows it ticked and locked. Defaults to `false`. |
| `group` | The heading to file the scope under, or `null` to show it on its own. |

A scope that is not registered yields `null` for `displayName`, `description` and `group` and `false` for the two flags, and the login app falls back to its own wording. See [Scopes](scopes) for registering the wording.

Errors:

| Status | Body | When |
|---|---|---|
| `401` | none | No signed-in user. |
| `404` | `{ "error": "client_not_found" }` | Unknown `client_id`. |
| `400` | `{ "error": "no_pending_consent_request" }` | There is no live consent offer for this user and client (none was recorded, or it expired). |

### Submit Consent

```
POST /consent
Content-Type: application/json

{
  "clientId": "my-app",
  "decision": "allow",
  "scopes": ["openid", "profile", "email"],
  "returnUrl": "/connect/authorize?..."
}
```

Records the user's consent decision (requires cookie auth) and returns `{ "redirect": "..." }` for the SPA to navigate to. On allow, the granted scopes are persisted (filtered to the client's `AllowedScopes`, a tampered body can't record scopes the client couldn't request) and the redirect points back to the authorize flow. On `"decision": "deny"`, the redirect points to the client's `redirect_uri` with an `access_denied` error. A request that was pushed (`request_uri`) is answered the same way, at the `redirect_uri` and with the `state` that were pushed. The page can follow this answer as it is: the server puts only a `redirect_uri` the client registered in it, or `/`. A consent page of your own should not hold it to the apps' home URLs, as `resolveRedirect` does, because such a client need not have a home URL and may be on loopback or a custom scheme; refuse only the schemes that run script (`javascript:`, `data:`, `vbscript:`, `blob:`).

A session whose account's security stamp has changed, or whose user is deactivated or deleted, records nothing: it is signed out and answered `401`.

### List Grants

```
GET /consent/grants
```

Returns all applications the user has authorized:

```json
[
  {
    "clientId": "my-app",
    "clientName": "My Application",
    "scopes": ["openid", "profile", "email"],
    "consentedAt": "2026-04-09T12:00:00Z"
  }
]
```

### Revoke Grant

```
DELETE /consent/grants/{clientId}
```

Revokes consent for a specific application. The user will be prompted to re-consent on their next login.

## Discovery and Signing Keys (JWKS)

Both are public and anonymous. They are what a resource server uses to validate the tokens this server issues.

```
GET /.well-known/openid-configuration
GET /.well-known/oauth-authorization-server
GET /.well-known/openid-configuration/jwks
```

- The two metadata paths return the same discovery document; its `jwks_uri` is `{issuer}/.well-known/openid-configuration/jwks`.
- The JWKS lists every non-expired signing key (`kty`, `use`, `kid`, `alg`, and `crv`/`x`/`y` for the EC keys). Rotation publishes the next key days ahead, so a cached copy never lacks the key a token was signed with.
- Responses carry `Cache-Control: public, max-age=3600`.
- Signing is ES256 only; discovery advertises `id_token_signing_alg_values_supported: ["ES256"]`.
- The issuer comes from `ITenantContext`, and the keys from `IKeyManager`, so a multi-tenant host with a per-tenant key manager serves per-tenant keys.
- A node that has read no signing key answers the JWKS with `503` `temporarily_unavailable` and `Retry-After: 30`, not an empty key set.

## Authorization Endpoint Behaviour

`GET /connect/authorize` is the entry point for the authorization code flow. Two behaviours matter to anyone building a client or a login UI against it.

### Issuer in the response (RFC 9207)

Every redirect back to the client's `redirect_uri` carries an `iss` query parameter holding the issuer, on success (alongside `code` and `state`) and on error (alongside `error`, `error_description` and `state`). The same applies to the error redirect when a user denies consent at `/consent`. The discovery document advertises this with `authorization_response_iss_parameter_supported: true`. A client that talks to several authorization servers should compare `iss` with the issuer it started the flow against, which is what defeats the mix-up attack; clients that ignore the parameter are unaffected. Errors raised before a trusted `redirect_uri` is known (unknown `client_id`, an unregistered redirect URI) are returned as a JSON error body, not a redirect, so there is no `iss` on those.

### `prompt` and `max_age`

| Request | Behaviour |
|---|---|
| `prompt=login` | An existing session is signed out and the user is sent to `/login` to authenticate again. The `login` value is stripped from the `returnUrl` so the fresh sign-in is not forced to re-authenticate in a loop; `consent` stays and is asked after the sign-in. For a [pushed request](par) the prompt rides the stored payload, and the loop is broken by requiring the session's `auth_time` to be at or after the moment the request was pushed (for a sign-in through an identity provider, the moment that sign-in completed here) |
| `prompt=select_account` | Treated as `prompt=login`: the server holds one session per browser, so account choice is the login screen |
| `prompt=create` | An unauthenticated user is sent to `/login/register` instead of the sign-in form. An existing session just proceeds |
| `prompt=consent` | The consent screen is shown even if a stored grant would satisfy the request, once per request (the satisfied marker is single-use) |
| `prompt=none` | No UI is ever shown. The server answers with a redirect carrying `login_required` (no session), `interaction_required` (MFA step-up or enrolment needed) or `consent_required` (consent needed) |
| `max_age=N` | If the session's `auth_time` is older than `N` seconds, or absent, or was [not stated by the identity provider](#a-provider-that-does-not-say-when-it-authenticated-the-user) that signed the session in, the user is re-authenticated exactly as for `prompt=login`. `max_age=0` always re-authenticates. When the user is sent to sign in, `max_age` is removed from the `returnUrl`, so the sign-in that follows is not asked for twice |

`prompt=none` combined with any other value is rejected with `invalid_request`, as is any value outside `none`, `login`, `consent`, `select_account` and `create`. The embeddable `Authagonal.Protocol` host honours `prompt=login`, `select_account`, `none` and `max_age` the same way, but has no consent interface, so it answers `prompt=consent` with `consent_required`.

### Sign-ins through an identity provider

When authorize sends the user to a SAML or OIDC connection, `prompt=login` and `max_age` go with the request. A SAML AuthnRequest carries `ForceAuthn="true"` for either one. An upstream OIDC authorization request carries `max_age=N` for a `max_age`, and `prompt=login` for a `prompt=login` or a `max_age=0`. A `prompt=login` with no `max_age` of its own also sends `max_age=0`, which OIDC Core treats as equivalent, so that the provider has to state `auth_time`. They reach the federation endpoints on the `returnUrl` as `upstream_reauth` and `upstream_age_limit`, so a custom login UI must pass `returnUrl` on unchanged. For a [pushed request](par) the server also checks the pushed demand itself.

The session's `auth_time`, and so the ID token's, is when the provider says it authenticated the user: the assertion's `AuthnInstant`, or the upstream id_token's `auth_time`. A value later than now is read as now. A missing one is read as now too when the request asks neither `prompt=login` nor `max_age`, or when the connection accepts it ([below](#a-provider-that-does-not-say-when-it-authenticated-the-user)). A fraction or a numeric string is rounded down; a value that is not a number is refused with `login_required` when the request carried either parameter, and otherwise read as missing. Completing a second factor here does not move it.

If that time is too old for the request (more than 5 minutes for `prompt=login`, more than `max_age` plus 5 minutes for `max_age`, the 5 minutes covering clock differences), no session is created, and the client receives `error=login_required` at its redirect URI.

#### A provider that does not say when it authenticated the user

An upstream id_token with no `auth_time`, or an assertion with no `AuthnInstant`, cannot answer `prompt=login` or `max_age`: no session is created and the client receives `error=login_required`, both at the provider's callback and when a pushed request resumes. A session such a provider signed in does not answer a later `max_age` either: the user is sent to sign in again, and the provider then has to state the time. A request with neither parameter is not affected.

- [Microsoft Entra ID](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference) sends `auth_time` only when it is added to the app registration as an optional claim. Add it.
- [Google](https://developers.google.com/identity/openid-connect/reference) sends `auth_time` only when the authorization request asks for it in the `claims` parameter, which Authagonal does not add, and documents no `prompt=login` and no `max_age`. If clients that send either one must still sign in through Google, turn `AllowUnstatedAuthTime` on for that connection.

`AllowUnstatedAuthTime` is set per connection, OIDC or SAML, and is off by default. When it is on, a missing time is accepted and `auth_time` is the time the sign-in completed here. That does not show that the provider authenticated the user again, so a client that sends `prompt=login` or `max_age` gets no such assurance from that connection. A time the provider does state is still checked. Set it when the connection is created, through the [Admin API](admin-api) afterwards, or in the configuration seed, whose value is written on every start. A session created while it was on keeps the allowance until it ends.

Without either parameter nothing is asked of the provider, and `auth_time` is still the time the provider reports: where the provider reused its own session it can be hours or days old. The server has no default maximum age for a client. A client that checks `auth_time` against a limit of its own should send that limit as `max_age`.

## Building a Custom Login UI

The default SPA (`login-app/`) is one implementation of this API. To build your own:

1. Serve your UI at the paths `/login`, `/forgot-password`, `/reset-password`, `/consent`, `/device`
2. The authorize endpoint redirects unauthenticated users to `/login?returnUrl={encoded-authorize-url}`
3. After successful login (cookie set), redirect the user to the `returnUrl`
4. Password reset links use `{Issuer}/login/reset-password?p={token}` (the login SPA is mounted under `/login`), followed by `&returnUrl=...` or `&continue_client=...` when the request came with a sign-in (see [Forgot Password](#forgot-password)). Keep it on your links back to sign in and to ask again
5. Keep `returnUrl`, `continue_client` and the device page's `client_id` on your own links, including the `returnUrl` you send a signed-out person to sign in with. [Branding sets](branding#how-a-page-finds-its-client) find the client by them
6. An OIDC provider's error on return lands on `/login?error=oidc_error&error_description=...`, with the sign-in's `returnUrl` when the host has [branding sets](branding#branding-sets), the sign-in had one and the returned `state` matches the browser's cookie

Your UI must be served from the **same origin** as the API because:
- Cookie auth uses `SameSite=Lax` + `HttpOnly`
- The authorize endpoint redirects to `/login` (relative)
- Reset links use `{Issuer}/login/reset-password`
