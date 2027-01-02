---
layout: default
title: Organizations
nav_order: 14
---

# Organizations

An organization is a customer inside your tenant. One deployment can serve many of them: each has its own identity, its own members, and its own `org_id` on the tokens your applications receive.

## Overview

Before organizations, a user record carried an `OrganizationId` string (written by TCC provisioning or by a SCIM token binding) and that string was emitted as the `org_id` claim. There was nowhere to say what the organization *was*, who belonged to it, or whether it could be authenticated as at all.

An `Organization` gives it a record: an immutable opaque id, an immutable tenant-unique slug, a display name, an enabled flag, a metadata bag, and a branding override. An `OrganizationMembership` records who belongs, and is what actually authorizes issuing a token for that organization.

**What this is for.** An ISV whose product is deployed per customer (one app instance, one database, resolved by hostname) registers one tenant and one organization per customer. Its application reads `org_id` off the access token and refuses anything that is not the instance it is serving. The routing decision the application used to make for itself is now made by the authorization server, and proven by a signed claim.

**The tenant is still the isolation boundary.** One signing key, one issuer, one user store. An organization partitions identity *within* that boundary; it does not create a second one. Two organizations in one tenant share a user directory, and a user may belong to several.

**Not supported yet:**

- **No organization picker.** A user who belongs to several organizations, on a request that names none, gets `account_selection_required`, an error the relying party can act on by retrying with a parameter. There is no hosted screen that asks them to choose.
- **No delegated organization administration.** There is no permission that lets a customer's own administrator manage their members.

## Creating an organization

Organizations are stored through `IOrganizationStore`. A durable implementation is required before any can be created. The built-in default is empty and read-only, and refuses writes with a message naming the missing registration. That is deliberate: organization records decide token issuance, and a process-local dictionary would keep minting tokens on every node that had not seen a revocation.

A custom organization store has to persist `Organization.SignInRules`, `Organization.Scim` and `Organization.DomainsCheckedAt` and, on each domain, `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`. A custom membership store has to persist a membership's `GroupRoles`, `NeverAdmitted` and the whole of its `Scim` link, `TurnedOff` and `RefusedUserName` among its fields. A custom SCIM token store has to persist `ScimToken.OrganizationScoped`: an organization-scoped token read back without it is refused with `401`. A custom SCIM group store has to set a new `ScimGroup.WriteId` on every write, and persist it and `ScimGroup.Unconfirmed`.

```csharp
await organizationStore.UpsertAsync(new Organization
{
    Id = "org_7f3a",              // opaque, immutable, emitted as org_id
    Slug = "international-sos",   // tenant-unique, immutable, emitted as org_slug
    DisplayName = "International SOS",
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Slug` must match `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$`: 1 to 64 characters of lowercase letters, digits and interior hyphens, with no leading or trailing hyphen. Lowercase because the `organization` parameter is lowercased before the slug lookup, so an uppercase slug would be a value no request could ever resolve.

`Slug` must be unique within the tenant, and **ids and slugs share one namespace**: a store rejects an upsert whose slug is already held by another organization, and equally one whose slug equals another organization's id, or whose id equals another's slug. Two records answering one value would make the `organization` parameter mean one organization while every stored id means another.

`Id` must match `^[A-Za-z0-9._~-]{1,200}$`: the same shape as the `organization` parameter, so every id can always be sent as one. An id outside that shape is an id no request can select, and a client restricted to one would refuse every request.

`Id` **should** also contain at least one character a slug may not: an uppercase letter, `.`, `_` or `~`. Ids and slugs share one lookup namespace, and an all-lowercase value is resolved slug-first, so an id that is itself slug-shaped is one that could later be refused at creation because someone took that slug, while an id carrying a non-slug character never can. The recommended shape for new ids is an `org_`-prefixed opaque value (`org_7f3a9c`): `_` is not slug-legal, so the prefix alone guarantees it. No convention is enforced, and the values already in the field are arbitrary: they come from a downstream app's TCC `/try` response (`TccProvisioningOrchestrator`) or an operator's SCIM token binding (`ScimToken.OrganizationId`, stamped on new users by `ScimUserEndpoints`).

Both `Id` and `Slug` are immutable in practice. Relying parties compare them against the instance they are serving and will hard-code them, so changing either is an outage with no error message. `DisplayName` is freely mutable and is what a screen renders.

## Granting membership

```csharp
await membershipStore.UpsertAsync(new OrganizationMembership
{
    OrganizationId = "org_7f3a",
    UserId = user.Id,
    Status = MembershipStatus.Active,
    JoinedAt = DateTimeOffset.UtcNow,
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Status` is `invited`, `active` or `suspended`. **Only `active` authorizes token issuance.** The account's own `OrganizationId` does not come from a membership, and an `invited` one takes nothing away from it: somebody invited whose account already names the organization still gets `org_id` (rule 5 under [Selecting an organization on an authorization request](#selecting-an-organization-on-an-authorization-request)). Suspending rather than deleting keeps the record of who invited whom. A fourth value, `removed`, is written only by an organization directory's [SCIM `DELETE`](scim#accounts-and-active), where deleting the row would not keep the person out. It is no membership: the members API and SCIM do not show it, and adding the person through either writes a fresh row over it. A host that reads `IOrganizationMembershipStore` itself sees these rows and has to skip them. An administrator's `DELETE` of a `removed` row through the members API answers `204` and lifts the directory's block: with automatic membership on, a qualifying person is a member again at their next token. No route lists these rows.

### Invitations

An `invited` row carries `InvitedByUserId`, `InvitedAt`, and any roles the invitee was offered. The admin API writes one when it invites someone into an organization ([Inviting people](#inviting-people)), and a host may write one itself. The library promotes the row to `active` (keeping roles, inviter and invitation time, and stamping `JoinedAt`) in three places:

- **Accepting the invitation.** Setting a password through the invitation link confirms the address, and the library's activation hook moves every `invited` membership of that user to `active` and writes `organization.member.joined`.
- **Signing in through an organization-scoped SAML or OIDC connection.** The organization's own IdP vouching for the person accepts the invitation (`FederatedOrganizationBinding`, 0.30.2). Without it an invitee who only ever signs in through SSO would be refused a token by the membership gate.
- **Automatic membership** (below), when the user qualifies. It stamps `JoinedAt` only at the person's own sign-in.

A [directory](scim#changing-people) moves a person's address only when they have no **open invitation**, of any organization. An invitation is open from the invite until the person accepts it, and it is ended by:

- the person following a mailed link (email confirmation, password reset or invitation): every open invitation of the account;
- a sign-in through the organization's own SAML or OIDC connection: that organization's;
- a sign-in of their own at which [automatic membership](#verified-domains-and-automatic-membership) takes them, or finds them already an active member: that organization's;
- an administrator adding the member as `active`, or setting them `active`: that organization's.

Nothing a directory does ends one (create, `active: true`, `PUT`, `PATCH`), and neither does removing the member (by a directory or an administrator) or adding them again. While it is open the membership is `invited`, or has `InvitedAt` and no `JoinedAt`. An administrator setting a member who had accepted back to `invited` opens a new one. `JoinedAt` is emptied for it. Changing a membership records nothing about the address, so whether sending the invitation again keeps their password, factors and external sign-ins turns on the record of acceptance at their address, described below. When a membership with an open invitation goes, the account records it in the attribute `authagonal:server_record_no_registration_can_write:never_accepted:{organizationId}`. Deleting the organization leaves its invitation open the same way, with one exception, for a membership row still there when the organization is deleted: where the account has an acceptance on record for its present address, or an organization's directory made the account and is still linked to it, no note is written, an earlier one of that organization is dropped, and that invitation is no longer open. Where no row is left, a note an earlier removal made stays. Some accounts are already in use: one with an acceptance on record for its present address, one that has signed in (a recorded sign-in or a linked external login), or one that an organization's directory made and is still linked to. For such an account, a note about an organization that has since been deleted no longer counts as an open invitation, so it does not stop a directory from moving the address. For any other account it still counts. Where the account has no room left for that note and no removed membership is kept, the record goes with the membership. An account notes at most 20 organizations: where it already notes open invitations of 20 others, the one noted longest ago is dropped to make room for the new one.

A `suspended` or `removed` row keeps its status through all of these: accepting stamps `JoinedAt` on it and changes nothing else.

### Verified domains and automatic membership

`Organization.Domains` holds the email domains the organization has claimed, each an `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }`, plus the dates the [re-check](#re-checking-a-verified-domain) keeps (`LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`). When the re-check last looked up the healthy claims is one date for the whole organization, `Organization.DomainsCheckedAt`. `Domain` is stored lowercase, trimmed, with no trailing dot. The admin API stores the claim, proves control with a DNS TXT record carrying `VerificationToken`, and stamps `VerifiedAt` ([Domain verification](#domain-verification)). The record has to stay published: it is [re-checked](#re-checking-a-verified-domain). A host with its own proof can record the domain as verified with `"verified": true`, which stamps `VerifiedAt` with no DNS check and keeps no `VerificationToken`, so no record is looked for; one that stamps `VerifiedAt` itself leaves `VerificationToken` empty for the same reason.

`Organization.AllowAutoMembership` (off by default) lets a user join without an invitation. When the organization is **explicitly** selected (a carried refresh grant, the `organization` parameter, an organization-scoped connection, or a client restricted to exactly that organization) and the user has no active membership, they are made a member if **all** of these hold:

- the organization is enabled and `AllowAutoMembership` is on,
- `AuthUser.EmailConfirmed` is true,
- the part of the email after the last `@`, lowercased, **exactly** equals a domain with `VerifiedAt` set and no `LapsedAt`. A verified `acme.com` does not admit `user@eu.acme.com`.

`EmailConfirmed` counts however the address was confirmed and whenever: an account confirmed earlier, including by a sign-in through another connection before the organization verified the domain, qualifies.

A missing row is created `active` with no roles; an `invited` row is promoted; a `suspended` or `removed` row is never touched. It applies at authorize and on every refresh, so while the flag is on, deleting a qualifying member's row does not keep them out (they rejoin at their next token); suspend them instead. An organization inherited only from `AuthUser.OrganizationId` never auto-joins. Each auto-join is logged at Information.

At the person's own sign-in (authorize, or a device they approve) this accepts their [invitation](#invitations) to the organization, also where the row is already `active`. A refresh and a token an administrator asks for sign nobody in: an `invited` row is still promoted, with no `JoinedAt`, and the invitation stays open until they sign in.

### Membership from a SCIM token

A SCIM token minted with `organizationId` stamps that value as `org_id` on every user it creates. `POST /api/v1/scim/tokens` refuses an `organizationId` that names no organization with `400 unknown_organization` (a malformed one with `400 invalid_request`), the same refusal an SSO connection gets, so a token minted through the admin API never carries a tag no organization lists. When the id names an organization, the create also writes an `active` membership with no roles and audits `scim.organization_member_added`. A token that already carries an id naming nothing stays a bare tag. Creation only: a later sync does not re-tag or add members. See [SCIM](scim#tagging-a-connectors-users-with-an-organization).

Such a token is not confined to the organization. An [organization-scoped](scim#organization-scoped-scim) credential is, and provisions its members and groups.

### Listing and deleting

`IOrganizationStore.ListPageAsync(cursor, limit)` and `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor, limit)` return a page (`Items` and an opaque `NextCursor`, null on the last page). `limit` is clamped to 1..200 and a malformed cursor throws `ArgumentException`. The cursor is keyset-based, so a row added or removed between reads never shifts or repeats a page. Both have default implementations over the unpaged listings, so a custom store keeps compiling; the Azure Table stores override them with a server-side range query.

Deleting a user through the admin `DELETE /api/v1/profile/{userId}`, a client-scoped token's SCIM `DELETE /scim/v2/Users/{id}` or the SCIM reclaim path also deletes every membership they hold (`AccountArtefactPurge.PurgeAsync` with an `IOrganizationMembershipStore`; the three-store overload purges none). A host with its own delete path must pass the membership store too, or organizations keep listing the deleted member.

## Administering organizations over HTTP

The admin API (`AdminApi:Enabled`, the admin scope) manages organizations, memberships, domains and invitations. The [Admin API](admin-api#organizations) page gives every request, success status and error code; in short:

| Routes | Purpose |
|---|---|
| `GET /api/v1/organizations`, `POST /api/v1/organizations` | List (paged) and create |
| `GET /api/v1/organizations/{idOrSlug}`, `PUT /api/v1/organizations/{id}`, `DELETE /api/v1/organizations/{id}` | Read, update, delete (the members, the organization's SCIM groups and its organization-scoped SCIM tokens go with it) |
| `GET /api/v1/organizations/{id}/members`, `POST /api/v1/organizations/{id}/members`, `PUT /api/v1/organizations/{id}/members/{userId}`, `DELETE /api/v1/organizations/{id}/members/{userId}` | List, add, change status and roles, remove |
| `POST /api/v1/organizations/{id}/domains`, `POST /api/v1/organizations/{id}/domains/{domain}/verify`, `DELETE /api/v1/organizations/{id}/domains/{domain}` | Claim, prove and release an email domain |
| `GET /api/v1/organizations/{id}/events` | The organization's recorded [events](#organization-events), newest first (404 unless events are on) |
| `GET /api/v1/organizations/{id}/sign-in-rules`, `PUT /api/v1/organizations/{id}/sign-in-rules`, `DELETE /api/v1/organizations/{id}/sign-in-rules` | Read, set and clear the organization's sign-in rules |
| `GET /api/v1/organizations/{id}/scim`, `PUT /api/v1/organizations/{id}/scim`, `DELETE /api/v1/organizations/{id}/scim` | Read, set and clear the organization's [SCIM settings](admin-api#scim-settings) |
| `POST /api/v1/organizations/backfill` | Turn legacy `OrganizationId` values into organizations |
| `GET /api/v1/profile/{userId}/organizations` | The organizations one user belongs to |
| `POST /api/v1/profile/invite`, `POST /api/v1/profile/{userId}/resend-invite` | Invite someone by email, send the invitation again |

With the library's SQL, DynamoDB and Azure Table stores, an update that overlaps the organization's delete answers `404 organization_not_found`: it does not write the organization back.

An organization deleted while somebody is being added to it keeps nobody. The members API, an invitation, a SCIM create, automatic membership, the organization's own SSO connection and the backfill each read the organization again once the row is written, and take the row back where it has gone. The members API and an invitation then answer `404 organization_not_found`, and the invitation removes the account it made. An organization's directory answers `404`. Where automatic membership was joining somebody, the request is answered as for an organization that does not exist. A client-scoped token's SCIM create still creates the account, without the organization. The backfill does not count the membership. A sign-in through the organization's own connection completes, but the session stays bound to that organization: authorization refuses it with `access_denied`, as for any session whose connection's organization is gone. The same holds for a connection still naming an organization deleted earlier, which leaves no membership behind either.

A failure answers `{ "error": "<code>", "error_description": "..." }` with `400` (invalid input), `404` (not found), `409` (conflict) or `502` (`invite_email_failed`). An organization is one stored item, domains, metadata and branding included, so one larger than the storage provider holds (on Azure Tables, 64 KiB in one property or 1 MiB in all; on DynamoDB, 400 KB) is `400 organization_too_large`.

## Domain verification

`POST /api/v1/organizations/{id}/domains` with `{ "domain": "acme.com" }` claims the domain, unverified, and answers `201` with the record to publish: `recordName` (`_authagonal-org.acme.com`) and `recordValue` (`authagonal-org-verify=<token>`). The token is 256 random bits, one per claim. Publish a TXT record at that name with exactly that value, then call `POST /api/v1/organizations/{id}/domains/acme.com/verify`.

A match stamps `VerifiedAt` and writes `organization.domain_verified`. A miss is `409 verification_failed`, never a `200` with `verified: false`, and its description spells out the record name and value to publish and what was found there. Verifying a verified domain returns it unchanged, unless it has lapsed: then the record is looked up again, and a match lifts the lapse and writes `organization.domain_recovered`. One domain belongs to at most one organization, verified or not (`domain_taken`). Removing a domain stops future auto-joins and evicts nobody.

The DNS read goes through `ITxtResolver` (`Authagonal.Core.Services`): `ResolveTxtAsync(name, ct)` returns the TXT values published at a name, an empty list when the name's servers answer that there are none, and throws when the lookup fails (reported as `verification_failed`; the exception's own text is never returned). The default reads real DNS through DnsClient and joins the character-strings of a record into one value. It is registered with `TryAdd`, so a resolver you register before `AddAuthagonal()` (an internal one, DNS-over-HTTPS) wins. A resolver of your own must not keep a cache of its own: every call has to ask DNS, or a record that has been removed goes on being found.

### Re-checking a verified domain

A domain can change hands, so the proof is not kept for good. About once a day the server looks up the record of every verified domain again. A domain is healthy while it is neither missed nor lapsed. The healthy domains of an organization that carry no `lastConfirmedAt` of their own (see below) are looked up together: when one of them is due, all of them are looked up in the same run. A healthy domain that carries one is due by that date and makes no other due. A missing or lapsed domain is due by its own last miss. A lookup ends in one of three ways:

- **Found**: the record is there with the claim's token. Nothing is written to a healthy domain without a date of its own: once the organization's lookups are done, one write sets its `DomainsCheckedAt` to the time they started, so a day of healthy checks is one write to the organization however many domains it has. A healthy domain whose check did not complete (a failed lookup that was not counted, or a store that failed) does not hold that write back: the write gives it a `LastConfirmedAt` of its own, the date it showed before, and it is looked up again by itself once due by that date, which as a rule is the next run. Where the organization's row has no room for those dates, `DomainsCheckedAt` is written without them, and such a domain then reads as confirmed at the run's time. Where more than ten checks of an organization did not complete, the resolver or the store is failing: nothing is written, and the next run looks all of them up again. Nothing is written either where no record was found, with one exception: where every check completed and a miss found no room on the organization's row, `DomainsCheckedAt` is still written, so that those of them with no `lastConfirmedAt` of their own are not looked up again at every sweep. Where every healthy domain carries a date of its own, this write is not made. A domain that had been missed or had lapsed has its misses cleared and gets a `LastConfirmedAt`, which goes at the next write of `DomainsCheckedAt` whose run finds its record. A run that looks up only domains with a date of their own, in an organization that also has healthy domains without one, leaves `DomainsCheckedAt` as it is and dates the ones it found.
- **Missed**: DNS answers that the name does not exist, that it has no TXT record, or none of its records holds the token. A failed lookup can count as a miss too (see below). `FirstMissedAt` is set on the first miss, which also keeps on the claim, as `LastConfirmedAt`, when the record was last found (where the organization's row has room for it), and `MissedChecks` counts the misses. The domain **lapses** (`LapsedAt`) once the record has been missing for the whole grace period, 7 days by default, and at least three checks have missed it. The grace period is measured from `FirstMissedAt` to a later check that misses the record too, and only across checks no further apart than the grace period, or twice `IntervalHours` where that is longer: where the last miss is longer ago than that, `FirstMissedAt` and `MissedChecks` begin again. So where checks of a domain come further apart than both, because a run takes too few of them for the number of domains, nothing lapses: raise `Organizations:DomainRecheck:MaxLookupsPerRun`, or the grace period. With the sweep at its default and enough lookups a run, a domain whose record stays missing lapses within the grace period plus about two intervals, and a sweep for each check, of the first miss; three checks have to miss it however short the grace period is. With `GraceDays` `0` three misses lapse the domain however far apart they are.
- **Failed**: a timeout, `SERVFAIL`, `REFUSED`, no resolver, a referral, or anything else that says nothing about the name. The server then looks up a control name, `Organizations:DomainRecheck:ControlName` (`example.com` by default), which no claimant controls. If the control name is answered, the server's DNS works and only this domain's name fails: the check counts as a miss, with the same grace period and audit rows. If the control lookup fails too, nothing changes and the domain stays due, so a later run checks it again. There is no time limit on this: while the control name cannot be answered, a failed lookup is never counted and no domain lapses through one, however long it lasts, and each run logs a warning for every such domain. So a server that cannot make DNS queries never lapses a domain, and the holder of a domain cannot keep an old proof alive by breaking the lookup. That last point holds only where the resolver stops serving an expired record at some time: one configured to serve expired records without a limit goes on answering with the old record when the lookup breaks, and the record is then found.

A lapsed domain no longer lets anyone join automatically by their address, and the organization's directory adds nobody new whose `userName` is in it, or at one of its subdomains (a subdomain verified in its own right is judged by its own claim). A `POST` does not put that rule to the `emails` address: an account it creates with an address in a lapsed domain, or outside the organization's verified domains, has that address unconfirmed unless a provisioning app answers `emailVerified`. A `PUT` or `PATCH` with `active: true`, for somebody who is not already an active or suspended member, does ask it of the account's present address as well (see [SCIM](scim#organization-scoped-scim)). The organization's own OIDC and SAML connections, whether the sign-in rules pin them to a tenant or hosted domain or not, go on adding members as before. The organization keeps what it has: it still holds the domain, so no other organization can claim it, `VerifiedAt` stays, and the lapse by itself removes nothing from existing members: their sessions and memberships stand (the next two paragraphs say what a later change of address or sign-in can still meet). Publishing the record again lifts the lapse at the next check, or at once with `POST /api/v1/organizations/{id}/domains/{domain}/verify`. The organization's SCIM token refuses to add, by a `POST` or by `active: true`, a user whose `userName` is in the domain and who is not already an active or suspended member, does not take an account from elsewhere in by an address in it, and does not confirm such an address. A member the directory has not named yet is linked to it. [Sign-in rules](#sign-in-rules) on the domain still apply.

A directory that moves a member to another address in the lapsed domain (a new email, or a new `userName` where the old one was the email) leaves that address unconfirmed, because nothing vouches for it, even where the old address was confirmed. As after any directory's [change of address](scim#a-change-of-address), nothing the account had opens it until the new address is proven: password sign-in answers `403 address_changed`. A company sign-in the account already has can prove it, and the address stays unconfirmed. Where the server requires a confirmed address to sign in, as it does by default, password sign-in then answers `403 email_not_confirmed` until the address is confirmed, which a password reset link mailed to it does. A first sign-in by a login the account did not have treats it as one that never confirmed its email: its sign-in methods [start afresh](self-service-sso#adopting-an-account-that-never-confirmed-its-email).

The organization's own SSO connection no longer adopts [an account that belongs to another organization](self-service-sso#an-account-that-belongs-to-another-organization) on the strength of a lapsed domain. So a member of two organizations whose OIDC subject or SAML NameID changes is refused by this organization's connection while the domain is lapsed and let in while it is verified. That reaches the organization's own members too: an active member who also belongs to another organization and has not signed in through the connection before is refused with `access_denied`. Where a [sign-in rule](#sign-in-rules) on the domain allows only that connection, password sign-in and password reset are refused as well, so they cannot sign in until the record is found again, or an administrator links the account ([`POST /api/v1/profile/{userId}/identities`](admin-api)). Such a member whose address its directory has changed is refused with a login the account already has too, until the address is [proven](scim#a-change-of-address) another way. A `PUT` or `PATCH` from its directory that turns on somebody whose create was never finished is refused like a create, `400 invalidValue`.

**Known limit.** In the DynamoDB and Azure Table stores an organization is one item with a size limit. One stored so close to it that not even the smallest form of a miss fits (see below) records no miss and does not lapse: each run that looks such a domain up logs a warning that there is no room. Make the organization smaller, and a later run records it.

The token is public while the record is published, which is a limit of any DNS proof. A later holder of the domain who recorded it can publish it again: the record is then found, which also lifts a lapse. Removing the domain from the organization ends the claim for good, because claiming it again makes a new token. A recursive resolver may also keep answering from its cache until the record's TTL ends, so a removed record can still be found for that long. A resolver configured to serve expired records answers past the TTL too, and with no limit on that an old record can go on being found for good: the resolver the server uses has to limit it.

The first miss and the lapse are each logged as a warning and audited (`organization.domain_missed`, `organization.domain_lapsed`), and `organization.domain_recovered` is written when the record is found again. The admin API returns the domain's `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`, `missedChecks` and `lapsedAt`, and the organization's `domainsCheckedAt`. `lastConfirmedAt` is when the record was last found. A date the claim carries itself says it, whatever `domainsCheckedAt` says; a healthy domain that carries none shows the organization's `domainsCheckedAt`, or its `verifiedAt` where that is later. A claim an administrator made with `"verified": true` has no verification token, is never looked up, and shows `null`. `verified` stays `true` on a lapsed domain. Each check that could not be completed is logged as a warning, with the domain's organization and when it was last confirmed. A record that is found takes no room on the organization's row, but recording a miss does. A miss or a lapse that does not fit is tried once more in its smallest form: a miss without `lastConfirmedAt`, and a lapse as `lapsedAt` and `lastMissedAt` only, without `firstMissedAt`, `missedChecks` and `lastConfirmedAt`. That lapse takes less than the miss recorded before it, so a domain whose miss was recorded has room to lapse. Where not even the smallest form of a miss fits, it is not recorded, and the domain does not lapse until there is room. Its `lastConfirmedAt` stays at its own date where the claim carries one; where it carries none, it goes on reading as confirmed at the organization's `domainsCheckedAt` although its record was not found. Each run warns, by name, about up to ten domains of an organization whose miss it could not record, and then says how many more there are. Where there is no room even for `DomainsCheckedAt`, a warning says so and the domains are looked up again on every run. Remove domains that are no longer needed. An administrator's edit saves the organization as it read it, so one made while a check or a `verify` was being recorded can undo what was just recorded: the next check records a check's result again. A first `verify` that an edit undid leaves the claim unverified, and no check looks at an unverified claim: call `verify` again.

Only a claim that has both `VerifiedAt` and a `VerificationToken` is re-checked. A host that stamped `VerifiedAt` itself on a claim that has a token is re-checked like any other: clear the token, or switch the re-check off. In the SQL, DynamoDB and Azure Table stores, an organization row that cannot be read is skipped and logged, and its domains are not re-checked until it is repaired.

**After upgrading.** The re-check is on by default. A claim verified by an earlier version counts as last confirmed on its `VerifiedAt`, so it is looked up soon after the first start. If its TXT record has since been deleted, the domain stops admitting new members automatically about a week later. To restore it, publish the record again (the admin API gives the domain's `recordName` and `recordValue`). To switch the re-check off, set `Organizations:DomainRecheck:Enabled` to `false`; a domain that has already lapsed stays lapsed until it is verified again. The other settings are in [Configuration](configuration#verified-domain-re-check).

**Who runs it.** `AddAuthagonal` runs the re-check as a hosted service on the cluster leader. A host built on `AddAuthagonalCore`, such as a multi-tenant one, does not get the service: call `OrganizationOperations.RevalidateDomainsAsync(options, cursor, ct)` on one node, in each tenant's scope, passing that tenant's `NextCursor` back on its next call.

If the server's resolver answers that a name does not exist when it merely does not serve it (split-horizon or filtering DNS), that counts as a miss: register your own `ITxtResolver`, or switch the re-check off. The control name must be one that fails whenever the server cannot reach the DNS its claimed domains live in. Change `Organizations:DomainRecheck:ControlName` only when the server's resolver answers for the claimed domains and not for `example.com`. A name that only an internal resolver serves would be answered while every public domain fails, and those domains would lapse.

During a rolling upgrade, an older node that saves an organization drops the new fields. The grace period then starts again, and a lapsed domain admits members until it lapses again. Older nodes ignore a lapse.

**Verified without a DNS proof.** A host that already holds its own proof of a domain, or is carrying verified domains in from another system, skips the TXT record: `POST /api/v1/organizations/{id}/domains` with `{ "domain": "acme.com", "verified": true }` records the claim as verified at once, on a new claim and on an existing unverified one, and stamps `VerifiedAt`. Another organization's domain is still `409 domain_taken`, and without the flag a claim stays unverified. The audit row is `organization.domain_added` (a new claim) or `organization.domain_verified` (an existing one), its detail ending `proof=none`. The claim keeps no verification token, so there is no record to publish and the re-check leaves it alone. A claim that is already verified keeps its token and is still re-checked, and `"verified": true` does not lift a lapse. On a claim with no token, `recordValue` is an empty string; `verify` on such a claim that is unverified or lapsed first gives it a token, and answers `409 verification_failed` with the record to publish.

### What a verified domain means for single sign-on

A verified domain is held by its organization. An SSO connection that belongs to **another** organization
cannot adopt an account at that domain or create one. A tenant-level connection that lists the domain in
`AllowedDomains` adopts an existing account and creates a confirmed one. A tenant-level connection with no
`AllowedDomains` does not adopt an account there, and creates an unknown user with the email unconfirmed. An
account already linked to an upstream subject is not judged again, unless a directory's
[change of address](scim#a-change-of-address) is unproven. The full rule is in
[Domains an organization has verified](self-service-sso#domains-an-organization-has-verified).

A domain that no organization has verified is not protected: claiming it without verifying it changes nothing
about which connections may speak for it. An organization's own connection still does not adopt
[an account that belongs to another organization](self-service-sso#an-account-that-belongs-to-another-organization) there.

## Backfill

Before organizations, `AuthUser.OrganizationId` was free text. `POST /api/v1/organizations/backfill` groups users by that exact string and creates one organization per distinct value, with an `active` membership (no roles) for each user. The slug is the value lowercased with every run of other characters collapsed to a hyphen (`-2`, `-3` and so on on a collision), the display name is the value itself, and the organization is stamped with the `legacyOrganizationId` metadata key. The body is `{ "dryRun": true }`; **a dry run is the default**, also with no body at all, and writes nothing.

Running it again is idempotent: an organization already stamped for a value is reused, even after a rename, and a user who already has a membership is counted in `usersSkipped`. The response carries `dryRun`, `organizationsCreated`, `membershipsCreated`, `usersSkipped`, `organizations` (the first 50, each `legacyValue`, `slug` and `users`) and `truncated`. One run scans at most 50,000 users; `truncated: true` means run it again. A real run writes `organization.backfill`.

## Inviting people

`POST /api/v1/profile/invite` takes `email` (required), `firstName`, `lastName`, `locale`, `organizationId` and `organizationRoles`. It creates the account at once, unconfirmed and with no usable password, and emails a link; the answer is `200` with `{ "userId", "email" }`. With `organizationId` it also writes an `invited` membership carrying the roles, `InvitedByUserId` (the calling administrator) and `InvitedAt`, and the email names the organization and wears its branding ([Branding](branding#organisation-branding-in-invitation-emails)). Everything about the organization is checked before the account exists, so a refused invite leaves no stray user. Only new accounts can be invited: an existing address is `409 user_already_exists`, and an existing user joins through `POST /api/v1/organizations/{id}/members`.

The link carries a single-use `password_reset` grant that lives seven days and is redeemed by the existing `POST /api/auth/reset-password`; there is no second redeem endpoint. Setting the password confirms the address and fires `IAuthHook.OnEmailConfirmedAsync`, and the library's own activation hook then moves every `invited` membership of the user to `active` (roles, inviter and invitation time kept, `JoinedAt` stamped) and writes `organization.member.joined`, with the new member as the actor. A `suspended` or `active` row is left alone, a store failure is logged and never fails the confirmation, and the hook is idempotent. It runs wherever the library fires `OnEmailConfirmedAsync`, whatever hooks your host registers.

`POST /api/v1/profile/{userId}/resend-invite` mints a fresh link and sends it: `404 user_not_found`, `400 already_accepted` once the address is confirmed (use a password reset instead, which is mailed only to an account that has a password), and `502 invite_email_failed` when the send throws. An account whose [address a directory changed](scim#a-change-of-address) counts as neither confirmed nor accepted until the new address is proven: the link is sent, and what the account had is removed first. Where no password can sign in at the new address because its domain is routed to a connection, the answer is `409 address_confirmation_required` instead, and nothing is removed: [confirm the address](scim#what-an-administrator-can-do). Every account that is not yet confirmed gets the same answer where a [sign-in rule](#sign-in-rules) on its address's domain leaves out password, since the link sets a password and that is refused there: nothing is removed and nothing is mailed. The first invite is more forgiving: a failed send is logged and the user and link exist, because the invite can be resent. A resent invite names the organization when the user holds exactly one `invited` membership. **Check this before sending again to an address that was never confirmed:** unless an acceptance is recorded on the account for the address it has now, sending again first removes its password, external sign-ins, second factors, sessions, and grants other than the password and invitation links already mailed, and the person sets them up again through the new link. An acceptance is recorded for one address, as a digest of it, and counts only while the account has that address: an account moved to another address has to accept again, and one moved back is recognised again only if nothing was recorded for another address in between, as an account holds one such record. It is recorded when a mailed confirmation or password link is followed (accepting an invitation follows one), when an administrator confirms the address (`POST /api/v1/profile/confirm-email`, or `emailConfirmed: true` on `PUT /api/v1/profile`), at a sign-in through a connection trusted for the address the account has (where the sign-in asserts that address, the provider does not say `email_verified: false` and the domain is not routed to another connection), and when a confirmed address is taken away: by `emailConfirmed: false`, a directory's rename, or an import or migration. Adding somebody to an organization, or setting a membership active, says nothing of the address and records nothing. A resend that finds such a record made while it runs, or the address confirmed, answers `already_accepted` and mails nothing. Somebody who accepts after the resend's last write to the account keeps what they accepted with, and the mail still goes out. A removal it had already begun is finished: a password set by following a mailed link is kept, while a sign-in that records its acceptance after the password was cleared and before the external sign-ins were removed is left with neither, and sending the invitation again then mails a link and removes nothing. No earlier release wrote this record, so an account from an earlier release that is still unconfirmed has none: a resend starts it afresh, and the person accepts again from the mail. That includes somebody invited on v0.32.0 who accepted only by signing in through their organization's OIDC or SAML connection, never following the mailed link, unless a sign-in since the upgrade has recorded their address as described above (signing in records nothing where the connection is not trusted for it, or the provider asserts another address); an account that accepted by the link and whose address an administrator later set unconfirmed; and an account that was imported or created by an administrator and never confirmed, even one in daily use. To keep what such an account has, do not resend first: have an administrator mark the address confirmed with `emailConfirmed: true` on `PUT /api/v1/profile`. Where a directory has changed the address, the same request must also send the new address as `email`. A resend then answers `already_accepted` and removes nothing. Where the account has a password and no [sign-in rule](#sign-in-rules) on the address's domain forbids one, the person can use the password reset instead, whose link records the acceptance (on an account whose changed address is unproven, a reset removes what the account has); otherwise nothing is mailed. An invitation link already mailed stays usable while the account has the address it was sent to.

The email goes through `IEmailService.SendUserInviteEmailAsync(toEmail, tenantName, acceptUrl, locale, ct, organization)`, a default interface member whose body sends the password-reset email with the accept link, so a host with its own `IEmailService` still delivers a link that works; override it to send an invitation of your own. The built-in sender writes the invitation in the inviting administrator's language when the library ships it (the first `Accept-Language` it recognises, else the request's `locale`), else the invitee's, else English.

Where the link points is `IInviteLinkBuilder` (`Authagonal.Core.Services`): `Task<string> BuildAcceptUrlAsync(string token, Organization? organization, CancellationToken ct = default)`. The default returns `{issuer}/accept-invite?p=<token>`, with `&organization=<slug>` for an organization invite, both escaped. Register your own before `AddAuthagonal()` (it is added with `TryAdd`) to serve the page elsewhere, such as an organization's own domain; invite and resend build every link through it.

## The accept-invite page

The login app serves `/accept-invite` at the host root, outside the `/login` basename, and the standalone server's SPA fallback serves it. It reads the token from `p`, asks for a new password twice, checks it against the password policy and posts it to `/api/auth/reset-password`. When the link carries `organization`, the page names that organization: by its display name when the host's boot data (`getOrganization()`) carries the same organization, otherwise by the slug from the link, which is what the standalone server shows. A link with no token shows an invalid-or-expired message and no form; a token that is unknown or expired shows the same message when the password is submitted. A password the server refuses (`weak_password`) shows the server's message. The copy is in all eleven locales. A host built on the npm package imports `AcceptInvite` from `@authagonal/login` and mounts it at `/accept-invite`.

## Calling the services from code

The endpoints are thin: `OrganizationOperations` and `UserInviteOperations` (`Authagonal.Server.Services`, registered scoped with `TryAdd`) own every rule, error code and audit row, so a host surface of its own (a portal route, a tool) can call them and write the same rows. `OrganizationOperations` has `ListPageAsync`, `GetAsync`, `CreateAsync`, `UpdateAsync`, `DeleteAsync`, `ListMembersPageAsync`, `AddMemberAsync`, `UpdateMemberAsync`, `RemoveMemberAsync`, `AddDomainAsync`, `VerifyDomainAsync`, `RemoveDomainAsync`, `ListUserOrganizationsAsync` and `BackfillAsync`; `UserInviteOperations` has `InviteAsync` and `ResendInviteAsync`. `OrganizationScimOperations` has `GetSettingsAsync`, `SetSettingsAsync` and `ClearSettingsAsync`. They take the audit actor as a string and no HTTP type, and who may call them (who may invite into an organization, how often an invite may be resent) is the host's policy.

Each returns `OperationResult<T>`: `Outcome` (`Ok`, `Invalid`, `NotFound`, `Conflict` or `Failed`), `Value`, `Error` (the code), `Message`, `Fields` and `Succeeded`. The admin API maps the outcomes to `400`, `404`, `409` and `502`. A list returns `ResultPage<T>` (`Items` and `NextCursor`). `ListUserOrganizationsAsync` and `BackfillAsync` return their value directly.

## Sign-in rules

An organization can say which sign-in methods its people may use. The rule is `Organization.SignInRules`, set over HTTP ([Admin API](admin-api#sign-in-rules)) and stored with the organization on every store. Null is no rule: every method the host offers is allowed, exactly as before the property existed, and a row written before it reads back as null. A host that sets no rule and lists no `registrationDomains` sees no answer change anywhere.

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

- `methods` lists what is allowed: `password`, `passkey`, or the id of an OIDC or SAML connection, a tenant-level one or one of the organization's own. The host's Microsoft, Google and Apple sign-ins are OIDC connections, so they are named by whatever ids the host gave them (`entra` and `google` above are only illustrations). At least one is required.
- `tenantPins` maps an OIDC connection in `methods` to the Entra tenant ids it admits: a sign-in through that connection passes only when the id_token's `tid` is one of them, compared ignoring case. Tenants are given in the rule and never looked up.
- `hostedDomainPins` lists OIDC connections in `methods` that admit only an id_token whose `hd` is one of the organization's verified domains. A consumer Google account carries no `hd` and is refused.

A pin reads a claim of an id_token, so only an OIDC connection can carry one: a pin on a SAML connection is `400 invalid_pin`. Moving a connection to another organization takes it out of the first one's rule in effect, and sign-ins through it for that organization's addresses are refused, so put a new rule in place first.

### Which rule holds an address

An address is held by the rule of the organization whose **verified** domain is the longest match for the address's domain, walking up its labels: `p@eng.acme.com` is held by a verified `eng.acme.com` before a verified `acme.com`. Only an organization that has a rule takes part, an unverified domain holds nobody, and a rule holds whether or not the organization is enabled. An address under no rule is unrestricted.

Each process keeps a snapshot of the organizations' rules and verified domains and rebuilds it once it is older than `Cache:SignInRulesCacheSeconds` (default `30`, see [Configuration](configuration)), so a sign-in reads no organization store between rebuilds. A write this process makes to an organization drops the snapshot at once; a change another instance makes shows within that time. A rebuild that fails fails the sign-in that needed it, rather than judging it against no rule.

### What a refusal says

A method the rule does not allow is refused with the code `sign_in_method_not_allowed` and an `error_description` that names the allowed methods by display name: "Your organization requires you to sign in with Acme Entra, a passkey or your email and password." Connections come first, then the passkey, then password. A connection the rule allows, whose token is not from the pinned tenant or hosted domain (or carries no `tid` or `hd` at all), is refused with `sign_in_account_not_managed` and "Your organization requires you to sign in with your organization's Acme Entra account." The answers carry `allowedMethods`, and the login app shows its own translation of the code. See [Auth API](auth-api#sign-in-rule-refusals).

### Where a rule is enforced

| Way in | Counts as | A refusal is |
|---|---|---|
| `POST /api/auth/login` | `password` | `403`, after the `sso_required` check and before the password is checked, so a wrong password gets the same answer as a right one |
| `POST /api/auth/mfa/passwordless/complete` | `passkey` | `403`, after the `sso_required` check |
| The OIDC callback | the connection, with its `tid` and `hd` pins | a redirect carrying the error, which reaches the login app as `?error=<code>` (the application itself after `idp_hint`, or when the sign-in was routed to an organization's connection), before any just-in-time user is created |
| The SAML ACS | the connection | the same redirect, before any user is created |
| `POST /api/auth/register` | `password` | `409 sso_required` toward the connection when exactly one external method is allowed, otherwise `403` |
| `POST /api/auth/forgot-password`, `POST /api/auth/reset-password` | `password` | `403`, and no mail is sent |

The rule is found by the stored user's address when there is one, otherwise by the address the sign-in carries, and a refusal leaves nothing behind: no user, no session. Reset password is held when the token is redeemed, so a reset link or an invitation sent before the rule existed is refused after it, with the password unchanged and the token not spent. Accepting an invitation goes through reset password, so an invitee is held there too.

A rule holds for an account whose [changed address](scim#a-change-of-address) is unproven too. Where it leaves out password, no reset link is mailed and a refused company or passkey sign-in says `address_changed_contact_admin`: a company sign-in proves the address, or an administrator confirms it.

### A session is checked again

A session remembers how it signed in: its cookie carries a `sign_in_method` claim (`password`, `passkey`, a connection id, or `urn:authagonal:admin-token` on a token an administrator minted; a connection whose id is `password` or `passkey` carries `urn:authagonal:connection:password` or `...:passkey` instead, which no rule's list names, so a rule refuses it and it is never counted as the built-in method), which is never put on any token. The MFA step that finishes a sign-in keeps the method it finishes, so a password sign-in completed by TOTP stays `password`. A cookie from before the claim counts as the connection of its `upstream_connection_id` when it has one, and as `password` otherwise.

- **At `/connect/authorize`**, a cookie session whose method the rule no longer allows, or whose federated `tid` or `hd` no longer passes a pin, is signed out and treated as not signed in: `login_required` under `prompt=none`, otherwise the login app, with the user's address as `login_hint` when the request gave none. A session whose method still passes is untouched. A host that serves authorize from `Authagonal.Protocol` gets the same answer from `UserStoreOidcSubjectResolver.ResolveAsync`, which rejects with `OidcRejection.LoginRequired`.
- **On refresh**, `ResolveRefreshAsync` rejects with `OidcRejection.AccessDenied`, which refuses that refresh (`400 invalid_grant`) without revoking the grant, so the session returns when the rule allows the session's method again. The method rides on the grant as `OidcSubject.SignInMethod`, and the federated `tid` and `hd` the pins read ride beside it as `OidcSubject.SignInTenantId` and `OidcSubject.SignInHostedDomain`, none of them ever put on a token. A device grant carries the approving session's.
- **At device approval** (`POST /api/auth/device/approve`), the approving cookie session is checked as at `/connect/authorize`: one whose method or pins no longer pass is signed out and answered `401 not_authenticated`, as a caller with no session is, and the device code stays unapproved.
- **A token an administrator minted** (`POST /api/v1/token`) is marked `urn:authagonal:admin-token` and exempt: no one signed in to be checked.

A code exchange is not checked again, because a code is minted by an authorize that has just checked.

### Registration domains

A tenant-level OIDC or SAML connection can list `registrationDomains`, the email domains whose owners are sent to it when they register, so a default such as "everyone at this company registers through its Microsoft connection" is configuration (`["acme.com", "acme.co.uk"]`). It applies at registration only, after the organization rules: an organization's rule decides first, and a rule that allows password lets the address register whatever a connection lists. A listed domain matches its subdomains, the longest match wins, and it never refuses a password sign-in, unlike `allowedDomains`. The answer is the login's own `409 sso_required` with a `redirectUrl` that carries the address as `loginHint`. An organization's own connection cannot carry any (`400 invalid_request`).

### The sign-in-methods lookup

`GET /api/auth/sign-in-methods?email=` is anonymous and answers which methods an address may use, so the login app can show only those, with a notice that the organization limits how its people sign in. It reads the address's domain alone and never says whether an account exists. See [Auth API](auth-api#sign-in-methods).

The endpoints are thin here too: `OrganizationSignInRulesOperations` has `GetSignInRulesAsync`, `SetSignInRulesAsync` and `ClearSignInRulesAsync`, and `AddDomainAsync` takes an optional `verified`. `SignInRuleService` is the one place every way in asks: `FindAsync`, `EvaluateAsync` and `EvaluateRegistrationAsync` judge, and `GetSignInMethodsAsync` answers the lookup. A host that writes organizations by another route calls `Invalidate()` or waits out the snapshot.

## Audit actions

Every write goes through `IAuditLogger`, with entity type `organization` (`user` for the last two) and the admin caller's subject as the actor (the [re-check](#re-checking-a-verified-domain) writes as `system:domain-recheck`).

| Action | Written when | Detail |
|---|---|---|
| `organization.created` | an organization is created | the slug |
| `organization.updated` | an organization is updated | the slug |
| `organization.deleted` | an organization is deleted | the slug |
| `organization.member.added` | a member is added | `user=<userId>` |
| `organization.member.updated` | a member's status or roles change | `user=<userId>` |
| `organization.member.removed` | a member is removed | `user=<userId>` |
| `organization.member.invited` | an invitation creates the `invited` membership | `user=<userId>` |
| `organization.member.joined` | an `invited` membership becomes `active` on email confirmation (the actor is the user) | `user=<userId>` |
| `organization.domain_added` | a domain is claimed | `domain=<domain>` |
| `organization.domain_verified` | a domain is proved | `domain=<domain>` |
| `organization.domain_missed` | a verified domain's record is first found to be missing | `domain=<domain>` |
| `organization.domain_lapsed` | a domain lapses and stops admitting members automatically | `domain=<domain>` |
| `organization.domain_recovered` | the re-check finds a missing record again, or verifying lifts a lapse | `domain=<domain>` |
| `organization.domain_removed` | a domain is released | `domain=<domain>` |
| `organization.sign_in_rules_set` | a sign-in rule is set | `methods=<ids> tenantPins=<n> hostedDomainPins=<n>` |
| `organization.sign_in_rules_cleared` | a sign-in rule is cleared | the slug |
| `organization.backfill` | a backfill that is not a dry run | `organizationsCreated=<n> membershipsCreated=<n>` |
| `organization.scim_settings_set` | SCIM settings are set | `externalTenants=<issuer/tenant,...> roleMap=<n> defaultRole=<role> groupRoles=<n>` |
| `organization.scim_settings_cleared` | SCIM settings are cleared | the slug |
| `scim.organization_member_added` | a SCIM directory adds a member | `<userId>` |
| `scim.organization_member_linked` | a SCIM directory links a member | `<userId>` |
| `user.invited` | someone is invited | the address with its local part masked (`***@acme.com`) |
| `user.invite_resent` | an invitation is sent again | the same |

The rows above go through `AuditEntry` (`Authagonal.Core.Services`), which carries the organization a row is about as a field of its own: `OrganizationId`. See [Audit rows by organization](#audit-rows-by-organization). The `scim.` rows have the SCIM credential as the actor, and [organization-scoped SCIM](scim#audit-and-events) writes more of them.

### Audit rows by organization

`IAuditLogger` has a default interface member, `LogAsync(AuditEntry entry, CancellationToken ct = default)`, that forwards to the six-parameter `LogAsync(actor, action, entityType, entityId, detail, ct)` unchanged. `AuditEntry` is `{ Actor, Action, EntityType, EntityId, Detail, OrganizationId }`. Every row the library writes about one organization goes through the new member with `OrganizationId` set: the `organization.*` actions above (the invitation's `organization.member.invited` and the activation's `organization.member.joined` included), the `scim.organization_member_added` row and the other rows of [organization-scoped SCIM](scim#audit-and-events), and the SSO connection and SCIM token rows (`saml_connection.created`, `saml_connection.updated`, `saml_connection.deleted`, `oidc_connection.created`, `oidc_connection.updated`, `oidc_connection.deleted`, `scim_token.created` and `scim_token.revoked`) of a connection or token bound to an organization, whose `OrganizationId` is null when it is not. Two rows carry none: `organization.backfill`, which spans many organizations, and `user.invited`, which is about the user (the organization's own row is written in the same call). `user.invite_resent` carries the id of the organization the pending invitation is for, and none when no single organization is pending.

A logger that overrides the member can store and read rows by organization; one that implements only the six-parameter method gets every row exactly as before, so a host that changes nothing sees nothing change. The library keeps no audit rows of its own, so reading them by organization is the host's logger's job. For what the library itself stores, see [Reading an organization's events](#reading-an-organizations-events).

## Organization events

A host that keeps something of its own in step with organizations (seats, billing, a cache of who may do what) can have the library tell it about every change. Each change to an organization, to one of its memberships or to one of its domains is recorded in the host's own store and then handed to a sink the host registers, whatever made the change: the admin API, an invitation and its activation, automatic membership, an organization-scoped sign-in, SCIM, the purge of a deleted account, or a call a host makes to `OrganizationOperations` or to the stores. A re-check that only records when a domain was last found or missed fires no event; a lapse, and its lifting, are `organization.updated`.

**Events are off until a host turns them on.** Without the call below nothing is recorded, decorated or dispatched, no table is created, and organizations behave as they always did.

### Turning events on

Implement `IOrganizationEventSink` (`Authagonal.Core.Services`) and register it with `AddAuthagonalOrganizationEvents<TSink>`:

```csharp
public sealed class SeatSink(ISeatLedger seats) : IOrganizationEventSink
{
    public Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
        => seats.ApplyAsync(evt, ct);   // throw to have the event offered again
}

builder.Services.AddAuthagonal(builder.Configuration);
builder.Services.AddAuthagonalOrganizationEvents<SeatSink>(o =>
{
    o.RetryMaxDelay = TimeSpan.FromMinutes(1);
});
```

**Call order matters.** Call it after `AddAuthagonal` (or `AddAuthagonalCore`) and after the storage provider's registration. It decorates the `IOrganizationStore` and `IOrganizationMembershipStore` registered at that moment (the last registration of each, whatever its lifetime), so a store registered after the call is not captured. With either store unregistered it throws `InvalidOperationException` naming this order, and it throws if it is called twice. It registers the sink scoped (a new scope per dispatch pass), the configured `OrganizationEventOptions` as a singleton (its presence is how the events route and the other components tell events are on), the dispatcher as a hosted service, and an in-memory `IOrganizationEventStore` only when the storage provider registered none; the in-memory store loses its events with the process, so use a provider that keeps them (see [Where events are stored](#where-events-are-stored)).

**Your organization stores must work outside a request.** Events are for a host whose organization stores resolve the same data outside a request. The dispatcher resolves them in a background scope with no request, so stores that pick their tenant from the current request would have entries resolved against the wrong tenant, or none.

`OrganizationEventOptions` has five settings, all `TimeSpan`, all of which must be positive, with `RetryMaxDelay` no shorter than `RetryInitialDelay`:

| Setting | Default | Meaning |
|---|---|---|
| `PendingTimeout` | 30 seconds | How old a write announced but never committed must be before the dispatcher resolves it from the store's current state |
| `PollInterval` | 2 seconds | How often the dispatcher looks for work |
| `RetryInitialDelay` | 1 second | The wait before an event the sink threw on is offered again; each further failure of the same event doubles it |
| `RetryMaxDelay` | 5 minutes | The longest wait between attempts at one event |
| `Retention` | 30 days | How long a delivered event is kept, counted from its `OccurredAt`, before it is purged; at least 1 hour |

`PollInterval` can be at most 1 day and the other four at most 36500 days; registration refuses a longer one, and a `Retention` under 1 hour.

### The event

`OrganizationEvent` (`Authagonal.Core.Models`) carries:

| Property | Meaning |
|---|---|
| `Id` | Unique, and the same on every redelivery of the event |
| `Type` | One of the ten types below (the constants of `OrganizationEventTypes`) |
| `OrganizationId` | The organization the change belongs to. Always set |
| `Version` | The subject's version after the change: strictly increasing per subject, with gaps allowed. A [restore](backup-restore) takes it back |
| `OccurredAt` | When the state the event carries was read back from the store after the write |
| `Organization` | The organization's fields, on `organization.*` and `organization.domain.*` events |
| `Membership` | `UserId`, `Status`, `Roles` and `GroupRoles`, on `organization.member.*` events. `EffectiveRoles()` gives the roles that count |
| `Domain` | `Domain` and `VerifiedAt`, on `organization.domain.*` events |

A **subject** is an organization (by its id) or a membership (by organization id and user id). Versions count per subject: the organization's events share one counter, and each member's events another.

| `Type` | Fired when | Carries |
|---|---|---|
| `organization.created` | an organization is created | `Organization` after the change |
| `organization.updated` | a field of the organization changes, a domain is added, or a domain's fields change (an un-verified or re-stamped `VerifiedAt` included) | `Organization` after the change |
| `organization.deleted` | an organization is deleted | `Organization` as it was |
| `organization.member.invited` | a membership becomes `invited` (from none, `active` or `suspended`) | `Membership` after the change |
| `organization.member.joined` | a membership becomes `active` (from none, `invited` or `suspended`) | `Membership` after the change |
| `organization.member.suspended` | a membership becomes `suspended` | `Membership` after the change |
| `organization.member.removed` | a membership is deleted, or a directory marks it `removed` | `Membership` as it was before the removal |
| `organization.member.roles_changed` | the set of roles that count (`EffectiveRoles()`) changes and the status does not | `Membership` after the change |
| `organization.domain.verified` | a domain's `VerifiedAt` goes from null to set, or a domain is added already verified (`organization.updated` fires too) | `Organization` after the change, and `Domain` as verified |
| `organization.domain.removed` | a domain is removed from the organization | `Organization` after the change, and `Domain` as it was (there is no state after) |

These are the event types. They are not the audit actions: `organization.domain_verified` is the audit row a domain verification writes, `organization.domain.verified` is the event.

Which type a change fires is decided from the state before and after one store write. A status change that also changes roles fires the status event alone, which carries the new roles. A write that changes nothing fires nothing. The exception: when another instance writes the same organization or membership while a write is under way, that write fires an event carrying the stored state even if it changed nothing itself, so the other instance's event is not left as the last word. One write to an organization can fire `organization.updated` together with domain events; a write whose only changes are domain verifications or removals (and `UpdatedAt`) fires those domain events alone; a write that changes nothing but `UpdatedAt` fires nothing. Domains are matched by name, and `CreatedAt` and `UpdatedAt` are bookkeeping the comparison ignores.

### Delivery guarantees

- **Recorded before delivery.** The event is written to the event store before the sink hears of it, and it is handed on only once the change itself is stored. A write that fails, or whose process dies halfway, produces no event unless the stored state did change: after `PendingTimeout` the dispatcher compares the organization's or membership's current state with its state before the write, and records an event if they differ.
- **At least once.** An event is marked delivered only after `DeliverAsync` returns. A sink that throws gets the same event again after a backoff (`RetryInitialDelay`, doubling to `RetryMaxDelay`), and later events wait behind it. None is skipped, so none is lost; the store keeps a delivered event for `Retention`.
- **Ordered per commit.** Events are delivered one at a time in the order they were committed to the store, by a single dispatcher. With clustering configured only the leader dispatches. Without it every instance dispatches, which can deliver an event twice and never loses one.
- **Possibly delivered twice.** A crash after the sink took an event and before it was marked delivered, a failover, or a second instance delivers it again, with the same `Id`.

Writes to one subject by concurrent writers get increasing versions, and the highest version carries the latest stored state, whichever event reaches a consumer first.

### Applying events in a consumer

Treat `DeliverAsync` as idempotent. Skip an event whose `Id` you have already applied, and keep for each subject the state from the highest `Version` applied; an event with a lower or equal version for the same subject is older state and changes nothing. That leaves the consumer at the latest state whether an event arrives twice or out of order. Versions may skip numbers and only go up until a backup is restored, so never wait for a missing one.

**A restore takes versions back.** Restoring a backup returns the versions to what they were when it was taken, along with the rest of the data, so later changes are numbered from there and can be at or below the highest version you hold. After a restore, discard your applied-version marks and read the organizations' and members' current state again before applying any more events.

```csharp
public async Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
{
    var subject = evt.Membership is { } m ? $"{evt.OrganizationId}/{m.UserId}" : evt.OrganizationId;
    if (!await ledger.TryAdvanceAsync(subject, evt.Version, ct)) return;   // already applied, or older

    switch (evt.Type)
    {
        case OrganizationEventTypes.MemberRemoved:
            await seats.ReleaseAsync(evt.OrganizationId, evt.Membership!.UserId, ct); break;
        case OrganizationEventTypes.MemberJoined:
        case OrganizationEventTypes.MemberRolesChanged:
            await seats.SetRolesAsync(evt.OrganizationId, evt.Membership!.UserId, evt.Membership.EffectiveRoles(), ct); break;
        // ...
    }
}
```

`TryAdvanceAsync` here is the host's own: one atomic compare-and-set of the subject's highest applied version. A removal or deletion carries the state as it was, so apply it as a delete and remember its version, so that an older event for the subject arriving later does not bring it back.

### Where events are stored

Each provider keeps events in its own store, implementing `IOrganizationEventStore` (`Authagonal.Core.Stores`): Azure Table Storage in `Authagonal.AzureProvider`, DynamoDB in `Authagonal.AwsProvider`, and Postgres and SQLite in `Authagonal.SqlProvider`. The store keeps the pending entries, a version counter per subject, the committed events with their delivery marks and a store-wide commit sequence. The version counter is incremented by one atomic write (an ETag-checked update on Azure, an `UpdateItem` with `ADD` on DynamoDB, a single `UPDATE` statement on SQL), and committing an event is idempotent by its `Id`.

**Its tables are created only when events are turned on.** Each provider registers its event store beside its organization stores, but creates the store's tables on its first use, which only the decorators and the dispatcher make. A host that never calls `AddAuthagonalOrganizationEvents` gets no new table, no decorator and no hosted service. A host with a store of its own implements the interface and registers it as a singleton before the call.

### Reading an organization's events

`GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}` answers an organization's recorded events, newest first (the reverse of the order they were committed in, never ordered by `OccurredAt` or `Version`), as `{ "items": [...], "nextCursor": "..." }`, paged as [List Members](admin-api#list-members) is and behind the same admin authorization. It answers `404` when events are not turned on. See [Admin API](admin-api#list-organization-events). The `404` for events that are not turned on carries the error `organization_events_not_enabled`. A deleted organization's events stay readable, newest first, until they are purged; `organization_not_found` is answered only for an id with no organization, no cursor and no events.

## Organization-scoped roles

`OrganizationMembership.Roles` holds the roles a user has **within** that organization. The names come from the tenant's existing role catalogue: an ISV declares "Auditor" once, and every customer grants it to their own people.

```csharp
membership.Roles = ["Auditor", "Site Manager"];
```

`OrganizationMembership.GroupRoles` holds those that the organization's [SCIM groups](scim#groups) give. It is kept apart, so that saving `Roles` never makes a group's role permanent. `EffectiveRoles()` is the two together, and is what counts wherever this section says roles.

They are unioned into the `roles` claim alongside the user's directly-assigned roles and any granted by SCIM group membership, under the same `roles` scope gate. A resource server does not have to know whether a role was granted tenant-wide or per organization, but it **does** have to read `org_id` alongside `roles`, because the same role name now means "in this organization".

Four rules bound it:

- **Only an explicitly selected organization contributes roles**: one named by the `organization` parameter or by a single-entry client restriction. An organization inherited from `AuthUser.OrganizationId` contributes none, the same asymmetry the membership gate has.
- **Only an `active` membership contributes.** An invited-but-unaccepted or suspended member grants nothing, exactly as they authorize nothing.
- **Roles never cross organizations.** They are read from the membership row keyed by the selected organization, so a role held in one cannot reach a token issued for another.
- **Reserved prefixes are stripped.** A role beginning `tenant:` or `platform:` is dropped at the union and logged at Warning. A membership row is customer-scoped data, so a membership able to grant `tenant:admin` would turn "may manage my own organization" into "may administer the tenant". Directly-assigned roles and the tenant-wide SCIM group→role mappings, which never read an organization's groups, are unaffected: those are written by an operator through an authenticated admin surface, which is the authority a membership row does not have.

Roles are re-read from the membership row on every refresh rotation, so changing them reaches a live session at its next refresh.

Tenant-wide roles are **unioned with**, not replaced by, the organization's: `tenant:admin` is portal authority and survives selecting an organization.

### Member, Administrator and AccountOwner

An application whose organizations have ordinary members, administrators and an owner holds those roles here, with no role model of their own: the role names `Member`, `Administrator` and `AccountOwner` are written to `OrganizationMembership.Roles` like any other organization-scoped role, and reach the `roles` claim of a member signing in for that organization under the four rules above.

```csharp
membership.Roles = ["AccountOwner"];
```

The library gives the three names no meaning of its own: it does not check them, rank them, or let one imply another, so a member who is to hold both `Administrator` and `AccountOwner` has both in the list. What each allows is the resource server's decision. A change to a member's roles through the [admin API](admin-api#update-member) (or any other writer) fires `organization.member.roles_changed` when [events](#organization-events) are on.

### Role-gated scopes at authorize

A scope with `Scope.AllowedRoles` is granted only to a user who holds one of them. At `/connect/authorize` the gate is applied to the roles the code's token will carry in `roles`: the account's own roles and, only where an organization is **explicitly selected** (the `organization` parameter, an organization-scoped SSO connection, or a client restricted to exactly one organization; see [Precedence](#precedence)), the roles a SCIM group mapping grants plus the roles of the `active` membership of it. With no organization selected the gate sees the account's own roles alone. A scope gated to `Administrator` or `AccountOwner` is therefore granted at authorize to a member holding it in the selected organization, as it already is at refresh. The same four rules apply: an organization inherited from `AuthUser.OrganizationId` contributes none, an invited or suspended member contributes none, a disabled organization or one the client may not use contributes none, and a reserved-prefix role is stripped. The second rule has one exception: a missing or `invited` membership of a user whom [automatic membership](#verified-domains-and-automatic-membership) will join at subject resolution counts the roles the joined row will carry (none for a missing row, the offered roles of an invited one), worked out in memory and never written, so the gate and the token cannot disagree.

The lookup only reads. It runs only when the account's own roles already cost a requested scope, so a host whose scopes name no organization role reads nothing more and sees no difference. It never writes, refuses or throws: automatic membership and every refusal stay where they were, at subject resolution. A scope the user is still not entitled to is dropped, or the request is refused with `access_denied` if no requested scope survives. The [device flow](#device-flow) has no `organization` parameter and no SSO connection, but a device client restricted to exactly one organization selects it (see [Precedence](#precedence)), so at both device gates (the approval screen and the approval itself) the approver's roles are joined, as at authorize, by the roles a SCIM group mapping grants and the roles of their `active` membership of that organization. A device client with no restriction, or one naming several organizations, selects none and its gates see the account's own roles alone.

## Selecting an organization on an authorization request

Send `organization` with an organization slug or id:

```http
GET /connect/authorize
  ?client_id=mobiom-web
  &response_type=code
  &redirect_uri=https://audit.example.com/callback
  &scope=openid%20profile
  &organization=international-sos
  &code_challenge=...&code_challenge_method=S256
```

The value must match `^[A-Za-z0-9._~-]{1,200}$` (the RFC 3986 unreserved set); anything else is `invalid_request`. How it resolves depends on its case:

- **Any uppercase character → resolved as an id only, exactly.** Slugs are lowercase-only, so such a value cannot be one. Lowercasing it and asking the slug index anyway would ask "is some organization's slug the lowercased form of this id?", and if one were, a caller naming an id would be handed a different customer.
- **All lowercase → slug first, then id.** It could be either, and a slug is what a relying party usually sends. Unambiguous because a store refuses to let an id and a slug share a value.

`org_slug` and `org_id` are accepted as aliases: both are in the wild at other providers, and quietly ignoring the one this server did not pick is worse than accepting both. Sending two that name *different* organizations is refused with `invalid_request`: the request means two things, and whichever the server chose, the relying party would have been told the other. Repeating any of the three is refused for the same reason `redirect_uri` is.

The parameter survives the round trip through the login UI, because the whole authorize URL travels as `returnUrl`. It also works through [Pushed Authorization Requests](par) with no extra work: the PAR endpoint stores every field it is given, and `/connect/authorize` reads the pushed payload instead of the query.

### Precedence

The organization is resolved in this order:

1. **On a refresh, the organization the grant was issued for.**
2. **The organization an [organisation-scoped SSO connection](self-service-sso#organisation-scoped-connections) authenticated this session for.** The only source here that was *proven* rather than asserted by a caller: the user signed in at an IdP that belongs to exactly one organization. A request naming a different one is refused with `access_denied` rather than quietly issued the other.
3. **The `organization` parameter.**
4. **`OAuthClient.RestrictedToOrganizationIds`, when it holds exactly one entry.** A per-customer application names its organization once, at registration, and its relying party never sends a parameter at all. This is the shape most single-instance-per-customer products want.
5. **`AuthUser.OrganizationId`**: the account's own stored organization.

Rules 1-4 are *explicit* selections and must satisfy membership. Rule 5 does not require a membership: the account record is itself the assertion of belonging, and demanding a second one would lock out every pre-existing user the moment the matching organization was created. A `suspended` or `removed` membership wins over the record; an `invited` one does not, so an `OrganizationId` on the account that no removal has cleared keeps working for somebody who is also invited. A `suspended` or `removed` member inherits nothing from `AuthUser.OrganizationId` (the token carries no `org_id`), and removing a membership, through the admin API or `OrganizationOperations`, also clears the account's `OrganizationId` when it names that organization, since a deleted row cannot be told apart from one that never existed. A host that deletes membership rows through `IOrganizationMembershipStore` directly has to clear the field itself.

Removing a member notes on the account what the removal took off. The `OrganizationId` is put back once the person's membership is `active` again (added through the members API or the organization's directory, made active there, joined through a verified domain or a sign-in through the organization's own connection, or by accepting an invitation), unless the account has been given another since. Adding them back as `invited` or `suspended` leaves the field empty and keeps the note until then. A suspension counts only for the organization it is in: where one legacy value names two organizations, an active membership of one of them lets the account keep carrying it, and removing the person from the other leaves it in place. Where adding and removing one person run at the same time, the field follows the membership that is left: with none, the account does not keep the organization. A legacy value that named two organizations, and that removal from both took off, is put back by adding the person to either.

The notes are custom attributes of the account. It keeps them for the 20 organizations the person was removed from most recently. For an older one, adding the person back restores nothing and its directory's create is `409`. The same holds where the account's custom attributes leave no room for a note (past 32,500 characters as JSON as stored, non-ASCII characters counted as the six-character escapes they are written as; past 24,000 on Azure Table with a field cipher): the removal goes ahead without it and a warning is logged, it still clears `OrganizationId`, and adding the person back does not restore it. Where the value the removal took off no longer names the organization, as when one matched to a legacy value by its display name has been renamed since, the account gets the organization's id instead.

A [provisioning](provisioning) app that returns an organization is assigning it. An account with no `OrganizationId` takes the one an app returns, and an app that has not yet provisioned the user is still asked later, for instance when a client that requires it is first authorized. So an app that still returns the organization for a removed member puts the tag back: remove the member there too.

Before anyone has authenticated (home-realm discovery, the login page's provider list, `/sso-check`), there is no user and no grant, so rules 3, 4 and then `ITenantContext.OrganizationId` are resolved on their own. See [Organisation-scoped connections](self-service-sso#organisation-scoped-connections).

## Restricting a client to an organization

```csharp
client.RestrictedToOrganizationIds = ["org_7f3a"];
```

Each entry must match the organization id shape `^[A-Za-z0-9._~-]{1,200}$`; the admin API answers `400 invalid_request` for an empty or malformed one, because a restriction listing an id no `organization` parameter can send matches nothing, and a restriction that matches nothing refuses every request. A `null` list is normalized to empty.

Empty (what every existing client has) means unrestricted. A request whose organization is not on the list is refused with `access_denied`. A list of one also selects, per rule 4 above. A list of several restricts but does not select: the request must still name one, or it is refused with `account_selection_required`.

## Organizations on the login page

Before anyone has signed in there is no user, so the login page has to learn which organization it is for from the request itself. `PreAuthOrganizationResolver` does this for the login page in the order below; the first rule that names an organization wins.

1. **An authoritative host pin.** The host has pinned the request's domain to one organization and marked the pin authoritative (see [Pinning a host to an organization](#pinning-a-host-to-an-organization)). A pin that names no organization (one that was deleted) is no pin: resolution carries on. The login page does this silently; only the enforcement on `/connect/authorize` and `/connect/par` logs a warning.
2. **`organization` on `/accept-invite` only.**
3. **The authorization request's organization**: `organization`, `org_slug` or `org_id` in the query of `returnUrl`, or inside the pushed request that its `request_uri` names, in which case that request's parameters and client replace the outer ones.
4. **The single entry of an enabled client's `RestrictedToOrganizationIds`.**
5. **A pin that is not authoritative**, last.

Every name is resolved as a slug first and then as an id, as in [Selecting an organization on an authorization request](#selecting-an-organization-on-an-authorization-request). This resolution does not test whether the organization is enabled, so the login page of a disabled organization still shows its branding; the authorization endpoint still refuses it. Any failure resolves to no organization, never to an error page.

### Pinning a host to an organization

A host marks the organization it resolved for a request as authoritative by returning `true` from `ITenantContext.OrganizationIdIsAuthoritative`, a default interface member that is `false`. A pin is authoritative only when that is `true` and `OrganizationId` is non-empty. A host that sets neither behaves as it always did: the pin ranks last, as rule 5 above.

The standalone server needs no code. Map each host name to an organization **id** (not a slug) under `Organizations:PinnedHosts`:

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

or, without a file:

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

The host is compared case-insensitively with the request's host name, and the port is ignored. A matching entry sets `OrganizationId` and makes it authoritative; no entry, or no section, changes nothing. An id that names no organization is a dangling pin, treated as above.

### What an authoritative pin enforces

Under an authoritative pin, `/connect/authorize` and `POST /connect/par` (and no other endpoint) are held to the pinned organization:

- A request that names no organization (`organization`, `org_slug` or `org_id`) has `organization=<pinned id>` added: to the query, or for PAR to the form body. For an authorization request that carries a `request_uri`, the pin is applied to the parameters of the stored request it names: one that names no organization is resumed with the pinned one, and one that names any other is refused as below. These parameter names are matched without regard to case.
- A request that names the pinned organization, by slug or id, goes through.
- A request that names any other organization, or one that does not exist, is refused, never redirected:

```http
HTTP/1.1 400 Bad Request
Cache-Control: no-store

{"error":"access_denied","error_description":"The requested organization is not available on this domain."}
```

- PAR is read only when its body is `application/x-www-form-urlencoded`; any other body is refused. A declared length over 32 KiB is left to the endpoint, which answers 413; a body with no declared length is read up to 32 KiB and refused past that. The body is restored after it is read.

Refusals the endpoints already made once the organization is chosen (no membership, a client restriction, a disabled organization) are unchanged.

### Organization branding

`Organization.BrandingJson` is merged field by field over the branding beneath it by `OrganizationBranding.Merge(JsonObject tenantBranding, Organization organization, ILogger logger)`. On a login page that is the tenant's branding, with the client's [branding set](branding#branding-sets) over it when the page has one. It returns a new `JsonObject` and does not change its input. The rules:

- A key that is null or absent inherits the value beneath.
- Unknown keys are ignored. Keys match case-insensitively.
- A value of the wrong JSON kind for its key keeps the value beneath for that key only.
- `languages` replaces the list beneath; it is not merged.
- A `BrandingJson` that is malformed, or is not a JSON object, changes nothing.
- `showRegistration` cannot be set by an organization; it always keeps the value beneath.

The keys an organization may set are the login app's branding options (see [Branding](branding)) and the five email colours (`emailBg`, `emailHeaderColor`, `emailCardBg`, `emailFooterColor`, `emailLogoBg`).

### The login boot payload

`LoginBootPayloadBuilder` makes one login-page resolution and returns `{ branding, providers, organization }`: the merged branding (the tenant's, then the client's [branding set](branding#branding-sets), then the organization's), the provider list for that organization, and `organization` as `{ id, slug, name }` or `null`. `MapAuthagonalLoginFallback()` serves the login app's `index.html` with that payload inlined as `<script type="application/json" id="authagonal-boot">` just before `</head>`; the standalone server calls it. See [Branding](branding#organisation-name).

## The claims

On both the ID token and the access token:

| Claim | Value | Scope |
|---|---|---|
| `org_id` | `Organization.Id` | none; always present when the subject has an organization |
| `org_slug` | `Organization.Slug` | none; always present when the organization is a real record |
| `org_name` | `Organization.DisplayName` | `profile` |

**`org_id` and `org_slug` are deliberately not scope-gated.** They are authorization context, not profile data: they say which customer the token may act for, which is the first thing a multi-customer resource server checks, before it has decided whether it cares about a name, and often on a token that requested no profile at all. Under a `profile` gate an API-only client asking for `openid` alone received a token with no organization on it, which reads as "belongs to nobody": the resource server either refuses a legitimate caller, or treats the token as unscoped and serves every customer's data from it. The second failure is silent, and it is the one that matters.

Releasing them ungated discloses nothing the client had not already established: it chose the organization, or it is restricted to one. `org_name` keeps the `profile` gate because it is presentation, and nothing should authorize on it.

An account with no organization emits none of the three, so a token that carried no organization claims before carries none now.

All three are reserved: no scope's `UserClaims` list and no custom user attribute can produce or override them. That matters most for `org_slug`, which is the stable key a relying party compares against the customer instance it is serving. A self-asserted one would be that comparison's answer.

An account carrying an organization id that resolves to no record emits `org_id` alone. Absent `org_slug` means "there is no slug", never "withheld".

**Validate `org_id` in your application:**

```csharp
var orgId = User.FindFirst("org_id")?.Value;
if (!string.Equals(orgId, ThisInstanceOrganizationId, StringComparison.Ordinal))
    return Results.Forbid();
```

## Userinfo, introspection and token exchange

**`/connect/userinfo`** answers `org_id`, `org_slug`, `org_name` and `roles` from the **presented token**, not from the user record. `org_id` and `org_slug` are returned whenever the token carries them and the organization still stands for the person (see [Refresh](#refresh)), with no scope gate, for the same reason they are ungated on the token itself; `org_name` needs `profile`. That is the only source that can be right once a user may belong to several organizations: the account carries one default, while the token names the organization the grant was actually issued for. Profile fields (`email`, `name`, `phone_number`) stay live: those are the subject's current details, which is what userinfo is for.

So re-tagging an account does not change what userinfo says about a token already issued, and a user signed in to organization B is never told `org_id` A by the same server that put B in their ID token.

**`/connect/introspect`** includes `org_id` and `org_slug` when the token carries them and the organization still stands for the person. A resource server that validates the JWT itself reads them off the token; one that introspects instead now gets the same answer.

**RFC 8693 token exchange** carries `org_id`, `org_slug` and `org_name` from the subject token onto the exchanged one, and enforces the **exchanging** client's `RestrictedToOrganizationIds` against them: a client registered to serve one customer cannot exchange another customer's token, and cannot exchange a token that carries no organization at all. Because `org_id` is ungated, that check also works for a resource-server token minted without the `profile` scope: under the old gating such a token looked unattributed, and a restricted client was refused its own traffic. A refusal is `invalid_target`, matching the other target-policy refusals on that path. An exchange is a projection of an existing session, and a projection that dropped the organization it was acting for would be unattributed rather than narrower. A host's `ITokenExchangeSubjectTransformer` may still re-bind the exchange to another organization deliberately (that is what context-bound exchanges are for), but it has to say so.

An organization the transformer binds, which is one it puts on the subject that differs from the one the subject held when the transformer was handed it, is the host's decision rather than the person's standing, and the exchanged token records that in the `org_bound_by_host` claim. `/connect/userinfo` and `/connect/introspect` report the organization of such a token as the token says, without the membership check described above: also where the organization requires a membership the person does not have, and where the id has no organization record. **The host answers for ending a bound organization**: nothing done to a membership or to the organization takes it off the answers about a token already issued, which names it until it expires or is revoked. No custom attribute, scope claim, transformer attribute or client can put the claim on a token or take it off, and neither endpoint returns it. It is not set when the transformer leaves the organization as it was. The transformer sets the slug and the name of the organization it binds: an `org_slug` or `org_name` it leaves as it was handed them is left off the exchanged token. That is judged by the value, so where the bound organization has the very same name as the one handed over, the token carries no `org_name`. Roles and groups stay as handed over, those held in the organization bound away from included, so a transformer that binds another organization sets them itself. A further exchange of such a token does not carry the claim over: the membership is read again, as for any subject token, so an organization the person has no standing in is dropped there unless the transformer binds it again.

An exchange gives the organization only what a refresh of the subject token would give at that moment, so the membership is read again. When the person has since been suspended in or removed from the organization, the organization has been disabled or deleted, or it requires membership for tokens and the person no longer has one, the new token carries no `org_id`, `org_slug` or `org_name`, and a client restricted to organizations is refused with `invalid_target`. Roles and groups the account no longer holds are left off, and so is a scope that is open only to a role it no longer holds; a request that names such a scope is refused with `invalid_scope`. The check is `IOidcSubjectResolver.ResolveExchangeStandingAsync`: the library's user store resolver implements it, and a host with a resolver of its own implements it too, or its exchanges copy these claims from the subject token unchecked.

## Refresh

The organization a grant was issued for is carried across every refresh rotation, and re-checked on each one. Three things therefore take effect at the next rotation rather than waiting out the refresh lifetime:

- removing or suspending a membership,
- disabling an organization (`Enabled = false`),
- narrowing a client's `RestrictedToOrganizationIds`.

**Each one refuses the refresh; none of them revokes the grant.** The presented refresh token is left unconsumed and the family is left intact, so the chain stays refusable for as long as the condition holds and resumes the moment it stops holding: restoring a membership, or re-enabling an organization, brings the session back with no fresh sign-in. The grant still expires on its own absolute lifetime. This is the same shape as a deactivated user, whose refreshes are refused while `IsActive` is false.

The first of the three has an exception. An organization with [`RequireMembershipForTokens`](#turning-the-membership-gate-off) off refuses nothing over a membership: where it was explicitly selected, new tokens and refreshes still name it for a person who has since been suspended or removed, without the membership's roles. `/connect/userinfo` and `/connect/introspect` leave it out while a `suspended` or `removed` row is on record; after a removal that deleted the row, they go on reporting it.

To actually end a session, revoke the grant: `POST /connect/revocation` with the refresh token, or `GrantRevocation` on the host side. Disabling an organization is a gate, not a revocation.

A grant that merely inherited the account's organization is re-derived on every rotation instead, so re-tagging an account still takes effect. So does a suspension or removal: the refresh succeeds and the new tokens carry no `org_id`. A client restricted to two or more organizations is the exception: with no organization left to infer there is nothing to choose between them, and the refresh is refused with `400 invalid_grant` for as long as that lasts.

Access tokens already issued are not changed by a suspension or removal: a resource server that checks a token by itself reads `org_id` off it until it expires. `/connect/userinfo` and `/connect/introspect` read the membership again, as token exchange does, and leave out `org_id`, `org_slug` and `org_name` once the organization no longer stands for the person, unless the host [bound it at a token exchange](#userinfo-introspection-and-token-exchange). The token stays valid for the person. For an account that has been deleted, userinfo refuses the token, and introspection still reports it active but leaves `org_id` and `org_slug` out on the same terms. If your host has its own `IOidcSubjectResolver`, implement `ResolveExchangeStandingAsync` on it. Without that method, userinfo and introspection report the organization named in the token, even after the person has been suspended in it or removed from it.

**Switching organization is a new authorization request**, not a refresh. Send `/connect/authorize` again with a different `organization`; the existing session is reused, so there is no second sign-in, and a new grant begins. Do not expect the refresh endpoint to change organization: it has no user agent and no consent, and the grant records the scopes approved for the organization it was issued for.

## Turning the membership gate off

```csharp
organization.RequireMembershipForTokens = false;
```

On by default. Turn it off for a deployment using organizations for branding and routing rather than for access: anyone who can name the organization is then issued a token for it. An organization whose membership is advisory is not a boundary; make that choice deliberately.

## Refusing an issuance from a host hook

`IAuthHook.OnTokenIssuingAsync` fires immediately before the `authorization_code`, `refresh_token` and `device_code` grants mint anything, with the resolved subject:

```csharp
public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
{
    if (IsOffboarded(context.SubjectId, context.ClientId))
        throw new InvalidOperationException("This account is being offboarded.");
    return Task.CompletedTask;
}
```

Throwing refuses the issuance with `access_denied` and the exception's message as `error_description`; throwing a `ProtocolTokenException` instead names your own OAuth error. On the refresh path the gate runs **before** the rotation, so a refusal leaves the presented refresh token unconsumed and the family intact: "not right now" is not "end this session".

It is a default interface member, so an existing `IAuthHook` that does not override it is unaffected. The two agentic mints (`client_credentials` and token exchange, each with an agent profile) fire it exactly as they did before.

## Refusals

| Condition | Error |
|---|---|
| Two selectors naming different organizations | `invalid_request` |
| Any selector repeated | `invalid_request` (delivered directly, not reflected to `redirect_uri`) |
| Named organization does not exist | `access_denied` |
| Organization is disabled | `access_denied` |
| Client not permitted for this organization | `access_denied` |
| User is not an active member (explicit selection) | `access_denied` |
| Client serves several organizations, request named none | `account_selection_required` |

## Device flow

The device grant has no authorization request to carry a parameter, so it falls through to the client restriction and then the account default. A device client that must be pinned to one organization should be registered with a single-entry `RestrictedToOrganizationIds`.

## Upgrading an existing deployment

Nothing changes until an organization exists. With no records:

- no request can select an organization,
- no membership gate engages,
- an account carrying a legacy `OrganizationId` keeps emitting `org_id` from the user record, exactly as before,
- a token for a user with no organization carries none of the three claims,
- role-gated scopes are filtered at authorize against the account's own roles alone, as before,
- no organization event is recorded or delivered, and no table for events exists, until a host calls `AddAuthagonalOrganizationEvents`.

A membership removed by an earlier version left the account's `OrganizationId` in place, and such an account cannot be told apart from one that never had a membership. To stop it carrying that organization, add the membership back as `suspended`.

Once you create organizations, grant memberships **before** pointing a client or a relying party at one: an explicit selection demands an active membership, and a customer whose users have records but no memberships will be refused.

Sign-in rules and registration domains are off until configured. With none, every sign-in, registration and password reset answers as it did before, the session's `sign_in_method` claim changes no token, and an organization or connection stored before them reads back with no rule and no registration domains.
