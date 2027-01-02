---
layout: default
title: Provisioning
---

# TCC Provisioning

Authagonal provisions users into downstream applications using the **Try-Confirm-Cancel (TCC)** pattern. This ensures that all apps agree before a user gains access, with clean rollback if any app rejects.

## When Provisioning Runs

Provisioning runs automatically whenever a user is created, regardless of the creation path, except that an invited user is provisioned not at invitation but at their first authorization through a client with `ProvisioningApps`:

| Endpoint | Trigger |
|---|---|
| `POST /api/v1/profile/` | Admin user creation |
| `POST /api/auth/register` | Self-service registration |
| SAML ACS (`POST /saml/{id}/acs`) | First SSO login (new user) |
| OIDC callback (`GET /oidc/callback`) | First SSO login (new user) |
| SCIM (`POST /scim/v2/Users`) | Identity provider provisioning |
| `GET /connect/authorize` | First authorization through a client with `ProvisioningApps` |

Already-provisioned app/user combinations are skipped (tracked in the `UserProvisions` table). An [organization admission](#organization-admission) over SCIM asks every app again, and an organization-scoped `POST` with `active: false` creates the account without asking any.

The user-creation paths provision into **every configured app**. The authorize endpoint provisions only into the client's `ProvisioningApps` list.

**On rejection:** If any provisioning app rejects the user in the Try phase, a callback fails, or the transaction fails after the confirms, every app that may hold something for the user is cancelled or compensated (see [Failure and Compensation](#failure-and-compensation)) and the newly created user is rolled back by one rollback the user-creating paths share (see [Rollback of a Created User](#rollback-of-a-created-user)). The user ends up in Authagonal and in every provisioned app, or in none. This prevents half-created users. What the caller sees depends on the path:

| Path | Response |
|---|---|
| Admin create (`POST /api/v1/profile/`), self-service register | `422 Unprocessable Entity` with the rejection reason |
| SAML ACS, OIDC callback | `400 Bad Request`, `{ "error": "provisioning_rejected", "message": "..." }` |
| SCIM create, client-scoped | SCIM `400`, `scimType: invalidValue`, with a fixed message (the downstream app's text is not echoed to the identity provider) |
| SCIM, organization-scoped | See [Organization admission](#organization-admission) |
| Passwordless account claim confirmation | `400 provisioning_rejected` as JSON, or a redirect to `/login?error=provisioning_rejected&error_description=...` for a browser click (see [User upgrade](user-upgrade)) |
| `GET /connect/authorize` | Redirect back to the client with `error=access_denied` |

The admin create request accepts `skipProvisioning: true`, for a first-party caller that is itself the provisioning target and does not want its own callback re-entered while it is mid-way through setting the user up. Nothing is provisioned and no apps are called for that user.

## Configuration

### 1. Define Provisioning Apps

In `appsettings.json`:

```json
{
  "ProvisioningApps": {
    "my-backend": {
      "CallbackUrl": "https://api.example.com/provisioning",
      "ApiKey": "secret-bearer-token",
      "TryTimeoutSeconds": 60
    }
  }
}
```

`ReceiveGroups` is optional (default `false`): the app also receives [group callbacks](#group-callbacks).

`TryTimeoutSeconds` is optional (default 60). It applies in full to the Try for somebody SCIM adds to an organization or lets back in, and to `/groups/try`; every other Try (registration, sign-in, admin create) is given up after 10 seconds at most, whatever it says. Raise it when the downstream app does real work during those two. Confirm, Cancel and Deprovision always use a short fixed timeout (10 seconds) and are not tunable; they should always be cheap. A value of zero or less set in configuration stops the host at start, naming the setting.

The `ProvisioningApps` configuration section is only read when no `IProvisioningAppStore` is registered. The Azure Table, AWS and SQL providers each register one, and the library then resolves apps from the store instead (see [Custom App Resolution](#custom-app-resolution)), so with a persistent provider define apps through the admin API rather than in `appsettings.json`.

### 2. Assign Apps to Clients

Each client declares which apps its users must be provisioned into, via the `provisioningApps` field on the client record. Set it through the client admin API (the `Clients` seed configuration does not carry this field). Creating a client binds the whole record, and `PUT /api/v1/clients/{clientId}` merges the fields you send over the stored client, so a request that carries only `provisioningApps` leaves the rest of the client unchanged:

```
PUT /api/v1/clients/web-app
{
  "provisioningApps": ["my-backend"]
}
```

When a user authorizes through `web-app`, they are provisioned into `my-backend` if they haven't been already.

## TCC Protocol

Authagonal makes three types of HTTP calls to your provisioning endpoint. All use `POST` with JSON bodies and `Authorization: Bearer {ApiKey}`.

### Phase 1: Try

**Request:** `POST {CallbackUrl}/try`

```json
{
  "transactionId": "a1b2c3d4...",
  "userId": "user-id",
  "email": "user@example.com",
  "firstName": "Jane",
  "lastName": "Doe",
  "organizationId": "org-id-or-null",
  "customAttributes": { "key": "value" }
}
```

Null fields (including `customAttributes` when the user has none) are omitted from the payload. `organizationId` is the account's own, and is left out while the person is suspended in or removed from that organization.

**Expected responses:**

| Status | Body | Meaning |
|---|---|---|
| `200` | `{ "approved": true }` | User can be provisioned. App creates a **pending** record. |
| `200` | `{ "approved": false, "reason": "..." }` | User is rejected. No record created. |
| `2xx` | Empty body | Treated as approved. |
| `2xx` | Unparseable body | Treated as approved, except on an [organization admission](#organization-admission). |
| Non-2xx | Any | Treated as failure. |

Return an explicit `approved` value. A response whose body cannot be read as JSON is approved, so a misconfigured endpoint that answers `200` with an HTML page approves every user. An [organization admission](#organization-admission) is the exception: there it is a failure.

The `transactionId` identifies this provisioning attempt. Your app should store it alongside the pending record.

An approved response may also return `organizationId`, `customAttributes` and `emailVerified`. Authagonal merges them onto the user: `organizationId` is applied only if the user doesn't already have one (later apps in the same transaction see the earlier assignment), `customAttributes` entries are merged key by key, and `emailVerified: true` marks the user's email as confirmed (use it when the downstream app has already verified the address; self-service registration then skips the verification email). Both `organizationId` and the attributes flow onto tokens (`org_id` claim; custom attributes via scope `UserClaims` configuration). The merged values are saved to the user once every app has confirmed. On an [organization admission](#organization-admission), `organizationId` is ignored.

It may also return `alreadyExists: true` (a boolean, `false` when absent) to say that the app held this user before this transaction, as one brought over by a migration is held without a provision record. See [Apps the user already had](#apps-the-user-already-had).

### Phase 2: Confirm

Called only if **all** apps returned `approved: true` in the try phase.

**Request:** `POST {CallbackUrl}/confirm`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Expected response:** `2xx` (any body). Your app promotes the pending record to confirmed. A non-2xx response or a timeout (10 seconds) counts as a failed confirm. Only the status is read, so the size of the body does not matter. A successful answer means your app holds the user's account now, whatever it answered to `/try`: see [Apps the user already had](#apps-the-user-already-had).

### Phase 3: Cancel

Called when the transaction fails, to clean up what it left:

- If **any** app's try was rejected, failed (a response over 1 MiB counts as failed) or timed out, **every app already tried is sent cancel**: the apps whose try succeeded, and the app whose try failed too, because it may have done work before the refusal or the failure reached Authagonal (a timed-out try in particular may have finished on the app's side).
- If an app's confirm fails, the failing app and every app not yet confirmed are sent cancel (see [On Partial Confirm Failure](#on-partial-confirm-failure)).

Because the failing app is cancelled too, a cancel can reach an app that holds no record for the `transactionId`; answer it with `2xx` all the same. An app that already held the user can be sent cancel after its confirm (see [Apps the user already had](#apps-the-user-already-had)).

**Request:** `POST {CallbackUrl}/cancel`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Expected response:** `200` (any body). Your app deletes the pending record.

A cancel that fails is sent once more at once, and if that fails too Authagonal logs the error and moves on: a cancel is never retried after that, because your app's own expiry of unconfirmed records covers it. Your app should **garbage-collect unconfirmed records after a TTL** (e.g., 1 hour) as a safety net.

## Flow Diagram

```
Authorize Endpoint
    │
    ├─ User authenticated ✓
    ├─ Client requires apps: [A, B]
    ├─ User already provisioned into: [A]
    ├─ Need to provision: [B]
    │
    ├─ TRY B ──────────► App B: create pending record
    │   └─ approved: true
    │
    ├─ CONFIRM B ──────► App B: promote to confirmed
    │   └─ 200 OK
    │
    ├─ Store provision record (userId, "B")
    ├─ Issue authorization code
    └─ Redirect to client
```

### On Failure

```
    ├─ TRY A ──────────► App A: create pending record
    │   └─ approved: true
    │
    ├─ TRY B ──────────► App B: rejects
    │   └─ approved: false, reason: "No license available"
    │
    ├─ CANCEL A ───────► App A: delete pending record
    ├─ CANCEL B ───────► App B: delete whatever its try left
    │
    └─ Redirect with error=access_denied
```

### On Partial Confirm Failure

If a confirm fails, Authagonal rolls the whole transaction back:

1. The failing app and every app that has not yet confirmed receive `POST {CallbackUrl}/cancel`.
2. The failing app, then every app that already confirmed **in this transaction** (latest first), are compensated with `DELETE {CallbackUrl}/users/{userId}` (the same call as [deprovisioning](#deprovisioning)). The failing app is deleted from too because its confirm may have landed before the failure reached Authagonal (a timeout, a connection dropped on the answer), and cancel does nothing for an app past its confirm. Apps the user was provisioned into by an earlier transaction are left alone (see [Apps the user already had](#apps-the-user-already-had)).
3. A provisioning error is raised, and the calling path rolls the newly created user back (or, for the authorize endpoint, answers with an error).

No provision record is written for a transaction whose confirm failed, so a retry attempts all of the apps again.

The same compensation runs when something after the confirms fails: writing the provision records, or saving the values the apps merged onto the user (`organizationId`, `customAttributes`, `emailVerified`). Every app confirmed in this transaction is sent the `DELETE`, and the provision records the transaction wrote are removed.

## Failure and Compensation

| Where it fails | What Authagonal does |
|---|---|
| Before the first try (the app list or the user's provision records cannot be read, or an app has no configuration) | Nothing has been called, so nothing is cancelled. A provisioning error is raised and the caller rolls back. |
| A try is rejected, fails or times out | Every app already tried, the failing app included, is sent `/cancel`. |
| A confirm fails | The failing app and every unconfirmed app are sent `/cancel`; the failing app and every app confirmed before it are sent `DELETE`. |
| Writing the provision records or saving the merge fails | Every app confirmed in this transaction is sent `DELETE`. |
| A compensating `DELETE` is not done | Sent once more at once; if that is not done either, it is **owed** (below). |

Every failure inside provisioning, a store read before the first try included, reaches the caller as a provisioning error, so the caller's rollback runs. Compensation runs even if the request that started it has been abandoned: the client hanging up cannot leave an app account behind.

### Compensating DELETEs and owed deletes

A compensating `DELETE {CallbackUrl}/users/{userId}` is **done** when the app answers `2xx` or `404` (it holds no account for that user, which is what the delete was for). Any other answer, or no answer, is not done.

A `DELETE` that is not done is sent again at once. If that fails too, it is recorded as **owed**: one record per user and app, in a table of its own (`OwedCompensations` in Azure Table Storage, DynamoDB and SQL alike) that is never read as a provision record, so an owed delete is never mistaken for the user being provisioned into that app. The record carries the transaction id, when the delete became owed, the number of retries and what the app last answered.

The owed-compensation retrier then sends the `DELETE` again until the app answers `2xx` or `404`, and removes the record. It:

- first sends it a minute after it became owed, and waits twice as long after each failed attempt, up to one hour; it holds at one hour and **never gives up**, logging every attempt and what the app answered;
- runs on the cluster leader only (a standalone node is always the leader), and reads the owed table every five minutes when nothing is due sooner;
- keeps retrying an app that is no longer configured, since the delete is still owed, as long as the host has at least one app configured;
- drops an owed delete unsent when the user has since been provisioned into that app again (a provision record newer than the debt), because sending it would delete the account the later transaction made;
- is registered by `AddAuthagonal`. A host that composes with `AddAuthagonalCore` and registers its own stores registers it with `AddHostedService<OwedCompensationRetrier>()`; a host that registers no `IOwedCompensationStore` has no way to owe one: the retrier stops at once, and a compensating DELETE that fails twice is only logged at Error and dropped, so the app account is left behind and must be removed by hand. Such a host should register an `IOwedCompensationStore`.

A host with no provisioning app configured never reads the `OwedCompensations` table and sees none of this. Deletes still owed from when it had one stay stored, and are worked again once an app is configured. `OwedCompensations` is in the default [backup](backup-restore#default-tables) tables.

### Apps the user already had

A forced reprovision (`ReprovisionAsync`) re-runs every app even where the user already has a provision record. Compensation never sends `DELETE` to such an app, only `/cancel`: a failed reprovision must not take away an app account the user has today. So `/cancel` must also undo that transaction's `/confirm`. The same holds where another transaction recorded the user in the app while this one ran (the same request sent twice): the app is sent `/cancel`, and the record stays.

Authagonal otherwise knows of an account only from its provision record. An app that held the user without one, for example an app whose people were brought over by the [migration tool](migration), says so by answering `/try` with `alreadyExists: true`. For that transaction the app is treated as one the user already had: it is sent `/cancel` and never `DELETE`, at once or owed. The provision record is still written when the transaction succeeds and removed when it fails.

Such an app still owes the account at `/confirm`. A successful answer to `/confirm` means the app holds the user's account now, whatever it answered to `/try`: between the two, another sign-in of the same person may have failed and had the account deleted. An app that finds it gone makes it again, or answers `/confirm` with an error, which fails the transaction, so that the next sign-in asks again.

### Rollback of a Created User

The paths that create a user and then provision them roll back through **one shared rollback** when provisioning fails:

| Caller | Answer |
|---|---|
| Self-service register (`POST /api/auth/register`) | `422`, `provisioning_rejected` |
| Admin create (`POST /api/v1/profile/`) | `422`, `provisioning_rejected` |
| SAML ACS | `400`, `provisioning_rejected` |
| OIDC callback | `400`, `provisioning_rejected` |
| SCIM create (`POST /scim/v2/Users`), client-scoped | SCIM `400`, `scimType: invalidValue` |
| SCIM, organization-scoped | See [Organization admission](#organization-admission) |

The rollback removes everything the create made for that user, in this order: the user's provision records, the SCIM external-id index entry the create set (only a SCIM create sets one), and the user. A request sent again afterwards finds nothing of the first and succeeds. Each removal runs on its own, never on the request's cancellation token, so a client that hangs up cannot leave the user half removed. One removal failing does not stop the others; once all have been tried the failures are thrown together, so a caller never reports a rollback that did not happen (the answer in the table is then not sent). Owed deletes are not part of the rollback: they describe deletes still to be made from downstream apps and outlive the user.

Each caller keeps its own answer, as in the table; only the removal is shared.

## Organization Admission

When an organization's [directory](scim#organization-scoped-scim) makes somebody an `active` member, or opens their closed account, every provisioning app is asked first. Changes of name, roles or groups, deactivation and `DELETE` do not ask.

This is a transaction like any other, with these differences:

- Every configured app is asked, also one that already holds the person.
- `organizationId` in `/try` is the organization being joined, whatever the account's own is.
- **Approve a `/try` for somebody you already count in that organization, without taking a second place.**
- **`/cancel` must undo that transaction's `/confirm` as well as its `/try`.** An app that already held the person is never sent `DELETE` (see [Apps the user already had](#apps-the-user-already-had)).
- A `2xx` answer with a body that cannot be read is a failure, not an approval. An empty body approves.
- `organizationId` in the answer is ignored. `customAttributes` and `emailVerified` are merged, and taken off again if the admission fails.
- The membership is written after every app has confirmed. If that write fails, the apps are compensated as for a failed confirm.

| Outcome | SCIM answer |
|---|---|
| An app answers `"approved": false` | `400 invalidValue`, with the app's `reason` |
| Any other failure | `503`; the request can be sent again |

In both cases nobody is let in, and an account made for the request is removed.

**Your own orchestrator.** `IProvisioningOrchestrator.ProvisionOrganizationMemberAsync(user, organizationId, commit, ct)` has a default that runs `ReprovisionAsync` and then `commit`. An existing implementation keeps compiling, but its apps are not told the organization and keep their place when `commit` fails. Override it if an app counts places. Run `commit` only after every app has agreed. For a `400` with the app's reason, throw a `ProvisioningException` with `Refused = true`; any other failure is a `503`.

## Group Callbacks

An app with `ReceiveGroups` is asked about each change a directory makes to an organization's [SCIM groups](scim#groups), and may refuse it. The groups of client-scoped tokens are not sent. The calls are `POST {CallbackUrl}/groups/try`, then `/groups/confirm` or `/groups/cancel`, with `Authorization: Bearer {ApiKey}`.

A design tool that gives each member of `Design team` a place in a licence pool receives this on `/groups/try`:

```json
{
  "transactionId": "a1b2c3d4...",
  "organizationId": "org_acme",
  "change": "upsert",
  "group": { "id": "group-id", "externalId": "directory-group-id", "displayName": "Design team" },
  "addMembers": ["user-id-1", "user-id-2"],
  "removeMembers": []
}
```

`change` is `upsert` or `delete`. `externalId` is left out when the group has none. A deletion lists the group's members in `removeMembers`. `/groups/confirm` has the same body, with the members as they were written. `/groups/cancel` has:

```json
{ "transactionId": "a1b2c3d4...", "organizationId": "org_acme" }
```

Answers to `/groups/try`:

| Status | Body | Meaning |
|---|---|---|
| `2xx` | Empty, or `{ "approved": true }` | Agreed. |
| `2xx` | `{ "approved": false, "reason": "..." }` | The change is refused. |
| `2xx` | `{ "refusedMembers": [{ "userId": "user-id-2", "reason": "No place left" }] }` | Agreed, except for these people. |
| `2xx` | A body that cannot be read | Failure. |
| Non-2xx | Any | Failure. |

- The order is: every app's `/groups/try`, then the group is written, then every app's `/groups/confirm`.
- A refusal is `400 invalidValue` to the directory, with the `reason`. The apps that had agreed are sent `/groups/cancel`.
- `refusedMembers` counts only for people in `addMembers` or `removeMembers`. On `PATCH` the rest of the change is made and the answer is then `400`. On `POST`, `PUT` and `DELETE` the whole change is refused.
- On a failure the group is left as it was and the answer is `503`; the directory sends the request again. `/groups/cancel` must undo that transaction's `/groups/try` or `/groups/confirm`.
- If the group changes while the apps are asked, so that the change is more than they agreed to, they are asked again with a new `transactionId`. After three rounds the answer is `503`.
- `/groups/try` waits for `TryTimeoutSeconds`; confirm and cancel wait 10 seconds. A failed cancel is sent once more, so expire unconfirmed records yourself.

A person who leaves the organization or is suspended is not sent here. The [organization events](organizations#organization-events) `organization.member.removed` and `organization.member.suspended` are the only notice.

## Custom App Resolution

The library picks the app source for you:

- When an `IProvisioningAppStore` is registered, which the Azure Table, AWS and SQL providers all do, apps come from the store (`StoreProvisioningAppProvider`) and are managed through the admin API below.
- Otherwise they are read from the `ProvisioningApps` configuration section (`ConfigProvisioningAppProvider`).

Register your own `IProvisioningAppProvider` before `AddAuthagonal` to resolve apps some other way, for example per tenant; the library's default is added only if none is registered:

```csharp
builder.Services.AddSingleton<IProvisioningAppProvider, MyAppProvider>();
builder.Services.AddAuthagonal(builder.Configuration);
```

The provider returns a list of apps and their callback URLs. The `TccProvisioningOrchestrator` calls Try/Confirm/Cancel on each.

> **`CallbackUrl` must be publicly routable by default.** Authagonal validates it when it is written and again on every request it makes, refusing loopback, RFC1918, link-local and `.internal`/`.local` targets (a provisioning callback is a server-fetched URL). A provisioning app that runs inside your own network is a supported deployment: name it in [`Auth:AllowedInternalTargets`](configuration#outbound-fetches-ssrf-guard).

### Admin API

Apps held in the store are managed at `/api/v1/provisioning/apps` (policy `IdentityAdmin`; every change is audited):

| Route | Behaviour |
|---|---|
| `GET /` | `{ "apps": [{ "appId", "name", "callbackUrl", "hasApiKey", "tryTimeoutSeconds", "receiveGroups" }], "limit": n }`. The API key is never returned, only `hasApiKey`. `limit` is the app quota, null when there is none. |
| `POST /` | Create. `name` and `callbackUrl` are required; `apiKey`, `tryTimeoutSeconds` and `receiveGroups` (default `false`) are optional. A 12-character `appId` is generated. Over the quota, `400 provisioning_app_limit`. |
| `PUT /{appId}` | Replace `name`, `callbackUrl` and `tryTimeoutSeconds` (both `name` and `callbackUrl` are required again). `apiKey` omitted or null leaves the key unchanged; an empty string clears it. `receiveGroups` omitted leaves it unchanged. `404 app_not_found` for an unknown app. |
| `DELETE /{appId}` | `{ "removed": true }`. |
| `POST /{appId}/test` | Posts a Try with a fixed test user (`test-user`, `test@example.com`) to the app, with a 10 second timeout. Returns `{ "success", "statusCode", "body" }` (body truncated to 1000 characters). Connection failures return `success: false, statusCode: 0` rather than an error status. |

`callbackUrl` must be an absolute `http` or `https` URL on an external host, as described above. `tryTimeoutSeconds` is clamped to 5 to 300 seconds. The `appId` is what a client lists in `provisioningApps`.

## Deprovisioning

When a user is deleted via the admin API (`DELETE /api/v1/profile/{userId}`) or deprovisioned via SCIM by a client-scoped token (`DELETE /scim/v2/Users/{id}`, a soft-delete that deactivates the user), Authagonal calls `DELETE {CallbackUrl}/users/{userId}` on each app the user was provisioned into, with a 10 second timeout, and removes the provision record. This is best-effort: failures are logged but don't block the deletion. An app that is no longer configured is skipped with a warning.

An [organization-scoped](scim#organization-scoped-scim) SCIM `DELETE` calls no app: it ends a membership, and the organization event `organization.member.removed` says so.

`ReprovisionAsync` on `IProvisioningOrchestrator` re-runs Try and Confirm for every app even where the user is already provisioned. The library uses it when a passwordless account is claimed (see [User upgrade](user-upgrade)); a plain re-login never does.

## Implementing the Upstream Endpoints

### Minimal Example (Node.js/Express)

```javascript
const pending = new Map(); // transactionId → user data

app.post('/provisioning/try', (req, res) => {
  const { transactionId, userId, email } = req.body;

  // Your business logic: can this user be provisioned?
  if (!isAllowed(email)) {
    return res.json({ approved: false, reason: 'Domain not allowed' });
  }

  // Store pending record with TTL
  pending.set(transactionId, { userId, email, createdAt: Date.now() });

  res.json({ approved: true });
});

app.post('/provisioning/confirm', (req, res) => {
  const { transactionId } = req.body;
  const data = pending.get(transactionId);

  if (data) {
    createUser(data); // Promote to real record
    pending.delete(transactionId);
  }

  res.sendStatus(200);
});

app.post('/provisioning/cancel', (req, res) => {
  pending.delete(req.body.transactionId);
  res.sendStatus(200);
});

// Cleanup unconfirmed records older than 1 hour
setInterval(() => {
  const cutoff = Date.now() - 3600000;
  for (const [id, data] of pending) {
    if (data.createdAt < cutoff) pending.delete(id);
  }
}, 600000);
```
