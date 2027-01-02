---
layout: default
title: SCIM 2.0 Provisioning
nav_order: 13
---

# SCIM 2.0 Provisioning

Authagonal supports SCIM 2.0 (System for Cross-domain Identity Management) for automated user provisioning from enterprise identity providers such as Microsoft Entra ID, Okta, and OneLogin.

## Overview

SCIM is an inbound provisioning protocol: your identity provider pushes user and group changes to Authagonal. This is complementary to the existing TCC (Try-Confirm-Cancel) outbound provisioning that pushes users to downstream applications.

**Supported operations:**
- User CRUD (create, read, update, and delete: soft deactivation, or removal from the organization in [organization scope](#organization-scoped-scim))
- Group CRUD with member management
- Filtering (`eq` and `co` operators on `userName`, `externalId`, `displayName`)
- Pagination: cursor-based (`cursor`/`nextCursor`) on both users and groups; `startIndex` is still accepted on groups, and on organization-scoped users, but is not advertised
- PATCH for partial updates (including `active=false` deactivation)
- Group-to-role mapping resolved at token issuance

**Not supported:** bulk operations, sorting, ETags, password management via SCIM.

A token is scoped to its SCIM client: a user or group created by one client is invisible (404) to every other. An [organization-scoped](#organization-scoped-scim) credential is scoped to one organization instead.

## Generating a SCIM Token

SCIM endpoints are authenticated with static Bearer tokens, or with an [external issuer](#external-issuers)'s token. Generate tokens via the Admin API:

```http
POST /api/v1/scim/tokens
Authorization: Bearer {admin-token}
Content-Type: application/json

{
  "clientId": "your-client-id",
  "description": "Entra ID SCIM token",
  "expiresInDays": 365,
  "organizationId": "org_acme",
  "allowedEmailDomains": ["acme.example", "acme-eu.example"]
}
```

The response includes the raw token **once**. It is stored as a SHA-256 hash and cannot be recovered later, so store it securely:

```json
{
  "tokenId": "abc123",
  "clientId": "your-client-id",
  "token": "base64-encoded-token",
  "description": "Entra ID SCIM token",
  "createdAt": "2024-01-01T00:00:00Z",
  "expiresAt": "2025-01-01T00:00:00Z",
  "organizationId": "org_acme",
  "allowedEmailDomains": ["acme.example", "acme-eu.example"]
}
```

Omit `expiresInDays` (or pass `0`) for a non-expiring token.

### Tagging a connector's users with an organization

`organizationId` is optional. When set, every user provisioned through that token is written with that
`OrganizationId`, which is emitted as the `org_id` claim on their tokens. SCIM has no way for a connector
to say which of your customers it is syncing: core SCIM defines no organization attribute, and the
enterprise extension is not implemented (see *Schema support* below). Binding it to the credential
answers the question without one OAuth client per customer.

Omit it and users are untagged, which is how every token behaved before this existed. Nothing is ever
derived from the client id.

Two rules:

- **Creation only.** A later sync through a differently tagged token does not re-tag a live account.
- **It precedes provisioning.** A TCC `/try` response only fills an organization that is still empty
  (see [Provisioning](provisioning.md)), so an explicit credential binding wins, and the `/try` payload
  carries the bound value so a downstream app can see which customer the sync came from.

When `organizationId` names an existing [organization](organizations), the create also writes an `active` membership of it (no roles) and audits `scim.organization_member_added`, so the user is not then refused a token by the organization's membership gate. An id that names no organization stays a bare `org_id` tag, which is what tokens minted before organizations existed do. Like the tag, the membership is written on creation only.

> **Tagging is not isolation.** Ownership is enforced per **client**, not per token. Two tokens issued
> against the same client are one identity with two secrets, and each can read, rename, deactivate and
> delete what the other created. That is fine when one party holds them all. If mutually untrusted
> connectors each hold their own, give them a client each and keep the tokens client-scoped.
> [Organization-scoped](#organization-scoped-scim) tokens isolate connectors only when they belong to different
> organizations: two of one organization share every member and group, whatever client each is issued against.

### Bounding which identities a connector may create

`allowedEmailDomains` is the only control over **which** users a SCIM credential can provision. Set it.

Omitting it produces an unrestricted token, and unrestricted is wider than it sounds. A user that a client-scoped token creates is
written with `EmailConfirmed = true` (the address is treated as proven from that moment on), so an
unrestricted connector can create `ceo@some-other-company.example` as a pre-verified account. When the real
owner later signs in through federation, a record with no existing external logins is adopted rather than
refused, so their sign-in binds to that account; and because `ScimProvisionedByClientId` still names the
connector that created it, that connector keeps full ownership of the object: it can read the profile, rename
the `userName`, deactivate it (which revokes every grant), or delete it, which purges the user's passkeys and
group memberships and tombstones the row so the legitimate connector for that domain gets 404 on every
operation.

A token that omits the field logs a warning at mint time naming the token id.

Supply bare domains (`acme.example`, not `@acme.example`, and not an address). A value that could never match is
refused rather than stored, because a bound that permits nothing looks identical to a misconfigured connector.

Operators can also set a bound in configuration:

```json
{
  "Scim": {
    "Clients": {
      "your-client-id": { "AllowedEmailDomains": ["acme.example"] }
    }
  }
}
```

The two are **intersected**, and an empty list from either source means "no bound from this source". So both
empty is unrestricted; either one alone applies on its own; and when both are set, only domains in both are
permitted: minting a token can narrow an operator's configured bound but never widen it.
If both are set and share no domain, the token permits no address at all, and minting such a token is refused
with `400 invalid_request`. (After the configured bound changes, a token minted earlier is refused on every address only if it has a bound of its own that shares no domain with the new one; otherwise it goes on working, for the domains both bounds allow, or, where only one of the two is set, for that one.)

Enforced on create, `PUT` and `PATCH` alike, so a rename cannot move an account into a domain the credential
is not allowed to provision.

### Listing tokens

```http
GET /api/v1/scim/tokens?clientId=your-client-id
Authorization: Bearer {admin-token}
```

### Revoking a token

```http
DELETE /api/v1/scim/tokens/{tokenId}?clientId=your-client-id
Authorization: Bearer {admin-token}
```

## Configuring Your Identity Provider

### Tenant URL

```
https://your-authagonal-instance/scim/v2
```

### Authentication

Use **OAuth Bearer Token** with the token generated above, or accept the identity provider's own token ([External issuers](#external-issuers)).

### Microsoft Entra ID

1. In Azure portal, go to **Enterprise Applications** > your app > **Provisioning**
2. Set Provisioning Mode to **Automatic**
3. Enter Tenant URL: `https://your-instance/scim/v2`
4. Enter Secret Token: the raw token from the generation step
5. Click **Test Connection** to verify
6. Configure attribute mappings (see below)

### Okta

1. In Okta admin console, go to **Applications** > your app > **Provisioning**
2. Enable **SCIM connector**
3. Set Base URL: `https://your-instance/scim/v2`
4. Set Authentication Mode: **HTTP Header**
5. Enter the Bearer token

### OneLogin

1. In OneLogin admin, go to **Applications** > your app > **Provisioning**
2. Enable provisioning
3. Set SCIM Base URL: `https://your-instance/scim/v2`
4. Set SCIM Bearer Token

## SCIM Endpoints

| Method | Path | Description |
|--------|------|-------------|
| GET | `/scim/v2/Users` | List/filter users |
| GET | `/scim/v2/Users/{id}` | Get a user |
| POST | `/scim/v2/Users` | Create a user |
| PUT | `/scim/v2/Users/{id}` | Replace a user |
| PATCH | `/scim/v2/Users/{id}` | Partial update |
| DELETE | `/scim/v2/Users/{id}` | Tombstone (deactivates; a later GET is 404). In organization scope, removes the member |
| GET | `/scim/v2/Groups` | List/filter groups |
| GET | `/scim/v2/Groups/{id}` | Get a group |
| POST | `/scim/v2/Groups` | Create a group |
| PUT | `/scim/v2/Groups/{id}` | Replace a group |
| PATCH | `/scim/v2/Groups/{id}` | Add/remove members |
| DELETE | `/scim/v2/Groups/{id}` | Delete a group |
| GET | `/scim/v2/ServiceProviderConfig` | Capabilities |
| GET | `/scim/v2/Schemas` | Schema definitions |
| GET | `/scim/v2/ResourceTypes` | Resource types |

Every endpoint is also mapped without the `/v2` segment (e.g. `/scim/Users`) for identity providers that append their own path. The discovery endpoints (`ServiceProviderConfig`, `Schemas`, `ResourceTypes`, and the bare `/scim/` and `/scim/v2/` base URLs, which return the ServiceProviderConfig) are anonymous; everything else requires a SCIM Bearer token.

User and group endpoints are rate-limited to 200 requests per minute per SCIM client, or per organization in organization scope; excess requests receive a SCIM error with status `429`.

## Attribute Mapping

### User attributes

| SCIM Attribute | Authagonal Field |
|---------------|------------------|
| `userName` | `Email` |
| `name.givenName` | `FirstName` |
| `name.familyName` | `LastName` |
| `displayName` | `FirstName LastName` |
| `emails[type eq "work"].value` | `Email` |
| `active` | `IsActive` |
| `externalId` | `ExternalId` |
| `preferredLanguage` (falling back to `locale`) | `Locale` |

### Group attributes

| SCIM Attribute | Authagonal Field |
|---------------|------------------|
| `displayName` | `DisplayName` |
| `externalId` | `ExternalId` |
| `members` | `MemberUserIds` |

### Schema support

Core SCIM 2.0 `User` and `Group` (RFC 7643) only. The tables above are the complete supported set.

The **enterprise user extension is not implemented**, so `employeeNumber`, `costCenter`, `organization`,
`division`, `department` and `manager` are accepted and ignored rather than stored, on create, replace and
PATCH alike. Entra and Okta map several of these in their default attribute mappings, so a stock connector
does not need them removed. (Before 0.27.0 a PATCH carrying one was rejected WHOLE with
`400 invalidPath`, which failed every incremental sync while creates succeeded, and could strand an
`active: false` deprovision behind an unrelated attribute.)

The relaxation is narrow: a misspelled CORE path such as `name.givenNam` still answers `400` to a
client-scoped token, and read-only attributes (`id`, `meta`, `groups`) keep their `mutability` refusal.

A PATCH operation with no `path` applies every attribute above that its `value` names, including `emails` (where no `userName` is given), `displayName` (where neither `name.givenName` nor `name.familyName` is given) and names written as `name.givenName`. An attribute in such a value that the server does not know, a misspelled one included, is ignored: the rest of the value is applied and the answer is `200`. A misspelled or unknown core attribute named in a `path` is answered `400 invalidPath` instead, except on a user under an organization-scoped token, which ignores it there too. In an `add` with no `path`, an `emails` entry changes the account's address only if it is primary, of type `work` or of no type; another address leaves it as it is. An `emails` value that names no address (an empty string or array, or entries whose `value` is missing, `null` or empty) leaves the address as it is, and the rest of the operation is applied. A string attribute (`userName`, `externalId`, the name parts, `displayName`, `preferredLanguage`, `locale`) given a value that is not a string, an `emails` that is neither a string nor an array, an `emails` entry that is not an object, and an `emails` entry with a `value` of another type are refused with 400 `invalidValue`, with or without a `path`. `null` is different: for `emails` or a string attribute it is ignored in an operation with no `path`, and refused with 400 where a `path` names the attribute. `active` given as `null` is refused with 400 either way. A Group's `members` is changed only by an operation whose `path` names it, and there an entry that is not an object is refused with 400 `invalidValue`.

Note that the enterprise `organization` attribute does **not** become the user's `org_id`. That value is
asserted by the customer's own identity provider, whereas the credential binding above is set by the
operator; use `organizationId` on the token instead.

## Behavior Details

User creation and deactivation here are a client-scoped token's. For the other kind, see [Organization-scoped SCIM](#organization-scoped-scim).

### User creation
- SCIM-provisioned users are created with `EmailConfirmed = true` (SSO-only, no password).
- The `ScimProvisionedByClientId` field tracks which SCIM client created the user.
- If the client has `ProvisioningApps` configured, TCC provisioning is triggered automatically. If provisioning rejects the user, the SCIM create is rolled back and the response is a SCIM `400` with `scimType: invalidValue` and a fixed message (the downstream app's own text is deliberately not echoed to the SCIM client).
- Creating a user whose `userName` or `externalId` already exists returns a SCIM `409` conflict. Email changes via PUT or PATCH are conflict-checked the same way. A changed address also has to be [proven](#a-change-of-address) before the account opens again.
- The `externalId` index is written after the account. A request that stopped in between is finished by sending it again: a `PUT` or `PATCH` as usual, and a `POST` although it still answers `409` on the `userName`. When another account takes the `externalId` between the check and that write, the answer is `409` and the account is put back as it was, before any grant is revoked, hook run or audit entry written. A request that leaves the `externalId` alone is not refused for it: where its index row was lost and another account takes it at that moment, the request is carried out, and the index stays with the other account. A `PUT` or `PATCH` that leaves an account deactivated revokes its grants, also where it was deactivated already. A `GET` filtered by `externalId eq` answers only where that index and the account agree. Where something other than SCIM changed the account's `externalId` (a migration rerun, for one), it finds nothing, for the old value and the new, until a `PUT` that sends the new value, or any `PATCH`, writes the index.

### User deactivation
- `DELETE /scim/v2/Users/{id}` **tombstones** the resource: it deactivates the user, keeps the local record, and stamps `ScimDeletedAt`. A subsequent `GET /scim/v2/Users/{id}` returns **404**, as RFC 7644 §3.6 requires ("the service provider MUST return a 404 for all operations associated with the previously deleted resource"). Do not confirm a deprovision by reading the resource back and expecting `active: false`. The read is a 404, and that is success.
- The record is retained rather than erased so a re-hire can be re-created: the tombstone releases the `userName`/`externalId` a new resource needs, while the local account, its audit history and its group memberships survive.
- `PATCH` with `active = false` also deactivates the user.
- Deactivated users cannot log in via password, SAML, or OIDC.
- All grants (refresh tokens, sessions) are revoked upon deactivation.
- Deprovisioning of downstream apps is triggered by `DELETE` only; a `PATCH` deactivation revokes grants but leaves downstream apps untouched.
- Deleting the account itself (the admin API, a purge) removes the `externalId` index rows bound to it, so the `externalId` can be used again.

### Filtering
The full RFC 7644 §3.4.2.2 filter grammar is supported.

**Operators:** `eq`, `ne`, `co`, `sw`, `ew`, `gt`, `ge`, `lt`, `le`, and `pr` (presence).
**Logical:** `and`, `or`, `not (...)`, with parenthesised grouping. `and` binds tighter than `or`.
**Paths:** sub-attributes (`name.givenName`), multi-valued attributes (`emails.value`), value paths (`emails[type eq "work"].value`) and URN-prefixed names (`urn:ietf:params:scim:schemas:core:2.0:User:userName`).

```
userName eq "user@example.com"
userName sw "sales-" and active eq true
emails[type eq "work"].value co "@acme.com"
not (title pr)
meta.lastModified gt "2026-01-01T00:00:00Z"
```

Semantics follow the RFC: string comparison is case-insensitive, a multi-valued attribute matches when any element matches, and an absent attribute makes every comparison false except `ne`. Input that is not a valid SCIM filter is rejected with `400` and `scimType: invalidFilter`, naming the problem.

**Performance.** `userName eq` and `externalId eq` (the lookups Entra and Okta issue before every create or update) are resolved via indexed point lookups rather than a listing scan, so they stay fast at any user count. Every other filter is evaluated while paging through the client's users, bounded: user PII is encrypted at rest and searchable only through blind indexes, so richer predicates cannot be pushed down to storage. Under cursor pagination `totalResults` is **omitted** while `nextCursor` is present, and is the exact total once `nextCursor` is absent. See Pagination.

### Pagination
User listings use **cursor pagination**. Each page of `GET /scim/v2/Users` returns a `nextCursor` property in the list response; pass it back as `?cursor=` to fetch the next page. When `nextCursor` is absent, the listing is complete. Page size is controlled by `count` (default 100, maximum 200).

For a client-scoped token, requesting `startIndex` greater than 1 on the Users endpoint returns a `400` error directing you to cursor pagination; offset paging past the first page is not offered. `totalResults` is **omitted entirely** while `nextCursor` is present, and carries the exact total only on the final page. It deliberately does not report the returned page's size: a syncing client that read `totalResults`, saw it equal the number of resources it had just received, and concluded it held the whole directory silently under-read the tenant. Drive the loop off `nextCursor`, never off `totalResults`, and treat an absent `totalResults` as "not yet known", not as zero.

**Group listings are cursor-paginated too.** `GET /scim/v2/Groups` returns a `nextCursor` on both its filtered
and unfiltered forms; follow it the same way. `startIndex` is still accepted on Groups for clients already using
it, but it is **not advertised** in `ServiceProviderConfig` and should not be relied on: `pagination.index` is a
claim about the provider, not about one collection, and `/Users` does not support it, so the only value that is
true everywhere is `false`. Use cursors, which work on both.

A filtered group listing scans in bounded windows rather than materialising the whole tenant, so it can return
an empty page while matches still exist further on. When that happens it returns a `nextCursor` and **omits**
`totalResults`: an empty page with a cursor means "keep going", and an empty page with no cursor means the
filtered set really is empty. Do not treat the first empty page as the end of the collection.

`count=0` returns `totalResults` with no resources (RFC 7644 §3.4.2.4) on both collections, and a negative
`count` is refused with a `400` rather than clamped.

### Group membership via PATCH
`PATCH /scim/v2/Groups/{id}` accepts the membership shapes the major identity providers actually send:

- **Add members:** `op: "add"` with `path: "members"` and a value array of `{ "value": "user-id" }` objects. Duplicates are ignored.
- **Replace members:** `op: "replace"` with `path: "members"` replaces the entire membership with the supplied array.
- **Remove a specific member (value array):** `op: "remove"` with `path: "members"` and a value array of the member ids to remove (the shape Entra ID sends).
- **Remove a specific member (path filter):** `op: "remove"` with `path: 'members[value eq "user-id"]'`, the id carried in the path filter with no value (the shape Okta sends for deprovisioning).
- **Remove all members:** `op: "remove"` with `path: "members"` and no value clears the group.

A `members` value that is not an array is refused with `400 invalidValue`.

A `PUT` or `PATCH` of a group that is deleted while the request is being applied answers `404` and does not bring the group back.

### Group-to-role mapping
Membership in a SCIM group can grant application roles. Mappings are one row per (group, role) pair, and a group may grant several roles. They are resolved at **token issuance**: a user's effective roles are their directly assigned roles plus the roles of every mapped group they belong to, so adding or removing a group member takes effect on the next token without touching the user record. An empty mapping store is a no-op.

Mappings are persisted via the `IScimGroupRoleMappingStore` (implemented by the Azure and AWS storage providers; an in-memory default is registered otherwise) and are managed by the hosting application's admin surface, not via the SCIM API itself.

Optionally, a client with `IncludeGroupsInTokens` enabled also receives the user's SCIM group display names as a `groups` claim in issued tokens.

## Organization-scoped SCIM

An organization-scoped credential provisions one [organization](organizations). Its users are that organization's members, and its groups belong to it. Elsewhere on this page, where the two kinds differ, the text describes a client-scoped token.

### Scope

| Credential | How it is made | Confined to |
|---|---|---|
| A library token that is `organizationScoped` | `POST /api/v1/scim/tokens` | its `organizationId` |
| A token from an [external issuer](#external-issuers) | the identity provider signs it | the organization that holds its tenant |

```json
{ "clientId": "your-client-id", "organizationId": "org_acme", "organizationScoped": true }
```

- `organizationScoped` without an `organizationId` is `400 invalid_request`. An `organizationId` that names no organization is `400 unknown_organization`.
- A token with only an `organizationId` is **not** scoped. It [tags](#tagging-a-connectors-users-with-an-organization) what it creates and still owns by client. A token made before `organizationScoped` existed is not scoped.
- Each listed token shows `organizationScoped`.
- An organization-scoped token's value begins `authagonal_org_`, and a node on v0.32.0 or earlier answers it `401`.

Both credentials see the same members and the same groups of their organization, and nothing of any other. A client-scoped token never sees an account or a group that an organization-scoped one made.

A scoped library token still has its `clientId`, so its `allowedEmailDomains` and `Scim:Clients:{clientId}:AllowedEmailDomains` still bound `userName` and `email`: a `POST` outside them is `400`, and a `PUT` or `PATCH` does not move an address outside them. An external issuer's token has no such bound.

| Status | When |
|---|---|
| `401` | the token is unknown, revoked or expired; its client is missing or disabled; its organization is gone; an external token fails a check, or no organization holds its tenant |
| `403` | the organization is disabled |
| `429` | more than 200 requests in a minute for one organization, across all its credentials |
| `503` | the issuer's keys or a store cannot be read; `Retry-After: 30` |

### External issuers

An identity provider can send its own access token instead of a library token. List the issuers you accept under `Scim:ExternalIssuers`. This accepts Microsoft Entra's v1 tokens:

```json
{
  "Scim": {
    "ExternalIssuers": [
      {
        "Name": "entra-v1",
        "MetadataAddress": "https://login.microsoftonline.com/common/.well-known/openid-configuration",
        "Issuer": "https://sts.windows.net/{tenantid}/",
        "Audiences": ["api://your-scim-application-id"],
        "TenantClaim": "tid",
        "RequiredClaims": { "appid": "the-provisioning-application-id" },
        "AllowDelegatedTokens": false
      }
    ]
  }
}
```

Take the values of `Audiences` and `appid` from a token your directory sends.

| Key | Meaning |
|---|---|
| `Name` | Required, unique ignoring case. An organization's settings name the issuer by it. |
| `MetadataAddress` | Required. The `https` address of the OpenID metadata document that names the signing keys. |
| `Issuer` | Required. The expected `iss`, with `{tenantid}` exactly once. |
| `Audiences` | At least one. The token must carry one of them. |
| `TenantClaim` | The claim that holds the tenant id. Default `tid`. |
| `RequiredClaims` | Claims the token must carry, each with the one value allowed. |
| `AllowDelegatedTokens` | Default `false`: a token issued for a signed-in person, an access token or an ID token, is refused. |

The host does not start with an incomplete entry or with a misspelled key under `Scim:ExternalIssuers`.

A token is accepted when all of these hold:

- it is signed by one of the issuer's keys with `RS256`, `RS384`, `RS512`, `PS256`, `PS384`, `PS512`, `ES256`, `ES384` or `ES512`;
- it has an `exp`, is in date, and carries one of the `Audiences`;
- `iss` equals `Issuer` with the token's own tenant claim in place of `{tenantid}`;
- unless `AllowDelegatedTokens` is on, it has no `scp` and shows it is an application's own: it has no `nonce`, and either it says `idtyp: app`, or it names a client (`appid`, `azp` or `client_id`) and its `sub` is missing, is that client, or equals its `oid` while the token has no `scope` claim. For a provider whose application tokens fit neither, turn `AllowDelegatedTokens` on together with `RequiredClaims` that only the application's token carries;
- every claim in `RequiredClaims` matches.

Set `RequiredClaims`. Without it, any application that can get such a token for a tenant an organization holds is accepted.

Signing keys are cached for `Cache:OidcDiscoveryCacheMinutes`. An unknown key id fetches them again, at most once in 30 seconds. If they cannot be fetched, the cached keys serve for up to 24 hours.

### Organization settings

An organization says which tenants are its own, and how its directory's names map to roles, at `/api/v1/organizations/{id}/scim` ([Admin API](admin-api#scim-settings) has the routes and error codes):

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

One tenant of an issuer belongs to one organization. A change applies to the next SCIM request on every instance.

### Members

- `GET /scim/v2/Users` lists every member of the organization, however they joined. `active` is `true` when the membership is `active` and the account is not closed.
- The membership keeps what the directory calls the person, in `scim`: `userName`, `externalId` and `createdAccount` (SCIM made the account; a directory that deletes the person and creates them again keeps it). The [members API](admin-api#list-members) shows it. `userName` in SCIM is that value, else the account's email. `refusedUserName` is a name the directory sent that was not applied ([Changing people](#changing-people)). Once a request has changed the person's `roles`, `roleNames` keeps the names the directory assigned: removing one takes away only what no other assigned name gives.
- `userName eq` matches that value, then the email, then a `userName` the membership remembers as refused (`scim.refusedUserName`, see [Changing people](#changing-people)), ignoring case. `externalId eq` matches that value exactly.
- `startIndex` and `count` work (default 100, maximum 200; `count=0` returns only the total), and so does `cursor`. `totalResults` is always the total.

### Adding people

`POST /scim/v2/Users` answers `201` when it creates an account, adds an existing one, or links a member the directory has not named before.

- `userName` is required. Its domain must be a [verified domain](organizations#verified-domains-and-automatic-membership) of this organization, or a subdomain that no other organization has verified. Otherwise: `400 invalidValue`. A domain whose claim has [lapsed](organizations#re-checking-a-verified-domain) admits nobody new, nor does it at a subdomain not verified in its own right, so a user who is not already an active or suspended member of the organization is `400 invalidValue` too, while a member the directory has not named yet is linked. An address in the domain is neither confirmed nor a reason to take an account from elsewhere in.
- The account's email is the primary email, else the work email, else `userName`. The domain rule for `userName` above is not put to this address: a new account may have one outside the organization's verified domains, or in a lapsed one.
- An existing account with that email joins. It is `409 uniqueness` if the account is not a member, its email is not in this organization's domain, and it was not made for this organization. Somebody the directory had linked when an administrator removed them can be added again.
- An existing account that never confirmed its email loses what could sign in to it before, just before this organization's directory links it for the first time: its password, second factors, external logins, sessions and grants. Where a company sign-in removed this way sends another address than the account's, the person's next sign-in through it finds neither the login nor the account and makes a second account (with just-in-time accounts off it is refused with `access_denied`). The way back is to [link the identifier](admin-api#link-external-identity) to the first account (`POST /api/v1/profile/{userId}/identities`, with the `provider` and `providerKey` that the second account lists in `externalLogins`). The account records that it was [adopted](self-service-sso#adopting-an-account-that-never-confirmed-its-email), so deleting somebody adopted this way and adding them again removes nothing, and neither does adding again somebody an administrator removed while the directory had them linked. An account linked by an earlier release carries no such record: where the organization holds none either (the `DELETE` deleted the membership, or an administrator removed or added the person before this release), the next create counts as the first. A create that the apps refuse changes nothing. For a person invited to this organization who has not accepted, the invitation link keeps working, unless the account also holds an unused password-change token that a sign-in handed out: that is removed and the link with it, so send the invitation again.
- A member who is already linked is `409`. So is a `userName` or `externalId` that another member of this organization has. A `PUT` or `PATCH` that turns the person off is the exception, see [Changing people](#changing-people).
- A new account has `organizationId` set to the organization, unless its email is in another organization's verified domain. Its email is confirmed only if it is in the organization's domain, or a provisioning app answers `emailVerified`.
- An account on another organization's domain never has its name or email changed by this directory, and it cannot move an account onto such an address. Once such a person is deleted, adding them again is `409`.
- `active` left out means `true` for somebody being added. It accepts a boolean or the strings `"True"` and `"False"`.

### Changing people

`PUT` and `PATCH` on somebody who is not a member are `404`.

- `active: false` suspends the membership; `active: true` makes it `active`.
- `active: true`, by a `PUT` or a `PATCH`, for somebody who is not already an active or suspended member asks what the `POST` asks, of the account's present address, of any `userName` the membership keeps (a refused one included) and of the one the request gives: each must be in a domain this organization has verified (the most specific verified domain decides, so a subdomain another organization has verified is not this one's), one the token's own domains allow, and not on a [lapsed](organizations#re-checking-a-verified-domain) claim. Otherwise `400 invalidValue`, as for the `POST`. This covers somebody invited who has not accepted, and somebody left suspended by a join that admitted nobody. Turning such a person off while one of those checks refuses them leaves them one who was never admitted, and a later `POST` that does not mention `active` keeps them off. Linking them afterwards, by a `PUT` or by a `PATCH` of `externalId` or `userName`, does not change that, and neither does being told again that they are off. So somebody invited at an address outside this organization's domains, and since linked by the directory, is not turned on by it: a `PUT` or `PATCH` of `active: true` is `400`, and a `POST` is `409`. They become active by accepting the invitation, or by an administrator setting them active. Once the directory has turned them off the invitation can no longer be accepted, and only an administrator turns them on. A `DELETE` removes the membership: after it, accepting the invitation no longer makes them a member, a `POST` is still `409`, and an administrator has to add them again. Somebody turned off who is a member (one the directory created, or invited, and turned off while those checks passed, among them) is still a member: `active: true` turns them on again without those checks, even where their domain has lapsed since. That is intended: turning a member on again is not a new admission. A change of address within a lapsed domain leaves the new address unconfirmed, for a member too: see [Re-checking a verified domain](organizations#re-checking-a-verified-domain).
- `PUT` clears the name, language and `externalId` that it leaves out; `PATCH` keeps them. Neither clears `userName`, and roles change only when `roles` is sent.
- `PATCH` takes `add` and `replace`, with or without `path`, `remove` only with a `path`, and filtered paths such as `emails[type eq "work"].value`. Removing `userName` or `active`, or writing `id`, `meta` or `groups`, is `400 mutability`.
- The email follows a new `userName` only where the old `userName` was the email. Where the address is then not moved (the person has not accepted an invitation, the claim on a domain has lapsed, another rule below or the token's own domains refuse it), that `userName` is not stored either: the answer shows the earlier one, and the same request sent once the refusal has passed moves the address. The membership remembers the refused name as `scim.refusedUserName`, so a directory that keeps no `externalId` still finds the person: `userName eq` matches it as well as the earlier one, and a `POST` of it, or another member's change to it, is `409`. A name that is another account's address is not remembered, and one that becomes an account's address later is no longer matched: it is that person's, and a `POST` of it creates them. It is dropped when the name is applied or the directory sends another. Where the request gives a new `userName` together with a different new `emails` value, the `userName` is stored as sent although the address stays, and the same request sent once the refusal has passed moves the address to the `emails` value. An address that does move has to be [proven](#a-change-of-address).
- A `userName`, `externalId` or email that somebody else has is `409`. The exception is a `PUT` or `PATCH` with `active: false`: a `userName` or `externalId` that another member has is left as it was, and so is an email that another account has or that is not a valid address (not `400 invalidValue`), the rest of the request applies, and the answer shows what is stored.
- `active: true` on somebody whose create was never finished is refused like a create, `400 invalidValue`, while the claim on their domain has [lapsed](organizations#re-checking-a-verified-domain).
- The address of somebody with an open invitation, from this organization or any other, is not moved. A request that would move it writes none of name, language or email, and the answer shows what is stored. A directory never ends an invitation: turning the person on or off, removing them and creating them again leave it open ([Invitations](organizations#invitations) says what ends it).

An account can belong to several organizations. This one may write the **name, language and email** only when the account's email, and the new one, are in its verified domain, or when SCIM made the account for it, neither email is in another organization's verified domain, and no other organization has the person. Otherwise those changes are accepted and not applied, and the answer shows what the account holds. `active`, `roles`, `userName` and `externalId` still apply. While the claim on the domain of the account's present email has [lapsed](organizations#re-checking-a-verified-domain), the domain alone moves no address: a new email is written only when SCIM made the account for this organization.

The library holds no enterprise attributes, addresses, phone numbers or photo from SCIM. They, and other attributes it does not hold, are accepted and ignored.

### Accounts and `active`

`Scim:DeactivateAccounts` (default `false`) says whether a directory also closes accounts:

| Request | Off | On, for an account the organization manages |
|---|---|---|
| `active: false` | suspends the membership | also closes the account |
| `DELETE` | removes the membership | also closes the account |
| `active: true`, or a `POST` that adds the person | makes the membership `active` | also opens a closed account |

A closed account cannot sign in, and its sessions and grants are revoked. **A closed account stops the person in every organization.** The account is never deleted.

The account's **email**, not its `userName`, decides whether the organization manages it:

- in this organization's verified domain: managed;
- in another organization's verified domain: not managed, whatever the `userName`;
- in no verified domain: managed only if the account was made for this organization (`createdAccount`, or the account's `organizationId`). A host that imports people must set one of the two.

While the claim on the domain has [lapsed](organizations#re-checking-a-verified-domain), an account that holds an invitation to this organization which nobody has accepted, and that was not made for it, is not managed: it may belong to the domain's new holder.

For an account it does not manage, `active` and `DELETE` change only the membership, and neither opens an account that is closed. It opens a closed account that it does manage whoever closed it. Turning the setting off again opens nobody. Client-scoped tokens are not affected by it.

`DELETE` also removes the person from the organization's groups, answers `204`, and is `404` when repeated. As with a removal through the API, it also clears the account's `organizationId` where that names this organization, when the account's email is in one of the organization's verified domains. Otherwise the value stays, so that the directory can add the same person back. Where that value, or `AllowAutoMembership` for an email in the domain, would still put the person in, the membership is kept as [`removed`](organizations#granting-membership) instead of deleted: no token names the organization for them, SCIM and the members API do not show them, and a sign-in does not add them back. (An organization with `RequireMembershipForTokens` off still names itself to a request that asks for it.) Anywhere else the membership is deleted, and the person is a member again if `AllowAutoMembership` is turned on later or they sign in through the organization's own SSO connection. `DELETE` calls no provisioning app: an app learns of it from the `organization.member.removed` [event](organizations#organization-events).

### Seat check

When `active` turns somebody on (a new member, an invited or suspended one, or a closed account being opened), every provisioning app is asked first: [Organization admission](provisioning#organization-admission). A refusal is `400 invalidValue` with the app's reason. Any other failure is `503`, and the request can be sent again.

### Roles

Organization-scoped users have `roles`. A role map turns the directory's names into [organization roles](organizations#organization-scoped-roles). The host sets a default for all organizations:

```json
{ "Scim": { "RoleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] }, "DefaultRole": "Member" } }
```

- An organization's own `roleMap` replaces the whole of `Scim:RoleMap`. Its `defaultRole` comes before `Scim:DefaultRole`, and `Member` is used when neither is set. Names are matched ignoring case. The library ships no map.
- The directory manages only the roles the map names, and the default role. Any other role, such as `AccountOwner`, is never added or removed.
- A value the map does not name is ignored and logged. A member left with no managed role gets the default.
- `roles` in an answer lists the map's names for the roles the person holds. The first is marked `primary`.
- A `remove` by filter takes `roles[value eq "…"]` or `roles[primary eq "…"]`. Any other filter is `400 invalidFilter`.

### Groups

- The groups belong to the organization. All its organization-scoped credentials see the same ones; any other group is `404`.
- Every member of a group must be a member of the organization. `POST` and `PUT` are refused whole with `400 invalidValue`, naming each refused member. `PATCH` applies the others, then answers `400`.
- `externalId` is unique within the organization. `Auth:MaxScimGroupsPerClient` is the most groups one organization may have (`403`), and `Auth:MaxScimGroupMembers` applies.
- `groupRoles` in the organization's settings maps a group's `displayName`, ignoring case, to roles. They count like the member's other roles, and are kept apart from them: see [Organization-scoped roles](organizations#organization-scoped-roles). SCIM `roles` does not show them.
- The tenant-wide [group-to-role mapping](#group-to-role-mapping) never reads an organization's groups.
- The `groups` claim lists an organization's groups only on a token issued for that organization to an `active` member.
- Apps with `ReceiveGroups` are asked about each change: [Group callbacks](provisioning#group-callbacks).
- `503` means that an app or a store failed. Send the request again.

### Audit and events

The audit actor is `scim:{clientId}/token/{tokenId}` for a library token and `scim:organization:{orgId}` for an external one. The actions are `scim.organization_member_added`, `scim.organization_member_linked`, `scim.user_created`, `scim.user_replaced`, `scim.user_patched`, `scim.user_deleted`, `scim.group_created`, `scim.group_replaced`, `scim.group_patched` and `scim.group_deleted`, each with the organization's id.

`IAuthHook` hears of a new account and of a changed one, never of a deletion. Membership changes fire the [organization events](organizations#organization-events). A change to `userName` or `externalId` alone fires none, and neither does a refused request.

## A change of address

A directory sends the same request when it renames one person and when it hands an account to somebody else. So once a SCIM `PUT` or `PATCH` gives an account another email address, nothing the account had before opens it until the new address is proven. This is so for a client-scoped token, and for an organization's directory where it [may write the address](#changing-people).

A change of letter case is not a change of address. An account moved back, while the new address is still unproven, to the address it was last proven for opens as before. Sessions that ended stay ended.

A client-scoped token's directory that sends one address in `userName` and another in `emails`, in separate `PATCH` requests, changes the account's address each time, and each change signs the person out.

### Until the address is proven

- The person is signed out. Refresh tokens, authorization codes, device codes and links already mailed stop working. `/connect/authorize`, device approval, giving consent, answering an approval request and changing second factors refuse an earlier session at once. Elsewhere it lasts until its next security stamp check (`Auth:SecurityStampRevalidationMinutes`, 30 by default), and until then it can still read the session and the application list (`GET /api/auth/session`, `GET /api/auth/apps`), read and change the profile, list and end consents and grants, list approval requests, look up and deny a device code, sign out and, with [server-side sessions](auth-api#sessions-self-service), list the account's sessions and end them, those opened since the change included, along with their refresh tokens.
- `/connect/userinfo` refuses an earlier access token with `401`, a token exchange refuses one as its `subject_token` with `invalid_grant`, and [introspection](auth-api#token-introspection-rfc-7662) answers `active: false`. As an `actor_token`, which is only checked to be a valid token of the calling client, an earlier token is accepted and changes nothing in the result. An API that checks access tokens by itself accepts one until it expires.
- Introspection answers `active: false` for every token of the account until the address is proven, one an administrator has minted since the change included.
- The proof brings nothing back. An access token or a refresh token from before it stays refused, and so does what is redeemed from a sign-in or a device approval that was under way when the address changed.
- The right password, or a passkey, is answered `403 address_changed`. A wrong password is answered as before.
- A company sign-in the account already has, where it does not prove the address, is returned with [`error=address_changed`](auth-api#sign-in-rule-refusals).
- Where a password reset is [no way in](#how-the-person-gets-back-in), a company sign-in says `address_changed_contact_admin` instead, and so does a passkey under a sign-in rule that leaves out password and still allows passkeys. A password there, and a passkey on a routed domain or under a rule that leaves passkeys out, are answered as for any account; under a rule that allows only a company sign-in that is `403 sign_in_method_not_allowed`. The login app shows the new code with no reset link.
- `EmailConfirmed` and `email_verified` do not say whether the address is proven. A change by a client-scoped token leaves them as they were. An organization's directory confirms the new address only where it is in the organization's verified domain and that claim has not [lapsed](organizations#re-checking-a-verified-domain).

### How the person gets back in

A company sign-in the account already has, and an administrator's confirmation, keep the account's sign-in methods and revoke its grants once more, keeping password links mailed to the new address.

**With a company sign-in the account already has.** One sign-in through it opens the account, which keeps its password, passkeys, second factors and company sign-ins. The provider has to send the new address, and must not say `email_verified: false`. The domain must not be routed to another connection. And the connection has to be one that could [adopt the account](self-service-sso#domains-an-organization-has-verified) by that address, or one trusted for it: it belongs to the organization that verified the domain, on a claim that has not lapsed, or it belongs to no organization and either lists the domain in `AllowedDomains` or no organization has verified it. Where the provider identifies people by their address, the old address stays on the account as a login after this too: [remove it](#what-an-administrator-can-do) before that address goes to somebody new.

At a connection with no organization and no `AllowedDomains`, on a domain no organization has verified, that proof is the provider's word alone, also where the provider does not say whether the address is verified. Where a provider lets people edit their own address, give the connection `AllowedDomains`, which refuses every other domain, or verify the domain, which stops a connection proving an address there unless it belongs to that organization or lists the domain. Neither stops a person choosing a colleague's address in a domain the connection is trusted for, so the provider has to be one where only an administrator can change the address.

**With a password reset.** [Forgot password](auth-api#forgot-password) mails a link to the new address, for an account with no password too. A reset is no way in where the new address's domain is routed to a connection, or a [sign-in rule](organizations#sign-in-rules) leaves out password: a password cannot sign in there, and nothing is mailed. The reset first removes the earlier password, second factors, passkeys and company sign-ins, so the person sets them up again.

**As somebody new.** A password reset, a first sign-in by a company login the account did not have, and an account [claimed by registering](user-upgrade) all count as somebody new: what the account had before is removed, and then it opens. Where a reset is no way in, the account cannot be claimed by registering either. A provider that identifies a person by their address (a SAML `emailAddress` NameID, or a `sub` that is the address) sends a new login after a change of address, so this is what its people get. Where the connection may not adopt the account, that sign-in is refused with `access_denied`.

A company sign-in does not get the person in where:

- the provider sends another address than the account's: still the old one, or an alias it always sends. Confirm the address as an administrator, before any password reset, which would remove the company sign-in too. On a routed domain the confirmation is then the only way back in. Confirming does not help where that company sign-in is not on the account: the person never used it, or it was removed by an administrator, a password reset or a resent invitation. If the connection creates accounts (`JitProvisioningEnabled`), their sign-in then makes a second, empty account. Later sign-ins with the same identifier open that second account too, also when they send the new address. If the connection creates no accounts, the sign-in is refused with `access_denied`. To make the sign-in open the first account, link it to that account (`POST /api/v1/profile/{userId}/identities`): see **Merge a second account** below.
- the connection's `AllowedDomains` does not list the new domain. The sign-in is refused with `access_denied` until it does, and confirming the address does not change that.
- the person also belongs to another organization, and the connection's organization has not verified the new domain or that claim has lapsed. Confirm the address, or let the person reset their password where a reset is a way in.
- the provider identifies the person by their address and the connection may not adopt the account. The new identifier is a new login, so confirming alone does not help, and after the confirmation an account without a password is mailed no reset either. Reset first, where a reset is a way in, or [link the new identifier](admin-api#link-external-identity) (`POST /api/v1/profile/{userId}/identities`).

### What an administrator can do

**Confirm the address**, where the account is still the same person's. Send `PUT /api/v1/profile` with `emailConfirmed: true` and the account's new address as `email`, also where the account already reads as confirmed. Without `email`, or with another address, the answer is `409 confirmed_email_required` and nothing changes, so a form that sends `emailConfirmed: true` back with every save does not confirm an address nobody looked at. `POST /api/v1/profile/confirm-email` does the same with the token of a verification mail.

Where the provider identifies people by their address, the old address stays on the account as a login. Before that address goes to somebody new, [remove the login](admin-api#unlink-external-identity) (`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`), or that person's company sign-in opens this account.

**[Resend the invitation](admin-api#resend-invite)** to start the account afresh: what it had is removed, and a link is mailed to the new address. Where a reset is [no way in](#how-the-person-gets-back-in), it is refused with `409 address_confirmation_required` and nothing is removed: the link would set a password that signs in nowhere. Confirm the address instead.

**Merge a second account**, where a company sign-in has made another one for the same person: [link the identifier](admin-api#link-external-identity) to the first account (`POST /api/v1/profile/{userId}/identities`, with the `provider` and `providerKey` that the second account lists in `externalLogins`), and confirm the first account's address where it is still waiting. The company sign-in then opens the first account, and the second can be [deleted](admin-api#delete-user).

A password set by an administrator does not prove the address. Nor does the person following the link an administrator sends with [`send-verification-email`](admin-api#send-verification-email), which goes only to an unconfirmed address.

### Before a company moves to a new domain

Set up the new domain on their connection first. Add it to `AllowedDomains`, where the connection has them, and for an organization [verify it](organizations#domain-verification). Then change the addresses in the directory. A connection that has `AllowedDomains` without the new domain refuses everybody at it.

### A new person needs a new entry

When an account is to go to somebody else, do not rename the directory entry. Add a new entry for the new person and remove the old one. A renamed entry can keep the identifier the provider signs in with (the OIDC `sub`, or a SAML persistent NameID). It is then taken for one person's new name: the new person's first company sign-in opens the account with the earlier person's password, passkeys and second factors still on it.

### What is stored

While the address is unproven, the account carries the custom attribute `authagonal:server_record_no_registration_can_write:address_moved_not_proven`. A host with its own `IUserStore` has to persist `CustomAttributes`. Where the account's other custom attributes leave no room for it, the change of address is refused with a SCIM `400 invalidValue` and nothing is written. A request that sets the person inactive is not refused for this: the address stays and the rest is applied. A client-scoped token's request is applied the same way where the person was inactive already and stays so.

## Known Limitations

- **Group size:** a group is capped at `Auth:MaxScimGroupMembers` (default 10,000), and the storage provider has a limit of its own, because a group is one stored item: 1 MiB on Azure Table Storage, which holds the default 10,000, and 400 KB on DynamoDB, about 10,500 members with 36 character ids. A group the provider cannot hold is refused with `400` `invalidValue` and left as it was.
- **No bulk operations:** users and groups must be provisioned individually.
- **No sorting:** user listings return storage order under cursor pagination; group listings are ordered by creation date.
- **No password management:** SCIM-provisioned users authenticate via SSO only.
- **Tombstone, not erasure:** `DELETE` deactivates and tombstones the resource (a later `GET` is a 404, per RFC 7644 §3.6) rather than permanently removing the local user record. For erasure, use the admin API.
- **Client ids:** do not begin a client id with `organization:`. Organizations' groups are stored under that prefix.
- **Concurrent creates:** two `POST`s at the same moment can give two members of an organization one `externalId`.
- **An `externalId` taken during a create:** a `POST` to `/scim/v2/Users` whose `externalId` another account takes while it is being written answers `500`, and leaves the account it created without the `externalId` index and not provisioned to apps. A repeated `POST` answers `409` for its `userName`.
- **A change refused twice over:** a `PUT` or `PATCH` that loses an `externalId` to another account, and cannot put its own account back, because it was written again meanwhile or because the address it had has since been taken, answers `500` with its change still applied, the `externalId` on the account included, while the index keeps naming the other account. Nothing that follows the write runs, so a change that deactivated the account leaves its grants in place until the request is sent again, which answers `200`, revokes them and runs the `IAuthHook`s. The index still names the other account.
