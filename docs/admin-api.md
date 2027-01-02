---
layout: default
title: Admin API
---

# Admin API

Admin endpoints require a JWT access token with the `authagonal-admin` scope (configurable via `AdminApi:Scope`).

All endpoints are under `/api/v1/`.

## Bootstrapping the first admin token

Every `/api/v1/*` endpoint requires a bearer token carrying the admin scope, but the admin API itself (and [dynamic client registration](client-registration)) **refuses to create or update any client holding that scope** (`403 forbidden_scope`), so a runtime-created client can never escalate to admin. The only way to mint an admin token is a **config-seeded client**: entries in the `Clients:` configuration section are upserted at startup by `ClientSeedService`, and config is trusted, the forbidden-scope guard applies only to the runtime APIs.

Seed a `client_credentials` client with the admin scope in `appsettings.json` (or the equivalent environment variables / secret store):

```json
{
  "Clients": [
    {
      "Id": "admin-cli",
      "Name": "Admin CLI",
      "ClientSecret": "a-long-random-secret",
      "GrantTypes": ["client_credentials"],
      "Scopes": ["authagonal-admin"]
    }
  ]
}
```

(`ClientSecret` is hashed at startup; supply `SecretHashes` instead if you prefer to keep only a pre-hashed value in config. `ClientId`/`ClientName`/`AllowedGrantTypes`/`AllowedScopes` are accepted as aliases for `Id`/`Name`/`GrantTypes`/`Scopes`.)

Then exchange the credentials for a token at the standard token endpoint:

```bash
curl -X POST https://auth.example.com/connect/token \
  -H "Content-Type: application/x-www-form-urlencoded" \
  -d "grant_type=client_credentials" \
  -d "client_id=admin-cli" \
  -d "client_secret=a-long-random-secret" \
  -d "scope=authagonal-admin"
```

```json
{ "access_token": "eyJhbGci...", "token_type": "Bearer", "expires_in": 1800, "scope": "authagonal-admin" }
```

The `client_credentials` grant validates the requested scope against the client's `AllowedScopes`, since the seeded client holds `authagonal-admin`, the token is issued. Use it as `Authorization: Bearer {access_token}` on every admin call:

```bash
curl https://auth.example.com/api/v1/clients -H "Authorization: Bearer eyJhbGci..."
```

Keep the seeded client's secret in your deployment's secret store; rotating it is a config change + restart.

## Users

### Get User

```
GET /api/v1/profile/{userId}
```

Returns the profile plus what a support console needs to diagnose a sign-in problem:
`emailConfirmed`, `isActive`, `lockoutEnd`, `accessFailedCount`, `roles`, the linked
`externalLogins`, and `hasPassword` (presence only, never the hash). That last one is the difference
between "they have forgotten their password" and "they have never had one, they sign in with SSO",
which are opposite pieces of advice.

Returns user details including external login links. `phone` comes with `phoneNumberConfirmed`, whether the phone number is confirmed (carried across by the [Duende migration](migration) from a source's `PhoneNumberConfirmed` column; `false` on every other user). It is not a token or userinfo claim: `phone_number_verified` is not emitted.

### User Exists

```
GET /api/v1/profile/{userId}/exists
```

Returns `204` if the user exists, `404` otherwise (a cheap existence probe, no body).

### Register User

```
POST /api/v1/profile/
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Creates a user and sends a verification email. Returns `409 user_exists` if the email is already taken.

Optional admin-only fields: `userId` (caller-supplied id, `409 user_id_in_use` on collision), `emailConfirmed` (create the user already verified, skipping the verification email), `companyName`, `organizationId`, `phone`, `locale`, and `customAttributes` (a string map persisted on the user and forwarded to provisioning targets).

`skipProvisioning: true` creates the identity without running provisioning. It is for a first-party
app that is ITSELF a provisioning target and is already part-way through setting this user up: it is
calling here to mint the identity, not to be called back about a user it is in the middle of
creating. Without it that app receives its own Try for a half-built user, carrying only the
attributes that survived the round trip, and, if it recovers, ends up provisioning the user twice.

### Update User

```
PUT /api/v1/profile/
Content-Type: application/json

{
  "userId": "user-id",
  "firstName": "Jane",
  "lastName": "Smith",
  "organizationId": "new-org-id"
}
```

`userId` is required; every other field is optional, only provided fields are updated. The answer carries the user's `phone` and `phoneNumberConfirmed` beside the other profile fields.

`isActive` deactivates or reactivates the account. `emailConfirmed` (accepted as `emailVerified`
too) marks the address confirmed without sending a verification mail, for when possession has been
established some other way. It also opens an account whose [address a directory changed](scim#a-change-of-address),
keeping its sign-in methods, also where the account already reads as confirmed. Such an account is confirmed only by a
request that names the address being confirmed, in `email`: without it, or with another address than the account's, the
answer is `409 confirmed_email_required` and nothing in the request is applied. `email` is read for nothing else and
never changes the address.

Changing `organizationId`, or deactivating, triggers:
- SecurityStamp rotation (invalidates all cookie sessions within 30 minutes)
- All refresh tokens revoked

A block that only takes effect at next login is not a block, which is why deactivation revokes
rather than waiting for expiry.

### Search Users

```
GET /api/v1/profile/search?q=jane&maxResults=20
```

Prefix search over the email and name indexes. Returns `{ "users": [ ... ] }`. Each user carries `phone` and `phoneNumberConfirmed`, as do the users of [Get User by Email](#get-user-by-email) and [List Users](#list-users).

### Get User by Email

```
GET /api/v1/profile/by-email?email=jane@example.com
```

Exact lookup, distinct from search, which is a prefix match and may return several people. A caller
resolving "this address" to "this account" wants one answer or none. `404` if there is no such user.

### List Users

```
GET /api/v1/profile?organizationId=&count=100&continuationToken=
```

Cursor-paged directory listing; pass the returned `continuationToken` back for the next page, and
stop when it is null. Cursors rather than offsets because the store pages by token: an offset would
re-scan from the start every page. Each user in the page carries `phone` and `phoneNumberConfirmed`.

### Which Users Exist

```
POST /api/v1/profile/exists
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Returns the subset that exist, plus `truncated: true` when the request exceeded the 500-id cap, so
a caller is told its batch was trimmed rather than silently answered about 500 of 600. For
reconciling an id set against another system's.

### MFA Status for Many Users

```
POST /api/v1/profile/mfa-status
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Returns `{ "statuses": { "a": true, "b": false }, "truncated": false }`: `true` means the user has at least one MFA credential; an unfinished set-up does not count. Capped at 500 ids; `truncated: true` says the request was trimmed. For "uses MFA" badges on a directory view.

### Set a Password

```
POST /api/v1/profile/{userId}/set-password
Content-Type: application/json

{ "password": "N3w!Password" }
```

The support path for someone locked out of an account whose address no longer reaches them. Subject
to the password policy. Revokes every refresh token and rotates the security stamp: a password
change that leaves the old sessions running has not changed who can act as that person. It does not
prove an [address a directory changed](scim#a-change-of-address): such an account stays closed until
the address is proven.

### Unlock a User

```
POST /api/v1/profile/{userId}/unlock
```

Clears the lockout and its failed-attempt count, letting someone back in now rather than when the
lockout happens to expire.

Set password, unlock and update: a change that meets another write to the account is made again on the account as it then is, and answers `409` `concurrent_update` if the account keeps changing. An organization change or deactivation that answers it has already revoked the refresh tokens. A set password that answers it has likewise already ended the account's password-reset links: it ends them before it writes, so that a link followed meanwhile cannot replace the password. A field sent with the value the account had when the request read it is left as the other write made it, and an `emailConfirmed: true` sent for an address the account has since been moved from is not applied (where a directory moved it, the answer is `409 confirmed_email_required`).

### Delete User

```
DELETE /api/v1/profile/{userId}
```

Deletes the user, revokes all grants, and deprovisions from all downstream apps (best-effort).

### Confirm Email

```
POST /api/v1/profile/confirm-email?token={token}
```

Marks the address confirmed, with the token of a verification mail. It also opens an account whose [address a directory changed](scim#a-change-of-address), keeping its sign-in methods.

### Send Verification Email

```
POST /api/v1/profile/{userId}/send-verification-email
```

Mails the link that confirms the address; `400 already_confirmed` where it is confirmed already. The link goes to the public `/api/auth/confirm-email`, so following it does not open an account whose [address a directory changed](scim#a-change-of-address).

### Link External Identity

```
POST /api/v1/profile/{userId}/identities
Content-Type: application/json

{
  "provider": "saml:acme-azure",
  "providerKey": "external-user-id",
  "displayName": "Acme Corp Azure AD"
}
```

### Unlink External Identity

```
DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}
```

URL-encode `provider` and `externalUserId`: a value holding `/` is sent with `%2F`, and one holding the characters `%2F` themselves with `%252F`. Only a link that names this user is removed; the answer is `204` whether or not there was one.

### List a User's Organizations

```
GET /api/v1/profile/{userId}/organizations
```

Returns `{ "items": [ { "organizationId", "slug", "name", "status", "roles", "groupRoles" } ] }`: every organization the user holds a membership of, whatever its status, except `removed`. `groupRoles`, the roles the user's [SCIM groups](scim#groups) give, is left out when empty. A membership whose organization no longer exists is skipped.

### Invite User

```
POST /api/v1/profile/invite
Content-Type: application/json

{
  "email": "ada@acme.com",
  "firstName": "Ada",
  "lastName": "Lovelace",
  "locale": "en",
  "organizationId": "org_0123456789abcdef0123456789abcdef",
  "organizationRoles": ["Auditor"]
}
```

Only `email` is required. Creates the account (unconfirmed, no usable password) and emails a single-use link, valid for 7 days, to `/accept-invite`. With `organizationId` (the organization's id, not its slug) the invite is into that organization: an `invited` membership carrying `organizationRoles` is written, and it becomes `active` when the invitee sets a password. The email is written in the first `Accept-Language` of your request that the library ships, else `locale`, else English. See [Organizations](organizations#inviting-people).

Returns `200` with `{ "userId": "...", "email": "ada@acme.com" }` (the address lowercased). A failure is `{ "error", "error_description" }`:

| Status | `error` | When |
|---|---|---|
| 400 | `email_required` | `email` is missing or blank |
| 400 | `invalid_email` | `email` is not a usable address |
| 400 | `invalid_role` | an organization role begins `tenant:` or `platform:` |
| 404 | `organization_not_found` | `organizationId` names no organization |
| 409 | `user_already_exists` | the address already has an account |

### Resend Invite

```
POST /api/v1/profile/{userId}/resend-invite
```

Mints a fresh link and sends it. Returns `200` with `{ "sent": true }`. `404 user_not_found` for an unknown user, `400 already_accepted` once the address is confirmed (use a password reset, which is mailed only to an account that has a password), and `502 invite_email_failed` when the email cannot be sent. While a directory's [change of address](scim#a-change-of-address) is unproven there is no `already_accepted`, confirmed or not: what the account had is removed and the link is mailed to the new address. Where no password can sign in at that address, because its domain is routed to a company connection or a [sign-in rule](organizations#sign-in-rules) leaves out password, the answer is `409 address_confirmation_required` instead and nothing is removed: [confirm the address](scim#what-an-administrator-can-do) (`PUT /api/v1/profile` with `emailConfirmed: true` and that address as `email`). Every account that is not yet confirmed gets the same answer where a sign-in rule on its address's domain leaves out password: nothing is removed and nothing is mailed. Where a company sign-in has already made a second account for the same person, join the two. Take the `provider` and `providerKey` that the second account lists in `externalLogins`, add them to the first account with [Link External Identity](#link-external-identity), and confirm the first account's address if it is still unproven. The company sign-in then opens the first account, and the second account can be deleted. When the address was never confirmed and no acceptance is recorded on the account for the address it has now, the password, external sign-ins, second factors, sessions, and grants other than the password and invitation links already mailed, are removed first. An account from an earlier release that is still unconfirmed has no such record, unless a sign-in through a trusted connection since the upgrade recorded one; until then that includes one that accepted an invitation on v0.32.0 only by signing in through a connection: a resend starts it afresh, and the person accepts again from the mail. See [Organizations](organizations).

## MFA Management

### Get MFA Status

```
GET /api/v1/profile/{userId}/mfa
```

Returns MFA status and enrolled methods for a user.

### Reset All MFA

```
DELETE /api/v1/profile/{userId}/mfa
```

Removes all MFA credentials and sets `MfaEnabled=false`. The user will need to re-enroll if required.

### Remove Specific MFA Credential

```
DELETE /api/v1/profile/{userId}/mfa/{credentialId}
```

Removes a specific MFA credential (e.g., a lost authenticator). If the last primary method is removed, MFA is disabled.

## SSO Providers

### SAML Providers

```
POST   /api/v1/saml/connections                    # Create
GET    /api/v1/saml/connections/{connectionId}     # Get one
PUT    /api/v1/saml/connections/{connectionId}     # Update (partial: only supplied fields change)
DELETE /api/v1/saml/connections/{connectionId}     # Delete
```

Create requires `connectionName`, `entityId`, and **exactly one of** `metadataLocation` (a metadata URL) or `metadataXml` (pasted IdP metadata, for IdPs without a metadata URL, it is parse-validated and condensed at save). Optional: `nameIdFormat` (omit for the emailAddress default, `"none"` to omit NameIDPolicy, recommended for ADFS, or a NameID format URN), `signAuthnRequests`, `iconUrl`, `allowedDomains`, `disableJitProvisioning`, `organizationId`, `allowUnstatedAuthTime` (default `false`, also accepted on update, see [a provider that does not say when it authenticated the user](auth-api#a-provider-that-does-not-say-when-it-authenticated-the-user)). Every connection gets a server-generated SP keypair; it is never returned by the API. See [SAML](saml) for details.

`organizationId` scopes the connection to one [organization](organizations): it is offered only when that organization is selected, its `allowedDomains` are matched only within it (and are *not* written to the tenant-wide SSO domain index), and everyone who signs in through it becomes a member of it. Omitted or `null` = a tenant-level connection. An organization that does not exist is `400 unknown_organization`. On update, `null` (the field absent) leaves the scope alone, `""` returns the connection to tenant level, and either direction rewrites the domain index accordingly. See [Organisation-scoped connections](self-service-sso#organisation-scoped-connections).

### OIDC Providers

```
POST   /api/v1/oidc/connections                    # Create
GET    /api/v1/oidc/connections/{connectionId}     # Get one
PUT    /api/v1/oidc/connections/{connectionId}     # Update allowUnstatedAuthTime
DELETE /api/v1/oidc/connections/{connectionId}     # Delete
```

Create requires `connectionName`, `metadataLocation`, `clientId`, `clientSecret`, `redirectUrl`. Optional: `iconUrl`, `allowedDomains`, `passthroughParams`, `organizationId` (same meaning as on a SAML connection, above), `allowUnstatedAuthTime` (default `false`). The client secret is protected at rest and never returned. The update route takes `allowUnstatedAuthTime` only: a field it does not know is ignored, as on the SAML update route, and a field left out stays as it is. See [OIDC Federation](oidc-federation).

A **tenant-level** SAML or OIDC connection also takes `registrationDomains`, a list of email domains: at registration, an address in one of them (or in a subdomain of one) is sent to this connection with `409 sso_required` and a `redirectUrl` that carries the address as `loginHint`, which is how a default such as `["acme.com", "acme.co.uk"]` becomes configuration. Each entry is trimmed, lowercased and de-duplicated, and must be a bare domain (`400 invalid_domain`). It is set on create, replaced on update when supplied (omitted leaves it alone), and read back as `registrationDomains`. An OIDC connection's list is fixed when it is created: its update route takes `allowUnstatedAuthTime` only. An organization's own connection cannot carry any: `400 invalid_request`. Unlike `allowedDomains` it never refuses a password sign-in; see [Registration domains](organizations#registration-domains).

### SSO Domains

```
GET    /api/v1/sso/domains                 # List all
```

## Clients

Manage OAuth clients at runtime. All routes require the `IdentityAdmin` policy (the admin scope).

```
GET    /api/v1/clients              # List all clients
GET    /api/v1/clients/{clientId}   # Get one client
POST   /api/v1/clients              # Create a client
PUT    /api/v1/clients/{clientId}   # Update a client
DELETE /api/v1/clients/{clientId}   # Delete a client
```

### Create / Update Client

```
POST /api/v1/clients
Content-Type: application/json

{
  "clientId": "my-app",
  "clientName": "My Application",
  "allowedGrantTypes": ["authorization_code"],
  "redirectUris": ["https://app.example.com/callback"],
  "allowedScopes": ["openid", "profile", "email"]
}
```

`POST` returns `409` if the client already exists. `PUT` updates an existing client (`404` if not found); on update, only newly-added scopes are escalation-checked.

Notes:

- **Secret hashes are never returned.** `clientSecretHashes` is stripped from every response (list, get, create, update). On update, omitting `clientSecretHashes` preserves the stored secret; supplying new hashes rotates it.
- **The admin scope cannot be granted to a client.** Requesting `AdminApi:Scope` (default `authagonal-admin`) in `allowedScopes` returns `403 forbidden_scope`, no client may hold the admin scope, otherwise a `client_credentials` client could mint admin tokens indefinitely.
- Adding scopes the caller is not permitted to grant returns `403`.
- **`brandingSet`** names the [branding set](#branding-sets) the client's login pages wear. On `PUT`, leaving it out keeps the stored value, and `null` or `""` clears it. A name that is no set is refused with `400 invalid_request`. That is checked only when the request sends the field, so a client whose set was deleted can still be edited. A `PUT` that sends the whole record back sends the field too.

## Scopes

Manage custom OAuth scopes at runtime. See [OAuth Scopes](scopes) for the full scope model.

```
GET    /api/v1/scopes           # List all scopes
GET    /api/v1/scopes/{name}    # Get one scope
POST   /api/v1/scopes           # Create a scope
PUT    /api/v1/scopes/{name}    # Update a scope (only supplied fields change)
DELETE /api/v1/scopes/{name}    # Delete a scope
```

```
POST /api/v1/scopes
Content-Type: application/json

{
  "name": "billing.read",
  "displayName": "Billing, read-only",
  "description": "View invoices and payment history",
  "userClaims": ["billing_plan"]
}
```

Returns `201` on create (`409` if the scope already exists), the scope JSON on get/update, and `204` on delete.

## Branding Sets

Manage [branding sets](branding#branding-sets) at runtime. All routes require the `IdentityAdmin` policy. A change shows on the next login page served.

```
GET    /api/v1/branding-sets           # List all sets
GET    /api/v1/branding-sets/{name}    # Get one set
POST   /api/v1/branding-sets           # Create a set
PUT    /api/v1/branding-sets/{name}    # Replace a set's branding
DELETE /api/v1/branding-sets/{name}    # Delete a set
```

```
POST /api/v1/branding-sets
Content-Type: application/json

{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" }
}
```

A set comes back as:

```json
{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" },
  "createdAt": "2026-01-15T09:30:00+00:00",
  "updatedAt": "2026-01-15T09:30:00+00:00"
}
```

| Route | Success | Errors |
|---|---|---|
| `GET /` | `200` `{ "brandingSets": [ ... ] }` | |
| `GET /{name}` | `200`, the set | `404` |
| `POST /` | `201`, the set, with a `Location` header | `400 invalid_request`, `409 branding_set_exists` |
| `PUT /{name}` | `200`, the set | `404`, `400 invalid_request` |
| `DELETE /{name}` | `204` | `404` |

- `name` is 1 to 64 ASCII letters, digits, `-`, `_` and `.`, starting with a letter or digit, and is case-sensitive.
- `branding` is a JSON object in [`branding.json`'s shape](branding#options). `PUT` takes `{ "branding": { ... } }` and replaces the whole document.
- `branding` is at most 32,000 characters of JSON. A longer one is `400 invalid_request`, and `error_description` names the limit.
- `400 invalid_request` is for a bad name, a `branding` that is not an object, or a known key with a value of the wrong kind, when `error_description` names the key. Other keys are kept and have no effect.
- A set can be deleted while clients name it. Their pages fall back to the tenant's branding.
- A host that registers no `IBrandingSetStore` answers `501 not_supported` on all five routes, and refuses a client's `brandingSet` with `400 invalid_request`.

## Provisioning Apps

Manage downstream provisioning targets at runtime. All routes require the `IdentityAdmin` policy.

```
GET    /api/v1/provisioning/apps               # List apps (also returns the configured limit)
POST   /api/v1/provisioning/apps               # Create an app
PUT    /api/v1/provisioning/apps/{appId}       # Update an app
DELETE /api/v1/provisioning/apps/{appId}       # Delete an app
POST   /api/v1/provisioning/apps/{appId}/test  # Send a test /try call to the app's callback
```

### Create / Update Provisioning App

```
POST /api/v1/provisioning/apps
Content-Type: application/json

{
  "name": "Backend",
  "callbackUrl": "https://api.example.com/provisioning",
  "apiKey": "secret-api-key",
  "tryTimeoutSeconds": 30,
  "receiveGroups": false
}
```

- `name` and `callbackUrl` are required; `callbackUrl` must be an absolute `http(s)` URL.
- `tryTimeoutSeconds` is clamped to the range 5–300.
- `receiveGroups` sends the app [group callbacks](provisioning#group-callbacks). Default `false`; an update that omits it leaves it unchanged. Each listed app shows it.
- **The API key is never returned.** Responses expose `hasApiKey` (a boolean) instead of the key itself. On update, omitting `apiKey` leaves it unchanged, an empty string clears it, and a value replaces it.
- Creation is subject to a configurable per-deployment quota (`IProvisioningAppQuota`); exceeding it returns `400 provisioning_app_limit`. The list response includes the current `limit`.

### Test a Provisioning App

```
POST /api/v1/provisioning/apps/{appId}/test
```

Sends a synthetic `POST {callbackUrl}/try` with a sample payload (and the app's API key as a bearer token if set) and returns `{ success, statusCode, body }` so you can verify connectivity from the admin UI.

## Roles

### List Roles

```
GET /api/v1/roles
```

### Get Role

```
GET /api/v1/roles/{roleId}
```

### Create Role

```
POST /api/v1/roles
Content-Type: application/json

{
  "name": "admin",
  "description": "Administrator role"
}
```

### Update Role

```
PUT /api/v1/roles/{roleId}
Content-Type: application/json

{
  "name": "admin",
  "description": "Updated description"
}
```

### Delete Role

```
DELETE /api/v1/roles/{roleId}
```

### Assign Role to User

```
POST /api/v1/roles/assign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

Assignment is by **role name**, not role id. Returns the user's updated role list.

### Unassign Role from User

```
POST /api/v1/roles/unassign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

### Get User's Roles

```
GET /api/v1/roles/user/{userId}
```

### Users in a Role

```
GET /api/v1/roles/{roleName}/users?maxResults=200
```

The reverse of the above (who holds this role), answered from a role membership index rather than
by reading every user. Returns `{ "roleName": "...", "members": [ { "userId", "email", "firstName",
"lastName", "roles" } ] }`; each member carries their full role set, because a console listing one
role almost always wants to show what else its members have.

`404 role_not_found` for a role that does not exist, rather than an empty list: "nobody holds this"
and "you have misspelled the role" are different problems. `501 not_supported` if the configured
store does not index role membership, for the same reason: an empty membership list would read as
"nobody administers this".

Accounts written before the index existed are invisible to it until reindexed
(`IUserStore.ReindexUserAsync`, which upserts a user's memberships without removing any).

## Organizations

Organizations, their members and their email domains (see [Organizations](organizations) for what they mean). Failures are `{ "error": "<code>", "error_description": "..." }` with status `400` (invalid input), `404` (not found) or `409` (conflict).

Lists are paged with `?cursor={cursor}&limit={limit}`: `limit` is clamped to 1..200 (default 50), and the answer is `{ "items": [...], "nextCursor": "..." }` with a null `nextCursor` on the last page. Pass `nextCursor` back unchanged; a cursor the listing did not issue is `400 invalid_cursor`.

An organization is `{ "id", "slug", "name", "brandingJson", "metadata", "enabled", "requireMembershipForTokens", "allowAutoMembership", "createdAt", "updatedAt", "domains", "signInRules" }`. `signInRules` is the organization's [sign-in rule](#sign-in-rules), `null` when it has none; it changes only through those routes, never through an update. `domainsCheckedAt`, when the [re-check](organizations#re-checking-a-verified-domain) last looked up together the healthy domains that have no date of their own, is left out until the re-check has set it, and an update cannot change it. A domain whose check did not complete in the run that set it has a `lastConfirmedAt` of its own where the organization's row had room for it. `scim`, the organization's [SCIM settings](#scim-settings), is left out when there are none, and also changes only through its own routes.

### List Organizations

```
GET /api/v1/organizations?cursor={cursor}&limit={limit}
```

`200`, in id order. `400 invalid_cursor`.

### Create Organization

```
POST /api/v1/organizations
Content-Type: application/json

{
  "slug": "acme",
  "name": "Acme Corp",
  "brandingJson": "{\"appName\":\"Acme\",\"primaryColor\":\"#1a56db\"}",
  "enabled": true,
  "requireMembershipForTokens": true,
  "allowAutoMembership": false,
  "metadata": { "plan": "enterprise" }
}
```

`slug` and `name` are required; the rest is optional and keeps the organization's own default when omitted. `brandingJson` is a string holding a JSON object. Returns `201` with a `Location` header and the organization; its `id` is `org_` followed by 32 hex digits.

| Status | `error` | When |
|---|---|---|
| 400 | `slug_required` | `slug` is missing or blank |
| 400 | `slug_invalid` | `slug` is not 1 to 64 lowercase letters, digits and interior hyphens |
| 400 | `name_required` | `name` is missing or blank |
| 400 | `invalid_branding_json` | `brandingJson` is not a JSON object |
| 400 | `organization_too_large` | the organization, with its branding and metadata, is larger than the storage provider holds; nothing is created |
| 409 | `slug_taken` | another organization holds the value as its slug or its id, including a concurrent create |

### Get Organization

```
GET /api/v1/organizations/{idOrSlug}
```

`200`, looked up by id and then by slug. `404 organization_not_found`.

### Update Organization

```
PUT /api/v1/organizations/{id}
Content-Type: application/json

{ "name": "Acme Corporation", "enabled": true }
```

Every field is optional and changes only itself: `name`, `brandingJson`, `enabled`, `requireMembershipForTokens`, `allowAutoMembership`, and `metadata` (replaced whole; `{}` clears every key except `legacyOrganizationId`, which the backfill stamps and which survives any replacement). `slug` is accepted only to be refused when it differs. Returns `200` with the organization. `404 organization_not_found`, `400 slug_immutable`, `400 invalid_branding_json`, `400 organization_too_large` (the organization is left as it was).

### Delete Organization

```
DELETE /api/v1/organizations/{id}
```

Deletes every membership, then the organization. Deleting an organization also deletes its `organization:{orgId}` SCIM groups and revokes its organization-scoped SCIM tokens. `204`; `404 organization_not_found`.

### List Members

```
GET /api/v1/organizations/{id}/members?cursor={cursor}&limit={limit}
```

A page, in user id order, of `{ "organizationId", "userId", "email", "name", "status", "roles", "groupRoles", "scim", "createdAt", "updatedAt" }`; `email` and `name` come from the user record and are null when it no longer exists. `roles` are the roles this API sets. `groupRoles` are those the member's [SCIM groups](scim#groups) give, left out when empty. `scim` is `{ "userName", "refusedUserName", "externalId", "createdAccount", "roleNames", "turnedOff" }`, what the organization's [directory](scim#members) calls the member, left out when SCIM has never linked the membership. Inside it, `userName`, `refusedUserName`, `externalId` and `roleNames` are left out when unset, and `turnedOff` when false. `turnedOff` is true where the directory sent `active: false` for somebody who was never a member and whom it could not have taken in. `404 organization_not_found`, `400 invalid_cursor`. A [`removed`](organizations#granting-membership) membership is not listed and cannot be updated (`404 membership_not_found`). Adding the person replaces it, and [removing](#remove-member) it clears the account's `organizationId` where that names this organization.

### Add Member

```
POST /api/v1/organizations/{id}/members
Content-Type: application/json

{ "userId": "user-id", "status": "active", "roles": ["Auditor"] }
```

Names an existing user by `userId` (checked first) or `email`. `status` is `invited`, `active` (the default) or `suspended`; `roles` is optional. A role is any name the host uses, such as `Member`, `Administrator` or `AccountOwner`, and reaches the member's `roles` claim and passes a role-gated scope at `/connect/authorize` (see [Role-gated scopes at authorize](organizations#role-gated-scopes-at-authorize)). Returns `201` with a `Location` header and the membership.

| Status | `error` | When |
|---|---|---|
| 404 | `organization_not_found` | no such organization |
| 404 | `user_not_found` | neither `userId` nor `email` names a user |
| 409 | `membership_exists` | the user is already a member |
| 409 | `membership_changed` | the membership changed or was removed while it was being written, and there is none; send it again |
| 400 | `invalid_role` | a role begins `tenant:` or `platform:` |
| 400 | `invalid_status` | `status` is none of the three |

### Update Member

```
PUT /api/v1/organizations/{id}/members/{userId}
Content-Type: application/json

{ "status": "suspended", "roles": [] }
```

Both fields are optional. Returns `200` with the membership. A change of roles on its own fires `organization.member.roles_changed`, and a change of status fires `organization.member.invited`, `organization.member.joined` or `organization.member.suspended`, when events are on. `404 membership_not_found`, `400 invalid_status`, `400 invalid_role`, `409 membership_changed` (the membership kept changing while this update was being written; send it again).

### Remove Member

```
DELETE /api/v1/organizations/{id}/members/{userId}
```

`204`; `404 membership_not_found`. The user is also removed from the organization's SCIM groups; no [group callback](provisioning#group-callbacks) is sent.

### Add Domain

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com" }
```

Claims the domain, unverified. The domain is lowercased and trimmed first, and must be a bare name such as `acme.com`. Returns `201` with a `Location` header and `{ "domain", "verified", "verifiedAt", "createdAt", "lastConfirmedAt", "firstMissedAt", "lastMissedAt", "missedChecks", "lapsedAt", "recordName", "recordValue" }`; publish a TXT record at `recordName` holding `recordValue` (see [Domain verification](organizations#domain-verification)).

To record the domain as verified at once, with no DNS proof (a host that holds its own proof, or is carrying verified domains in from another system), add `"verified": true`:

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com", "verified": true }
```

`VerifiedAt` is stamped now on a new claim and on an existing unverified one, which is otherwise `409 domain_exists`; one already verified is returned unchanged. The answer has the same `201` shape, with `verified: true`. Another organization's domain is still `409 domain_taken`, and without the flag a claim stays unverified. The audit row is `organization.domain_added` (a new claim) or `organization.domain_verified` (an existing one), its detail ending `proof=none`. A claim recorded this way keeps no verification token, so its `recordValue` is an empty string: there is no record to publish.

| Status | `error` | When |
|---|---|---|
| 404 | `organization_not_found` | no such organization |
| 400 | `domain_invalid` | not a bare domain name |
| 409 | `domain_exists` | this organization already claims it |
| 409 | `domain_taken` | another organization claims it, verified or not |
| 400 | `organization_too_large` | the organization with this domain is larger than the storage provider holds |

### Verify Domain

```
POST /api/v1/organizations/{id}/domains/{domain}/verify
```

Looks up the TXT record. Returns `200` with the domain (`verified: true`), also when it was verified already; a lapsed domain is looked up again and the lapse lifted. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`, `409 domain_taken`, and `409 verification_failed` when the record is missing or wrong; its `error_description` gives the name and value to publish and what was found. It also answers `409 verification_failed` when the claim's token is no longer the one that was looked up, as when the domain was removed and added again meanwhile; an organization disabled or deleted, or a domain removed, while `verify` was at work stays so.

### Remove Domain

```
DELETE /api/v1/organizations/{id}/domains/{domain}
```

`204`. Members are untouched. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`.

### List Organization Events

```
GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}
```

The organization's recorded [organization events](organizations#organization-events), as a page of events, **newest first**: the reverse of the order they were committed to the event store and delivered in, never ordered by `occurredAt` or `version`. Paged as [List Members](#list-members) is (`limit` clamped to 1..200, default 50; the answer is `{ "items": [...], "nextCursor": "..." }`, `nextCursor` null on the last page), behind the same admin authorization. An item is `{ "id", "type", "organizationId", "version", "occurredAt", "organization", "membership", "domain" }`, where `type` is one of the ten event types (`organization.created`, `organization.updated`, `organization.deleted`, `organization.member.invited`, `organization.member.joined`, `organization.member.suspended`, `organization.member.removed`, `organization.member.roles_changed`, `organization.domain.verified`, `organization.domain.removed`) and `organization`, `membership` and `domain` are set as the type says. Delivered events are kept for `OrganizationEventOptions.Retention` (30 days by default); undelivered ones are kept until delivered. An organization that has been deleted still answers its recorded events, its `organization.deleted` event first (newest first), until they are purged (a delivered event goes `Retention` after its `occurredAt`); `organization_not_found` is answered only for an id with no organization, no cursor and no events. `organization`, `membership` and `domain` are `null` where the type sets none, and they are the stored models, in camelCase, exactly as the host's sink receives them, not the admin API's response bodies: an event's `organization` carries `displayName` where `GET /organizations/{id}` carries `name`, and a `domain` is `{ "domain", "verificationToken", "createdAt", "verifiedAt" }` where the admin API's domain is `{ "domain", "verified", "verifiedAt", "createdAt", "recordName", "recordValue" }`.

| Status | `error` | When |
|---|---|---|
| 404 | `organization_not_found` | no such organization, no cursor in the request and no recorded events for the id |
| 404 | `organization_events_not_enabled` | organization events are not turned on: the host has not called `AddAuthagonalOrganizationEvents` |
| 400 | `invalid_cursor` | a cursor the listing did not issue |

### Sign-in Rules

```
GET    /api/v1/organizations/{id}/sign-in-rules    # Show
PUT    /api/v1/organizations/{id}/sign-in-rules    # Set (replaces the whole rule)
DELETE /api/v1/organizations/{id}/sign-in-rules    # Clear
```

Which methods an organization's people may use, and from which Entra tenants and hosted domains; see [Sign-in rules](organizations#sign-in-rules) for what a rule does. The body of `PUT`, and the answer to `GET` and `PUT`:

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

`methods` lists `password`, `passkey` and connection ids (tenant-level, or the organization's own); `tenantPins` maps a connection id in `methods` to its Entra tenant ids; `hostedDomainPins` lists connection ids in `methods`. Both pins are optional and default to none. `PUT` trims each value, drops repeats and answers `200` with the rule as stored. `GET` answers `404 sign_in_rules_not_found` while the organization has none (the organization's own `GET` shows `signInRules` as `null` instead), and `DELETE` answers `204` and is idempotent. Every write is audited as `organization.sign_in_rules_set` or `organization.sign_in_rules_cleared`, and holds at once on the instance that handled it.

| Status | `error` | When |
|---|---|---|
| 404 | `organization_not_found` | no such organization |
| 400 | `invalid_sign_in_rules` | `PUT` has no body |
| 400 | `methods_required` | `methods` is empty |
| 400 | `unknown_method` | a method is not `password`, `passkey` or a connection this organization may use |
| 400 | `invalid_pin` | a pin names a connection that is not in `methods`, or is not an OIDC connection |
| 400 | `sign_in_rules_too_large` | the rule takes more than 30,000 characters of JSON |
| 400 | `invalid_tenant_id` | a tenant id is empty, or a connection in `tenantPins` lists none |

### SCIM Settings

```
GET    /api/v1/organizations/{id}/scim    # Show
PUT    /api/v1/organizations/{id}/scim    # Set (replaces all the settings)
DELETE /api/v1/organizations/{id}/scim    # Clear
```

What an organization's [SCIM directory](scim#organization-scoped-scim) needs: its tenants at [external issuers](scim#external-issuers) and its role names. The body of `PUT`, and the answer to `GET` and `PUT`:

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Every field is optional, and one that is not set is left out of the answer. `issuer` is the `Name` of a configured issuer. `DELETE` answers `204` and is idempotent. A change applies to the next SCIM request on every instance, and `PUT` and `DELETE` work the members' group roles out again. The writes are audited as `organization.scim_settings_set` and `organization.scim_settings_cleared`.

| Status | `error` | When |
|---|---|---|
| 404 | `organization_not_found` | no such organization |
| 404 | `scim_settings_not_found` | `GET`, and the organization has no settings |
| 400 | `invalid_scim_settings` | `PUT` has no body, or an empty name in `roleMap` or `groupRoles` |
| 400 | `unknown_issuer` | `issuer` is not a configured issuer |
| 400 | `invalid_tenant_id` | a `tenantId` is empty |
| 400 | `invalid_role` | a role is empty |
| 400 | `role_reserved` | a role begins `tenant:` or `platform:` |
| 400 | `scim_settings_too_large` | the settings take more than 30,000 characters of JSON |
| 409 | `scim_tenant_taken` | another organization holds the tenant of that issuer (compared ignoring case) |

### Backfill Organizations

```
POST /api/v1/organizations/backfill
Content-Type: application/json

{ "dryRun": true }
```

Creates organizations and memberships from the legacy `OrganizationId` on users. `dryRun` defaults to true, with or without a body, and then nothing is written. Returns `200` with `{ "dryRun", "organizationsCreated", "membershipsCreated", "usersSkipped", "organizations": [ { "legacyValue", "slug", "users" } ], "truncated" }`. See [Backfill](organizations#backfill).

## SCIM Tokens

### Generate Token

```
POST /api/v1/scim/tokens
Content-Type: application/json

{
  "clientId": "client-id",
  "description": "Entra provisioning",
  "expiresInDays": 365
}
```

`description` and `expiresInDays` are optional (omit `expiresInDays` for a non-expiring token). Returns the raw token once. Store it securely, it cannot be retrieved again.

`organizationId` is optional and tags every user the token creates (see [Organizations](organizations#membership-from-a-scim-token)). It must name an existing organization: one that does not is `400 unknown_organization`, and a malformed value is `400 invalid_request`.

`"organizationScoped": true` confines the token to that organization: see [Organization-scoped SCIM](scim#organization-scoped-scim). Without an `organizationId` it is `400 invalid_request`.

### List Tokens

```
GET /api/v1/scim/tokens?clientId=client-id
```

Returns token metadata (ID, created date) without the raw token value. Each token shows `organizationScoped`, `true` or `false`.

### Revoke Token

```
DELETE /api/v1/scim/tokens/{tokenId}?clientId=client-id
```

## Tokens

### Impersonate User

```
POST /api/v1/token?clientId=client-id&userId=user-id&scopes=openid%20profile
```

Issues tokens (access, refresh, and, when `openid` is requested, id token) on behalf of a user without requiring their credentials. Useful for testing and support. Parameters are passed as query strings.

| Query parameter | Required | Description |
|---|---|---|
| `clientId` | Yes | The client the tokens are issued for. Token lifetimes come from this client's configuration. |
| `userId` | Yes | The user to impersonate. |
| `scopes` | No | **Space-separated** list of scopes (URL-encode the spaces). Defaults to the client's `AllowedScopes` when omitted. |

Restrictions:

- Scopes are constrained to the client's `AllowedScopes`, requesting any scope the client could not itself request returns `400 invalid_scope`.
- The admin scope (`AdminApi:Scope`, default `authagonal-admin`) **cannot** be issued through this endpoint; requesting it returns `403 forbidden_scope`. This prevents a (possibly time-limited) admin token from minting a long-lived admin access/refresh token.
- A request whose organization cannot be settled returns `400 access_denied` or `400 account_selection_required`.

The response is a standard token response with `access_token`, `refresh_token`, optional `id_token`, `expires_in`, and the granted `scope` (space-separated).
