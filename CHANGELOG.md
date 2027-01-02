# Changelog

## [Unreleased]

### Upgrading
- **`NdjsonUserImportStores` has a new `required` member, `Grants`.** A host that builds the import engine itself passes
  its `IGrantStore` there.
- **A host with its own authorize endpoint must extend a pushed request it accepts.**
  `ProtocolPushedAuthorizationService.LoadAsync` lengthened a request's life to 15 minutes before the issuer and
  organization were checked, and no longer does. Call the new `ExtendForInteractiveLegAsync` once the request is
  accepted, or it runs out 90 seconds after it was pushed.
- **`UserInviteOperations` takes two more constructor arguments,** an `ISsoDomainStore` and a `SignInRuleService`. A
  host that resolves it from the container needs no change.
- **Confirming an address that a directory changed now takes the address.** `PUT /api/v1/profile` with
  `emailConfirmed: true` (or `emailVerified`) opened such an account on the flag alone, so a form that sent the flag back
  with every save confirmed an address nobody had looked at. It now answers `409 confirmed_email_required` and applies
  nothing unless the new `email` field is the account's address; `email` never changes it.
- **`resend-invite` can answer `409 address_confirmation_required`.** Where a sign-in rule on the address's domain
  leaves out password, or a directory had changed the address and the domain is routed to a connection, it mailed a link
  to set a password that could not be used there, after removing the account's sign-in methods where no acceptance was
  on record. It now removes nothing and mails nothing. Where a directory had changed the address, confirm it. Otherwise
  the person signs in through the organization, where the rule allows a company connection and that connection may open
  the account: it lists the address's domain, or links accounts by address. Confirming the address sends nothing, and a
  resend after it answers `already_accepted`.
- **Confirming a passwordless-account claim now ends on choosing a password** (`Auth:AllowPasswordlessAccountClaim`).
  The password and names typed at registration are now discarded; before, they became the account's when its owner
  confirmed. The click leads to `/login/reset-password?p=...` (a JSON caller gets `setPasswordUrl` to send the person
  to), and forgot password mails a link to somebody who closed that page. A claim nobody confirmed is no longer mailed a
  reset link: the account's address gets one once a claim of it was confirmed, or from registering again. A `returnUrl`
  on a registered app's own origin is no longer carried past the click: as on a mailed reset link, a `returnUrl` is kept
  only where it leads back to this server, and otherwise the page gets the `continue_client` it named.
- **A claim begun on 0.33.0 can be left with no self-service way to a password.** Where
  `Auth:AllowPasswordlessAccountClaim` is off by now, asking for a password reset no longer finishes it, whether the
  emailed link expired, or had not and the person followed it and then closed the page that asks for a password: an
  administrator sets a password, or the person signs in through their company.
- **The SAML and OIDC login routes answer `429` past 60 requests a minute** for one connection from one source address.
  `GET /saml/{connectionId}/login` and `GET /oidc/{connectionId}/login` are anonymous, store a row on every hit and had
  no limit. Behind a proxy that is not declared, everybody shares one source address: see
  [Undeclared proxy](docs/configuration.md#undeclared-proxy-every-per-source-quota-is-shared).
- **The SAML logout route answers `429` past 60 requests a minute** for one connection from one source address, `GET`
  and `POST /saml/{connectionId}/slo` together. The budget is separate from the sign-in ones. Behind a proxy that is not
  declared, everybody shares it.
- **Tokens from before an address was proven stay refused after the proof.** Proving an address a directory had changed
  let earlier access tokens be accepted again and an earlier code or device approval be redeemed, and introspection
  never looked. Introspection now answers `active: false` while the address is unproven, and what came before the proof
  is refused at userinfo, token exchange, introspection and code, device and refresh redemption; a proof made before
  this upgrade recorded no time, so nothing is refused for it. The token endpoint refuses such a refresh, and a refresh
  of an account whose address is unproven (but for a token an administrator minted), also where the host resolves
  refreshes with an `IOidcSubjectResolver` of its own; there a consumed token of such a chain is answered the same way
  and not taken for a replay, so it ends no sign-in made since. That resolver need not return
  `OidcSubject.AddressProvenAt` or `OidcSubject.SignInMethod` from a refresh: the grant keeps what it has. A host that
  serves authorize from Authagonal.Protocol with a resolver of its own, beside this server's token endpoint, has to
  carry `OidcSubject.AddressProvenAt` over from the server's resolver. Without it, the authorization code of an account
  that was moved to another address and has since proven it is refused.
- **Introspection fails with `500 server_error` when a store cannot be read.** A revocation read that failed while a JWT
  was being judged was answered `{ "active": false }`, which a resource server takes to mean the token is dead. The user
  and organization reads that introspection now makes fail the request the same way. Ask again.
- **Userinfo and introspection drop the organization claims once the organization no longer stands for the person.** A
  token issued before somebody was removed or suspended went on answering `org_id` until it expired. Both now leave out
  `org_id` and `org_slug` (userinfo `org_name` and that organization's `groups` too), and introspection does so for a
  deleted account's token as well; the token stays valid, and an API that reads it itself still sees the claims. Both
  ask `IOidcSubjectResolver.ResolveExchangeStandingAsync`: a host's own resolver that does not implement it leaves
  nothing out, and one that does is now also called by userinfo and introspection, with an empty list of audiences. An
  organization that a token exchange transformer bound is the exception: see the next entry.
- **A token exchange whose transformer binds an organization now carries `org_bound_by_host`.** Userinfo and
  introspection report such an organization as the token says, without that membership check: also where the person has
  no membership of it that stands, or it has no record. **The host answers for ending it**: no change to a membership or
  an organization takes it off a token already issued. `org_bound_by_host` is a reserved claim name. Where the
  transformer binds another organization, an `org_slug` or `org_name` that still reads as it was handed over is no
  longer issued; set both for the organization you bind. An organization with the very same name as the one left
  therefore gets no `org_name`.
- **A host that switches new accounts off in `OnUserCreatedAsync` now has the first company sign-in refused.** Where the
  connection belongs to no organization, that sign-in went through. The company login is kept, so the person gets in once
  the account is switched on.
- **A domain claim added with `"verified": true` by a build from master before domains were re-checked lapses.** Such a
  claim kept a verification token whose record nobody was asked to publish, so the re-check finds nothing and lapses it
  after about a week. Remove the claim and add it again; no release wrote one.
- **A host with its own `IScimGroupStore`: implement `TryUpdateAsync` if the backend can write conditionally.** The
  client-scoped SCIM group `PATCH` now writes with it. Its default writes with `TryReplaceAsync`, so a group deleted
  under a `PATCH` stays deleted where the store implements `TryReplaceAsync`, but without a conditional write two
  `PATCH`es at once can still lose one's change.
- **A host with its own `IOrganizationMembershipStore`: a delete beside a write must not leave the row under the
  person.** Such a row reads as a membership, or as an invitation nobody can close. Write both rows so that a delete
  cannot fall between them, or read the membership again after writing the row under the person, and remove that row,
  only while it is still the one you wrote, if the membership has gone; `ReplaceIfUnchangedAsync` then answers false.
- **A host with its own `IMfaStore`: `StoreChallengeAsync` must replace what is stored under the id,** a consumed
  challenge included. A first enrolment that is undone stores its set-up token again; where that fails, the person has
  to sign in again for a new one.

### Changed
- **A company sign-in refused at a changed address names the administrator first.** The message now says to contact the
  administrator, or to reset the password with a link sent to the new address, which ends that company sign-in. The
  device page shows the reason, where it showed only "Sign in to continue".
- **The custom attributes of a self-service registration may take 12,000 characters in all,** counted as the JSON they
  are stored as (non-ASCII takes six each). One that would go over is dropped, as one over the other limits is; without a
  total, an account could be left with no room for the server's own records.
- **A provider's userinfo is asked less often.** An `email_verified: false` for a linked account with no acceptance on
  record is now remembered in memory for an hour. Linking a confirmed account lists its organizations once, not twice.
- **A SAML signature's `SignedInfo` may hold only what the XML Signature schema gives it.** That is
  `CanonicalizationMethod`, `SignatureMethod` and one `Reference`, with `Transforms`, `DigestMethod` and `DigestValue`
  inside it, each in the schema's order and with the schema's attributes, plus namespace declarations and the
  `InclusiveNamespaces` of exclusive canonicalization. No `xml:` attribute is accepted inside it. Any other signature on
  a response, an assertion or a logout message does not verify, and metadata carrying one is refused.
- **SAML XML may nest at most 32 elements deep** (it was 64), **and one element may carry at most 256 attributes,**
  namespace declarations included. This applies to responses, decrypted assertions, logout messages and metadata. A
  response over a limit is answered as unreadable XML is, pasted metadata is refused with a `400`, and a connection whose
  metadata URL serves such a document cannot sign anybody in.

### Fixed
- **A fetched metadata or OIDC document that starts with a byte order mark is read.** Microsoft Entra's SAML metadata
  starts with one: from v0.22.0 to v0.33.0, a SAML connection added with such a metadata URL answered its sign-in with
  `500`. Pasted metadata was not affected. OIDC discovery documents and key sets sent with the mark were refused and are
  now read, as are SAML responses and logout messages that start with a UTF-8 mark.
- **A first company sign-in whose adoption cannot be written is no longer answered `500`.** Where the account had been
  deleted, it was a JSON `404`. Both are now sent back with `oidc_error` or `saml_error`, with nothing linked and no
  session.
- **Two first sign-ins of one new person at once no longer answer one of them `500`.** The second looks the account up
  again and is judged as any later sign-in is. With `UseUpstreamSubjectAsUserId`, one that arrives while the account is
  still being written is sent back with `oidc_error`, to sign in again.
- **An account changed while a company sign-in was linking or joining it is noticed.** A deactivation, deletion or
  change of address landing then could leave the login linked, the invitation accepted or the browser signed in. The
  sign-in is now refused, the login it added is removed where the account is gone or has moved, and the membership or
  invitation it wrote is taken back. An invitation it had accepted is open again even where the member was written
  since, so an administrator who set the same member active in that instant sets them active again; a suspension stands,
  and so does a member removed and added again. A membership the sign-in made that somebody has changed since is left.
  An organization tag the sign-in had put back on the account comes off again with the membership. What the refused
  sign-in made or accepted is taken back also where another sign-in of the same person, or an invitation link they
  followed, relied on it in that instant: they are a member again at their next sign-in through their company, and until
  then, where the organization requires membership for tokens, such a session can be answered `access_denied`.
- **Nobody is left a member of an organization that is being deleted.** A membership written during the deletion is now
  taken back: the members API and an invitation answer `404 organization_not_found` (the invitation removing the account
  it made), a directory's create answers `404`, and a client-scoped SCIM create keeps the account without the
  organization. A sign-in that would have made the membership is refused, as for any organization that is gone.
- **A membership deleted while it was being written no longer leaves a row under the person.** Where an organization was
  deleted as a member was added or changed, the person could keep its row; an invited one read as an open invitation
  that could not be closed, and stopped a directory moving their address. Rows already left are not removed. On Azure
  Table Storage, adding a member whose membership is removed as it is written now answers `409 membership_changed`. A
  company sign-in, an automatic join and a directory's create leave such a removal standing; the directory's create
  answers `503`, to be sent again.
- **A restore from the change log no longer brings back the row under a person for a membership deleted as it was
  written** (Azure Table Storage). The log's last word could be the write, for a row that was gone. A row a restore has
  already brought back is not removed.
- **A directory `DELETE` no longer writes back a member an administrator removed while it ran.** Where the row keeps
  changing, it answers `503`.
- **Two SCIM group `PATCH` requests at once from a client-scoped token keep both changes.** One lost its members with no
  error. Where the group keeps changing under a request, it answers `503`. A group store of your own needs a conditional
  `TryUpdateAsync` for this (see Upgrading).
- **Adding back somebody removed before their organization was renamed tags them with the organization's id.** They got
  the old display name, which no longer named it.
- **A lapsed domain no longer lets a directory with `Scim:DeactivateAccounts` close an account it only invited.** It
  could be the account of the domain's new holder. Accounts the directory made, people who accepted and domains that have
  not lapsed are as before.
- **A deleted organization's invitation no longer holds the address of an account in use.** The person's own directory
  could not move the address, though the account had accepted, signed in, or been made by that directory. A directory
  that deletes a person and creates them again also still counts as having made the account, as does one whose member an
  administrator removed.
- **Azure Table Storage: an over-long paging cursor is `400 invalid_cursor`.** On the organization and member listings, a
  made-up cursor longer than a key can be was answered `500`.
- **A factor deleted by a session the account has moved past is put back.** A password session signed in while the first
  factor was being turned on could delete it, switching multi-factor off after the owner was told it had worked. That
  delete is now answered `401` and the factor stays.
- **A first enrolment that cannot turn multi-factor on is undone.** It answered `500` and left the factor active with
  multi-factor off. The factor is now removed where the write that turns multi-factor on is refused or fails, where a
  read before that write fails, and where the write that activates the factor fails after reaching the store and
  multi-factor is not on by then. A refused write answers `409 concurrent_update`, and the set-up page asks the person to
  try again, with the same session or set-up token; any other failure is answered as it was. Once the write that turns
  multi-factor on has gone through, the enrolment stands: a later failure, a dropped connection included, leaves the
  factor and multi-factor on, the person signs in with the factor, and `OnMfaEnrolledAsync` runs for it. Where the
  password was set or reset before that write, the factor is removed whether or not anything then fails, and a session or
  set-up token from before stays refused. A factor another sign-in enrols meanwhile counts: removing a failed one leaves
  it, and multi-factor on for it, while the password and address are unchanged, and an enrolment that finds its own
  factor gone with another authenticator app or passkey stored leaves multi-factor on and answers `400 setup_expired`.
- **The forced set-up page offers sign-in when its set-up token no longer works.** Reloading it showed only a generic
  error.
- **Authenticator set-up is limited separately for sessions and set-up tokens:** starting one, 10 in 30 minutes each,
  and confirming one, 10 a minute each. A signed-in session could use up the limit the owner needed.
- **Confirming a passkey removes unfinished authenticator set-ups,** as confirming an authenticator does.
- **Fewer refresh retries are taken for replay on a slow server or with no signing key.** A retry is judged against the
  reuse window on when it arrived, so the time its own reads of the grant and the account take does not count. Its client
  authentication and a host's `OnTokenIssuedAsync` still do, as does the time the first request takes after reading the
  token, from which the window runs. The busy `503` is sent only to a retry that arrives with at least 6 seconds of
  window left, and after a slow write only while more than 4 are left. A server with no key asks the retry back after 30
  seconds where the window will still be open then, and otherwise after 2, running that token's window on once where even
  that is too long; a retry it cannot make room for is `invalid_grant`. The ID token is also signed before anything is
  written.
- **A refresh retry by a user who has lost every role its scopes need no longer signs them out elsewhere.** It was
  handled as replay; it is now `invalid_grant`. A deactivated or deleted account is still revoked.
- **The log limit on refusals for a missing signing key is per issuer,** up to 1,000 of them. One tenant's line hid
  another's.
- **SQLite rate limits hold through a burst.** With another process writing the database, queued counts ran out of time,
  were counted in the instance past the budget, and the store was logged as unreachable. Waiting counts are now written
  in one transaction.
- **An older request no longer signs a newer sign-in out,** with server-side sessions. A renewal could send its cookie
  for a session already removed, and a sign-out of a session signed in over deleted the newer cookie. Both now leave the
  newer one.
- **A refused revocation at BFF sign-out is logged, and a `429` is tried again.** A 429 or 5xx is retried once, after the
  `Retry-After` asked where it fits in 2 seconds; any other refusal logs its status. `OidcClient.revoke` now rejects on a
  429, and an `ITokenClient` of your own should throw on one as on a 5xx.
- **An NDJSON import that switches an account off ends the links mailed to it.** With `--OnDuplicate update`, reset,
  invitation and verification links stayed and worked again once the account was switched back on. The account also gets
  a new security stamp, so cookie sessions and pending sign-ins from before stay ended once it is switched on again.
- **Azure Table Storage: an account with a very long name can be saved, renamed and deleted.** A name too long for a row
  key was refused after the profile had been written. Keys that already fit are unchanged.
- **DynamoDB: an account with a very long name can be saved, renamed and deleted.** A name too long for a sort key was
  refused after the profile had been written, and the account could then not be deleted. Names that could be saved
  before are keyed as before. Without an `IIndexTokenizer`, a search by more of such a name than its key holds, close to
  1,000 bytes, does not find it. A search text over 1,024 bytes matches no name, and up to about 2,000 bytes no longer
  fails the search.
- **Azure Table Storage: an account id holding `/ \ # ?` or a control character works.** With
  `UseUpstreamSubjectAsUserId`, such an account could not be created or given a membership. Every id that could be
  stored before keeps its key, except one that reads as the encoded key of another, digest included. An id holding `/`
  still cannot be addressed by admin routes that take it in the path.
- **A factor being confirmed while the account's password is set or reset is not kept.** The authenticator app or
  passkey could be left stored on the account. It is now removed and the confirm answers `401`; recovery codes left
  from an earlier authenticator do not keep multi-factor on after it. A delete of a factor that overlaps its first
  enrolment no longer leaves the factor stored with multi-factor off.
- **A reset of an account with an unproven change of address removes the second factors again where the address was
  proven while it ran.** They are removed after the password is written, and sessions begun since that write end.
- **`/health` judges every active signing key.** It read only the one the store handed out first, so an unreadable
  key beside a readable one could be reported Healthy. It now answers Degraded while another active key signs, and
  Unhealthy when none does.
- **A merge refuses a data file holding another number of rows than its manifest records.** A file cut off at a line
  end was merged, and the loss stopped showing.
- **Device approval counts the roles a SCIM group mapping grants.** For a device client restricted to one organization,
  the approval screen and the approval dropped a role-gated scope for a role that only a group mapping gave, though the
  device's token carried the role. They now count it, as `/connect/authorize` does.
- **A refused group member is withdrawn while a directory keeps patching the group.** After a change whose process stopped
  before its confirm, each partial `PATCH` of an organization's SCIM group that named the refused person and somebody new
  restarted the five minutes the old change counts as under way, so the person stayed in the group.
- **The sign-in page no longer looks up an address that has been edited since.** Leaving the field and changing the
  address at once could show the earlier address's company sign-in button over the new one.

## [0.33.0], 2027-01-01

### Upgrading
- **A SCIM add that a build from master left unfinished is not resumed by itself.** The two marks an unfinished add
  leaves on an account have new names under `authagonal:server_record_no_registration_can_write:`, and the earlier
  ones are no longer read. No release wrote them. Where the person's row already says they are active, the provisioning
  apps are asked when the directory sets them inactive and then active again. Where the create left no row and the
  account's address is in another organization's domain, the create is answered `409` until the account is removed.
- **Finish an unfinished Duende migration first.** If a migration run from an earlier release or build stopped, or failed
  before its MFA pass finished, finish the migration with this release's CLI before the upgraded server takes sign-ins.
  Users that run wrote can have MFA on and no factor, and until an MFA pass succeeds this release offers them a new
  set-up after their password, after which the source's authenticator is never imported. The hosted runner cannot do
  this, because it runs after the server is listening. To see whether you are affected, and what to do if the CLI cannot
  write your target, see "Before you upgrade" in `docs/migration.md`.
- **Remove a `ProvisioningApps:{id}:TryTimeoutSeconds` of zero or less from configuration before upgrading,** where
  apps are read from configuration. The host now refuses to start, naming it. Such a value gave a Try no time: zero
  cancelled it as it was being made, and a negative number failed it. With an `IProvisioningAppStore` registered, as
  the Azure, AWS and SQL providers do, the section is not read and the host starts as before.
- **Finish the upgrade before a directory sends a very large group to Azure Table Storage.** A SCIM group of more
  members than one table property holds (about 900) is stored across several, and a node on v0.32.0 or earlier reads,
  and writes back, only the first part of it.
- **While v0.32.0 nodes run beside upgraded ones, an unfinished authenticator set-up can be left on an account.** An
  upgraded node no longer removes an earlier unfinished set-up when another begins, and a v0.32.0 node confirming one
  leaves the others. If the authenticator is then removed on a v0.32.0 node, that node can ask the account for a second
  factor it does not have. An upgraded node offers a new set-up, and an administrator's MFA reset clears it.
- **Finish the upgrade to stop two things v0.32.0 nodes still do.** They send the attributes beginning `authagonal:`,
  the server's own notes on an account, to provisioning apps with the account's other attributes. A member removed
  from an organization on such a node stays in that organization's SCIM groups.
- **Before a directory moves a whole company to a new domain, add that domain to their connection.** A SCIM change of
  address now signs the person out, and they get back in by a company sign-in that proves the new address (see "An
  address a directory changes" under Changed). A connection whose `AllowedDomains` does not list the new domain
  refuses them, as it refuses anybody at a domain it does not list. For an organization, verify the domain too: its
  directory leaves an address at a domain it has not verified unconfirmed.

### Added
- **`alreadyExists` in a provisioning app's `/try` answer.** An approved answer with `alreadyExists: true` says the app
  held the user before this transaction (people brought over by the migration tool, for one). A transaction that then
  fails sends that app `/cancel` and never `DELETE`. Absent means `false`. A host whose app already holds its migrated
  people must answer it, and a successful `/confirm` means the app holds the account, whatever it answered to `/try`.
  See [TCC Provisioning](docs/provisioning.md#apps-the-user-already-had).
- **`IssuerAliases`: one instance answers at extra host names, each as its own issuer.** Apps built for an old sign-in
  address keep signing in against the same instance: a request at an alias host gets that host as its discovery
  `issuer`, endpoints, `jwks_uri` and token `iss` (and its own API bearer scheme), while the instance's own `Issuer`
  host is unchanged. Off until `IssuerAliases` is configured; see the Configuration page for the startup checks, cookie
  and `LoginAppUrl` rules, and the upstream `{alias}/oidc/callback` registration.
- **Organization events.** A host turns them on with `services.AddAuthagonalOrganizationEvents<TSink>(configure)`, where
  `TSink : IOrganizationEventSink` (`Authagonal.Core.Services`, `Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)`).
  Every change to an organization, a membership or a domain, whatever made it (the admin API, invitations and their
  activation, auto-membership, organization-scoped sign-in, SCIM, account purge and the operations a host calls), is
  recorded in the host's own store and then handed to the sink, one event at a time in commit order. The ten types are
  `organization.created`, `organization.updated`, `organization.deleted`, `organization.member.invited`,
  `organization.member.joined`, `organization.member.suspended`, `organization.member.removed`,
  `organization.member.roles_changed`, `organization.domain.verified` and `organization.domain.removed`
  (`OrganizationEventTypes`). Each `OrganizationEvent` carries the `OrganizationId`, a unique `Id` that is stable across
  redelivery, a per-subject `Version` and the subject's state after the change (before it, for the three removals).
  An event is recorded before it is delivered, delivered only once the change is stored, retried with a backoff until the
  sink returns, and may be delivered twice, so a consumer applies it by `Id` and keeps the state of the highest `Version`.
  `OrganizationEventOptions` sets `PendingTimeout` (30 seconds), `PollInterval` (2 seconds), `RetryInitialDelay` (1 second),
  `RetryMaxDelay` (5 minutes) and `Retention` (30 days). Call it after `AddAuthagonal` (or `AddAuthagonalCore`) and the
  storage provider's registration: it decorates the organization stores registered at that moment and throws
  `InvalidOperationException` naming the order when either is missing. Without the call nothing is recorded or
  dispatched. A re-check that only records when a domain was last found or missed fires no event; a lapse, and its
  lifting, are `organization.updated`. See [Organizations](docs/organizations.md#organization-events).
- **`IOrganizationEventStore` on every provider.** `Authagonal.AzureProvider` (tables), `Authagonal.AwsProvider`
  (DynamoDB) and `Authagonal.SqlProvider` (Postgres and SQLite) each keep events in their own store, and
  `Authagonal.Server` has an in-memory default. The tables are created when events are first used, never at
  registration, so a host that does not turn events on gets no new table.
- **`GET /api/v1/organizations/{id}/events?cursor=&limit=`.** The organization's recorded events, newest first, as a
  page `{ items, nextCursor }` paged like the members listing, behind the admin policy; `404` with `organization_events_not_enabled`
  when events are not turned on. A deleted organization's events stay readable until they are purged, and
  `organization_not_found` answers only for an id with no organization, no cursor and no events.
- **`AuditEntry` and `OrganizationId` on audit rows.** `IAuditLogger` gains a default member
  `LogAsync(AuditEntry entry, CancellationToken ct = default)` that forwards to the six-parameter `LogAsync`
  unchanged. `AuditEntry` carries `Actor`, `Action`, `EntityType`, `EntityId`, `Detail` and `OrganizationId`, and every
  row the library writes about one organization (the `organization.*` actions, `scim.organization_member_added`, and the
  SSO connection and SCIM token rows of a connection or token bound to an organization) goes through it with
  `OrganizationId` set. A logger that does not override the member sees every row as before.
- **Roles at authorize.** A scope gated by `Scope.AllowedRoles` is now checked at `/connect/authorize` against the roles
  the token will carry wherever an organization is explicitly selected (the `organization` parameter, an
  organization-scoped SSO connection, or a single-entry client restriction): the account's own roles, those a SCIM
  group mapping grants and those of the `active` membership of that organization, as it already is at refresh. With
  none selected the gate sees the account's own roles alone, as before; a missing or `invited` membership that automatic membership will join counts the
  roles the joined row will carry, worked out in memory. The organization roles, `Member`, `Administrator` and `AccountOwner`,
  are held as membership roles with no new role model. An organization inherited from `AuthUser.OrganizationId`
  contributes none, a device client restricted to exactly one organization has that organization's membership roles counted at its approval gates, and a host that selects no organization sees no difference at authorize.

- **A user the Duende source flags `ChangePassword` must change their password at their first password sign-in.** The
  migrator reads the optional `ChangePassword` column of `AspNetUsers` (a `bit`, or an integer type where non-zero is
  set; an absent column or a NULL is clear) onto the new `AuthUser.PasswordChangeRequired`, which all three stores keep.
  A password sign-in by a flagged user issues no session: once the password, and any MFA step the user has or must
  enrol, are right, the answer is `403` `password_change_required` with a single-use `resetToken`, minted as a
  forgot-password email's token is, and a successful reset clears the flag. `POST /api/auth/mfa/verify` and the TOTP
  and WebAuthn setup confirms give the same answer when they finish a password sign-in. SAML, OIDC and passkey sign-ins
  are not gated, and a host with no flagged user sees no change.
- **The login app takes a `password_change_required` answer to its reset page.** From the sign-in, MFA challenge and
  MFA setup pages it goes to `/reset-password?p=<resetToken>&reason=password_change_required`, which says why the user
  is there, in the new `passwordChangeRequired` string of all eleven locales. Any other failure stays on its own page.
- **`PhoneNumberConfirmed` comes across in a Duende migration, and the admin API shows it.** The optional column is read
  as `ChangePassword` is, and the new `AuthUser.PhoneNumberConfirmed` is kept by all three stores. `phoneNumberConfirmed`
  is returned by the admin API's get, list, search, by-email and update answers, and list and search (and by-email) now
  return `phone` too. Tokens and userinfo do not change: `phone_number_verified` is not emitted.
- **The Duende migrator reads every claim type whatever its case.** Claim types compare ignoring case, so `Company`,
  `company` and `COMPANY` all set the user's company name, and any other claim type, `Industry` for one, comes across
  as one custom attribute however each row spells it. Claims are read in claim-`Id` order and the last row of a type
  wins, spelling and value both.
- **The suite migrates a Duende source whose `DateCreated` is `datetime`, one whose is `datetime2`, and a database
  with a case-sensitive collation**, each with nothing lost.
- **Deletes a failed provisioning transaction could not make are owed, and a retrier pays them.** A compensating
  `DELETE {callback}/users/{id}` the app does not answer `2xx` or `404` is sent once more at once, and if that fails too
  it is recorded as owed in the new `IOwedCompensationStore` (the `OwedCompensations` table of the Azure, AWS and SQL
  providers, and one of the backup tool's default tables). `OwedCompensationRetrier`, registered by `AddAuthagonal`,
  sends it again with a backoff from one minute up to an hour until the app answers, and never gives up. An owed delete
  is never read as the user being provisioned into that app.
  On DynamoDB the table is made when the first debt is recorded, not at startup. A host whose role may not create
  tables makes `OwedCompensations` itself (partition key `pk`, sort key `sk`, both strings) before it configures a
  provisioning app; without the table a debt cannot be recorded.
  A host that composes with `AddAuthagonalCore` and registers no `IOwedCompensationStore` has no way to owe one: a
  compensating DELETE that fails twice is only logged at Error and dropped, and the app account must be removed by
  hand. Such a host should register an `IOwedCompensationStore`. A transaction clears the debt owed for a user and
  app just before it confirms that app, and the retrier re-reads a debt before it sends, removes or reschedules it,
  so a late retry cannot delete an account a newer transaction made.
- **Per-organization sign-in rules.** An organization can say which sign-in methods its people may use: `password`,
  `passkey`, or any tenant-level OIDC or SAML connection or its own (the host's Microsoft, Google and Apple sign-ins
  are OIDC connections). Microsoft can be pinned to Entra tenant ids (`tenantPins`, against the id_token's `tid`) and
  Google to the organization's verified domains (`hostedDomainPins`, against `hd`). The rule is `Organization.SignInRules`
  and is set with `GET`, `PUT` and `DELETE /api/v1/organizations/{id}/sign-in-rules` (400 `methods_required`,
  `unknown_method`, `invalid_pin` or `invalid_tenant_id` for a malformed one; 404 `sign_in_rules_not_found` when
  there is none), shown as `signInRules` on the organization, and stored on the Azure, SQL and DynamoDB stores; a row
  written before reads back with no rule. An address is held by the longest verified domain of an organization that
  has a rule, whether or not the organization is enabled. A host that configures no sign-in rules behaves exactly as
  before.
  A seeded connection whose id is `password` or `passkey` is still seeded; its sessions are marked as that
  connection's, never as the built-in method, so a rule refuses them.
- **Sign-in rules are enforced at every way in, and say why.** Password login, passwordless passkey completion,
  registration, forgot password and reset password (which invitation acceptance goes through) answer `403` with
  `sign_in_method_not_allowed` or `sign_in_account_not_managed`, an English `error_description` naming the allowed
  methods, and `allowedMethods`; the OIDC callback (with its `tid` and `hd` pins) and the SAML ACS refuse by
  redirect, before any user is created, to the sign-in's own return address. In the ordinary flow that is
  `/connect/authorize`, which sends the login app `?error=<code>` without the description; a sign-in started with
  `idp_hint`, or routed to an organization's connection before anyone signed in, returns the error to the application
  instead, on its `redirect_uri`. Registration under a rule that leaves out
  `password` and allows exactly one external method answers `409 sso_required` toward it, with the address as `loginHint`.
- **Sessions are checked against the rule again.** A session remembers how it signed in as a `sign_in_method` cookie
  claim and `OidcSubject.SignInMethod`, neither ever put on a token. At `/connect/authorize` a session whose method is
  no longer allowed is signed out and sent to sign in (`login_required` under `prompt=none`); a refresh is refused
  (`OidcRejection.AccessDenied`, the grant kept, so the session returns when a rule allows its method again; the
  rejection sets the new `OidcSubjectResult.Rejected.KeepsGrant`, off by default, so a retry inside the reuse grace
  window keeps it too); approving a device code re-checks the approving session the same way; a token minted by
  `POST /api/v1/token` is exempt.
- **`GET /api/auth/sign-in-methods?email=`.** An anonymous lookup, read from the address's domain alone, of the methods
  a sign-in rule lets an address use: `{ restricted, methods: [{ id, type, name }] }`. The login app uses it to show
  only those methods, with a notice that the organization limits how its people sign in, and shows each refusal's
  reason in all eleven locales. `Cache:SignInRulesCacheSeconds` (default `30`) is how long a process reuses its snapshot
  of the organizations' rules and verified domains.
- **`RegistrationDomains` on tenant-level connections.** A tenant-level OIDC or SAML connection can list
  `registrationDomains` (set and read through the connection admin API; 400 on an organization's own connection):
  an address in one of them, or a subdomain, is sent to that connection at registration with `409 sso_required`, so a
  default connection by domain is configuration. An organization's rule holding the address decides first: one that
  allows `password` registers it, and one that leaves it out answers by its own methods. It never refuses a password
  sign-in.
- **A domain can be recorded as verified without a DNS proof.** `POST /api/v1/organizations/{id}/domains` takes
  `"verified": true`, which stamps `VerifiedAt` at once on a new claim or an existing unverified one, for a host that
  holds its own proof or is carrying verified domains in from another system; another organization's domain is still
  `409 domain_taken`. `OrganizationOperations.AddDomainAsync` takes an optional `verified`. Such a claim keeps no
  verification token, so the re-check leaves it alone.
- **Branding sets: a client can wear its own login pages.** A host defines named sets in a `BrandingSets`
  configuration section or through `/api/v1/branding-sets`, and each client names at most one (`brandingSet`). A
  person signing in to that client sees the tenant's branding, then the set, then the organization's, field by field.
  A set changes no email. Off until a set is configured and a client names it. The store,
  `IBrandingSetStore`, is optional: the Azure, AWS and SQL providers register one, and a host whose own provider
  registers none starts and serves as before. The new table is `BrandingSets`, one of the backup tool's default tables.
  On DynamoDB it is made when the first set is written, not at startup, so a host with no sets needs no table and no
  permission to make one; a host that provisions its tables itself needs it before it defines a set. See [Branding](docs/branding.md#branding-sets).
- **Organization-scoped SCIM.** A token made with `organizationScoped: true` and an `organizationId` reads and writes
  that organization's members and groups only. Every credential of one organization sees the same ones. Deleting an
  organization also deletes its SCIM groups and revokes its organization-scoped tokens. Nothing is scoped until a
  host makes such a token or configures an issuer. Such a token's value begins `authagonal_org_`, and a node on
  v0.32.0 or earlier answers it `401`. See `docs/scim.md`.
- **`Scim:ExternalIssuers`: an identity provider's own access token is accepted,** beside library tokens, and
  confined to the organization that holds its tenant. Microsoft Entra's v1 tokens are one example. Empty by default.
  A misspelled key under it stops startup.
- **`GET`, `PUT` and `DELETE /api/v1/organizations/{id}/scim`** set an organization's SCIM tenants, `roleMap`,
  `defaultRole` and `groupRoles`. The host's defaults are `Scim:RoleMap` and `Scim:DefaultRole`. A tenant belongs to
  one organization (`409 scim_tenant_taken`).
- **A directory manages members, not accounts.** Organization-scoped SCIM lists every member, adds people whose
  `userName` is in the organization's verified domain, and writes a shared account's name, language and email only
  where the organization has shown the person is its own. A membership records `userName`, `externalId` and
  `createdAccount` (`scim`). A domain whose claim has lapsed adds nobody new (an active member the directory names for the
  first time is linked), and an address in it is not confirmed.
- **`Scim:DeactivateAccounts`** (default off). On, `active: false` and `DELETE` from an organization's directory also
  close the accounts it manages, and `active: true` opens them.
- **Apps are asked before SCIM lets somebody into an organization.**
  `IProvisioningOrchestrator.ProvisionOrganizationMemberAsync` runs Try and Confirm with the organization's id. An
  app's refusal reaches the directory as `400` with its reason (`ProvisioningException.Refused`). The default member
  keeps an existing orchestrator compiling, but does not tell the apps the organization.
- **Group roles.** An organization's SCIM groups can give roles, held as `OrganizationMembership.GroupRoles` beside
  `Roles`. Both count in tokens, at authorize and in organization events, and the members API returns both.
- **`ReceiveGroups`: group callbacks.** A provisioning app that sets it receives `/groups/try`, `/groups/confirm`
  and `/groups/cancel` for an organization's SCIM groups, and can refuse a change or single members.
- **New store members, each with a default implementation:** `IOrganizationStore.FindByScimTenantAsync`,
  `IOrganizationMembershipStore.SetGroupRolesAsync` and `IScimGroupStore.TryUpdateAsync`.
- **Further new members, each with a default implementation.** `IUserProvisionStore.HoldAsync`, `GetHoldsAsync` and
  `ReleaseHoldAsync`: the defaults keep holds in one process, so a store shared by several servers overrides all three.
  `IOrganizationMembershipStore.ReplaceIfUnchangedAsync`: the default compares, then writes, which leaves the moment
  between the two open. `IProvisioningOrchestrator.AbandonAllAsync`: the default calls `DeprovisionAllAsync`.
  `ITenantContext.PrimaryIssuer`: defaults to `Issuer`; a context whose `Issuer` follows the request's host answers its
  main issuer here. `ISqlDialect.KeysCanHoldNul`: defaults to `true`; the PostgreSQL dialect answers `false`. The Azure
  Table, DynamoDB and SQL stores override the store members. Update Member
  (`PUT /api/v1/organizations/{id}/members/{userId}`) answers `409 membership_changed` when the membership changes
  under each of its five attempts to write it.

### Changed
- **An address a directory changes has to be proven before the account opens again.** A SCIM `PUT` or `PATCH`, from a
  tenant's directory or an organization's, that gives an account another email address does not say whether one person
  was renamed or the account was handed to somebody else. It now signs the person out: sessions, refresh tokens and
  links already mailed end, as at a deactivation. From then on nothing the account had before opens it, neither its
  password, a passkey, a company login nor a token, until the new address is proven. A change of letter case is not a
  move, and an account moved back to the address it was last proven for opens as before. `EmailConfirmed` and
  `email_verified` are decided as they were.
  - **What people do next.** Somebody with a company login signs in through it once. Where the provider sends the new
    address, and the connection could attach a login it has never sent before to the account at that address, or is
    trusted for the address, the account opens with its password, passkeys, second factors and logins as they were.
    Anybody else asks for a password reset, which is mailed to the new address, for an account with no password too. A
    reset, a first sign-in by a login the account did not have, or a password claimed by registering counts as
    somebody new: the earlier password, second factors, passkeys and company logins are removed first. A company
    login being removed that way opens no session, also where its sign-in ran at the same moment.
  - **Where no password can sign in at the new address, those others need an administrator to confirm it.** That is
    where its domain is routed to a company connection, or the organization's sign-in rule leaves out password. A
    reset would only take the company login away there. So none is mailed, and the answer is the one any address there
    gets; registering claims nothing; and a link mailed before the domain was routed is refused with
    `address_changed_contact_admin` while the account has a company login or a second factor to lose. It removes
    nothing then, and stays good. The link of `resend-invite` works on a routed domain as before. Under a sign-in rule
    that leaves out password, `resend-invite` removes the account's sign-in methods and its link is then refused with
    `403 sign_in_method_not_allowed`.
  - **What they are answered until then.** The right password, or a passkey, gets `403` with the new error
    `address_changed` and a message saying to reset the password. A wrong one is answered as before. A company login
    that does not prove the address comes back to the sign-in page with `error=address_changed`, or to the
    application, with an `error_description`, where the application or its organization chose the connection. A login
    page of your own needs a text for that code. A token from before is refused with `invalid_grant`, and by
    `/connect/userinfo` with `401`; an API that checks access tokens by itself accepts one until it expires. The
    login app shows the `address_changed` answer with a link to the password reset. Where no password can sign in at the
    new address, a company login gets `address_changed_contact_admin` instead, and so does a passkey under a sign-in
    rule that leaves out password and still allows passkeys, with a message saying to contact the administrator, and the
    login app shows no link with it; a login page of your own needs a text for that code too. A passkey on a domain
    routed to a company connection is answered `409 sso_required`, and one under a rule that leaves passkeys out
    `403 sign_in_method_not_allowed`, as for any account.
  - **What an administrator can do.** Confirm the address: `PUT /api/v1/profile` with `emailConfirmed: true`, also
    where it already reads as confirmed, or `POST /api/v1/profile/confirm-email` with the token mailed to it. That
    opens the account again and keeps everything on it. Sessions and refresh tokens are not kept: here, and at the
    company login that opens the account, any that outlasted the change of address is ended first, with the access
    tokens it gave. Where that fails the account stays closed and the next try does it again. Confirm it where the
    provider goes on sending the old address, or where the person also belongs to another organization and their
    connection's domain is not verified. A form that sends `emailConfirmed: true` back with every save does the same.
    `resend-invite` starts the account afresh and mails the link, where it answered `already_accepted`. A password an
    administrator sets does not prove the address, nor does the link of `send-verification-email` when the person
    follows it.
  - **Give a new person a new directory entry.** An entry renamed from one person to another can keep the identifier
    the provider signs in with, and is then taken for one person's new name: the first company sign-in opens the
    account with the earlier person's password, passkeys and second factors still on it. Remove the entry of whoever
    left and add another.
  - The account carries the custom attribute
    `authagonal:server_record_no_registration_can_write:address_moved_not_proven` meanwhile. Where its other
    attributes leave no room for that, the change of address is refused with SCIM `400` `invalidValue` and nothing is
    written, except that a request which sets the person inactive still does, and the address stays. A tenant's
    directory has the rest of such a request applied also where the person was inactive already. Accounts a directory
    moved before the upgrade are left as they are.
- **A failed Try sends `/cancel` to every app already tried.** The app whose Try was refused, failed or timed out is
  now cancelled as well as the apps whose Try succeeded: it may have done work before the answer reached us. A
  `/cancel` that fails is sent once more and then logged, as the app's own expiry of unconfirmed records covers it.
- **A failed `/confirm` is compensated.** The failing app and every app not yet confirmed are sent `/cancel`, and the
  failing app and every app confirmed before it are sent `DELETE`. A failure after the confirms, writing the provision
  records or saving the values the apps merged onto the user (which used to be logged and swallowed), compensates the
  confirmed apps the same way. An app the user already had a provision record for (a forced reprovision) is sent
  `/cancel` and never `DELETE`.
- **The five callers that create a user share one rollback.** Register, admin create, SAML ACS, OIDC callback and SCIM
  POST now call `ProvisioningRollback.RollBackAsync`, which removes the user's provision records, the SCIM external-id
  index entry the create set, and the user, on `CancellationToken.None`, so the user ends up in Authagonal and every
  provisioned app or in none. Each caller keeps its own answer: `422 provisioning_rejected` for register and admin
  create, `400 provisioning_rejected` for SAML and OIDC, SCIM `400` `invalidValue`.
- **The documentation no longer lists role-gated scopes at authorize, and organization events and audit, as not
  supported.** `docs/organizations.md`, `docs/admin-api.md` and `docs/extensibility.md`, and their translations, describe
  the roles, the events, `AuditEntry` and the events route above.
- **Emailed links and their landings keep the sign-in, on every host, with branding sets or without.** The
  password-reset link adds `returnUrl` when it is a path on this server or a URL of the issuer's origin of at most 2048
  characters and names no pushed `request_uri`, and otherwise `continue_client` when the sign-in names a client. Every `/login` address a confirm-email
  link leads to, failed ones included, adds the `continue_client` and `returnUrl` its token names. The login app keeps
  them, and the device page's `client_id`, on its own links, the set-up page's link to sign-in included.
- **A cancelled external sign-in keeps its `returnUrl` on a host with branding sets.** When an OIDC provider answers
  with an error and the `state` matches the browser's cookie, the `/login` landing adds the sign-in's `returnUrl`. The
  state and the cookie are left as they were, so pressing Back to the provider and completing there still signs in.
  `IOidcStateStore` gains a default member, `PeekAsync`, which reads a state without consuming it; a store that does not
  implement it lands without the `returnUrl`. A host with no branding sets lands as before.
- **`verification_uri_complete` names the client when the client has a branding set**, as `client_id`, and `/device`
  passes it on to the login app. Other clients' URIs are unchanged.
- **A store failure while a SCIM token is checked answers `503`** with `Retry-After`, where it was an unhandled
  `500`.
- **Eight new fields show with nothing configured:** a client has `brandingSet: null`, an organization has
  `signInRules: null`, a SAML or OIDC connection has `registrationDomains: []` and
  `allowUnstatedAuthTime: false`, a listed SCIM token has
  `organizationScoped: false`, a listed provisioning app has `receiveGroups: false`, and an admin user answer has
  `phoneNumberConfirmed: false` (get, list, search, by-email and update) and, where it had no `phone` before (list,
  search and by-email), `phone: null`.
- **The login app is on i18next 27 and react-i18next 18** (from 25 and 15), which clears the open i18next advisories.
  Its wording is unchanged in all 11 languages. Both packages ask for Node 22 or later when `@authagonal/login` is
  installed, and a host that calls the exported `i18n` directly should read i18next's migration notes for 26 and 27.
- **`Cache:CorsCacheMinutes` defaults to 5 (was 60), and is now the oldest a cached origin list may be when served,**
  including while the client table cannot be read. Each node reads the whole client table that much more often. A value
  above 5 logs a warning at start. The node that takes a client write drops its own cached list whether or not the change
  can be announced; an announcement that cannot be published logs a warning and is published again in the background.
  While a list is being refreshed, other requests are answered from the cached one, up to its maximum age, and a read
  that failed is not repeated for 5 seconds while that list is young enough to serve. Requests already waiting for a
  list share the one just read even when a client write announced meanwhile keeps it from being cached; a request
  that came in after the announcement never gets it.
- **DynamoDB reads the client list with strongly consistent reads,** so a list rebuilt straight after a client write
  contains it. Every caller of the list (CORS origins, the account and admin client lists, the MFA status page, the
  startup secret-hash check, the Duende migration) now uses twice the read units for it.
- **The organization that has verified a domain now decides what other connections may do with an address there.** On a
  first federated sign-in (SAML or OIDC), a connection of another organization neither adopts an existing account at
  that domain nor creates one (`access_denied`). A tenant-level connection that names no domain in `AllowedDomains` does not
  adopt there either, and creates the account with `EmailConfirmed` false. The organization's own connection, and a
  tenant-level connection that lists the domain, behave as before, as do accounts already linked to the upstream subject
  and domains nobody has verified. A disabled organization's verified domains count, and if the organizations cannot be
  listed the domain is treated as verified by another one.
- **An organization's own connection no longer adopts another organization's account.** On a first federated sign-in
  (SAML or OIDC) it is refused (`access_denied`) when the existing account has an active, suspended or invited
  membership of another organization, or an `organizationId` tag that is neither this organization's id nor the legacy value it was
  backfilled from, unless this organization has verified the address's domain and that claim has not lapsed. An invitation to this organization does
  not lift it, and unreadable memberships refuse. Accounts already linked to the connection, and connections that
  belong to no organization, are unaffected. Check for stale tags before relying on such a connection to adopt
  accounts: a tag no organization answers to counts as another's.
- **An OIDC provider that sends `email_verified: false` no longer adopts an existing account.** A provider that sends no
  such claim is unaffected. The claim is read from the id_token and, when the id_token carries the address without it,
  from the userinfo endpoint, which a first sign-in that would adopt an account, and a later one that would record the
  account's address, now call. Nor does one create an account
  where the id_token says `email_verified: false` and names no address, and userinfo supplies the address and says it is
  verified: that first sign-in, let through before, is answered `access_denied`.
- **Adopting an account that never confirmed its address now removes what could sign in to it before:** its password and
  staged password, second factors and recovery codes, other external logins, refresh tokens, tracked access tokens and
  other grants. Its security stamp is rotated, which ends its cookie sessions at their next revalidation
  (`Auth:SecurityStampRevalidationMinutes`, 30 by default). If any step fails the account is not adopted. An account
  with a confirmed address keeps everything. An organization directory's SCIM create does the same, just before the
  directory links the account for the first time. Where that account is invited to the
  organization, the password link mailed to it stays redeemable, unless the account also holds an unused password
  token that a sign-in handed out.
- **An account is adopted that way once.** It records that this was done, for the address it holds, in the custom
  attribute `authagonal:server_record_no_registration_can_write:federated_adoption`, and a later connection trusted for the address (one with no organization,
  or whose organization has verified the domain, on a claim that has not lapsed) leaves its password, second factors and sessions alone. An
  organization's connection at a domain nobody has verified, or on its own organization's lapsed claim, is remembered for that organization only. An account that
  a connection with no organization created, at an address it vouches for, and that has had no password, is not reset
  either; one created at an address it does not vouch for is reset by the next connection or directory that does. One
  prepared by self-registration or through another organization's connection still is. A directory adding again somebody it
  adopted this way, or somebody an administrator removed while it had them linked, removes nothing. Accounts adopted or created by an earlier version or build carry no record, so
  the next first-time link to one that is still unconfirmed removes what it holds, once. The Azure Table, SQL and
  DynamoDB stores keep the attribute; **a host with its own `IUserStore` has to persist `CustomAttributes`**, or every
  new connection resets such an account. Attributes beginning `authagonal:` are the server's own: registration,
  `POST /api/v1/profile`, sign-in passthrough values, provisioning answers and imports cannot set them, and they are
  not put in tokens or sent to provisioning apps.
- **A session whose account's security stamp has changed is refused at once where it could buy something lasting.**
  `/connect/authorize` signs it out and asks for a new sign-in (`login_required` under `prompt=none`); device approval,
  `POST /consent`, `POST /consent/agents` and `POST /approvals/{approvalId}` answer `401`. Elsewhere such a session still
  ends at its next revalidation.
  A deactivated or deleted user's session is treated the same way.
- **A suspended or removed membership now outranks the account's `OrganizationId`.** A suspended membership stops that
  field giving `org_id` for the organization, at sign-in and on refresh. Removing a membership, or deleting the
  organization, now clears the field when it names that organization. Memberships removed before this upgrade left
  nothing behind and cannot be told apart from an account that never had one: to keep such a person out, add them back
  with status `suspended`. A provisioning app that returns the organization for an account that carries none, or an
  existing link to the organization's connection, can otherwise bring a removed person back. The same holds where the
  account carries an organization's earlier free-text value and the organization was made from it by the backfill: a
  suspended member gets no `org_id`, and removing the membership or deleting the organization clears the value. A SCIM
  delete clears `OrganizationId` too (on an organization-scoped token, where the account's email is in one of the
  organization's verified domains; otherwise the value stays, so that the directory can add the person back), and a
  provisioning app's answer no longer puts an organization back on an account that lost it while the call was running.
  The `OrganizationId` the removal cleared is restored once the person's membership is `active` again (members API,
  directory, automatic membership, the organization's own connection or an accepted invitation), unless the account has
  another by then; adding them back as `invited` or `suspended` leaves it empty until that day. An `OrganizationId` the
  host put on the account still works for somebody who is also invited. Where an add and a removal of one
  person run at the same time, the field follows the membership that is left. A suspension counts only for its
  own organization: where one earlier value names two, an active membership of one keeps giving `org_id`, and where
  removal from both cleared it, adding the person back to either restores it. A directory
  that had the person linked when an administrator removed them can add them again. An administrator's `DELETE` of a
  `removed` row answers `204` and lifts the directory's block; no route lists those rows.
- **What the server notes on an account never stops a save.** A removal notes the value it cleared, and that the
  directory had the person, in the account's custom attributes; adoption notes itself there too, and so does following
  a mailed confirmation or password link. Each note is left out, with a warning, where the attributes would pass 32,500
  characters as JSON as stored, non-ASCII escapes included (an Azure Table property holds 32,768), or 24,000 where the
  Azure Table store has a field cipher; a store of your own that holds less sets `AuthUser.CustomAttributesRoom` on
  what it reads. An account a first sign-in is creating has not been read, so its note is measured against 24,000 on
  every store. The adoption, removal, organization deletion or link goes ahead as for any account. Without its note,
  the next first-time link resets such an unconfirmed account again; a removal still clears `OrganizationId`, and adding
  the person back does not restore it; the directory's create after an administrator's removal is `409`; and
  `resend-invite` resets the account if its address is later set unconfirmed. Removal notes are kept for the 20 organizations the person was removed from most recently.
- **A person an organization's directory deleted gets no token naming that organization.** Where the account's
  `OrganizationId`, or `AllowAutoMembership` for an email in a verified domain, would still put them in, an
  organization-scoped SCIM `DELETE` keeps the membership row with the new status `removed`
  (`MembershipStatus.Removed`) instead of deleting it. It is no membership: SCIM and the members API do not show it,
  it fires `organization.member.removed`, and adding the person again writes a fresh row. **A host that reads
  `IOrganizationMembershipStore` directly has to skip rows with this status.** An organization with
  `RequireMembershipForTokens` off still names itself to a request that asks for it.
- **Upgrade every instance before a directory deletes anybody.** An instance of the previous version does not know the
  `removed` status and reads such a row as a membership: it issues `org_id` from the account, lists the person in SCIM
  and the members API, and a SCIM `PATCH active=true` makes the row active. Rolling back after a directory has deleted
  people brings them back in the same way, so delete or suspend those rows first.
- **Changing sign-in factors needs a session that completed the second factor.** With an active factor on the account,
  `totp/setup`, `totp/confirm`, `webauthn/setup`, `webauthn/confirm`, `recovery/generate` and
  `DELETE credentials/{credentialId}` under `/api/auth/mfa` otherwise answer `403` `mfa_required`; a federated session
  counts as having completed it. Enrolling the first factor rotates the security stamp before the factor becomes active,
  and only while the enrolling session or setup token is still good for the account, so an earlier session cannot change
  the sign-in methods in between: the user's other cookie sessions end at their next revalidation and the enrolling
  session is re-issued. Of two first enrolments begun at once, the later is refused: `401`, or `403` `mfa_required` for a setup token once the other's factor is active. Recovery codes asked for by
  a session the account moves past while they are being written are deleted and the request answered `401`. What a
  sign-in made while the factor was being turned on has added by the time multi-factor is on is removed; a factor it is
  still adding at that moment can stay, listed with the account's sign-in methods. If such a sign-in deletes the new
  factor first, multi-factor stays off and the confirm answers `setup_expired`. If the factor cannot be activated, a
  signed-in user stays signed in and one enrolling with a setup token signs in again. An outstanding email verification link ends with the stamp too: a
  user with a password confirms the address through a password reset; for an account without one, an administrator sends
  a new verification email (`POST /api/v1/profile/{userId}/send-verification-email`). Tokens already issued are not
  revoked. Setup and verify challenges are refused once the stamp changes, which a custom `IMfaStore` supports by
  persisting `MfaChallenge.SecurityStamp`.
- **A setup token is refused for a deactivated account.**
- **Starting an authenticator app set-up no longer removes an unfinished one that can still be confirmed,** from a
  session or with a setup token, so a set-up started elsewhere cannot take away the authenticator being confirmed. An
  unfinished one stays until it expires (30 minutes), and any of the set-ups begun beside each other can be the one
  confirmed. With a setup token on an account already marked for multi-factor with no factor on file, starting again
  still replaces it. Starting one is limited to 10 in 30 minutes for each account; past that
  `POST /api/auth/mfa/totp/setup` answers `429` `too_many_attempts`, as the confirm limit does. A refused call removes
  nothing, so the last QR code can still be confirmed.
- **An account keeps one authenticator app.** Confirming one when another is already confirmed answers `409`
  `totp_already_enrolled`, as starting a set-up does, and the login app says so. Of two confirmed at the same moment at
  most one is kept. An account that already holds two keeps both. Confirming an authenticator removes the account's
  other unfinished authenticator set-ups.
- **For an account with a second factor, the failed sign-in count is cleared when the sign-in completes,** not at the
  password step, so wrong second factors add up across sign-ins towards the lockout. Completing a first enrolment with
  a setup token clears the count too, except on an account already marked for multi-factor with no factor on file, whose
  count stays until it signs in with the new one. On a locked account the enrolment is refused with `423` `locked_out`,
  and the login app's verification and set-up pages say so in words.
  A passwordless passkey sign-in clears the count as well.
- **`prompt=login` and `max_age` are passed on to the identity provider**, in place of any configured passthrough value:
  as `prompt` and `max_age` to an OIDC provider, and as `ForceAuthn="true"` to a SAML one. `auth_time` is now the
  provider's own (`auth_time` or `AuthnInstant`) for every federated sign-in, so a client that sends `max_age` may see
  users asked to sign in again sooner. When the provider reports a sign-in older than the request allows (with 5 minutes
  of clock skew) the client gets `login_required`. For a pushed request the server checks the pushed values against the
  provider's time itself, so editing the URL in the browser does not remove the demand. An `auth_time` sent as a fraction
  or a numeric string is read, rounded down; one that is not a number gives `login_required` when the request asked for
  either, as does a SAML `AuthnInstant` that is present and not a time.
- **`prompt=login` also sends `max_age=0` to an OIDC provider** when the request gives no `max_age` of its own. The two
  mean the same to the provider (OIDC Core 3.1.2.1), and `max_age` makes `auth_time` a required claim of the id_token.
- **A provider that does not state when it authenticated the user no longer satisfies `prompt=login` or `max_age`.** An
  OIDC `id_token` without `auth_time`, or a SAML assertion without `AuthnInstant`, now gets `login_required` for such a
  request, at the callback and when a pushed request resumes, and the session it signs in does not answer a later
  `max_age`. A request with neither parameter is unaffected. **Action:** Microsoft Entra ID sends `auth_time` only when it
  is added to the app registration as an optional claim, so add it. Google sends it only when asked through the `claims`
  parameter, which Authagonal does not add, so a Google connection whose clients send either parameter needs
  `AllowUnstatedAuthTime`. That per-connection setting (OIDC and SAML, default `false`, and `false` for connections saved
  before it existed) accepts the missing time, with no assurance that the user authenticated again; a time that is
  there and cannot be read, or is zero or earlier, is refused whatever it says. OIDC connections
  gained `PUT /api/v1/oidc/connections/{connectionId}`, which changes this setting only.
- **SAML XML is limited in nesting and size.** Responses, decrypted assertions, logout messages and IdP metadata
  (fetched or pasted) are refused if they carry a DTD, nest more than 64 elements deep or exceed 1,048,576 characters. A
  posted logout message is also held to 256 KiB.
- **Changes for hosts that extend or construct these types.** `ISqlDialect` gains `AttrsWith`, which a custom dialect
  has to implement. `SamlRequestBuilder.BuildAuthnRequestUrl` takes an optional `forceAuthn` parameter: recompile
  against this version. `IUserStore` gains `RecordPasswordRehashAsync(userId, verifiedPasswordHash, rehashedPassword)`, which stores
  a rehash only while the account still holds the hash that was verified. It has a default implementation; a custom
  store should override it with one conditional write. A custom `RecordFailedLoginAsync` that could not write the
  failure should throw `FailedLoginNotRecordedException` rather than return false.
- **Verified organization domains are re-checked, on by default.** About once a day the leader looks up the TXT record
  of every verified domain again. A domain whose record has been missing for seven days, over at least three checks,
  lapses: nobody joins automatically by an address in it, the organization's SCIM token adds nobody new in it or at its subdomains (by a
  `POST`, or by `active: true` on somebody invited, never admitted or left unfinished by a create, refused as a create
  is), and the
  organization's own SSO connection no longer adopts another organization's account on the strength of it. That connection still creates accounts at the domain,
  with an active membership, as for a domain never verified. Only checks
  no further apart than the grace period, or than twice `IntervalHours` where that is longer, count towards it: after a
  longer gap the count and the start begin again, so where checks of a domain come further apart than that (too low a
  `MaxLookupsPerRun` for the number of domains) nothing lapses. The
  organization still holds the domain, the lapse by itself removes nothing from existing members or their sessions,
  and the next check that finds the record, or `verify`, lifts the lapse. A change to a member can still cost them
  something while it lasts. A member of two organizations whose OIDC subject or SAML NameID changes is refused
  by its connection while the domain is lapsed and let in while it is verified. A directory that moves a
  member to another address in the domain leaves that address unconfirmed, besides waiting to be proven as after any
  directory's change of address (see that entry above). And the limit on adoption reaches the organization's own active member
  who also belongs to another organization and has not used the connection before: that sign-in is refused, and where a
  sign-in rule allows only that connection, so are their password sign-in and password reset. A lookup that fails
  counts as a miss when a control name (`Organizations:DomainRecheck:ControlName`, default `example.com`) is answered.
  When the control lookup fails too, nothing changes and the domain stays due, so a later run checks it again. **After
  upgrading, a verified domain whose record has since been deleted stops letting people join by their address about a
  week later.**
  Publish the record again, or set `Organizations:DomainRecheck:Enabled=false` before it lapses: turning the re-check
  off does not lift a lapse. A run takes about 500 lookups (`MaxLookupsPerRun`) and there is one an hour, so about
  12,000 domains are looked up a day: raise the limit where there are more. Where a run got to is lost on a restart. **After a rollback to an earlier version, lapsed domains admit again at once**: that
  version does not read the lapse. The healthy domains of an organization are looked up together, and finding them is
  one write a day to the organization however many it has: `Organization.DomainsCheckedAt`, new in every store, says
  when they were last looked up, and nothing is written to a healthy domain with no date of its own whose record is found. A healthy domain
  whose check did not complete does not hold that write back: it is given a `LastConfirmedAt` of its own in it and is
  due by that date (where the row has no room for that date, the time of the run is written without it, and the domain reads as
  confirmed then), and where more than ten of an organization did not complete, nothing is written. **A host that reads
  `OrganizationDomain.LastConfirmedAt` from a store or an event gets null on a healthy domain as a rule: where it is null
  there, the domain was last confirmed at `VerifiedAt` or `Organization.DomainsCheckedAt`, whichever is later.** (A claim made
  with `verified: true` has no token, is never looked up, and has no such date.) The
  admin API works the date out. It returns
  `domainsCheckedAt`, and each domain's `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`,
  `missedChecks` and `lapsedAt`, and the new audit actions are `organization.domain_missed`, `organization.domain_lapsed` and
  `organization.domain_recovered`. A host built on `AddAuthagonalCore` calls
  `OrganizationOperations.RevalidateDomainsAsync` itself, and a host that stamps `VerifiedAt` with a proof of its own
  leaves `VerificationToken` empty to stay out of the re-check. Recording a miss takes room on the organization's row,
  and one that does not fit is tried once more without `LastConfirmedAt`, a lapse as `LapsedAt` and `LastMissedAt` only,
  which takes less than the miss before it. Where even that miss does not fit it is not recorded and the domain does not lapse until there is room, and one with no
  date of its own goes on reading as confirmed at `domainsCheckedAt`. A warning names each
  such domain, up to ten of an organization in a run, then counts the rest. An administrator's edit saves
  the organization as it read it, so one made while a check was being recorded can put the earlier check fields back.
- **A SCIM `PATCH` or `PUT` that turns on somebody who is not a member yet asks what the `POST` asks.** For anybody
  who is not already an active or suspended member of the organization, `active: true` is `400 invalidValue` unless the
  account's address, every `userName` the membership keeps and the one the request gives are each in a domain the
  organization has verified (the most specific verified domain decides), one the token's own domains allow, and not on
  a lapsed claim. So a directory can no longer turn on somebody invited at a domain the organization does not hold, or
  at a subdomain another organization has verified, or under a `userName` with no domain. Where a kept `userName` is the
  one refused, send the new name in a request of its own first. Somebody turned off while a check refuses them stays
  never admitted (`scim.turnedOff`, a new member of `OrganizationMembershipScim`, which a custom membership store has
  to keep with the rest of the link), and a `POST` that does not mention `active` leaves them off. Linking them
  afterwards, by a `PUT` or by a `PATCH` of `externalId` or `userName`, does not make them admitted, and neither does
  being told again that they are off. A member, active or suspended, is turned on as before.
- **An administrator who makes somebody an active member lets in one a directory's add had left part way.** After
  adding or setting them active, they count as a member for that membership, so a later lapse does not leave the
  directory unable to turn them back on. The add itself stays unfinished until the directory turns them on again or
  sends the create again: that write still asks the host's apps and, where they were not removed in between, fires
  `OnUserCreatedAsync` for an account the add had made. Where the directory turns them off first, turning them back on
  asks the apps and fires nothing.
- The default `ITxtResolver` throws when a name server answers with an error or a referral, where it returned no
  records. An implementation of your own should return an empty list only when the record is known not to be there.
- The default `ITxtResolver` does not cache, and a cancelled lookup throws as a cancellation.
- `IOrganizationStore.TryUpdateAsync` is a conditional update, and the re-check writes through it. The SQL, DynamoDB and
  Azure Table stores implement it conditionally, so there the re-check cannot undo an administrator's concurrent change
  and never creates a row. The default implementation reads and then upserts, which a concurrent write can still slip
  between (an organization deleted there is written again): a custom store should override it if it can write
  conditionally. **A custom store that maps organization fields itself has to persist `DomainsCheckedAt` and, on each
  domain, `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks` and `LapsedAt`.** One that drops the
  domain's fields never lapses a domain and writes an `organization.domain_missed` audit row at every check that finds a
  record missing; one that drops `DomainsCheckedAt` looks every healthy domain up again on every run. The library's stores refuse an update that changes the organization's slug or external SCIM tenants;
  `UpsertAsync` is what claims and releases those tenants.
- A paged organization listing leaves out, and logs, a row it cannot read instead of failing.
- A paging cursor whose key the store cannot hold (NUL on PostgreSQL, over 1024 bytes on DynamoDB, `/`, `\`, `#`, `?` or a
  control character on Azure Table) is refused as `invalid_cursor`.
- **`IScimGroupStore` and `IOrganizationStore` gain `TryReplaceAsync`**, which writes only over a row that is still
  there. The SCIM group `PUT` and `PATCH` and the administration of an existing organization write with it, so an
  update that overlaps a delete answers `404` (`organization_not_found` on the organization routes) instead of bringing
  the row back. The SQL, DynamoDB and Azure Table stores implement it conditionally. The default implementation reads
  and then writes, which a delete can still slip between: a custom store should override it if it can write
  conditionally. `UpsertAsync` on the library's organization stores now throws when the organization it read was
  deleted before the write, and `TryUpdateAsync` on DynamoDB and Azure Table throws `StoreItemTooLargeException` for
  an organization too large to store, as their other writes do.
- **`/api/auth/mfa/verify` answers `403 account_disabled`** for an account deactivated after the first sign-in step,
  before any code is checked or spent.
- **An organization's directory moves a person's address only when they have no open invitation.** An invitation, of
  any organization, is open from the invite until the person accepts it: by following a mailed link (confirmation,
  password reset or invitation, which accepts all of the account's), by signing in through the organization's own
  connection, by a sign-in of theirs at which automatic membership takes them or finds them an active member, or by
  an administrator adding or setting them `active`. Automatic membership at a refresh, or at a token an administrator
  asks for, signs nobody in: it still promotes an `invited` membership, now without a `JoinedAt`, and accepts
  nothing. While one is open, a SCIM `PUT` or `PATCH` that
  would move the address writes none of name, language or email, and the answer shows what is stored. Nothing a
  directory does ends an invitation, and neither does removing the person or adding them again; the account records it
  when its membership goes, a SCIM `DELETE` of the user included, and creating the person again carries the record to
  the new account, one a provisioning app first refuses included. `JoinedAt` is empty while an invitation is open: a
  directory turning an invited member on or off no longer stamps it, and an administrator setting a member who had
  accepted back to `invited` clears it and stamps a new `InvitedAt`; whether a resent invitation then leaves their
  sign-in methods turns on the acceptance recorded for their address (see the entry on invitations sent again). Deleting
  the organization leaves it open too, except for an account that records an acceptance for its present address, or that
  an organization's directory made and is still linked to: no note of it is kept then, where the account still has a
  membership row there; where the row went earlier, the note it left stays. **What changes for a host:** a
  confirmed account, one in use, or one the directory made is held too while an invitation is open, so an address that
  moved before may not; and a password reset link followed by somebody already confirmed now makes their `invited`
  memberships `active`, and a confirmation link on such an account shows its button, where the page said the address was
  already confirmed, and pressing it does the same without signing the person out. On an account already confirmed,
  pressing the button does not use the link up, unless that press completes a passwordless-account claim: until the link
  expires, the account's address changes, or something else changes the account's security stamp (a password reset, for
  one), pressing it again accepts whatever invitation is open then. Memberships written before the upgrade read as open
  where the status is `invited` or there is an `InvitedAt` with no `JoinedAt`, and as accepted where both are set, which
  includes an invitation a directory switched on under an earlier release. A host that calls
  `FederatedOrganizationBinding.BindAsync` itself ends the invitation on the membership, not on the account. Where the
  account write that drops the record fails, the acceptance and the administrator's add still succeed: the failure is
  logged, the account reads as invited, and the next of these events drops it. Known limits: where the account has no
  room left for the note and no removed membership is kept, the record goes with the membership; and an account notes at
  most 20 organizations, so with 20 others already noted for open invitations the one noted longest ago is dropped to
  make room for the new one. Notes of open invitations are kept before the account's other removal notes.
- **A `userName` whose address is not moved is not stored.** Where the `userName` was the account's email and a `PUT`
  or `PATCH` gives a new one that is then refused (an unaccepted invitation, a lapsed domain, another organization's
  person or domain, the token's own domains), the answer shows the earlier `userName`, and the same request moves the
  address once the refusal has passed. The membership remembers the refused name (`scim.refusedUserName`, also in the
  members API; new property `OrganizationMembershipScim.RefusedUserName`, stored inside the existing record, no schema
  change): a `userName eq` filter matches it as well as the earlier one, and a `POST` of it answers `409`. It is
  dropped when the name is applied or another is sent; a node on an earlier version that rewrites the membership drops
  it too. A name that is another account's address is not remembered, nor matched once it becomes one, so that person
  can still be created. A new `userName`
  given together with a different new `emails` value is stored as before, the address stays, and the same request moves it
  once the refusal has passed. A `userName` that was not the email is stored as before.
- **An invitation sent again to an unconfirmed account removes what was set up before it.** `resend-invite`, for an
  account whose address was never confirmed and that records no acceptance for the address it has now, replaces its
  password, removes its second factors, passkeys and external sign-in links, and ends its sessions, and grants other
  than the password and invitation links already mailed, before the link is sent. An account that records one keeps
  them. Where somebody accepts while the resend is removing those, it answers `already_accepted` and mails
  nothing: one who followed a mailed password or invitation link keeps the password set through it, while a sign-in
  through a trusted connection that
  completes after the password was cleared and before the external sign-in links were removed leaves neither, and
  sending the invitation again then mails a link and removes nothing. Somebody who accepts after the resend's last write
  to the account keeps what they accepted with, and the mail still goes out. The record is the custom attribute
  `authagonal:server_record_no_registration_can_write:address_confirmed_by_link`, holding a digest of the address. It is
  written when a mailed confirmation or password link is followed; when an administrator confirms the address (`POST
  /api/v1/profile/confirm-email`, or `emailConfirmed: true`); at a sign-in through a connection trusted for the address
  the account has, where the sign-in asserts that address, the provider does not say `email_verified: false` and the
  domain is not routed to another connection; and when a confirmed address is taken away, by `emailConfirmed: false`, a
  directory's rename, or an import or migration. It counts for that address only: an account moved to another address
  has to accept again, and one moved back is recognised again only if nothing was recorded for another address in
  between, as an account holds one such record. Adding somebody to an organization, or setting a membership active,
  records nothing. Self-service callers cannot set the attribute and provisioning apps are not sent it. A registration's
  attribute names have been limited to 64 characters since v0.22.0 and this name is longer, so no account registered on
  v0.22.0 or later can carry it from before the upgrade. Releases up to v0.21.0 stored names of any length: if the
  deployment ran one, look for accounts with attributes beginning `authagonal:server_record_no_registration_can_write:`
  before upgrading. **Before pressing resend:** no earlier release wrote the record, so a resend starts afresh any
  account from an earlier release that is still unconfirmed, and the person accepts again from the mail. That includes
  somebody invited on v0.32.0 who accepted only by signing in through their organization's OIDC or SAML connection,
  never following the mailed link, unless a sign-in since the upgrade has recorded their address as above (signing in
  records nothing where the connection is not trusted for it, or the provider asserts another address); an account that
  accepted by the link and whose address an administrator later set unconfirmed; and one imported or created by an
  administrator and never confirmed, even one in daily use. To keep what such an account has, have an administrator mark the
  address confirmed (`emailConfirmed: true` on `PUT /api/v1/profile`) before anyone sends the invitation again: the
  resend then answers `already_accepted` and removes nothing. The person can use the password reset instead only where
  the account has a password and no sign-in rule on the address's domain forbids one: otherwise nothing is mailed.
  `UserInviteOperations`' public constructor now takes an `IMfaStore` and, optionally, an `IRevokedTokenStore`.
- **A mailed password or invitation link counts only for the address it was sent to.** Once the account's address has
  changed, by a directory or anything else, the link answers `400 invalid_token`; it used to set the password and
  confirm the new address. The grant now carries a digest of the address in the new `PersistedGrant.SentToHash`, which the
  built-in stores keep. A host's own `IGrantStore` has to keep it too, or its links behave as before. Links mailed before
  the upgrade, and links mailed while a node of an earlier release is serving, are not held to an address.
- **A provisioning app is not told an organization the person is suspended in or removed from.** `/try` leaves
  `organizationId` out when the account's own value names such an organization; the account is not changed. Suspending
  or removing a member still sends apps nothing.
- **Denying consent on a pushed request returns to the client.** The browser is sent to the pushed `redirect_uri` with
  `error=access_denied`, `state` and `iss`, as for a request that was not pushed, and no longer to `/`.
- **The login app follows a denied consent to the client.** The consent page sent the browser to `/`, pushed request or
  not, unless the `redirect_uri` was on the origin of a registered app's home URL, so a client with no home URL, one
  with its home elsewhere, and a loopback or custom-scheme client got no answer. After Deny the page now follows the
  server's redirect, which is a `redirect_uri` the client registered or `/`, and refuses only schemes that run script.
  After Allow, and on the other pages, redirects are judged as before.
- **SAML metadata signed with more than one reference is refused.** A signed metadata document, fetched or pasted, must
  have exactly one reference, with at most two transforms, each one a signed response may declare. This is checked
  before the signature is read.
- **The same is checked on a signed response, assertion or logout message before its signature is read**, and an
  element carrying two signatures has none that counts. A signature that does not fit is treated as one that does not
  verify. Identity providers send one signature on an element, with one reference and two transforms.
- **SAML documents from outside have three more limits**, checked with depth and size before they are loaded: 256
  comments, CDATA sections and processing instructions together; 64 distinct namespace declarations; and 8,192
  characters in an attribute value. A response or logout message over one is answered as unreadable, and pasted
  metadata is refused with a 400. Metadata a provider publishes with more than these stops being accepted.
- **A token exchange reads the membership again.** For a subject token that names an organization, the exchanged token
  carries `org_id`, `org_slug` and `org_name` only when a refresh of the subject token would at that moment: not once
  the person is suspended in or removed from the organization, or it is disabled. Roles and groups the account no longer
  holds are left off, with any scope open only to such a role; a request naming that scope gets `invalid_scope`, and a
  client restricted to organizations gets `invalid_target`. A subject token with no organization is not read again. A
  host with its own `IOidcSubjectResolver` implements `ResolveExchangeStandingAsync` to get the same; without it an
  exchange copies these claims as before. With the Server's resolver, an exchange for a token whose subject is not in
  the user store carries no organization, roles or groups when the token names an organization. This is meant: such a
  subject cannot be told from a deleted account.
- **A lapsed domain no longer lets an organization's directory change an account's address.** A SCIM `PUT` or `PATCH`
  changes the address of an account the directory did not create only while the domain of its present address is
  verified by the organization and has not lapsed. Otherwise none of name, language or email is written, and the answer
  shows what is stored.
- **The Duende migration copies an authenticator key and recovery codes only for a user with two-factor on**, and an
  `Upsert` rerun no longer turns MFA off for a user who has it on with a confirmed factor in the target. Accounts an
  earlier run left in either state stay in it: see [Two-factor users](docs/migration.md#two-factor-users) for how to
  find and reset them.

### Fixed
- **A first federated sign-in with an address that has no domain part (`ada@`) no longer answers `500` on DynamoDB.** No
  route is looked up for it, and the account is created, or linked where the connection links by email, as on the other
  stores.
- **Verifying a domain no longer writes over a change made while it ran.** An organization disabled or deleted, or a
  domain removed, during `verify`, or during an add with `"verified": true` of a domain the organization already claims,
  stays so, and a claim whose token changed during the lookup is answered `409 verification_failed` rather than
  verified.
- **Denying consent answers the same redirect URIs that approving does.** A loopback address on another port, an explicit
  default port or a different host case was accepted by `/connect/authorize` and sent to `/` on Deny. An unregistered
  `redirect_uri` still goes to `/`.
- **A federated sign-in is no longer answered 500 when the account is written from elsewhere while it writes it.** The
  names the provider fills in, the note that a trusted provider accepted an invitation, and the three writes that adopt
  an account whose address was never confirmed (two clear its earlier sign-in methods, one remembers that they were
  cleared) are now made on the account as stored, again where another write got there first. A sign-in that finds the
  account deactivated there answers `account_disabled`. One that finds its address changed, or keeps finding it changed,
  while writing the names or the note is sent back with `oidc_error` or `saml_error` to sign in again. So is a first
  sign-in that was to adopt an unconfirmed account and finds it confirmed as it writes the names: nothing is removed or
  linked, so a password its owner has just set stays, and the next sign-in adopts a confirmed account. **An adoption
  still answers `500`, with nothing linked,** where the account is found confirmed, deactivated, at another address or
  adopted by another sign-in as its password is about to be cleared (nothing is removed then), where the address changes
  before the adoption is remembered, and where the account has changed again at every one of five attempts. Signing in
  again judges the account as it then is. A directory's create that adopts an account writes it the same way. A connection
  with an organization reads the account once more before it accepts that organization's invitation or activates the
  membership, and does neither where the account has been deactivated or deleted: the sign-in is refused.
- **A login over a server-side session waits at most 2 seconds for its removal.** A store that did not answer the
  delete held the login. The removal carries on and the login goes ahead; until it is done the old cookie still opens
  the old session, and where it then fails, it does so until the session expires or is revoked. A removal that fails
  within the 2 seconds still fails the login.
- **The sign-out confirmation works under a path base.** The form on `/connect/endsession` posted to the root of the
  origin, so for a server mounted under a path the Sign out button did not reach it.
- **The email confirmation page works under a path base.** Its Confirm button posted to the root of the origin, so for
  a server mounted under a path it did not reach it. The form, the page it lands on and the page's sign-in link are now
  under the path base. The server's other redirects to `/login` are as before.
- **The login app shows under a path base.** At `{pathBase}/login` it rendered nothing, its router being fixed at
  `/login`. It now takes its basename from the address, and the MFA set-up page's way back from signing in is under it
  too. The app's API calls and the invitation page's sign-in link go where they did.
- **A failed revocation at BFF sign-out is tried again and logged.** Both BFFs ignored a 5xx answer to the refresh-token
  revocation, so the token stayed valid with nothing to show it. A revocation answered 5xx, or not at all, is now tried
  once more and then logged as a warning, without the token. The session still ends here whatever happens, and the
  sign-out waits at most 2 seconds; a second attempt still outstanding then carries on after the response. A custom
  `ITokenClient.RevokeAsync` that throws is tried twice. In `@authagonal/bff`, `OidcClient.revoke` now rejects on a 5xx
  or no answer instead of resolving.
- **The BFF's refresh lease no longer carries the session id.** With an `ILeaseProvider`, the lease was named
  `bff-refresh:<tenant>:<session id>`, so the session cookie's value was in the lease store (and in the debug logs
  of the SQL and DynamoDB providers). The name now ends in the SHA-256 of the id. **During a rolling upgrade** old
  and new instances take different leases and do not exclude each other: two refreshes of one session at once then
  redeem one refresh token twice. With `Auth:RefreshTokenReuseGraceSeconds` at 0, the Server default, the second is
  treated as a replay, which revokes the user's tokens for that client and signs the session out; a grace window
  lets both succeed. Set one for the upgrade, or stop the old instances first. Leases under the old names can be
  deleted afterwards. See [BFF](docs/bff.md#sessions-and-running-more-than-one-instance).
- **A login over a server-side session that cannot be read removes it.** The cookie handler treats such a login as a new
  session, so the old row stayed, and a copy of the old cookie opened it again once it could be read. The row is now
  removed by the login, without being read. The login waits at most 2 seconds for the removal and succeeds even where
  it fails or takes longer: a warning is logged, and the old cookie opens the old session once it can be read, until it
  expires. Where the old session was another user's, its entry stays in that user's session list until it expires or is
  revoked. Removing the old session takes its entry out of the list but leaves its grants: they last until they expire,
  "sign out other devices" ends them, and so does removing the application's consent.
- **A new Production deployment with an unencrypted key ring is now refused at startup, as documented.** ASP.NET Core
  writes the first DataProtection key from a hosted service registered ahead of the check, so a new ring always looked
  like one already in service and the host started, leaving an unencrypted key behind. The check now runs before any
  hosted service starts and no key is written. A host that was relying on this sets `DataProtection:KeyVaultKeyId` or
  `DataProtection:CertificateThumbprint`, or `DataProtection:AllowUnencryptedKeyRing=true`. Deployments whose ring
  already has keys start as before, and `Development` is never refused. A ring that cannot be read is not taken as one
  that has keys: it is read again over about 3.5 seconds, and if it still cannot be read, a host with no encryptor and
  without `DataProtection:AllowUnencryptedKeyRing` refuses to start and says why. Such a host, whatever its ring holds,
  now needs the key store to be reachable when it starts.
- **A browser-started SAML logout asks before it ends a session.** `GET /saml/{connectionId}/logout` signed out whoever
  followed the URL, from any site. It now takes the proof `/connect/endsession` takes: an `id_token_hint` naming the
  session's subject, or the confirmation page's own post. Hosts see the difference: a plain link to the URL now shows a
  "Sign out of …?" page first, and after confirming, the browser is moved on by a meta refresh page (`200`) rather than a
  `302`, because the page policy's `form-action 'self'` covers where a post redirects. A post that carries no session
  cookie no longer answers with one that expires it. With no session, a `GET` behaves as before.
- **The bulk MFA status does not count an unfinished set-up.** `POST /api/v1/profile/mfa-status` answered `true` for
  an account that had only started one, which has no factor to sign in with. It answers `false` for it now.
- **Ending a session from the account page removes that session's grants.** The page passed the session store's own id
  where grants carry the sign-in's `sid`, so ending another session removed no grant, and "sign out other devices"
  removed every session's grants, the current one's included. Both now match on the `sid`, and relying parties are told
  the same one. A custom `IUserSessionRegistry` whose `SessionId` is not the `sid` sets the new
  `SessionDescriptor.GrantSessionId`. The grants of a session whose `sid` cannot be known are left in place.
- **"Sign out other devices" ends a device approved from this browser.** A device signed in through the device flow
  carries the `sid` of the browser that approved it, so it was taken for the current session and kept. Its refresh
  grants now record that they came from the device flow, across rotations, and
  `POST /api/auth/sessions/revoke-others` ends them and revokes their access tokens. **Refresh grants issued before the
  upgrade do not say how they were issued:** those of the current session are ended too, so a relying party signed in
  from that browser before the upgrade signs in again. `IGrantStore` gains
  `RemoveWithinSessionAsync(subjectId, types, sessionId, match)`. Its default implementation cannot keep some of a
  session's grants while removing others: where one matches it removes all of that session's refresh grants. A custom
  store should override it.
- **A deactivated signing key never signs again.** A key deactivated while it had long enough left counted as the
  published successor, so it could be made the signing key again. `DeactivateKeyAsync` now records
  `SigningKeyInfo.Deactivated`; such a key is neither promoted nor counted as a successor, a node stops signing with
  it at its next refresh, and it stays in the JWKS until it expires. A custom `ISigningKeyStore` must persist the
  property. Keys deactivated by an earlier release carry no marker: delete any that must not return. Upgrade every
  node, since an older one can write a key row back without it.
- **A deleted signing key is dropped at the next refresh even while another key cannot be read.** A refresh that could
  not complete left the node signing with, and publishing, a key that had been removed from the store. It now stops
  using it at that refresh, and the published successor takes over where one can; with no key left that may sign, token
  requests answer 503. While the store cannot be listed at all, the node keeps the keys it has, as before.
- Deleting an account, by any route, removes the SCIM `externalId` index rows bound to it, in every store, so the
  `externalId` can be used again and an account later created under the same id does not answer to it.
- SCIM user `PUT` and `PATCH` write the `externalId` index after the account. A request answered `404` leaves no row,
  one that stops part-way is finished by sending it again, and so is a `POST` that stopped before the row was written
  (it still answers `409` on the `userName`). A row whose account no longer agrees with it, or has gone, is released
  instead of refusing the next create. A `GET` filtered by `externalId` finds nothing where the row and the account
  disagree (something other than SCIM changed the account's value), until a `PUT` that sends the value, or any `PATCH`,
  writes the row.
- **A SCIM user `PUT` or `PATCH` that loses a race for an `externalId` changes nothing.** It answered `409` having kept
  the rest of the change, a deactivation included, with its grants revoked, hooks run and an audit entry written. The
  account is now put back as it was before any of those. An account that already names an `externalId` another holds is
  no longer refused a change that leaves it alone, also where its index row was lost and the other takes it while the
  change is being written: the change is answered `200`, with its grants revoked and hooks run. A `PUT` or `PATCH` that leaves an account deactivated revokes its
  grants, also where it was deactivated already.
- On DynamoDB and Azure Table, a SCIM group write refused as too large leaves nothing behind in storage, and the next
  good write or the delete of the group removes what earlier refusals left.
- **A profile change that meets another write to the account no longer answers `500`.** `PATCH /api/auth/profile`
  read the account once, so a write in between (a first enrolment being confirmed, say) made the store refuse it. It
  now reads again and applies the request's fields to what it finds, and answers `409 concurrent_update` if the account
  keeps changing.
- **A password reset and an administrator's password, unlock and user changes that meet another write no longer answer
  `500`.** Each is made again on the account as read again, and answers `409 concurrent_update` if it keeps changing.
  A password reset spent its link before the write that failed: the link is now kept if the account can be read and is
  still as the reset found it. An organization change or a deactivation that answers `409` has already ended the account's grants,
  and a set password that answers it has already ended the account's password-reset links.
- **A password reset no longer writes over a change made while it ran.** Where an administrator set a password or
  reset the second factors, the account was deactivated, or the address moved, between the link being followed and the
  password being written, that change now stands: the reset answers `400 invalid_token` and the link is spent. A link
  followed for a deactivated account is answered the same way and sets no password; where the account was deactivated
  already when the link was followed, the link is not spent. A first MFA enrolment completed in
  between does not stop a reset; a reset that would write while one is still being completed answers the same way.
- **On Azure Table, something that may be used once now goes to one caller.** A delete that finds no row answers
  `404` there without throwing, so callers that claimed the same thing at the same moment could all get it: password
  reset and invitation links, device flow user codes, capability tickets, the OIDC state of a federated sign-in and
  the SAML request a response answers. Authorization codes, refresh tokens and device codes are claimed by a
  conditional update and were not affected; neither was the SAML assertion replay check.
- **A profile change made again after another write leaves alone what it did not change.** `PATCH /api/auth/profile`
  and `PUT /api/v1/profile` take forms that send back every field. A field sent with the value the account had when the
  request read it is no longer written over a change made meanwhile, so a deactivation, an organization or address
  change, or a name or number somebody else has just set stays. An `emailConfirmed: true` is not applied to an address
  the account was moved to during the request.
- **A first MFA enrolment no longer hands out a session on an account whose sessions were ended while it ran.** Where
  an administrator set a password or reset the second factors during the confirm, or the account was deactivated, the
  confirm does not succeed and no cookie carries the new security stamp.
- **A restore verifies the whole backup before it changes anything.** Files were checked one at a time between the
  writes, so a corrupt later file left earlier tables already cleaned and partly written. Every file in scope,
  tombstones included, is now hash-checked, decrypted, decompressed and parsed first, and any failure refuses the
  restore with the target untouched, naming the file; `--dry-run` runs the same checks. A line that is not a row or a
  tombstone now refuses the restore instead of being skipped. Tables are applied in the order of the table set, and a
  storage failure part way through names the tables completed, in progress and not started. A row the service rejects
  with a 4xx is still counted and passed over; a 5xx that outlasts the client's retries now stops the restore instead
  of being counted as a row error. The temp directory needs room for all the files in scope at once. The refusal of a
  tombstone file with no recorded hash now names `RestoreOptions.VerifyIntegrity`, not an option that does not exist.
- **A restore checks every table name before it changes anything.** A `--prefix` that made the name of a later table
  longer than Azure allows (63 characters) stopped the restore part way through. Every name, prefix included, is now
  checked against Azure's naming rules first, on a dry run too.
- **A clean restore empties tables that were empty at backup time.** Such a table has no data file, so `--mode clean`
  skipped it and rows added since the backup survived. Every table the manifest lists is now cleaned (within `--tables`
  and `--clean-env`). A manifest that records rows for a table with no data file is refused before anything changes, by
  restore in every mode (`--tables` can restore the others, unless the manifest also records a hash for the missing
  file) and by merge and rollup; they used to go on without those rows. Merge and rollup also refuse one whose data file
  for such a table holds no rows. A manifest that records deletes with no tombstone file is refused the same way; where
  no hash showed the file was missing, the deleted rows stayed. `--tables` does not lift this.
  `RestoreOptions.ApplyTombstones = false` restores the rows without the deletes (the restore tool has no option for
  it), unless a hash is recorded for the missing file and verification is on. The restore prints the tables it cleaned
  (`RestoreResult.CleanedTables`), and `--dry-run` prints the ones it would, and no longer creates missing tables. A
  rollup now lists the tables its full backup captured even when the chain leaves them empty; rollups made earlier do
  not, and a clean restore of one leaves those tables alone.
- **A dry run of a clean restore is refused where the restore itself would be.** With neither `--clean-env` nor
  `--allow-clean-all-envs`, `--mode clean --dry-run` reported success although the same command without `--dry-run` exits
  `1`. It now exits `1` with the same message, and `RestoreService` throws the same exception for a dry run.
- **Restoring an incremental no longer deletes a row that was deleted and then recreated.** Where a store logs its
  deletes but not its writes and a key can be used again (for example clients, scopes, SSO domains, SAML and OIDC
  providers, user provisions, stored consents and consent prompts, the external ids of SCIM groups, migrated MFA
  factors, and roles and SCIM groups where a host chooses their ids), the incremental holds both the recreated row and
  the earlier delete, and restore applied the delete last, so the row was lost while a rollup of the same chain kept it.
  Restore now compares the two the way rollup does, counting a row whose `Timestamp` cannot be read as having none. A
  row updated after its delete was logged but before it was carried out, and read by the backup in between, therefore
  counts as recreated too and is restored; restoring the next incremental normally removes it (see Tombstone replay in
  `docs/backup-restore.md`). This also fixes most backups already taken. Before v0.6.6 the recorded delete time is the
  writing host's clock, so a skewed clock can still decide wrongly, and an incremental from before v0.22.0 that holds
  both rows and deletes is refused by default, its tombstone file having no recorded hash. Restore holds the deleted
  keys in memory while it runs (about 220 MB per million).
- **A backup that captured nothing restores.** An incremental taken when nothing had changed, or a backup of empty
  tables, writes no data file and so records no file hash, and restore refused it as "no recorded file hashes". That
  stopped a chain restore at the first quiet incremental. Such a backup now restores without `--allow-unverified`; a
  file added to it is still refused.
- **An encrypted backup chain with a delete in it restores and rolls up.** `_tombstones.jsonl(.gz)` was written in
  plaintext beside encrypted data files, and restore and rollup then refused it as "not in the expected encrypted
  format", so the deletes were never applied. It is now encrypted like the data files, which also stops the deleted
  keys being readable on the backup target. Chains taken before this still restore and roll up with the manifest key:
  a plaintext tombstone file that matches the hash in the authenticated manifest is accepted, with a warning
  (`OnWarning` on `RestoreOptions`, `MergeService` and `RollupService`; standard error when unset). Without the
  manifest key the hash could have been rewritten with the file, so restore refuses it before changing anything unless
  `AllowUnencrypted` is set (the restore tool's new `--allow-unencrypted`), and a rollup refuses it.
- **`MergeService.MergeToCallbackAsync` reads its sources under the same checks as the merge that writes a backup.**
  It parsed encrypted files as plaintext and compared no file with the hash in its manifest. It now verifies each file,
  refuses a listed file that is missing, and has a new overload taking `encryptionKey` and `manifestKey` for encrypted
  or signed sources. A file is checked when its table is reached, so discard what the callback was given if the merge
  throws. Each run of either form keeps what it read from its inputs to itself, so merges sharing one `MergeService`
  no longer replace each other's manifests and keys. The callback form no longer hangs when the callback returns or
  throws before it has read a large table: the rest of that table is skipped, and the callback's own exception comes
  out. The stream is only readable until the callback's task completes.
- **Restoring a backup that does not exist is refused.** A mistyped id was reported as a backup with no recorded file
  hashes, and with `AllowUnverified` (`--allow-unverified`) as a successful restore of nothing. A backup id with no
  manifest and no files is now refused as not found, before anything changes and whatever options are set. A merge or
  rollup given such an id, for the full backup or an incremental, is refused the same way before it writes or deletes
  anything. An incremental that did not exist was merged without, and `RollupAndCleanAsync` then deleted the inputs.
- **A merge or rollup refuses an incremental given as the full backup.** The result was marked a full and held only
  that window.
- **A rollup refuses a file its manifest does not list, as restore does.** It read such a file without a check and
  included it in the merged backup. It now refuses before writing anything, in `MergeService` and `RollupService` alike:
  a data file when the manifest records file hashes, records a backup that captured nothing, or was verified under
  `manifestKey`, and a `_tombstones` file under `manifestKey` only, since older incrementals recorded no hash for it.
  A stray `README.md` or `Users.jsonl.bak` is refused too, not ignored; without recorded hashes, so is a file that is
  not named `{table}.jsonl` or `{table}.jsonl.gz` for a table of the backup set or of a source manifest, some of which
  restore would still read. Where both names are there for one table, a rollup still reads only the `.jsonl.gz`.
- **A rollup keeps the rows of a table its input's manifest does not name.** A table that disappears while it is
  being backed up can leave a data file that the manifest's `Tables` does not list; the merge dropped its rows without
  a word.
- **A passwordless claim's confirmation link keeps its client and `returnUrl`.** The link's credential binding was read
  as the client, and the client as the `returnUrl`, so the page after confirming led to neither.
- **A merge or rollup checks its chain before it writes anything.** Inputs were taken as listed. The first must now be a
  full backup and the rest its incrementals, oldest first and with none missing between them, each with a manifest that
  names the id it was read under. They must also come from the same table prefix, which a manifest now records
  (`TablePrefix`), and each incremental must cover every table the full lists or an incremental before it holds rows of.
  No input may list a table that an earlier one has in another letter case (`users` after `Users`): a merge would treat
  them as two tables. Take a new full backup, and keep the spelling in `--tables` the same on every run.
  Every run now records the tables it was asked to read (`RequestedTables`), and an incremental asked for more
  tables than its full, or for fewer, is refused. **After an upgrade that
  adds a table, after `Tables` changes, or after `IncludeSigningKeys` is turned on or off, take a new full backup.**
  Where the full records its list, an incremental taken since the change cannot be merged onto it, nor onto the new
  full, which it was taken before: only later incrementals follow that one. A full taken by an earlier version records
  no list: onto it, an incremental with more tables is merged with a warning, and one without a table that the full
  lists is refused. Leave a refused incremental out of the list only if it belongs to a chain with a full backup of its
  own: otherwise its changes are lost. A run of the file-system target with a `Tables` list not run there before normally
  starts a new full by itself; see the backup docs for when it does not. `BackupService` warns when it takes an
  incremental that reads more tables than the full, or fewer, where it can read the full's manifest, and says nothing
  where the fulls of an earlier version leave that unsettled. It names a full only where that full records the run's
  table prefix and storage account, and otherwise says why it gives no name. An incremental whose manifest records no
  `Watermark` is refused.
  For archives that do not record the prefix, a merge warns when the incrementals name different full backups. A rollup
  can no longer run past a later full backup: start from that one. An output id that is the id of an input, passed or
  derived from the time, is refused. `MergeToCallbackAsync` holds its inputs to the same chain checks. For a chain
  checked by hand, `AllowUncheckedChain` on `MergeService` and `RollupService` keeps only the id checks and the refusal
  of an incremental given as the full backup, and warns. It skips the `Source` comparison too, and does not lift the
  refusal of an unencrypted input. A rollup made by an earlier version is taken to hold data up
  to the time it was written. A manifest
  signed by this version does not verify under an earlier version, which does not know `TablePrefix`, `Source` or
  `RequestedTables`:
  upgrade whatever restores or merges with a manifest key before, or together with, whatever backs up. Manifests
  signed by earlier versions still verify here.
- **A merge or rollup refuses inputs read from different storage accounts or addresses.** A backup now records
  `Source`, a digest of the account endpoint and the table prefix, beside `TablePrefix`; a merged backup takes its
  full's, and all inputs that record one are compared. Two deployments that use the same prefix in different accounts
  could be merged together. After moving a deployment's storage, or changing the address it is reached by, take a new
  full backup. Backups made by earlier versions record none and are not compared.
- **A merge or rollup given an encryption key refuses an input that is not encrypted, as restore does.** It took the
  input as it was. For archives that predate backup encryption, set the new `AllowUnencrypted` on `MergeService` or
  `RollupService`; each such input is then reported through `OnWarning`. A rollup whose inputs go back to before
  encryption was switched on needs it.
- **`RollupAndCleanAsync` reads the new backup back before it deletes the inputs.** The manifest, its MAC when a key is
  given, and every file hash are checked first, and on a failure the inputs stay. If the target is another store than the
  source, set `RollupService.VerifySource`, or the call fails with the new backup written and nothing deleted. Reading
  back takes time in proportion to the size of the rollup.
- **A restore warns of a backup whose manifest names another id.** A copied or renamed backup directory is not
  refused for that, and the warning (`RestoreOptions.OnWarning`, or standard error) names the id in its manifest. A
  link or a mount point that gives a backup another name gets the same warning.
- **A SCIM group that the store cannot hold is a `400`.** A group over the storage item limit (1 MiB on Azure Tables,
  400 KB on DynamoDB) answered a `POST`, `PUT` or `PATCH` with `500`, or `503` to an organization's directory. It is
  now `400 invalidValue` and the group is left as it was. A third-party `IScimGroupStore` may throw
  `StoreItemTooLargeException` for the same answer.
- **Deleting a user while it is being updated no longer leaves index rows behind.** `IUserStore.UpdateAsync` could
  finish writing the lookup rows after the delete had removed them, so the deleted user's new address stayed taken
  ("already registered to a different user"). The update now removes what it wrote and throws
  `UserNotFoundException`, and it no longer drops an old address row that another account has claimed. An update
  refused because the new address is taken removes the old address's rows too when the user was deleted meanwhile. The
  delete removes the profile only if it is still the one it read, and otherwise reads it again, so an update in between
  is cleaned up as well.
- **The login migration keeps links written with field encryption and no blind index.**
  `IUserStore.MigrateUserLoginsAsync` tokenised the encrypted columns as if they were plaintext, so the link could no
  longer be found. Rows an earlier run damaged are not repaired, and those users have to link again. A row that cannot
  be decrypted is now left as it is, logged without its value through the store's `Logger`, and not counted. A link
  already stored in the new form is never replaced: the old row for the same subject is dropped.
- **A federated sign-in repoints a link that names a user who no longer exists.** OIDC and SAML sign-in created or
  adopted an account but left such a link as it was, so on a connection with no allowed domains the next sign-in was
  refused with "This email already belongs to an account".
- **Unlinking an external identity whose provider or subject holds a `/` removes the link.** `DELETE
  /api/v1/profile/{userId}/identities/{provider}/{externalUserId}` answered `204` and removed nothing, because the
  encoded slash reached the handler as `%2F`. The path is now decoded once: `%2F` is a `/`, and a subject holding the
  characters `%2F` is sent as `%252F`. The user's other links are not read, so one that cannot be decrypted no longer
  stands in the way, and a link that names another user is never removed.
- **Seeding and migrations skip a user deleted while they were updating it.** `UpdateAsync` no longer creates a
  missing user, so role seeding skips that member with a warning and the host still starts; the NDJSON import counts
  the record as skipped; and the Duende migration counts the user as skipped with a warning and writes none of their
  logins, MFA credentials or refresh tokens.
- **A failed organization create no longer leaves its slug taken, and an oversized organization is a `400`.** A create
  whose branding and metadata were more than a storage row holds answered `500`, the same slug then answered
  `409 slug_taken`, and reading it answered `404`. A create that fails now removes what it wrote, and a slug that names
  no organization (as earlier versions left behind) can be claimed again. Two exceptions: when the last write landed
  but its answer was lost or the call was cancelled, the organization and its slug both stay although the caller got an
  error; and when the storage fails during the clean-up too, the organization can stay and keep its slug. An
  organization the store cannot hold is `400 organization_too_large` on create, update and every domain route. A
  third-party `IOrganizationStore` may throw the new `StoreItemTooLargeException` to answer the same. Deleting an
  organization no longer removes a slug row that has changed owner meanwhile.
- **Federated users whose subject holds `/`, `\`, `#`, `?` or a control character can sign in on Azure Table Storage.**
  A SAML NameID such as `DOMAIN\jsmith`, or an OIDC `sub` such as `auth0|a#b`, answered every sign-in with a 500 and
  left a user with no login link behind. The login index now keys such a subject (and one too long for a key) by its
  SHA-256; other subjects are keyed as before, so no migration is needed. The subject still reads back as sent.
  Separately, when a first federated sign-in creates a user and then cannot record the login link, the new user is
  removed again (and deprovisioned, with its memberships, MFA credentials, SCIM group memberships and grants, and with
  `IAuthHook.OnUserDeletedAsync`) instead of being left behind. It is kept, and its link completed, when the link was
  recorded although its write failed.
- **A user deleted part-way through a federated sign-in or an email confirmation gets a redirect.** The OIDC and SAML
  callbacks redirect with `oidc_error` or `saml_error`, and the confirmation page answers as it does for an invalid
  link, not with a JSON error in the browser.
- **A rename no longer drops a user out of name search.** With an index tokenizer configured, changing a first or last
  name to one that starts the same way (Alice to Alicia) deleted the prefix rows the two share, on every provider, so
  `al`, `ali` and `alic` stopped finding the user. The same went for the part of an email address before the `@`.
  Users already affected are repaired by the at-rest backfill (`Auth:AtRestBackfillEnabled`) or
  `IUserStore.ReindexUserAsync`.
- **A write that loses a race with a delete or a deactivation no longer undoes it.** `IUserStore.UpdateAsync` on a
  user that does not exist never creates it, on any provider: it throws the new `UserNotFoundException`, which the
  HTTP APIs answer as `404` (`user_not_found`, or a SCIM error under `/scim`). A custom `IUserStore` should do the
  same. A login stamp or failed-attempt count for a user deleted meanwhile is dropped. The at-rest backfill rewrites
  a user row only if it is still the one it read, so it cannot restore a deleted user or revert a deactivation or
  password change, and it migrates a provisioning app's API key on the same terms. On SQL and DynamoDB a new user's row
  version starts at a random number, so a user deleted and created again under the same id is not taken for the old
  one. Deleting a user now removes its index rows twice (before and after the profile row), about twice the storage
  requests of a delete before.
- **Turning on blind-index tokenization no longer strands a plaintext email-domain row.** A row written before
  tokenization, naming the domain and the user id, was removed neither by the at-rest backfill nor by deleting the
  user, on any provider. Both remove it now. Rows left behind by a user already deleted are not found again: run a
  one-off cleanup of `UserEmailDomains` partitions that are not tokens if that matters to you.
- **BFF: `@authagonal/bff` claims now follow the refreshed id_token.** A role granted or removed after login did not
  reach a Node session until the next login. Each refreshed id_token is now verified as `Authagonal.Bff` verifies it
  (asymmetric signature, issuer, audience, `exp` required with 5 minutes of clock skew, `nbf`, and the session's own
  `sub`), and its claims replace the session's; one that fails leaves them as they were, and the new tokens are kept
  either way. Claim values are also written as `Authagonal.Bff` writes them, at login too: array claims such as
  `roles` were dropped and are now space-joined, and `null` and object claims now appear.
- **BFF: `@authagonal/bff` no longer fails logins and logouts when its clock is a little behind the provider's.** A
  fresh id_token or back-channel logout token carries an `nbf` of the provider's now, so a host a few seconds behind
  refused both. Both are now allowed 5 minutes of clock skew. A logout token is accepted until 5 minutes after its
  `iat`, as `Authagonal.Bff` accepts it; Authagonal's own were refused after 2, their `exp`. Login now verifies the
  id_token as `Authagonal.Bff` does, which also means one with no `exp` is refused, and one that expired less than 5
  minutes ago is accepted.
- **BFF: signing out works while the identity provider is unreachable.** `@authagonal/bff` answered logout with an error
  and kept the session when it had no discovery document and could not fetch one, and `Authagonal.Bff` answered an error
  whose response lost the cookie deletion, or waited on a revocation request for as long as the HTTP client allowed (100
  seconds by default), leaving the session in place if the browser gave up first. Both now always remove the session and
  clear the cookie, give the revocation 2 seconds, and answer as for a provider with no `end_session_endpoint` when that
  endpoint cannot be looked up.
- **BFF: a bad first discovery document no longer locks an `Authagonal.Bff` instance out for hours.** If the first
  document fetched for an authority failed the issuer or https checks (a placeholder page served during a deployment,
  say), it stayed cached, and every login and refresh kept failing until the next scheduled re-fetch. It is now fetched
  again on the next request.
- **BFF: logout now revokes the refresh token in `Authagonal.Bff`.** The revocation endpoint was looked for in a part of
  the discovery document that never holds it, so no revocation request was ever sent and the refresh token stayed valid
  at the identity provider after sign-out. Under an `https` authority a non-`https` `revocation_endpoint` is not used:
  both libraries log a warning naming it, send nothing to it, and use the rest of the discovery document.
  `@authagonal/bff` refused the whole document before, so logins through such a provider failed.
- **BFF: a token exchange that could not be done no longer reads as "no access".** In `Authagonal.Bff`, the proxy's
  exchange routes, `/bff/ws-ticket` and `/bff/token` answered 403 when the token endpoint was down or throttling, and 500
  when it could not be reached. A 5xx, 408 or 429, a network failure, a timeout or an unreadable success body now answers
  503 with `Retry-After`. A refusal is still a 403, now logged at Warning with the status and OAuth error code.
- **BFF: a rotated refresh token is no longer lost, which signed the user out everywhere.** In `Authagonal.Bff` and
  `@authagonal/bff`, once a refresh token has been sent it is redeemed and stored whether or not the request that
  started it is still there. Requests wait 10 seconds for the token call and then carry on as after any refresh that
  could not be completed, while the call runs on and its answer is stored; meanwhile that instance starts no second
  redemption for the session. The call is given up after 60 seconds (a shorter HTTP client timeout still applies), and
  the discovery fetch after 10. The cross-replica lock is held for all of it, so a slow call can no longer outlive it
  and let a second instance redeem the same token: an `ILeaseProvider` lease is asked for 30 seconds instead of 15 and
  renewed while the refresh runs, and `IBffRefreshLockStore` / `acquireRefreshLock`, which cannot be extended, for 90
  seconds instead of 15 (10 in `@authagonal/bff`), so an instance that dies holding that one delays the session's next
  refresh by up to 90 seconds. A session write that fails is retried, and if it still fails the new tokens are held in
  that instance's memory (at most 1000 sessions, for at most 10 minutes) and written by a later request; another
  instance cannot see them. A write attempt whose read of the session answers after its 3 seconds writes nothing, so it
  cannot put a spent token back over a newer one. A refresh that is still running, or held, does not write back a session
  signed out through `/bff/logout` on the same instance (`docs/bff.md` covers other removals), and that logout revokes
  the newest refresh token. `IBffSessionStore.SetAsync` / `IBffSessionStore.set` now receives a new object after a
  refresh, not the one the store returned.
- **BFF: a sign-out that cannot remove the session can be tried again without losing the newest refresh token.** A
  refreshed token held in memory was forgotten before the session was removed, so when the removal then failed, the next
  attempt revoked the spent token and left the new one valid. `Authagonal.Bff` and `@authagonal/bff` now keep it until
  the session is removed.
- **BFF: a session the identity provider has ended is answered as signed out when the store cannot remove it.** A
  removal that failed gave the request an error. `Authagonal.Bff` and `@authagonal/bff` now log it and answer as for
  any signed-out session, and treat a removal that has not finished after 3 seconds the same way.
- **BFF: the newest refresh token is kept when a store saves a write and reports it as failed.** When a store did that
  with a refreshed token held in memory, the token from the next refresh could be taken for older than what the store
  had, and was then neither saved, kept nor revoked at sign-out, so the following refresh presented a spent token.
  `Authagonal.Bff` and `@authagonal/bff` now save it, or keep it until they can.
- **BFF: a refresh lock that is slow to release no longer keeps requests waiting.** A request or a sign-out waited for
  as long as the release took, without limit if it never finished. `Authagonal.Bff` and `@authagonal/bff` now stop
  waiting after 3 seconds and log it (at Debug in `Authagonal.Bff`); a lock that is not released expires on its own.
  `Authagonal.Bff` takes each refresh's and each sign-out's `ILeaseProvider` lease under its own holder name, so a
  release that arrives late cannot free a lease taken later. While a release is outstanding, or after one has failed,
  the same instance's next refresh of the session waits for the lock as another instance would; new tokens it holds
  and could not write are served meanwhile while their access token lasts. A lock granted to a request that had already
  been given up on is released when the answer arrives.
- **Azure: `BlobLeaseProvider` honours the holder name.** Within one process, a second name renewed the first one's
  lease and could release it. Only the name that took a lease now renews or releases it, as with the SQL and DynamoDB
  providers.
- **BFF: an identity provider having a bad minute no longer signs users out.** Both `Authagonal.Bff` and
  `@authagonal/bff` ended the session on any error answer from the token endpoint, a 503 or a 429 included. A session
  now ends only when the answer is a 4xx whose OAuth `error` is `invalid_grant`. After anything else, `invalid_client`
  and `unauthorized_client` included, the session is kept: the access token is used until it actually expires, after
  which the proxy, `/bff/ws-ticket` and `/bff/token` answer 503 with `Retry-After` while `/bff/user` keeps answering
  signed in. The session's own lifetime cap still applies. A refusal that keeps the session is logged as a warning that
  names the error code, so a wrong client secret shows in the log. The same session is not retried for 5 seconds, or,
  when a 429 or 503 carries `Retry-After`, until that time, up to 60 seconds (a 503 naming less than 5 seconds is
  followed, down to 1 second, so that a retry inside the server's reuse grace window is not held past it).
  `BffTokenException` and `BffTokenError`
  now carry the HTTP status and OAuth error code; an `ITokenClient` that throws the message-only `BffTokenException`
  still ends the session, so one that can fail transiently should pass the status. `@authagonal/bff` adds
  `BffTokenError.retryAfterSeconds` and `BffRefreshUnavailableError`, thrown by `RefreshCoordinator.ensureFresh`, and
  serves its cached discovery document when a re-fetch fails, as the .NET package does; both now pause 5 seconds
  after a failed re-fetch and ignore a re-fetched document that does not pass the issuer and https checks. After such a
  document `@authagonal/bff` waits 5 seconds too, while `Authagonal.Bff` asks again at once and then at most every
  5 minutes; a document with an `http` `jwks_uri` under an `https` authority it counts as a failed fetch instead.
- **`@authagonal/bff`: a failed token refresh no longer ends the Node process.** A refresh that failed for any reason
  other than a token-endpoint error status (the identity provider unreachable, a body that is not JSON, a session store
  that throws) also raised an unhandled rejection, which Node's default turns into exit code 1, although the caller had
  handled the error. The caller still gets the error.
- **The token endpoint no longer answers `invalid_grant` for a failure of the server's own.** With no usable signing
  key, or when a store client threw an `InvalidOperationException` of its own (SqlClient does when its connection pool
  is exhausted), `/connect/token` answered 400 `invalid_grant`, on which clients end the session, and an authorization
  code or device code presented meanwhile was used up. With no usable signing key it now answers 503
  `temporarily_unavailable` with `Retry-After: 30`, before a code, refresh token or approval is consumed, so the same
  one works once the key is back. A retry inside the reuse grace window, whose token is already spent, is asked for
  that wait only if the window will still be open after it, for 2 seconds if only that fits, and is otherwise answered
  `invalid_grant`, revoking nothing. Any other such exception is now an unexpected error like any other (500). Refusals
  keep their codes and messages, and so does a hook that throws to refuse. A custom `IProtocolTokenService` or subject
  resolver that threw `InvalidOperationException` to refuse now gets a 500; throw `ProtocolTokenException` instead.
- **A node that has read no signing key no longer judges a token.** It answered `/connect/revocation` of an access token
  with `200` without revoking it, `/connect/introspect` with `active: false`, userinfo with `401 invalid_token`, and the
  JWKS with an empty key set that could be cached for an hour. All now answer `503` `temporarily_unavailable` with
  `Retry-After: 30`. An invalid token on a node that has its keys is answered as before, and a refresh token, which
  needs no key, is still introspected and revoked without one. Elsewhere such a node answers as before: end-session
  ignores the ID token hint, and the admin API and the other endpoints behind the bearer scheme answer `401`. A custom
  `IKeyManager` is read the same way: an empty `GetSecurityKeys` now means that no key has been read, so one that signs
  must list the public key it signs with, or the four endpoints above answer `503` for as long as the list is empty.
- **A rate-limited client authentication answers 429, not `invalid_client`.** Over the client-secret limit, the token,
  PAR, introspection, revocation and device authorization endpoints answered 401 `invalid_client`, which tells a client
  that its credentials are wrong. They now answer 429 `temporarily_unavailable` with `Retry-After: 60` and no
  `WWW-Authenticate` challenge. The limit itself is unchanged.
- **The Azure lease provider holds a lease for one node, as `ILeaseProvider` says.** It remembered a lease by resource
  alone, so with two node ids in one process the second was told it held the first one's lease, and could release it.
  A second node id is now refused while the lease is held, and only the holder's release does anything.
- **Releasing a lease no longer throws.** `ILeaseProvider.ReleaseAsync` is documented as never throwing, but the SQL and
  DynamoDB providers let a timeout or a cancellation out, and the Azure provider those and a network failure that
  outlasted its retries. All three now log it at Debug and leave the lease to expire.
- **A cluster event poll that keeps failing no longer logs an Error at every poll interval.** The Azure Table, SQL and
  DynamoDB buses log the first failure, then at most one line a minute with the number of polls that failed since the
  last one, and one Information line when polling recovers. `Authagonal.Core` gains `ClusterPollFailures`.
- **One cluster event that cannot be decoded no longer holds up its whole topic.** A row whose payload was not base64,
  or was otherwise malformed, failed every later poll of that topic for as long as the row lasted, so events around it
  were delivered again at each poll or not at all. The Azure Table, SQL and DynamoDB buses now skip it with one Warning
  naming the topic and row id, and deliver the rest once. On SQL and DynamoDB a row with no payload is skipped in the
  same way instead of being delivered as an empty event.
- **A federated login no longer returns 500 when the upstream IdP is down and nothing is cached.**
  `/oidc/{connectionId}/login` now answers as the callback does for the same failure: a redirect to `returnUrl` with
  `error=oidc_error`, logged at Warning with the connection id. A `jwks_uri` that answers something other than a key
  set, such as a maintenance page, is handled the same way. A connection whose metadata URL or document is wrong
  fails as before. A `returnUrl` (SAML: `RelayState`) still carrying `error` or `error_description` from an earlier
  attempt has them replaced, so the page no longer reads the old pair.
- **`Cache:OidcDiscoveryCacheMinutes` set to 0 or less no longer breaks every federated OIDC login.** The cache refused
  the lifetime and the login failed with an error; such a value is now read as 1 minute, as for SAML metadata.
- **A replica no longer drops out of cluster coordination until it is restarted.** The event bus poll loop (Azure Table,
  SQL and DynamoDB) ended for good on any cancellation that was not a shutdown, such as an HTTP timeout inside a
  subscriber, and nothing was logged. Now only stopping the bus ends it, and a failed poll is logged at Error and tried
  again at the next poll interval. On Azure, a first create of the lease container or the event table that failed was
  never retried, so the replica could not become leader or publish; it is now tried again, and a container or table
  deleted while the replica runs is created again. A create that keeps failing is logged at Warning the first time, then
  at most once a minute with a count, and at Information when it succeeds. A blob lease attempt that finds its container
  or blob missing now returns "not acquired" instead of throwing. An identity that may use the container or table but
  not create it (the create answers 401 or 403) is logged once, and the existing one is used.
- **Federated OIDC login no longer fails for up to an hour after the IdP rotates its signing key.** An id_token the
  cached keys do not verify now refetches the discovery document and JWKS and is validated once more, at most once
  every 5 minutes per metadata URL.
- **An upstream IdP outage no longer breaks logins as soon as the discovery cache expires.** The last document read is
  served for up to 24 hours past its expiry, with a Warning, and a failed fetch is not retried for 10 seconds. Logins
  that arrive while a fetch is running share it, and each fetch is bounded to 30 seconds. Upstream token refresh uses
  the same cache. A `jwks_uri` answer without a `keys` array, such as `{}` or a JSON error, or with one that has entries
  none of which is a key, such as `[null]`, counts as a failed fetch; an empty `keys` array is still taken as given.
- **A session that cannot be read no longer returns 500 on every page.** With server-side sessions, a storage error, a
  failing at-rest cipher or a corrupt session row made every request carrying that cookie fail, the login page and
  discovery included. Such a request is now handled as signed out and logged at Warning with a hash of the session id.
  No row is removed for failing to read: unless a new login replaces it, the session works again once a storage or
  cipher failure ends, and a row that cannot be decoded is left for the expiry sweep, since a newer node may be able to
  read it. Signing out is the other exception. While the session cannot be read, `/connect/endsession`,
  `/api/auth/logout` and the SAML logout endpoints answer 503 `temporarily_unavailable` with `Retry-After: 30` and keep
  the cookie, rather than report a sign-out that left the session alive. Signing out of a session that cannot be decoded
  removes its row, and `/connect/endsession` and `/saml/{connectionId}/logout` ask for confirmation first. Signing out
  of it through `/connect/endsession`, `/api/auth/logout` or
  `/saml/{connectionId}/logout` also revokes the user's session-bound grants and notifies the relying parties, using the
  user id stored on the row. Those notifications carry no `sid`, which cannot be read, and from `/api/auth/logout` and
  `/saml/{connectionId}/logout` they go over the back channel only. A session past the expiry stored on its row counts
  as expired instead: signing out with its cookie revokes and notifies nothing, and the row is left for the expiry
  sweep. A host's own `ITicketStore` is unchanged. The login app's Sign out button now stays signed in and shows an
  error when the sign-out fails, instead of showing the user as signed out.
- **A node no longer stops issuing tokens when its cached signing key expires.** It could not sign from the expiry
  until its next cache refresh, up to an hour later, although the successor was already published. The successor read at
  the last refresh now takes over at the expiry instant, and a refresh also runs shortly before the expiry and again at
  it. A refresh that fails within five minutes of the expiry, or after it, is retried after 1, 2, 4 seconds and so on up
  to 30, each failure logged, instead of waiting for `Auth:SigningKeyCacheRefreshMinutes`. A failure to publish the
  successor is logged and no longer fails the refresh. If the signing key options cannot be read, after a bad
  configuration reload for one, that is logged at Error and the refresh is tried again in 30 seconds.
- **A published signing key that cannot be read for a while stays in the JWKS.** A refresh that found a key's row but
  could not decrypt it dropped its public key from `/.well-known/openid-configuration/jwks`, so tokens signed with it
  stopped validating. The node now keeps the public key it had already published, and logs at Error, until the key can
  be read again or its retention ends. It never signs with a key it cannot read, and a node that
  has not read the key since it started has nothing to keep.
- **One signing key that cannot be read no longer stops the host from starting.** A key the at-rest cipher refuses, or
  whose material does not parse, is logged at Error with its id and, on a node that has not published it before, left
  out of the JWKS while another active, unexpired key can sign. The successor's due time is then measured on the key
  that does sign, and when that key expires its published successor takes over. In every take-over, beside an unreadable
  key or not and whichever row the store reads first, the successor is stored before the expired key is deactivated, so
  a take-over whose write fails is tried again, and a deactivation that fails is logged at Warning and does not fail the
  call. A key due for replacement that has another active key able to sign beside it gives way to that one, and no
  successor is promoted yet. When no active key can sign and no successor can take over, start and refresh fail with an
  error naming the key ids and no replacement is generated;
  restore the cipher, or delete the row if its key is lost for good. A published successor that cannot be read is
  replaced at most once, after it is an hour old; with two or more unreadable, unexpired successors nothing more is
  published and an Error names them. `/health` answers Degraded, which keeps its status 200, while the key it reads
  first cannot be read and another active key signs, and Unhealthy when none does. A running node whose refresh fails
  now keeps its previous signing key and JWKS together, less any key deleted or deactivated since. Keys more than two
  hours past expiry are no longer read through the cipher at all: the built-in stores return them with empty
  `KeyMaterialJson`, and their `StoreAsync` refuses a key with no material. `SigningKeyInfo` gains `ReadError`, which a custom `ISigningKeyStore` sets for a row it holds but
  cannot read (a store that throws instead behaves as before). The SQL and DynamoDB stores no longer decrypt and
  re-encrypt a key to deactivate it.
- **The French "Sign out" button reads "Se déconnecter"** rather than "Se déconnecte", and the button that ends another
  session reads "Déconnecter".
- **The "Delete my account" confirm button no longer clips its label.** On a narrow screen, or in several languages,
  the label wrapped inside a fixed-height button; the two buttons now stack when they do not fit side by side. The
  "Set up two-factor authentication" button above it grows to hold a two-line label.
- **Login app texts that showed in English in every language are translated.** The security, active sessions and
  "Your data" blocks of the account page, the "Manage account" button and several MFA setup messages passed keys that
  were in no locale file, and the device sign-in page passed none at all. All eleven locales now have them, and
  `npm run check:i18n` fails when the source names a key that `en.json` lacks. A host that fills in these keys itself with
  `i18n.addResourceBundle(lng, 'translation', resources, true, false)` (deep, no overwrite) now gets the shipped text;
  pass `true` as the last argument to keep its own.
- **A failed backup or restore exits `1` with a message.** A restore that was refused (an unsigned or corrupt
  archive, a wrong input path), a bad connection string, or an unreachable store ended both tools as an unhandled
  exception with exit code `134`; the documented code is `1`. The error now goes to stderr, without the connection
  string. The migration CLI does the same for a source or target connection string it cannot read. A dry run of restore ends "Dry run: N entities would be restored" rather than "Done: N entities restored", and
  `--input` with a trailing slash works.
- **The account page no longer offers a data export or account deletion that the server cannot do.** "Download my data"
  and "Delete my account" were always shown, although this library maps neither `GET /api/v1/account/export` nor
  `POST /api/v1/account/erasure`, and clicking them said "Please try again". `GET /api/auth/profile` now returns
  `accountExport` and `accountErasure`, worked out from the routes the host maps, however it serves the login app,
  and each button, or the whole "Your data" block, is hidden when its route is missing. A host that answers a route some other way (a gateway in front
  of it, middleware, or a different route template) must now set `Auth:ShowAccountExport` or `Auth:ShowAccountErasure`
  to `true`, or its button disappears. Where a button is shown and the call finds no route, the page says the feature is
  not available and to contact the administrator, and an expired session asks the user to sign in, whether it is found on loading the page, saving, listing or ending sessions, exporting or deleting. An
  older server without the two fields still shows both buttons.
- **The backup tool's image builds again.** `tools/Authagonal.Backup/Dockerfile` did not copy the
  `Authagonal.Backup` library the tool is built from, so `docker build` failed.
- **The command-line tools refuse what they do not understand.** `authagonal-backup`, `authagonal-restore` and both
  commands of the migration CLI ignored a mistyped or unknown argument, so `--DryRun` on restore performed a real
  restore and `--mode clen` restored as `upsert`. Each now says what is wrong, lists the valid options and exits `1`
  before it connects to anything, so a script that passed an ignored argument will now fail. `--DryRun` and `--dry-run`
  both work in every tool, a switch may be followed by `true` or `false` (`--dry-run false` on backup and restore used
  to mean a dry run), `--help` prints the options, and a dry run of the migration CLI no longer creates tables in the
  target. Command lines that used to run and are now refused: `--encryption-key ""`, such as from an unset shell
  variable, which made an unencrypted backup with only a warning; `--tables ""`, which backed up no tables, and `--tables`
  with no table name in it, such as `,`; `--output ""`; `--mode ""`; `--manifest-key ""`; a value that is only white
  space (`--prefix`, `--clean-env` and `--SecretProvider:VaultUri` still take an empty one); an option whose value begins with `--`, such as `--output --x`; `--UsersMode` or `--OnDuplicate` given as a
  number; and `--Version=` with nothing after it. `--name=value` and other casings, which backup and restore ignored
  before, now take effect, so `--mode=clean --allow-clean-all-envs` now deletes.
- **A federated sign-in for a user with MFA enabled and no credential asks them to set one up.** A SAML or OIDC
  sign-in for such an account went to an MFA challenge with no method to choose. It now goes to the MFA setup page, as
  under a `Required` policy. A connection with `ChallengeMfaAfterLogin: false` still skips MFA, and an account with any
  confirmed credential is still challenged.
- **A user with MFA enabled and no credential can sign in again.** A password sign-in for such an account (typically
  migrated from ASP.NET Identity with email or SMS two-factor, or with an authenticator key that could not be decoded)
  returned `mfaRequired` with no methods, a dead end. It now returns `mfaSetupRequired`, so the user enrolls a factor
  before getting a session; that includes users migrated before this release. `MfaEnabled` stays on. An account with
  any confirmed credential, usable or not, is still challenged. The Duende migration now warns with the count and ids
  of the users it carries over in this state. It writes the
  authenticator key and recovery codes of a user it creates before the user's row, so a target that is already serving
  sign-ins never asks such a user to enroll a new factor while the old one is still to be copied, except one who turns
  two-factor on in the source while the run is reading users (see "Two-factor users" in `docs/migration.md`); a factor
  that cannot be stored leaves the row unwritten and fails the users pass. The MFA pass no longer writes credentials for
  a user the target does not have, and factors written ahead of a row are taken back when the row cannot be created. It
  warns when it leaves a source user's factor out because they have one of their own in the target. A set-up left
  unfinished in the target no longer stops it copying a user's source factor. Completing that enrollment does not update
  `LastLoginAt` or clear the failed-attempt count, or upgrade an imported password hash; the next sign-in does. A set-up
  token no longer changes sign-in methods once the account has a factor: with MFA enabled and a confirmed authenticator
  or passkey, or an unused recovery code, the setup and confirm calls answer it `403 mfa_required`, and the set-up page
  then says that the account already has a sign-in method and links to the sign-in page.
- **One email collision no longer fails the Duende users pass.** Two source users whose emails differ only in case, or a
  source email that another user in the target already holds, made the users pass fail on every run, so the migration
  could not finish and external logins and MFA were never copied. The colliding row is now skipped with a warning naming
  both ids, and the run completes (the migration CLI exits `0` where it exited `2`). An `Upsert` run that moves
  an address from one user to another gives it to the new one, whichever is written first. When that means coming back
  to a row the target held, a user deleted while the run is going is not written back. Which row wins is fixed: a user
  already in the target, otherwise not deleted over deleted, then not blocked over blocked, then the lowest id; under
  `CreateOnly` a row already in the target cannot win an address it does not hold. Nothing
  keyed on the id of a skipped user with no row in the target is written; one who has a row keeps it unchanged, and the
  warning says that nothing else about the row, deactivation included, was applied. A dry run reports
  the same collisions and counts, including those with users only the target holds. A
  source `NormalizedEmail` that is not upper case is folded, where it was stored as written: that user could not be
  found by email, and the pass could fail on the address. A `CreateOnly` run does not rewrite a row already stored
  that way, and warns that it cannot be found by email. A rerun keeps a login the target has since linked to another
  user, and warns. A pass that does fail now reports the rows it had written instead of 0. A rerun indexes by email a user already in the target that an interrupted run left unfindable; a dry run repairs nothing, so where such a user shares an address it can name the other one as the winner. A rerun against the SQL or DynamoDB stores no longer fails on a user already there.
- **A failed Duende users pass no longer lets the user-keyed passes write for users it did not create.** The external
  logins, MFA and (when enabled) refresh-token passes work by user id and never check that the user exists, so when
  the users pass failed (for example an `IsBlocked` column of a type that cannot be read as a flag) the run still wrote
  logins, TOTP secrets, recovery codes and grants for users it had not migrated. They are now skipped when the users
  pass fails, and each one adds `<Pass>: skipped because the Users pass failed, ...` to the report's errors so the run
  still reads as failed and is retried. The report also gains `UserStateColumns`, the optional `AspNetUsers` columns
  (`FirstName`, `LastName`, `IsBlocked`, `IsDeleted`, `DateCreated`) the run found, in the database's own spelling, so
  an operator can see whether the user-state columns were read at all (empty for a plain Duende schema).
- **Duende migration carries blocked and deleted users, names and creation dates.** When the source `AspNetUsers`
  has the IdentityExpress-style columns `IsBlocked`, `IsDeleted`, `FirstName`, `LastName` and `DateCreated`, the users
  pass now reads them (by name, only when present; a plain Duende schema is read exactly as before). A blocked or
  deleted user is migrated with `IsActive = false` instead of being able to sign in, a non-empty name column wins over
  the `given_name`/`family_name` claims, and `DateCreated` becomes `CreatedAt` instead of the migration time (a date
  before 1601-01-01 UTC, which Table Storage cannot hold, is left at the migration time with a warning naming the
  user).
- **ASP.NET Identity V2 password hashes verify.** A base64 blob with marker `0x00` (PBKDF2-HMAC-SHA1, 1000 iterations,
  exactly 49 bytes) now verifies and is upgraded to the native format on the next login; it used to fail, so those
  users could not sign in after a migration.
- **ASP.NET Identity V3 PRF 2 is HMAC-SHA512, not SHA-384.** The V3 verifier mapped PRF 2 to SHA-384 and 3 to
  SHA-512, but Microsoft's `KeyDerivationPrf` is `0` = HMAC-SHA1, `1` = HMAC-SHA256, `2` = HMAC-SHA512. Every hash made
  by `PasswordHasher<T>` with default options (PRF 2) failed to verify. V3 hashes with PRF 2 are now verified as
  HMAC-SHA512, so any hash that had been built as PRF 2 = SHA-384 to match the old mapping no longer verifies. PRF 3
  remains accepted as SHA-512 (a legacy alias; Microsoft never writes it), and any other PRF value fails.
- **SCIM domain bounds that share no domain now permit no address.** When both
  `Scim:Clients:{clientId}:AllowedEmailDomains` and the token's `allowedEmailDomains` are set and have no domain in
  common, create, PUT rename and PATCH rename refuse every address, an organization-scoped token's included. A token already issued whose bound does not overlap
  the client's can therefore no longer provision, and minting one answers `400 invalid_request`, naming the
  configuration key.
- **SCIM PATCH attribute names are matched without regard to case** (RFC 7643 section 2.1), with or without their core
  schema URN, in value objects as in paths: pathless add and replace for Users and Groups, the `name` sub-attributes,
  `emails` `value` and `primary`, and `members` `value`. A pathless operation naming `members` is refused however it is
  spelled.
- **A SCIM PATCH that cannot be read one way is refused with `400 invalidValue`.** `active` must be a boolean, or `true`
  or `false` as a string; a number, an object or an array, or a `null` in an operation with no `path`, used to be
  answered `200` and leave the account as it was (a `null` where the `path` names `active` is refused with `invalidPath`
  for a client-scoped token and `invalidValue` for an organization-scoped one, whose `null` with no `path` is still
  ignored). One value object carrying the same attribute twice, under any spelling, is refused. So are a `members` entry
  that is not an object, and a string attribute (`userName`, `externalId`, the name parts, `displayName`,
  `preferredLanguage`, `locale`) given a value that is not a string; these used to answer `500`, or `200` with the value
  ignored or misread. `null` for a string attribute in an operation with no `path` is still ignored. Nothing in a
  refused request is applied.
- **SCIM `emails.primary` sent as the string `"True"` is honoured,** so a PATCH on `emails` takes that address as the
  `userName` and not the first one listed.
- **A SCIM PATCH with no `path` applies `emails`, `displayName` and names written as `name.givenName`,** which used to
  be answered `200` and dropped. `emails` applies where no `userName` is given, so it can change the login address, as
  `path: "emails"` does. In an `add`, only an entry that is primary, of type `work` or of no type changes it; a `home` or
  `other` address leaves it as it is. `displayName` applies where neither name part is given. An `emails` value that
  names no address (an empty string or array, or entries with no `value`) leaves the address as it is and the rest of
  the operation is applied, an `active: false` beside it included. An `emails` that is neither a string nor an array, an
  entry that is not an object, or an entry `value` that is not a string is refused with `400 invalidValue`. Both hold
  with or without a `path`.
- **A SCIM `members` value that is not an array is refused with `400 invalidValue`,** where it used to be answered `200`
  and change nobody.
- **Revoking an already-rotated refresh token ends the live token descended from it.** `/connect/revocation` follows
  the rotation chain and revokes the live refresh token and its access tokens. The user's other refresh token chains at
  the client are left alone, including when the live token is refreshed while it is being revoked, which answers
  `invalid_grant`. A revocation repeated after a failure part way ends what the first attempt did not. Otherwise,
  presenting a rotated token for a refresh is handled as before. The live token's grant is kept, marked revoked, until
  it expires, so a retry inside the reuse grace window of the token before it is refused with `invalid_grant` and ends
  nothing else. A node still on an earlier version reads a token so marked as a reused one when it is presented, so this
  holds once every node is upgraded. A host's own `IGrantStore` has to write `Data` along with `ConsumedAt` in
  `TryMarkConsumedAsync`, as the interface requires: revocation records itself there, and with a store that writes
  only `ConsumedAt` a refresh that meets a token being revoked is still read as replay and ends the user's other
  chains at the client.
- **The SQL and DynamoDB grant stores remove a subject's grants by type.** Removal by type matched no row on those
  stores: replay detection and sign-out left the refresh tokens working, and ending a session or revoking an authorized
  app removed no grant row. The type is now read from the index row's sort key, which covers rows written by earlier
  versions. A grant that an earlier removal left behind stays until it expires or is removed again.
- **A reused refresh token's grant is written back only while it is still live.** For a client that reuses its refresh
  token, a grant revoked or consumed while the refresh was being served stays so, and the request answers
  `invalid_grant`. Refreshes of one token running at once each record their access token on the grant, so revoking the
  refresh token revokes them too, and two retries inside the reuse grace window are both served. The one exception is a
  revocation that overlaps a refresh: an access token issued by a `ReUse` refresh, or by a retry inside the grace
  window, while the revocation is being made can stay valid until it expires. To that end a grant read by key carries
  `PersistedGrant.Version`, and `TryUpdateDataIfUnconsumedAsync` writes only if the row is still at it. A host's own
  `IGrantStore` behaves as before until it sets the property and checks it. A write that loses to another is made again
  after a random, growing pause, and a `ReUse` refresh keeps the scopes it filtered when it does, so its answer's `scope`
  and ID token leave out what the client or the user is no longer allowed. A request whose grant cannot be written within
  5 seconds answers `503` `temporarily_unavailable` with `Retry-After`: no access token is issued, the refresh token
  stays good and no session ends. A retry inside the grace window gives that answer only while the request it asks for
  still falls inside the window, giving up sooner to leave the time; where no such request would fit, with less than
  3 seconds of the window left or once a slow write has used that time up, it keeps trying until the 5 seconds have
  passed and then answers `invalid_grant`, revoking nothing. A successor token used while it is still trying after a
  slow write has used that time up refuses the retry in the same way, and is not read as replay.
- **A retry inside the reuse grace window is checked as a refresh is.** It is answered with only the scopes the client is
  still allowed, and with `invalid_grant`, revoking nothing, when none is left. The host's issuance gate
  (`IAuthHook.OnTokenIssuingAsync`) is now asked about it, with the same inputs as for any refresh, so a host that
  refuses the user answers `access_denied` and ends nothing. A retry got neither check before. A refresh that loses the
  rotation to another of the same token is served as a retry, and asks the gate a second time.
- **A revocation that cannot finish is not answered as done.** `/connect/revocation` answers `503`
  `temporarily_unavailable` with `Retry-After` when a refresh token's grant cannot be claimed within 5 seconds (it gave
  up after ten lost claims, with a server error). An access token whose revocation the store refuses now fails with a
  server error; it was answered `200` and stayed valid. Send the request again in both cases. A revocation that the
  host's own request timeout (`UseRequestTimeouts`) ends gets the answer the host configured for a timeout, also where
  `UseRequestTimeouts` runs before `UseAuthagonal`, which used to answer a server error there.
- **Renewing a server-side session updates only a session that still exists,** so a session revoked while a request is
  running stays revoked and reads as signed out on the next request. **A completed login over a session now gets a new
  session id**, including one made after the request's cookie failed revalidation: the session the request's cookie
  names is removed, so a copy of that cookie opens nothing (it used to open the new session, even after a password
  reset). The login ends with a session even if the one its cookie named was revoked while it was running. A request
  whose renewal finds the session gone, one still running when the browser signed in again included, sends no session
  cookie: it used to send the old one back over the new, which signed the browser out. A host that
  signs users in with its own `SignInAsync` call on the cookie scheme marks that with
  `CookieSignInHelper.MarkCompletedLogin`; without the mark, a sign-in over a live session is treated as a renewal and
  keeps the id. With server-side sessions the cookie scheme's `TicketDataFormat` and `CookieManager` are wrapped after
  every `Configure` and `PostConfigure`, so a host's own are kept, however it sets them. The wrapping is done as an
  options validation: a validation of these options that a host registers after `AddAuthagonal` sees the wrappers, so
  one that requires its own `CookieManager` or `TicketDataFormat` type now fails (with `ValidateOnStart`, the host does
  not start). Register it before `AddAuthagonal`. (A format set in a
  `PostConfigure` would otherwise replace the one that writes the new id, and that browser is signed out by its second
  sign-in with nothing in the log.)
- **A server-side session that cannot be renewed no longer fails the request.** With storage readable but refusing
  writes, a session due for renewal (past half its lifetime, or for security stamp revalidation) answered `500` on every
  page requested with its cookie. The cookie handler's own renewal is now logged at Warning with a hash of the session
  id, the request is answered with the session as it was and sends no session cookie, so that it cannot replace a newer
  sign-in's, and a later request renews it. Where the session was written and only its entry in the user's session
  list was not, the cookie is sent, whether or not the list already held the entry. A sign-in whose write fails still fails, a host's own `SignInAsync` over a live
  session included. A host that gives the cookie scheme an events class of its own, or sets `EventsType`, keeps the
  failing renewal. Where the entry could not be written and the store then does not answer whether the session has been
  removed meanwhile, the cookie is sent: it opens nothing if the session is gone, but where a sign-in in the same
  browser removed it, it replaces that sign-in's cookie.
- **A pushed authorization request is resumed only under the issuer it was pushed to, and under the resuming host's
  organization pin.** Another issuer answers `invalid_request`. A host with an authoritative organization pin
  (`ITenantContext.OrganizationIdIsAuthoritative`, `Organizations:PinnedHosts`) now supplies the pinned organization to
  a resumed request that names none and refuses a resumed request for another organization with `400 access_denied`.
  The pin reads parameter names without regard to case and checks every value given. A request stored by an earlier
  version records no issuer and is resumed under any. Requests pushed during a rolling upgrade may lose the recorded
  issuer until the last old node has stopped.
- **Expired SAML replay and server-side session rows are collected.** The Azure Table expiry sweep now covers
  `SamlReplayCache`, `Sessions` and `SessionsByUser`; the upstream refresh token stored for a session is left to its own
  expiry. Replay ids written by an earlier version state no expiry and are kept. On DynamoDB, replay rows now carry a
  TTL and TTL is enabled on the `SamlReplayCache` table at start: the host's credentials need
  `dynamodb:DescribeTimeToLive` and `dynamodb:UpdateTimeToLive` on it, or TTL has to be enabled on the `ttl` attribute
  by whoever provisions the table. Without either the host still starts, logs a warning naming the table and the reason,
  and the rows remain, as do rows written by an earlier version. A table for expiring rows that already has TTL on
  another attribute is left as it is, and the host logs a warning at start naming the table and both attributes.
- **The cluster-wide rate limit falls back to a per-instance limit when its store cannot answer.** With
  `Auth:DurableRateLimiting` on, a request the store cannot count, because it throws or does not answer in time (a
  locked SQLite database included: its counts are now made one at a time and give up after about 1.5 seconds, so a
  burst of checks no longer holds a thread each and is answered), is now
  counted in process against a budget of the same size, and an outage is logged once at its start and once at its end.
  The two counts are kept apart, so an instance whose store fails only some calls can allow two to three times the
  budget in a window. An Azure Tables counter that runs out of time under concurrent writes is counted the same way; one
  that has spent its retry budget is still refused. Both limiters hold a long key (over 512 characters, or with a
  character a store refuses) in one bounded form, at most its first 512 characters followed by part of a SHA-256 of the
  whole. The counter store's contention messages name the kind of bucket and no longer carry the key. For that the
  tenant now comes after the kind in the stored key, so nodes on the earlier version count separately during a rolling
  upgrade.
- **Guarded outbound requests are bounded by one deadline and a size cap.** The client's timeout (10 seconds where it is
  set to infinite) now covers every redirect hop, the headers and the body. A provisioning call has its own timeout,
  `TryTimeoutSeconds` included. Responses to requests sent through `SafeOutboundHttp.SendAsync`, the provisioning try
  and `/groups/try` among them, are read in full before they are returned and are refused above 1 MiB.
- **Provisioning confirm, cancel and deprovision, and back-channel logout, are judged by status.** The body of a
  successful answer is not read, so its size or a slow body no longer turns it into a failure
  (`SafeOutboundHttp.SendForStatusAsync`). `/groups/confirm`, `/groups/cancel` and an owed delete are judged the same
  way.
- **A failed user create no longer leaves part of a user behind, and user values that Azure Table Storage refuses in a
  key are encoded.** Names, addresses, external ids and the other user values used in table keys may contain `/`, `\`,
  `#`, `?` or control characters. The Azure, SQL and DynamoDB stores remove what a create had written when it fails. The
  escape character of the encoding is U+241B. An email or external-id row that an earlier version keyed with that
  character literally is still read and removed, and an id whose encoded form is such a row does not find its account;
  any other existing Azure table key so encoded that holds it
  (name-prefix, domain and role rows) is no longer found. External-login keys follow the rule given above for hostile
  and over-long keys, not this encoding.
- **An address whose email index row names a user with no profile can be registered again.** The create replaces the
  row only while it is still as it was read, and logs that at `Information`. Keep sign-ups off while restoring a backup
  into a live deployment.
- **Concurrent failed sign-ins count towards the lockout.** SQL and DynamoDB increment the count in one conditional
  statement; Azure Table Storage retries its conditional write with a jittered wait, up to 50 attempts; past that, which
  takes several hundred failures at once on one account, the sign-in is refused as usual and that failure is not
  counted.
- **The per-address sign-in and registration-mail limits count every spelling that the user lookup treats as one
  address.**
- **An email domain is keyed in the SSO domain index in one form** (upper-cased, then lower-cased), so every spelling of
  an address that reaches a user also reaches that domain's SSO row. ASCII domains key as before. SSO domain rows saved
  under the lower-cased form of a domain that now normalises differently are moved to the new key when the server
  starts. A row already under the new key is kept; an older row naming another connection is removed, with a warning
  that names both. Where there is more than one row for a domain, the one in force is kept and the others are
  removed, so that none of them takes over when that one is deleted. A host that registers only `AddAuthagonalCore`, or
  has a store per tenant, runs `SsoDomainRekey.RunAsync` over each store before serving. **A host's own
  `ISsoDomainStore` has to key rows by `EmailDomain.Normalize`** of the domain it is given, not its lower-cased
  spelling. An instance of the previous version does not see a moved row. **The server does not start when the SSO
  domain index cannot be read,** even with no domains to seed: a row still under its earlier key would not be seen by
  the SSO checks, and only reading the index shows whether there is one.
- **The admin token route answers 400 when the organization cannot be settled** (`access_denied` or
  `account_selection_required`). It answered 500.
- **`prompt=consent` survives a fresh sign-in.** `prompt=login consent`, or `max_age` with `prompt=consent`, lost the
  consent screen when the user had to sign in again.
- **Removing the last confirmed factor turns multi-factor off even when an unfinished enrolment is pending.**
- **The MFA setup page keeps its `returnUrl` and `backUrl`** when it sends the user to sign in again.
- **A sign-in that upgrades a password hash can no longer restore a password changed, or an account deleted, while it
  ran.**

### Security
- **The runtime floor is now .NET 10.0.16 and 9.0.23 (was 10.0.10 and 9.0.18).** A host with
  `Auth:RequireMinimumRuntime=true` on 10.0.10 to 10.0.15, or 9.0.18 to 9.0.22, now refuses to start; left at the
  default `false` it logs `Critical` and starts. 10.0.16 is the first release with the fix for CVE-2026-128145
  (`System.Text.Json`, `System.Formats.Cbor`). .NET 9 is out of support and no 9.0 runtime has that fix; on .NET 9 the
  server references `System.Text.Json` 10.0.16, which does. The published images move to 10.0.16, the
  `Microsoft.AspNetCore.Authentication.JwtBearer` lower bounds to 10.0.16 and 9.0.23, and the migration CLI's
  `System.Security.Cryptography.Xml` to 10.0.16. The SDK pin is unchanged.
- **The floor is checked against the ASP.NET Core shared framework as well as the .NET runtime.** The XML, PKCS and
  CBOR assemblies ship in the former, which one host can have at an older patch than the runtime; only the runtime was
  read, so such a host was told nothing. The message names which of the two is behind.
- **Referenced packages move to patched releases,** so the shipped projects no longer resolve a package NuGet audit
  reports where a patched release of the same line exists: `Microsoft.Bcl.Cryptography` 10.0.16 (was 10.0.2),
  `System.Text.Json` 10.0.16 on .NET 9, `System.Formats.Cbor` 9.0.24 on .NET 9, and
  `System.Security.Cryptography.Xml` and `System.Security.Cryptography.Pkcs` where they resolved lower.
  `Microsoft.AspNetCore.DataProtection`, a direct reference of the AWS and SQL providers, also moves from 10.0.11 to
  10.0.13, and from 9.0.19 to 9.0.21 on .NET 9, with its transitive packages. That one is an audit fix too: through it
  those two providers resolved `System.Security.Cryptography.Xml` and `System.Security.Cryptography.Pkcs` 10.0.11
  (9.0.19 on .NET 9), and now resolve 10.0.13 (9.0.21).
- **BFF log lines no longer carry a session's id.** `Authagonal.Bff` names a session by a short hash instead, and
  logs an error that names the id without it; `@authagonal/bff` writes `[session id]` in its place. Store errors in a
  browser's request name a short session reference too, as in a refresh. `Authagonal.Bff` throws one that named the id
  as a copy, which may have another type (a cancellation stays one). `@authagonal/bff` throws a new error, keeping
  `name` and `code`; an `AggregateError` stays one, with its inner errors, and a cancellation that does not carry the id
  passes as it came.

## [0.32.0], 2026-11-01

### Added
- **Organization admin API.** `/api/v1/organizations` (list, create, get by id or slug, update, delete), its members
  (`/{id}/members`, `/{id}/members/{userId}`) and email domains (`/{id}/domains`, `/{id}/domains/{domain}/verify`,
  `/{id}/domains/{domain}`), `POST /api/v1/organizations/backfill`, and `GET /api/v1/profile/{userId}/organizations`,
  behind `AdminApi:Enabled` and the admin scope. Failures are `{ error, error_description }` at 400, 404, 409 or 502.
  A domain is proved by a TXT record at `_authagonal-org.<domain>` read through the new `ITxtResolver` (DnsClient by
  default, replaceable). Every write is audited (`organization.created` through `organization.backfill`).
- **Invitations.** `POST /api/v1/profile/invite` creates an unconfirmed account, optionally with an `invited`
  organization membership, and emails a seven-day link; `POST /api/v1/profile/{userId}/resend-invite` sends it again.
  `IEmailService.SendUserInviteEmailAsync` is a default interface member (it sends the password-reset email with the
  accept link), the built-in sender writes it in the inviting administrator's language wearing the organization's
  `appName`, `logoUrl` and `primaryColor`, and `IInviteLinkBuilder` decides where the link points
  (`{issuer}/accept-invite?p=<token>` by default). Setting a password through the link confirms the address and moves
  the user's `invited` memberships to `active` (`organization.member.joined`).
- **Accept-invite page.** The login app serves `/accept-invite` at the host root, outside `/login`, and exports
  `AcceptInvite` for hosts built on `@authagonal/login`.
- **Backfill.** `POST /api/v1/organizations/backfill` turns the legacy free-text `AuthUser.OrganizationId` into
  organizations and `active` memberships; `dryRun` defaults to true and a run is idempotent.
- **Services for hosts.** `OrganizationOperations` and `UserInviteOperations` (`Authagonal.Server.Services`) hold every
  rule and error code the endpoints use and return `OperationResult<T>` and `ResultPage<T>`, so a host's own surface can
  call them directly.
- `Email:ResendApiUrl` sets the endpoint the built-in Resend sender posts to (default `https://api.resend.com/emails`).
- **Organization login surface.** The library now resolves the organization for a login page before authentication, and carries it into the login UI.
  - `ITenantContext.OrganizationIdIsAuthoritative`, a default interface member (`false`): a host marks its organization pin authoritative.
  - `Organizations:PinnedHosts` configuration (host name to organization **id**; `Organizations__PinnedHosts__<host>` in the environment, `--Organizations:PinnedHosts:<host>=<id>` on the command line; host compared case-insensitively, port ignored) pins hosts in the standalone server.
  - Under an authoritative pin, `/connect/authorize` and `POST /connect/par` inject `organization` when a request names none, and refuse another or an unknown organization with `400` `access_denied` ("The requested organization is not available on this domain."). PAR is read only when urlencoded, with a 32 KiB limit.
  - `OrganizationBranding.Merge(JsonObject, Organization, ILogger)`: an organization's `BrandingJson` merged field by field over the tenant's branding. Null inherits, unknown keys are ignored, a wrong kind keeps the tenant's value, `languages` replaces, malformed gives the tenant's branding, and an organization cannot set `showRegistration`.
  - `LoginBootPayloadBuilder` builds the login boot payload `{ branding, providers, organization }`, and `MapAuthagonalLoginFallback()` inlines it as `<script type="application/json" id="authagonal-boot">` before `</head>`.

### Changed
- `POST /api/v1/scim/tokens` refuses an `organizationId` that names no organization with `400 unknown_organization`.
- `AddAuthagonal` registers `EnvPartitioner.Live`, so the standalone server starts on Table storage; it failed at
  start for want of an `EnvPartitioner` before.
- **`PreAuthOrganizationResolver` resolves a login page** in this order: an authoritative host pin, `organization` on `/accept-invite` only, the authorize request's organization (query, `returnUrl`, or a read-only peek at a pushed request), a single-entry client restriction, then a non-authoritative pin. Its existing entry point is unchanged.
- **The standalone server serves the login page through `MapAuthagonalLoginFallback()`** instead of a plain fallback to `index.html`. `branding.json` is re-read on every request; any failure serves the plain `index.html`.
- The documentation (`organizations`, `branding`, `installation`, in every locale) no longer says the library resolves no organization before authentication or reads no organization branding.

### Security
- **ASP.NET Core 10.0.14 in the published images.** The server, migration and .NET demo images' `aspnet:10.0`
  base-image digests move from the 10.0.11 build to the 10.0.14 one. The 10.0.11 shared framework fails the release
  scan on CVE-2026-70188 and CVE-2026-88092 (CRITICAL) and ten HIGH findings, so a release from the old pin would
  publish its NuGet and npm packages and no image, as 0.30.0 did. The SDK pin and lock files are unchanged.

## [0.31.1], 2026-10-04

### Changed
- Dependency refresh, no code changes. CI actions: `docker/build-push-action` 7.4.0, `docker/setup-buildx-action`
  4.4.1, `grafana/setup-k6-action` 1.2.2. Base image digests: `dotnet/runtime:10.0-alpine` (Backup tool) and
  `nginx:alpine` (sample app frontend).

## [0.31.0], 2026-10-04

### Added
- **Japanese (`ja`).** The login UI (`login-app/src/i18n/ja.json`), server messages (`SharedMessages.ja.resx`) and
  the documentation site (`docs/ja/`, all 29 pages) are available in Japanese.
- **Server resources for Arabic, Afrikaans and Hindi.** The login UI already shipped `ar`, `af` and `hi`, but the
  server had no resources for them, so its own pages and errors fell back to English. They now have
  `SharedMessages.{ar,af,hi}.resx`.
- `SupportedLocales` (`Authagonal.Server.Services`): the one list of supported UI cultures, used by request
  localization, plus `Resolve(tag)`, which maps a stored or browser-supplied tag onto one of them by the login app's
  rules (exact, any `zh*` to `zh-Hans`, then the base language).

### Changed
- **Emails are localized.** The verification, password-reset and account-exists emails from `EmailService` are
  written in the recipient's stored `AuthUser.Locale`, else the request's UI culture, else English. A failed
  locale lookup never blocks the email.
- **Server-rendered pages are localized and carry `lang`/`dir`.** The email-confirmation page and the
  end-session pages take their text from `SharedMessages`; `dir="rtl"` is set for Arabic.
- The documentation was audited against the code and retranslated into zh-Hans, de, fr, es, pt and vi. A new
  `docs/bff.md` page covers the BFF packages.

## [0.30.2], 2026-10-03

### Fixed
- **Signing in through an organisation-scoped SSO connection accepts an outstanding invitation.**
  `FederatedOrganizationBinding` used to leave an `invited` membership as it was, so an invitee who signed in
  through their organisation's SAML or OIDC connection was then refused a token by the membership gate. The row
  now becomes `active` with `JoinedAt` stamped, keeping its roles, inviter, invitation time and creation time.
  A `suspended` row is still never modified.
- **Deleting a user removes their organisation memberships.** `AccountArtefactPurge.PurgeAsync` gains an
  overload taking an `IOrganizationMembershipStore` and deletes every membership the user holds. The admin
  `DELETE /api/v1/profile/{userId}`, SCIM `DELETE /scim/v2/Users/{id}` and the SCIM reclaim path all pass it,
  so an organisation no longer lists a deleted member, and a reclaimed id does not inherit the old account's
  memberships. The original three-store overload is kept and purges no memberships.

### Added
- **A SCIM token bound to an organisation makes the users it creates members of it.** When the token's
  `scim_organization_id` names an existing `Organization`, a SCIM create also writes an `active`
  `OrganizationMembership` and audits `scim.organization_member_added`. A binding naming no organisation keeps
  the previous behaviour (the `org_id` tag only). Creation only, like the tag.

## [0.30.1], 2026-10-03

### Fixed
- The `authagonal/authagonal-server` and migration Docker images now run `apt-get upgrade` in their runtime stage.
  The v0.30.0 image failed the release Trivy gate on libssl3t64 (CVE-2026-84782) in the pinned aspnet base image,
  so no 0.30.0 image was pushed. The 0.30.0 NuGet and npm packages published normally; 0.30.1 is otherwise identical.

## [0.30.0], 2026-10-03

### Added

- **Cursor paging for organisations and their members.** `IOrganizationStore.ListPageAsync(cursor,
  limit)` and `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor,
  limit)` return an `OrganizationPage` / `OrganizationMembershipPage` (`Items` + `NextCursor`, null
  on the last page). The cursor is opaque and keyset-based: it names the last key returned
  (organisation id / member user id, ascending ordinal order) and the next page starts strictly
  after it, so a row added or removed between reads never shifts or repeats a page the way an
  offset would. `limit` is clamped to 1..200. A malformed cursor throws `ArgumentException`, which
  a host maps to a 400. Both members ship with DEFAULT implementations that sort and slice the
  existing unpaged listings, so no custom store breaks; the Azure Table stores override them with a
  server-side `PartitionKey eq pk and RowKey gt after` query that reads one page, so a large tenant
  is no longer loaded whole for one admin screen. `KeysetCursor` is public for other providers that
  want to override the same way.
- **Organisations can hold verified email domains.** `Organization.Domains` is a list of
  `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }`. `Domain` is stored
  normalised (trimmed, lowercase, no trailing dot). The library stores the claim and reads
  `VerifiedAt`; proving control (DNS) is the host's job. Persisted by every provider: Azure in a new
  `DomainsJson` column on the organisation row (not written when empty), SQL and DynamoDB inside the
  existing JSON document. Rows written before this release read back with an empty list.

### Changed

- **`Organization.AllowAutoMembership` is now enforced.** It was stored and documented as inert.
  When an organisation is EXPLICITLY selected (a carried refresh grant, the `organization`
  authorize parameter, an org-scoped connection, or a client restricted to exactly that
  organisation) and the user holds no active membership, `OrganizationSelector` makes them a member
  when ALL of these hold: the organisation is enabled, `AllowAutoMembership` is on,
  `AuthUser.EmailConfirmed` is true, and the email's domain (after the last `@`, lowercased) EXACTLY
  equals one of the organisation's domains with `VerifiedAt` set. No subdomain matching. A missing
  row is created active with no roles; an `invited` row is promoted to active keeping its roles and
  inviter. A `suspended` row is never promoted. Applies at authorize and on every refresh, so while
  the flag is on, DELETING a qualifying member's row does not keep them out (they rejoin on their
  next token); suspension does. An organisation inherited from the account's own
  `AuthUser.OrganizationId` never auto-joins. Each auto-join is logged at Information.

## [0.29.0], 2026-09-14

### Added

- **SSO connections can belong to an organisation.** A tenant that serves many customer
  organisations could only hold ONE connection per email domain: `AllowedDomains` drives the
  tenant-wide `SsoDomain` index, whose key is the domain, so two customers could not both bring
  an IdP for `contoso.com`, and every connection was offered on every login screen the tenant
  served, so one customer's "Continue with Contoso Entra" button appeared on another's. Both
  provider configs now carry `OrganizationId` (null = a tenant-level connection, which is what
  every existing connection reads back as, and the only shape this library had until now).
  A connection that names one:
  - is **offered only when that organisation is selected**: never on the tenant's own login
    screen, and never to a request that resolved to no organisation, even one whose `login_hint`
    matches its domains exactly;
  - has its domains **matched within that organisation only**. It is deliberately not written to
    the tenant-wide `SsoDomain` index, so one domain may be claimed once at tenant level and once
    per organisation. A second claim inside one organisation is still refused (`domain_claimed`),
    across both protocols. Moving a connection into an organisation removes its index rows; moving
    it back (`"organizationId": ""` on the update endpoint) re-registers them;
  - **makes everyone who signs in through it a member.** The SAML ACS and the OIDC callback stamp
    the connection's organisation as `org_id`, overriding the account's own
    `AuthUser.OrganizationId` (a downstream provisioning artefact, not an assertion about this
    sign-in) and create an active membership when the user holds none. Without it every user of a
    self-service connection would authenticate successfully and then be refused a token by
    `Organization.RequireMembershipForTokens`, with nothing in the product able to create the row
    they were missing. An EXISTING membership is never modified: a `suspended` row stays suspended,
    so signing in again cannot restore access an administrator revoked.

  `/connect/authorize` resolves the organisation BEFORE authentication (the `organization`
  parameter, then a client restricted to exactly one, then the new `ITenantContext.OrganizationId`)
  and consults its connections ahead of every tenant-wide home-realm rule, because a customer's
  own IdP has to win over a tenant-level connection claiming the same domain and because an
  org-scoped connection is invisible to the index. With one resolved: `idp_hint` selects within it
  (SAML included, which the tenant-wide hint path cannot reach); one connection and no
  contradicting `login_hint` goes straight to it; several are told apart by the hinted email
  domain; no match falls through to exactly today's behaviour. The redirect carries the same
  connection interstitial and the same federation-error loop-breaker the `idp_hint` path already
  had, and can only ever name a registered connection of that organisation: resolution refuses a
  disabled organisation, an unknown one, and one the client's `RestrictedToOrganizationIds`
  forbids, each by resolving to no organisation rather than by erroring in front of the login
  screen.

  `OrganizationSelector` gains the session's connection organisation as its second-highest source,
  above the `organization` parameter and the client restriction: it is the only one that was proven
  rather than asserted by a caller. A request naming a different organisation is refused with
  `access_denied` instead of being quietly downgraded.

  `/api/auth/providers` and `/api/auth/sso-check` take an `organization` query parameter (falling
  back to `ITenantContext.OrganizationId`) and resolve it the same way, so the login card and the
  authorize endpoint cannot route one address to two different IdPs. With an organisation, its own
  button connections are listed first and `sso-check` matches its domains before the tenant index;
  the providers payload gains **`autoChallenge`**, naming the single connection an organisation has
  so a login app can skip the card entirely. It is advisory: the authorize endpoint performs the
  same auto-challenge itself. Admin create/update take and return `organizationId`; an organisation
  that does not exist is `400 unknown_organization`. Documented in docs/self-service-sso.md
  ("Organisation-scoped connections"), docs/organizations.md and docs/admin-api.md.

- **`ITenantContext.OrganizationId`**: the organisation a host resolves per request, before
  authentication (a per-organisation hostname or custom domain). A default interface member
  returning `null`, so it is **not** a breaking change: an existing `ITenantContext` implementation
  in another host keeps compiling untouched, and `null`, what every single-tenant deployment
  reports, is the behaviour this library had everywhere before. It is the lowest-precedence
  pre-authentication source and never widens access: the organisation it names is still checked for
  existence, for `Enabled`, and against the client's `RestrictedToOrganizationIds`.

### Changed

- **`upstream_connection_id` is set on every OIDC federation cookie**, not only when the connection
  opts into `RevalidateOnRefresh`, so a session always records which IdP owns it. Every existing
  consumer is additionally guarded on the upstream refresh token being present, so nothing changes
  for a connection that does not revalidate, except that the already-degraded revalidation
  diagnostic now performs one connection point read per refresh of such a session (it still warns
  only for a connection that asked to revalidate).

### Fixed

- **A failed federation reached by `login_hint` looped until the browser gave up.** The tenant-wide
  home-realm rule sends a request whose `login_hint` domain is in the `SsoDomain` index straight to
  that connection. A federation that fails redirects back to the authorize URL with `error` appended,
  and this rule re-fired on that URL, sending the browser to the same IdP again, round after round,
  until the user-agent reported "too many redirects" instead of the failure. It now falls through to
  the login card when the request carries an `error`, which is the recoverable outcome for this rule
  specifically: the card is still reachable, it may offer another connection, and a `login_hint` is a
  shortcut past it rather than a demand for that IdP. (The `idp_hint` path and the new
  organisation-scoped path instead reflect the error to the relying party, because for those the IdP
  named *is* the only way in.) The error stays on the returnUrl, so completing the sign-in still
  lands back at `/connect/authorize`.

## [0.28.2], 2026-09-14

### Fixed

- **AzureProvider: `ReindexUserAsync` deserialised `RolesJson` after re-encrypting the entity,
  throwing `JsonException` for every user holding a role and leaving the reverse role/organisation
  membership indexes unbuilt; the PII backfill therefore failed and retried every cycle.**

## [0.28.1], 2026-09-14

### Added

- **Login app shows the organisation name when a request resolves to an organisation.** The
  `authagonal-boot` payload's `organization` member (`{ id, slug, name }` or `null`: set by a
  multi-tenant host that resolves one per request, e.g. by custom domain; this library has no
  pre-authentication organisation resolution of its own) now reaches the SPA's `AuthagonalBoot`
  type and a new `getOrganization()` export. `AuthLayout` (the shared header behind every route
  (sign in, register, password reset, MFA, device, consent/agent-consent, grants, account))
  renders "Signing in to {name}" under the heading (`data-testid="login-org-name"`, i18n key
  `login.signingInTo`) whenever `organization.name` is present and differs, case-insensitively and
  trimmed, from `branding.appName`; nothing renders, and header spacing is unchanged, otherwise.
  `login.signingInTo` ships in `en.json` only for now: see docs/branding.md.

## [0.28.0], 2026-09-13

### Fixed

- **`FileSystemBackupTarget`/`-Source` no longer let two table prefixes collide on the same backup
  directory.** Every backupId-keyed path (data files, the manifest) was built from `backupId` alone,
  `{root}/{backupId}/...`, and `backupId` is a bare `yyyyMMdd-HHmmss` timestamp, truncated to the
  second, with no `--prefix` in it at all. Two DIFFERENT tenants' full backups landing in the same
  wall-clock second therefore got the identical directory: tenant B's manifest and data files
  landing on top of tenant A's, in a target whose whole documented purpose (`--prefix`) is running
  more than one tenant into one place. The chain-root FILE that names "the full this incremental
  applies onto" was already scoped per prefix correctly (`.lastfull-{scope}`, via the `scope`
  parameter every watermark/chain-root method already took), so `BackupChainRootTests
  .TheChainRootIsScopedPerPrefix` could still observe a tenant A incremental naming tenant B's full as
  its parent whenever both landed in the same second and happened to share the (also unscoped) bare
  id: the failure this test flagged intermittently before this fix. Fixed by giving
  `FileSystemBackupTarget`/`FileSystemBackupSource` an optional constructor `tablePrefix`, nesting
  every backupId-keyed path one level under it (`{root}/{prefix}/{backupId}/...`) exactly the way
  `BlobBackupTarget` (Authagonal Cloud's target) already nests every path under its
  constructor-supplied tenant slug: `--prefix` on `tools/Authagonal.Backup` now threads through to
  it. `BackupId` itself is untouched: still the exact historical `yyyyMMdd-HHmmss[-incr]`, so every
  existing archive, every consumer that compares or pattern-matches the id string (unaffected because
  the string never changes), and `docs/backup-restore.md`'s documented id shape all keep working
  unmodified, only unprefixed (single-tenant) runs keep the flat historical directory layout too;
  prefixed runs gain the extra nesting level, documented alongside the existing example.

### Added

- **A generic NDJSON user-import source, alongside the existing Duende migration.** Migrating a
  legacy app into Authagonal used to mean either the Duende SQL Server path or hand-rolling
  something against the store interfaces directly: there was no supported way to bring in users
  from an arbitrary legacy store (a hand-rolled ASP.NET Identity table, a Rails/Devise export, a
  Node app on scrypt) that isn't Duende. `Authagonal.Migration` now ships a second, independent
  import source that reads a flat NDJSON file (one JSON object per line: `email` required;
  optional `username`, `givenName`, `familyName`, `displayName`, `emailVerified`, `passwordHash`,
  `roles`, `organizationId`, `attributes`, `phoneNumber`, `disabled`, `createdAt`, `externalId`) and
  writes `AuthUser` rows through the same store abstractions the Duende engine uses, users only, no
  clients/roles/scopes/federation. `passwordHash` is stored verbatim in whatever legacy format
  `PasswordHasher` recognises (bcrypt, ASP.NET Identity V3, scrypt `$s2$`); it is not validated
  beyond non-empty, so an imported user logs in with their old password and is transparently
  rehashed to native PBKDF2 on the next successful login, the same lazy-rehash path Duende imports
  already rely on. Wired into `tools/Authagonal.Migration.Cli` as a new `import-ndjson-users`
  subcommand, in the same option style as the existing Duende command: `--Input`,
  `--Target:ConnectionString`, `--DryRun` (parse + validate + report counts, write nothing),
  `--OnDuplicate skip|fail|update` (duplicate = an existing user with the same email,
  case-insensitive; default `skip`, which is what makes re-running the same file idempotent),
  `--BatchSize`, `--AllowUnknownFields` (unrecognised top-level JSON fields fail that line by
  default, listing the offending names), and `--ContinueOnError` (exit 0 despite failed lines; does
  not apply to `--OnDuplicate fail`, which always aborts the run). The summary reports total lines,
  imported, skipped, updated and failed counts plus the first 20 failures as line number + reason.
  See `docs/migration.md`, "NDJSON user import", for the full schema and CLI reference.

### Added

- **`PasswordHasher` now verifies legacy Scrypt.NET (`$s2$`) password hashes and rehashes them to
  native PBKDF2 on first login**: the same accept-on-import, upgrade-on-login contract bcrypt and
  ASP.NET Identity V3 already have. `$s2$<N>$<r>$<p>$<salt-b64>$<hash-b64>` is the format
  Scrypt.NET's `ScryptEncoder` writes. `System.Security.Cryptography` ships PBKDF2 and HKDF but no
  scrypt on either net9.0 or net10.0, so `Authagonal.Core.Services.Scrypt` is a from-scratch RFC
  7914 implementation (Salsa20/8 core, BlockMix, ROMix, an outer PBKDF2-HMAC-SHA256), checked
  against all four of the RFC's published test vectors. N, r and p are read out of the stored
  hash (the same kind of attacker-influenced cost parameter every other imported format in this
  file already bounds) so a crafted `$s2$` blob with an oversized or non-power-of-two N, or r*p at
  or above 2^30, is refused before any derivation runs rather than after.
- **Organizations: a customer inside a tenant, as a first-class record rather than a string on a user.**
  `AuthUser.OrganizationId` has always been emitted as the `org_id` claim, but it was a bare label:
  written by TCC provisioning or a SCIM token binding, with nowhere to say what the organization was,
  who belonged to it, or whether it could be authenticated as at all. So an ISV serving many customers
  from one tenant had no way to make "which customer is this token for" a question the authorization
  server answered; every relying party routed it for itself, off data the token did not carry.
  `Organization` (immutable opaque id, immutable tenant-unique slug, display name, enabled flag,
  metadata bag, branding override) and `OrganizationMembership` (the record that actually authorises
  issuing a token for one) are stored through the new `IOrganizationStore` and
  `IOrganizationMembershipStore`. The shipped defaults are empty and read-only, registered by TryAdd,
  so a deployment that never creates an organization behaves exactly as it did: nothing can be
  selected, no gate engages, and a legacy `OrganizationId` keeps emitting `org_id` from the user
  record. The writes refuse rather than accept into a process-local dictionary, because an
  organization disabled on one node would otherwise keep minting tokens on every other.
- **`organization` on `/connect/authorize`, and `org_id` / `org_slug` / `org_name` on the tokens.**
  Named to match the parameter Auth0, WorkOS and Clerk already use, so a relying party porting from one
  of them changes an issuer and not its authorize call; `org_slug` and `org_id` are accepted as
  aliases, because both are in the wild and quietly ignoring the one this server did not choose is the
  failure mode every unread parameter on this endpoint has had. Two of them naming DIFFERENT
  organizations is refused rather than ranked (the request means two things, and whichever was picked
  the client would have been told the other) and all three joined the single-valued list, so
  repeating one is refused like a repeated `redirect_uri`. Neither PAR nor the login round trip needed
  work: the PAR endpoint stores every field it is given, and the whole authorize URL already rides as
  `returnUrl`. The three claims are gated on `profile` exactly as `org_id` was, and all three are
  reserved: `org_slug` especially, since it is the stable key a relying party compares against the
  customer instance it is serving, and a user-chosen custom attribute of that name would have been that
  comparison's answer. Resolution order is the parameter, then a client registered against exactly one
  organization, then the account's own, and the first two, being explicit, must satisfy membership
  while the third need not, so creating an organization cannot retroactively lock out the users already
  tagged with its id.
- **The selected organization survives refresh rotation, and is re-checked on every one.** Everything
  else on the subject is rebuilt from the user store at refresh, so an organization that lived only on
  the subject would have reverted to the account default on the FIRST rotation: roughly one
  access-token lifetime after login, handing the relying party another customer's `org_id` with no
  error anywhere. It is carried on `OidcSubject.OrganizationExplicitlySelected` rather than inferred by
  comparing the carried value against the account's current one, because after an operator re-tags an
  account those two differ whether the organization was selected or merely inherited, and the inferred
  version got it wrong in exactly that case. A grant that only inherited the account's organization is
  still re-derived each rotation, so re-tagging keeps taking effect. Revoking a membership, disabling
  an organization or narrowing a client's `RestrictedToOrganizationIds` therefore ends the refresh
  chain at the next rotation rather than waiting out the absolute refresh lifetime. Not yet supported,
  and listed in `docs/organizations.md`: the org picker, org-scoped SSO connections, delegated org
  admin, per-org SCIM, invitations and org-scoped groups.
- **Organization-scoped roles: `OrganizationMembership.Roles` now reaches the `roles` claim.** The
  field was persisted from the start and read by nothing, so a tenant could record that someone was an
  Auditor at one customer and a Site Manager at another, and every token said the same thing either
  way. They are unioned with the directly-assigned and SCIM-group-granted sets under the same `roles`
  scope gate, so a resource server does not have to know how a role was granted, but it does have to
  read `org_id` alongside, because the same name now means "in THIS organization". Bounded three ways:
  only an EXPLICITLY selected organization contributes (the same asymmetry the membership gate has, so
  an organization merely inherited from the account grants nothing); only an `active` membership
  contributes, because an invited-but-unaccepted or suspended member grants nothing exactly as they
  authorise nothing; and the roles are read from the row keyed by the SELECTED organization, so a role
  held in one can never reach a token issued for another. Re-read on every rotation, so changing them
  reaches a live session at its next refresh. A request that selects no organization produces the role
  set it produced before: the union is over an empty list.
- **`IAuthHook.OnTokenIssuingAsync` now fires from the three interactive mints, so a host can veto a
  token per (user, client, request).** There was no such gate. `OnTokenIssuedAsync` is documented
  "Throw to reject the token issuance" but the token endpoint calls it with a NULL subject
  (deliberately, since it runs before the grant is redeemed) so a host could refuse a client and never
  a user, and the question an authorization server is asked most often ("may THIS person have a token
  for THIS application right now") had nowhere to live. `OnTokenIssuingAsync` did carry the subject but
  fired from exactly two agentic mints, so it was unreachable for `authorization_code`, `refresh_token`
  and `device_code`: the three grants that issue tokens to people. No interface change: it is a
  default interface member, every existing implementor that does not override it stays a no-op, and the
  two agentic call sites keep firing on exactly their own conditions. Throwing yields `access_denied`
  with the exception message as `error_description`; throwing a `ProtocolTokenException` names your own
  error instead. On the refresh path the gate runs BEFORE the rotation, so a refusal leaves the
  presented token unconsumed and the family intact: a host saying "not now" is not a host ending the
  session. The device grant is handled outside `TokenGrantHandlers` and did not inherit its error
  mapping, so it was taught to translate the refusal rather than surface a 500.
- **Azure Table Storage provider for `IOrganizationStore` and `IOrganizationMembershipStore`.**
  `TableOrganizationStore` writes the organization as a full document to `Organizations` and
  maintains a separate `OrganizationSlugs` lookup table so resolving the `organization` authorize
  parameter is a point read (the same separate-index-table shape `TableScimGroupStore` uses for its
  external-id lookup) and rejects an upsert whose slug is already held by a different organization
  id, matching the in-memory reference store. `TableOrganizationMembershipStore` writes each
  membership as a full document to both `OrganizationMembers` (partitioned by organization, for the
  admin "who is a member" listing) and `UserMemberships` (partitioned by user, for the token-issuance
  path's "which organizations may this person authenticate as"), the same dual-full-document shape
  `TableScimTokenStore` uses for its forward/reverse indexes. Both stores route every write through
  `IChangeWriter` so incremental backups capture them, and all four tables are now in
  `BackupDefaults.Tables` (and `ChangeLoggedTables`, since every write path logs unconditionally).
- **DynamoDB provider for `IOrganizationStore` and `IOrganizationMembershipStore`.**
  `DynamoOrganizationStore` writes the organization as a full document to an `Organizations` table
  (pk = `org`, sk = the organization id) and maintains a separate `OrganizationSlugs` table
  (pk = `orgslug`, sk = the slug, data = the owning organization id) so resolving the `organization`
  authorize parameter is a `GetItem`, not a query (the same separate-table shape
  `TableOrganizationStore` uses on Azure) and rejects an upsert whose slug is already held by a
  different organization id, matching the in-memory reference store; a slug rename writes the new
  lookup row before dropping the stale one. `DynamoOrganizationMembershipStore` writes each
  membership as a full document to both `OrganizationMembers` (pk = `org|{orgId}`, for the admin
  "who is a member" listing) and `UserMemberships` (pk = `user|{userId}`, for the token-issuance
  path's "which organizations may this person authenticate as"), the same dual-full-document shape
  `DynamoScimTokenStore` uses for its forward/reverse rows; the membership `GetAsync` the
  token-issuance gate calls is a point read on the organization-partitioned row. Both stores take
  the optional `IChangeWriter` every other Dynamo store does, though no DynamoDB variant of the
  backup engine exists yet to read it (`BackupService`/`RestoreService` are Table-Storage-only).
- **Self-hosted SQL provider for `IOrganizationStore` and `IOrganizationMembershipStore`.** Same
  generic pk/sk/`attrs` table this provider uses everywhere, no EF Core and no migration files.
  `SqlOrganizationStore` writes the organization as a full document to an `Organizations` table
  (pk = `org`, sk = the organization id: the same shared-partition shape `SqlRoleStore` and
  `SqlScopeStore` use) and keeps a separate `OrganizationSlugs` table (pk = `orgslug`, sk = the
  slug, attrs = the owning organization id) so resolving the `organization` authorize parameter is
  a point read, not a scan, matching `TableOrganizationStore` on Azure and `DynamoOrganizationStore`
  on DynamoDB; it rejects an upsert whose slug is already held by a different organization id, and a
  slug rename writes the new lookup row before dropping the stale one. `SqlOrganizationMembershipStore`
  writes each membership as a full document to both `OrganizationMembers` (pk = `org|{orgId}`, for
  the admin "who is a member" listing) and `UserMemberships` (pk = `user|{userId}`, for the
  token-issuance path's "which organizations may this person authenticate as") (the same
  forward/reverse shape `SqlScimTokenStore` uses) and the membership `GetAsync` the token-issuance
  gate calls is a point read on the organization-partitioned row. Every lookup across both stores is
  exact-key equality, so none of it depends on the byte-ordinal `COLLATE "C"` pin the range-scanning
  SQL stores need; it is still verified against the same ICU-collated PostgreSQL fixture the rest of
  the provider is tested on. Both stores take the optional `IChangeWriter` every other SQL store does.

### Fixed

- **`org_id` and `org_slug` are no longer gated on the `profile` scope.** They are authorization
  context, not profile data: they say which customer a token may act for, which is the first thing a
  multi-customer resource server checks, before it has decided whether it cares about a name, and
  often on a token that requested no profile at all. Under the gate an API-only client asking for
  `openid` alone got a token with no organization on it, which reads as "belongs to nobody": the
  resource server either refuses a legitimate caller or, silently and much worse, treats the token as
  unscoped and serves every customer's data from it. The same gate also broke the exchange restriction
  added last slice: a resource-server token carried no `org_id`, so a client exchanging its OWN token
  for its OWN organization was refused as unattributed. `org_name` keeps the gate, because it is
  presentation and nothing should authorize on it. Ungating discloses nothing the client had not
  already established: it chose the organization, or it is restricted to one, and both names are
  reserved so no scope's `UserClaims` and no custom attribute can forge them. An account with no
  organization still emits none of the three. Applies to the access token, the ID token, both userinfo
  endpoints and introspection.
- **A mixed-case `organization` parameter resolves by id only.** Slugs are lowercase-only by the store
  rule, so a value carrying any uppercase character cannot be one, and lowercasing it to ask the slug
  index anyway asked "is some organization's slug the lowercased form of this id?". Where one was, a
  caller naming an id was handed a different customer. An all-lowercase value still resolves slug-first
  and then by id, which the store's cross-namespace rule keeps unambiguous.
- **`OAuthClient.RestrictedToOrganizationIds` is normalized and validated at the admin API.** The
  model's `= []` initializer does not survive JSON binding, so a body carrying an explicit
  `"restrictedToOrganizationIds": null` left the property null and every later `.Count` on it, on the
  authorize and exchange paths, was a NullReferenceException: one malformed admin call turned every
  subsequent token request for that client into a 500. Null is now normalized to empty on both the
  create and update paths, entries must match the organization id shape `^[A-Za-z0-9._~-]{1,200}$` or
  the request is `400 invalid_request`, and the token paths carry their own `?? []` guard so neither
  half has to trust the other. An id outside that shape is one no `organization` parameter can send, so
  a restriction listing it matches nothing, and a restriction that matches nothing refuses every
  request, which is a lockout written by a typo.
- **The two agentic mints pass the organization to `IAuthHook.OnTokenIssuingAsync`.** The delegated
  token exchange is the mint a gate most needs it for: it mints USER authority for an agent, and
  "which customer" is half of that decision. `client_credentials` passes none and cannot: it has no
  subject at all, and its context-binding seam runs after this gate by design, so a host vetoing on a
  machine token's bound context does it inside that transformer.

- **Organization ids are resolved as ids.** The organization carried across a refresh rotation, the
  account's own `OrganizationId` tag and a client's `RestrictedToOrganizationIds` entries were all
  resolved slug-first and then by id. All three hold ids this server minted, so the slug attempt was
  both a wasted round trip and a correctness hole: the moment any organization took the slug `a1`, a
  live grant issued for the organization whose ID is `a1` re-pointed at the newcomer on its next
  refresh, and every account tagged `a1` followed it. Only the `organization` authorize parameter is
  ambiguous, because only it comes from the caller, and only it keeps the slug-then-id order. A
  legacy-tagged account on a deployment with no organizations now costs one point read per mint
  instead of two misses. Ids and slugs are additionally refused as one namespace at the store: an
  upsert whose slug equals another organization's id, or whose id equals another's slug, is rejected
  rather than written.
- **The Azure Table client store now persists `OAuthClient.RestrictedToOrganizationIds`.** `ClientEntity`
  had no column for it, so on the Table-backed host, which is the batteries-included default, an
  operator who restricted a client to an organization saw the restriction vanish on the next read, with
  no error. The SQL and Dynamo stores serialise the whole record and were unaffected, which is how it
  passed review of those two. A row written before the column exists reads back as unrestricted rather
  than null. `ClientSeedService` maps the field too, so a per-customer deployment can name its client's
  organization in configuration.
- **The storage provider's organization and SCIM group→role stores are reachable from DI again.**
  `AddAuthagonalCore` registers empty in-memory fallbacks and `AddTableStorage` registers the durable
  stores, in that order, and both use `TryAdd`, which keeps the FIRST registration, not the best one.
  So the provider's registration never happened at all, and the batteries-included host resolved a
  store that answered empty forever and refused every write, silently. `IScimGroupRoleMappingStore` had
  the same bug and had had it since it shipped. The fallbacks are now lifted out of the way before the
  provider registers and restored by `TryAdd` afterwards, so they still apply to a host that wires no
  provider, and a host's own deliberate store is never removed.
- **An organization membership can no longer grant tenant- or platform-scoped authority.** Membership
  roles were unioned into the `roles` claim verbatim, so a row listing `tenant:admin` minted it. A
  membership is customer-scoped data (written by a customer's own administrator once delegated
  administration exists, and by whatever provisioning connector a customer points at the tenant before
  then) so that was an escalation from "may manage my own organization" to "may administer the
  tenant". Roles matching `ReservedRolePrefixes` (`tenant:`, `platform:`, case-insensitively) are
  dropped at the union and logged at Warning. Directly-assigned roles and SCIM group→role mappings are
  untouched: those come from an operator through an authenticated admin surface.
- **Token exchange enforces the exchanging client's organization restriction.** `org_id` was copied off
  the subject token without consulting `RestrictedToOrganizationIds`, so a client registered to serve
  one customer could be handed any user's token for another and exchange it into a token that still
  named that other customer: the restriction never consulted, because no `organization` parameter was
  involved. A token carrying no organization is refused for a restricted client too: unattributed is
  not permission to act for anyone. Refusals are `invalid_target`, like every other target-policy
  refusal on that path.
- **The embedded `Authagonal.Protocol` host honours the `organization` parameter.** It shares
  `AuthorizeRequest.Read`, so it parsed the parameter and refused a malformed one, and then built a
  three-argument resolution context and dropped the value, issuing a token for whatever organization
  the subject already carried. It was validating a parameter it did not act on.
- **The `organization` parameter has a charset, and slugs have a shape.** A length cap is not a
  charset: the value is a storage lookup key and was reflected into `error_description`, so a path
  separator, a fragment marker or a control character in it meant one thing to this server and another
  to whatever read it next. It must now match `^[A-Za-z0-9._~-]{1,200}$` (RFC 3986 unreserved) or the
  request is `invalid_request`. The slug attempt is lowercased so `organization=Acme` resolves the slug
  `acme`; the id attempt stays exact, because lowercasing an opaque id names a different organization.
  `Organization.Slug` itself must match `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$`, enforced by every
  store: an uppercase slug would otherwise be a stored value no request could ever resolve.
- **A caller-supplied organization value is no longer echoed to the relying party or logged at
  Information.** `error_description` travels to the RP, into its logs and often onto a screen, so
  echoing an attacker-chosen string there made the authorize endpoint a reflection surface for no
  diagnostic gain. The refusal is now a fixed message; the value is logged at Debug, and the
  Information line records the refusal without it.
- **`TokenIssuanceContext` carries the organization.** A gate answering "may this person have a token
  for this application" almost always needs the third term, which customer they are acting for, and
  without it a host could only decide tenant-wide. `OrganizationId` and `OrganizationSlug` are
  init-only, so existing five-argument construction is unaffected.

- **`/connect/userinfo` answers `org_id`, `org_slug`, `org_name` and `roles` from the presented token
  rather than re-reading the user record.** The record carries one default organization while the
  token names the one the grant was issued for, so on a multi-organization account the two disagree by
  construction: a user signed in to organization B was told `org_id` A by the same server that had just
  put B in their ID token, and handed A's roles with it. Re-tagging an account no longer changes what
  userinfo says about a token already issued. Profile fields (`email`, `name`, `phone_number`) stay
  live, because those are the subject's current details and that is what userinfo is for; these are
  authorization context, which belongs to the grant. The `Authagonal.Protocol` host already answered
  from the token and needed only the two new claim names.
- **RFC 8693 token exchange keeps the organization; `/connect/introspect` reports it.** The exchange
  rebuilds its subject from the subject token's claims and skips every reserved name, and all three
  organization claims are reserved, so a downscoped token came out naming no organization at all while
  the token it was derived from named one. An exchange is a projection of an existing session, and a
  projection that drops the customer it was acting for is not narrower, it is unattributed: a resource
  server gating on `org_id` read it as belonging nowhere. A host's `ITokenExchangeSubjectTransformer`
  may still re-bind deliberately, which is what context-bound exchanges are for, but it now has to say
  so rather than inherit silence. Introspection emits `org_id`/`org_slug` when present, so a resource
  server that introspects instead of validating the JWT itself gets the same answer as one that does.
- **`TableOrganizationStore`: the slug is now immutable, its uniqueness check is atomic, and it
  validates the slug pattern.** A slug rename used to write the new lookup row and drop the stale one
  under a plain read-then-write: a relying party hard-codes the slug into the `organization`
  authorize parameter, so a rename is now refused outright (`InvalidOperationException`) rather than
  supported unsafely. Two concurrent creates racing on the same brand-new slug could both pass the
  read-then-write uniqueness check and both write, so a new organization's slug row is now created
  with the table's own insert-only primitive (`AddEntityAsync`), and the loser's 409 is what rejects
  it, not a check that ran too early. An id and a slug can also no longer resolve to two different
  organizations (an incoming slug matching another organization's id, or vice versa, is refused), and
  `UpsertAsync` now validates the slug against `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$` before writing
  anything. `TableOrganizationMembershipStore.DeleteAsync` already deleted both rows and wrote both
  tombstones unconditionally: confirmed with a test for the orphan-repair case (only the reverse row
  present) rather than changed.
- **`DynamoOrganizationStore`: the slug is now immutable, its uniqueness check is atomic, and it
  validates the slug pattern; both organization stores now log upserts as well as deletes, and
  membership delete no longer skips the reverse row.** A slug rename used to write the new lookup
  row and drop the stale one under a plain read-then-write: a relying party hard-codes the slug
  into the `organization` authorize parameter, so a rename is now refused outright
  (`InvalidOperationException`) rather than supported unsafely. Two concurrent creates racing on the
  same brand-new slug could both pass the read-then-write uniqueness check and both write, so a new
  organization's slug row is now claimed with `DynamoTable.PutIfAbsentAsync`
  (`attribute_not_exists(pk)`), and the loser's `ConditionalCheckFailedException` is what rejects
  it, not a check that ran too early. An id and a slug can also no longer resolve to two different
  organizations (an incoming slug matching another organization's id, or vice versa, is refused with
  a `GetItem` point read each way), and `UpsertAsync` now validates the slug against
  `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$` before writing anything. Both `DynamoOrganizationStore`
  and `DynamoOrganizationMembershipStore` had mirrored `DynamoScimTokenStore`'s tombstone-on-delete-
  only pattern, which was the wrong sibling to copy: `DynamoUserStore`/`DynamoProvisioningAppStore`/
  `DynamoAgentProfileStore` all log an upsert too, so an incremental backup window that only ever saw
  upserts would have carried nothing for either store. `DynamoOrganizationMembershipStore.DeleteAsync`
  checked the forward row first and returned early when it was missing, so a membership left
  inconsistent by an earlier partial write (one row present, the other not) could never be cleaned up
  by a delete that only ever looked at the row it was about to skip; it now deletes and tombstones
  both rows unconditionally.
- **`SqlOrganizationStore`: the slug is now immutable, its uniqueness check is atomic, and it
  validates the slug pattern; `SqlOrganizationMembershipStore.DeleteAsync` no longer skips the
  reverse row.** A slug rename used to write the new lookup row and drop the stale one under a plain
  read-then-write: a relying party hard-codes the slug into the `organization` authorize parameter,
  so a rename is now refused outright (`InvalidOperationException`) rather than supported unsafely.
  Two concurrent creates racing on the same brand-new slug could both pass the read-then-write
  uniqueness check and both write, so a new organization's slug row is now claimed with
  `SqlTable.PutIfAbsentAsync` (`INSERT ... ON CONFLICT (pk, sk) DO NOTHING`), and the loser's `false`
  return is what rejects it, not a check that ran too early. An id and a slug can also no longer
  resolve to two different organizations (an incoming slug matching another organization's id, or
  vice versa, is refused with a point read each way), and `UpsertAsync` now validates the slug
  against `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$` before writing anything, matching
  `TableOrganizationStore` and `DynamoOrganizationStore`. `SqlOrganizationMembershipStore.DeleteAsync`
  checked the forward (`OrganizationMembers`) row first and let its absence skip the reverse
  (`UserMemberships`) row's deletion and tombstone entirely, so a membership left inconsistent by an
  earlier partial write (one row present, the other missing) could never be fully cleaned up; each
  side is now checked-and-removed independently with `SqlTable.DeleteIfExistsReturningAsync`, so
  whichever row actually exists is deleted and tombstoned regardless of the other's state.
- **`SqlOrganizationStore.UpsertAsync` self-heals a crash between the slug insert and the
  organization write, and shares the slug rule with every other store.** Slug-first ordering (see
  above) means a process that died right after `SqlTable.PutIfAbsentAsync` claimed the slug row but
  before the organization document itself was written leaves a slug row owned by an id with no
  organization row behind it, and a retry of that exact create used to read its own earlier claim
  back as "held by another organization," permanently. `UpsertAsync` now checks the pre-existing
  slug row's owner on that path: the same id means self-heal (finish the write), a different id
  means the genuine conflict it always was. The slug pattern is no longer a copy of the regex kept
  in `Organization.Slug`'s remarks: it now calls `OrganizationSlug.Validate` (`Authagonal.Core`),
  the one place the rule lives for every store to share.
- **`DynamoOrganizationStore.UpsertAsync` self-heals a crash between the slug insert and the
  organization write, shares the slug rule with every other store, and
  `DynamoOrganizationMembershipStore.DeleteAsync` now tombstones only the row it actually
  removed.** Slug-first ordering (see above) means a process that died right after
  `DynamoTable.PutIfAbsentAsync` claimed the slug row but before the organization item itself was
  written leaves a slug row owned by an id with no organization item behind it, and a retry of that
  exact create used to read its own earlier claim back as "already held by another organization,"
  permanently. `UpsertAsync` now checks the pre-existing slug row's owner on that path: the same id
  means self-heal (finish the write), a different id means the genuine conflict it always was. The
  slug pattern is no longer a copy of the regex kept in `Organization.Slug`'s remarks: it now calls
  `OrganizationSlug.Validate` (`Authagonal.Core`), the one place the rule lives for every store to
  share. Separately, `DeleteAsync` wrote a tombstone for both membership rows unconditionally, even
  when one (or both) never existed, so deleting an already-gone or partially-orphaned membership
  fabricated change-log entries for rows nothing had actually removed; it now deletes each side with
  `DynamoTable.DeleteIfExistsReturningAsync` (`ReturnValues=ALL_OLD`) independently and tombstones
  only the row that came back non-null.

### Changed

- **Registration order is documented, not changed: a storage provider goes BEFORE `AddAuthagonal()`.**
  That existing `IUserStore` registration is what makes `AddAuthagonal()` skip its built-in Azure Table
  wiring, and a provider registered afterwards loses every interface already filled by `TryAdd`.
  `IOrganizationStore`, `IOrganizationMembershipStore` and `IScimGroupRoleMappingStore` are the three
  special cases (their empty in-memory fallbacks are lifted before the provider registers and restored
  by `TryAdd` after) and that is now stated on `AddAuthagonal` and in `docs/installation.md`.
- **`Organization.Id` has a documented shape.** It must match `^[A-Za-z0-9._~-]{1,200}$`, the same as
  the `organization` parameter, so every id can always be sent as one. It SHOULD also carry at least
  one character a slug may not (uppercase, `.`, `_`, `~`) so it can never collide with the slug
  namespace; `org_7f3a9c` is the recommended shape, since `_` is not slug-legal. Advisory, not
  enforced: stores already refuse an actual collision. The values already in the field are arbitrary:
  they come from a downstream app's TCC `/try` response or an operator's `ScimToken.OrganizationId`
  binding.

- **`OidcSubjectResolutionContext` has a fourth positional parameter, `RequestedOrganization`.** It is
  defaulted, so every existing three-argument CONSTRUCTION keeps compiling, but the record's
  positional arity is now four, so a positional pattern match or an explicit `Deconstruct` into three
  variables does not. Nothing in this repository did either; a host that does will see a compile error
  rather than a silent behaviour change.
- **Documentation correction, no behaviour change: a revoked membership or a disabled organization
  REFUSES each refresh rather than revoking the chain.** `Organization.Enabled`,
  `IOidcSubjectResolver.ResolveRefreshAsync` and `docs/organizations.md` all said the chain was
  revoked. It is not: the presented refresh token is left unconsumed and the grant intact, so the
  chain stays refusable while the condition holds and resumes when it stops; the same semantics as a
  deactivated user. Ending a session is grant revocation, which these gates are not.

## [0.27.1], 2026-09-11

### Fixed

- **Dark mode no longer keeps the LIGHT page and card when a tenant brands only its light surfaces.**
  `AuthLayout` injects the per-mode branding colours as a stylesheet appended after the bundled CSS,
  with the light values at `:root`, and `:root` and `.dark` carry the same specificity, so those light
  values beat styles.css's `.dark` defaults on source order alone. A tenant that set `lightBg` /
  `lightCardBg` and left `darkBg` / `darkCardBg` null therefore got a white page and a white card in
  dark mode while `--auth-heading` and every Tailwind `dark:` variant flipped: a white heading and
  white labels on a white card, above a dark input. Nothing in the config said "light only": the
  config said nothing about dark at all. The light rule is now scoped `:root:where(:not(.dark))`, so it
  simply does not apply in dark mode and the built-in dark surfaces stand; `:where()` contributes no
  specificity, so the rule still ranks exactly as a bare `:root` and `customCssUrl` keeps overriding it.
  `lightLogoBg` was leaking the same way, against its own documentation ("set only `lightLogoBg` to chip
  the logo in light mode and leave it bare in dark mode"). `primaryColor` is unchanged and stays at
  `:root`: it is the base colour for both modes, which `darkPrimaryColor` overrides.

## [0.27.0], 2026-09-05

### Added

- **`ScimToken.OrganizationId`: a SCIM credential can name the organization it provisions into.** Core
  SCIM has no organization attribute and this provider does not implement the enterprise extension, so a
  connector had no way to say which customer it was syncing. The only lever was
  `ScimProvisionedByClientId`, which forced one OAuth client per customer to express something that is
  not about authorization at all. The binding lives on the TOKEN, mirroring `AllowedEmailDomains`, so one
  client can hand out a credential per customer: the authentication handler carries it as the
  `scim_organization_id` claim and `POST /scim/v2/Users` stamps it on the new user, which surfaces as
  `org_id` on every token they are issued. Applied at creation only, so a routine incremental sync never
  silently re-tags a live account, and it precedes provisioning so a `/try` response, which only fills an
  EMPTY organization, cannot override an explicit binding. An unbound token leaves users untagged, which
  is what every existing token does; nothing is ever derived from the client id. **This is not an
  isolation boundary.** Every SCIM ownership check keys on the client id, so two tokens on one client
  still see each other's users. It decides how users are tagged, not who may touch them.
  `POST /api/v1/scim/tokens` accepts `organizationId` and returns it on the list.
- **An organization membership index, so "who is in this organization" is a single partition read.**
  `OrganizationId` was a column on the user profile, which answers the opposite question, so
  `IUserStore.ListAsync`/`ListPageAsync` filtered an organization by paging the whole tenant and
  discarding non-matches. That is slow, and past the scan's page cap it is also WRONG: a sparse
  organization came back short with nothing to say the answer had been truncated. `UserOrganizations`
  holds one row per membership, partitioned by a SHA-256 of the id. The id is customer free text and
  Azure Table forbids `/`, `\`, `#` and `?` in a key, and the index is written inside user creation, so a
  raw key would have turned a downstream app's choice of id format into "this user cannot be created".
  Matching stays ordinal, as the scan it replaces was. Maintained on create, update, delete and reindex,
  write-before-delete like every other index here, and change-logged.
  **Reads are gated on a coverage marker:** an empty partition is ambiguous between "no members" and "not
  yet backfilled", and answering "nobody" to the second is the silent truncation the index exists to
  remove, so until a completed `IUserStore.MigrateOrganizationIndexAsync` writes the marker, lookups keep
  taking the correct scan path. `MarkOrganizationIndexCompleteAsync` asserts coverage without a scan, for
  a store whose users all postdate the index.

### Fixed

- **SCIM PATCH no longer rejects an attribute from a schema extension it does not implement.**
  `NormalizePath` strips only the two CORE schema URNs, so an enterprise-extension path stayed
  unrecognised, landed in the unsupported list and answered 400 `invalidPath`. A PATCH is refused WHOLE,
  so one unsupported attribute discarded every other operation in the same request. Entra and Okta both
  map `department` and `manager` through that extension in their DEFAULT attribute mappings, so a stock
  connector CREATED users happily and then FAILED every incremental sync, and a payload carrying
  `department` alongside `active: false` left the leaver ACTIVE. POST and PUT had always ignored the
  block, because nothing binds those JSON members, so only PATCH objected. Now any path still carrying a
  schema URN after core stripping is ignored, on both the user and group loops, matching what the create
  path already did. Deliberately narrow: a misspelled CORE path such as `name.givenNam` still answers
  400, and read-only attributes keep their `mutability` refusal. A path that is the bare core schema URN
  with no attribute now normalizes to pathless and applies the whole object, rather than being swallowed
  by the new rule.

## [0.26.1], 2026-09-04

### Added

- **`ITurnstileKeyProvider`: the Turnstile key pair now follows the requesting HOST.** A sitekey names
  a widget record at Cloudflare carrying an allowlist of hostnames, and the widget issues no token on
  any host outside it: a client-side error 110200, so the form's submit never enables and nothing
  reaches siteverify to explain why. A host serving ONE domain is unaffected and unchanged:
  `OptionsTurnstileKeyProvider` reads both keys from `TurnstileOptions` exactly as before, registered
  with `TryAddScoped` so every existing consumer keeps it without touching anything. A host serving
  customer-supplied domains substitutes its own scoped implementation, because Cloudflare caps a widget
  at 10 hostnames and an account at 20 widgets, so past ten customer domains they must be spread over
  several widgets and the key pair depends on which one the requesting host was allocated to.
  Both keys come from one object deliberately: resolved independently, the browser can render widget A
  while the server verifies against widget B, and Cloudflare reports that mismatch as an ordinary
  failed verification, indistinguishable from a forged token, and silent.
  `TurnstileVerifier.Enabled` now reflects the request's own secret rather than the configured one.

## [0.26.0], 2026-09-03

### Added

- **`IClientCredentialsClaimsTransformer`: a host seam on the `client_credentials` grant.** The
  machine-caller counterpart of `ITokenExchangeSubjectTransformer`: non-protocol form parameters on a
  client-credentials request (an `organization_id`, say) are forwarded to the registered transformer,
  which validates the binding against the host's own authority and forces the resulting claims onto
  the token, or rejects the issuance with an OAuth error. A client-credentials token has no `sub`, so
  the exchange seam could never reach it and a first-party service had no way to name the context it
  was acting in: the one thing a resource server partitioned by organization needs from it. Reserved
  protocol claim names are blocked at mint exactly as they are for `OidcSubject.AdditionalClaims`.
  `AddAuthagonalProtocol` registers a no-op default; `IProtocolTokenService.HandleClientCredentialsAsync`
  gains an optional `extraParameters` argument.
- **BFF: `GET {BasePath}/token` (opt-in, `TokenEndpointEnabled`).** Hands the browser an EXCHANGED access
  token (the session's token downscoped to an allow-listed `resource` (`TokenEndpointResources`) and
  bound to any allow-listed context parameter on the query (`TokenEndpointExchangeParams`, e.g.
  `project_id`)) for the one case the cookie model cannot cover: a resource server on another origin,
  such as an iframe app the SPA embeds, that must be called with a bearer. The browser never sees the
  session's primary token; what it gets is short-lived, single-audience and single-context, cached per
  (session, resource, binding) like the proxy's exchanged tokens, and reported with its remaining
  lifetime. A request naming an unlisted resource is refused before any session work.

## [0.25.10], 2026-09-03

### Security

- **.NET runtime 10.0.11 / SDK 10.0.111**: the v0.25.9 server image failed its release scan on
  CVE-2026-62901 (HIGH) in `Microsoft.NETCore.App.Runtime.linux-x64` 10.0.10. The SDK pin,
  both workflows, every `packages.lock.json` (re-evaluated together, as the global.json note
  prescribes) and the `sdk:10.0` / `aspnet:10.0` base-image digests move to the patched builds.
  No code change; the 0.25.9 packages are unaffected: only the server image never published.

## [0.25.9], 2026-09-03

### Fixed

- **A session's claims now follow the refreshed id_token.** The BFF refresh coordinator swapped in
  the new id_token and never read it, so `session.Claims` stayed exactly what the login handshake
  extracted: a role granted after login (a `ca:tier2` seat, a new admin) was invisible for the
  session's whole life (30 days on a persistent cookie) unless the user logged out and in. The
  refreshed id_token is validated the way the login token is (issuer, audience, signing keys,
  lifetime, asymmetric algorithms only), must name the session's own subject, and its claims replace
  the session's; on any failure the claims already held stand. `IBffIdTokenReader` is the seam.

## [0.25.8], 2026-08-23

### Fixed

- **A login that spans an email verification no longer dead-ends on `invalid_correlation`.** The
  callback treated a missing or unusable correlation cookie as fatal and returned the bare error
  code as plain text: a broken page, shown to a user who did nothing wrong, at the worst possible
  moment: immediately after they verified their address. It now restarts the login leg exactly once
  (tracked by a short-lived marker cookie, so a browser that cannot keep cookies fails visibly
  rather than looping). The user is already authenticated at the provider by then, so the restart
  completes silently through SSO and lands them signed in. Restarting mints a fresh state, nonce
  and PKCE verifier, so nothing about the old correlation is trusted.
- **`AuthagonalBffOptions.CorrelationLifetime`** (default 30 minutes, was a hard-coded 15): the
  window a login may take between `{BasePath}/login` and the callback. Fifteen minutes cannot span
  sign up → wait for email → click → sign in.
- The callback now **logs why** a correlation was unusable, with the number of correlation cookies
  the browser still holds, which is what distinguishes a browser that never ran the login leg
  (none) from eviction after repeated attempts (several) from a replayed callback (the expected one
  missing while others remain). Diagnosing this by hypothesis cost a round of wrong theories.

## [0.25.7], 2026-08-22

### Added

- **`AuthagonalBffOptions.PersistentCookie`.** Opt-in (default `false`). When set, the BFF session cookie is
  written with a `Max-Age` bounded to `SessionLifetime` instead of being a session cookie discarded when the
  browser closes, so a returning user whose sliding refresh token is still valid stays signed in. The cookie
  stays `HttpOnly`, `Secure` and `SameSite=Lax`, back-channel logout still ends the session server-side, and the
  delete path never sets a `Max-Age` (it would override the epoch `Expires` and stop the cookie clearing).

### Changed

- **The npm indexing wait in `release.yml` is non-fatal.** `npm view` propagation after a successful publish
  routinely exceeded the 100 second wait, which failed the release and skipped `publish-npm-bff` for a package
  that was already live. The wait is now 180 seconds and warns instead of failing on timeout.

## [0.25.6], 2026-08-21

### Fixed

- **`prompt=create` was refused before it could route.** 0.25.5 added the registration redirect, but the
  prompt-value allowlist in `AuthorizeRequestSupport` still rejected `create` with `invalid_request`
  ("Unsupported prompt value"). It is now an accepted prompt, and an unauthenticated `prompt=create` request
  redirects to `/login/register` with the authorize URL as `returnUrl`.

## [0.25.5], 2026-08-21

### Added

- **`prompt=create` sends an unauthenticated authorize request to registration.** `/connect/authorize` redirects
  to the login app's register page instead of the login page, carrying the authorize URL as `returnUrl` so
  finishing sign-up completes the flow. `AuthorizeRequestSupport.WantsRegistration` exposes the prompt. It is
  honoured only when the user is not signed in (an existing session just proceeds). This lets a BFF offer a "get
  started" entry without hand-building the authorize URL.

## [0.25.4], 2026-08-21

### Added

- **Dynamic client registration can be opened per tenant.** `ITenantContext.DynamicClientRegistrationEnabled`
  (default `null`, deferring to the host-wide `Auth:DynamicClientRegistrationEnabled`) is honoured first by both
  the `/connect/register` gate and the discovery document's `registration_endpoint` advertisement, so a
  multi-tenant host can override it from tenant settings and open registration for one tenant, the door an MCP
  connector or other agentic client needs, without opening anonymous registration on every other. It is resolved with `GetService`, so single-tenant hosts that register no
  tenant context are unaffected.

### Changed

- **The release commit restores lockfiles to their released state.** The first v0.25.4 release commit had
  absorbed local-SDK `ILLink` drift into the `src` lockfiles, which locked-mode restore on CI rejects.

### Fixed

- **Dynamically registered clients may name a `resource` again.** `AudiencesDeclared` was set unconditionally at
  `/connect/register`, so a stock RFC 7591 registrant, which cannot send the Authagonal `audiences` extension,
  read as having declared none and every `resource` it sent failed at authorize with `invalid_target`. The MCP authorization spec requires a client
  to name the MCP server as its resource, so a connector could register, log in, and then fail on the very next
  redirect. The flag
  now records whether the registrant actually answered: omitting `audiences` keeps the permissive RFC 8707
  reading, and sending the field (even `[]`) pins the client to its answer. `docs/client-registration.md` and
  `docs/configuration.md` described different behaviours and now agree. The admin API and seed paths are unchanged
  (their requests carry the whole record, so their answer always counts). Covered end to end in
  `ClientRegistrationEndpointTests`, not by a store-built stand-in.
- **`GET /consent/grants` carries the interactive-origin guard.** Its three siblings already had it (the DELETE gained it when a live
  cross-origin revocation was demonstrated); the listing
  read the cookie subject inline and was missed, and the list names every application the user has consented to.

## [0.25.3], 2026-08-12

Two login-path defects, both found by driving the deployed reference integration rather than by a unit
suite, and both of a kind that reads as user error from the outside.

### Fixed

- **The recovery-code field could not hold a recovery code.** `RecoveryCodeService` generates 10
  alphanumerics and presents them as `$"{code[..5]}-{code[5..]}"`: `XXXXX-XXXXX`, eleven characters. The MFA
  challenge input carried `maxLength={9}`, and a placeholder advertising `XXXX-XXXX`, a 4-4 shape the server
  has never produced. So the browser silently truncated every code to nine characters, the server rejected
  the remainder, and the page answered "Invalid code. Please try again."

  A correct code, pasted correctly, failing as though the user had mistyped it, and the one place this
  matters is the path back in after a lost authenticator, where there is no other factor to fall back on and
  no reason to doubt the code you were told to keep. Recovery codes were unusable in the hosted UI.

  `maxLength` is now unset for recovery rather than raised to 11: the server normalises by stripping dashes
  and spaces before verifying, so a paste carrying either has to work, and a length cap on this input buys
  nothing it has not already cost. TOTP keeps 6, which drives its auto-submit.

- **`RecordSuccessfulLoginAsync` now re-reads and retries when the concurrency guard refuses the write.**
  Its default implementation is a read-modify-write through `UpdateAsync`, which refuses a write whose
  `ConcurrencyToken` has gone stale. That refusal is right in general (the store cannot know which of two
  conflicting intents should win) but it does not reach this method: everything the stamp writes is
  last-writer-wins login state, so re-reading and reapplying is the same answer against a fresher record,
  not a guess.

  Without the retry the refusal escaped as an unhandled exception on a login that had ALREADY SUCCEEDED,
  observed as `server_error` at the MFA challenge with the second factor already verified. Bounded at three
  attempts and then rethrown, because a persistent refusal means something is genuinely contending for the
  record and swallowing it would trade a visible failure for a silently unrecorded login.

  `TableUserStore` already overrides this with its own If-Match retry, so a host reaching the default is
  usually a host whose decorator forgot to forward the member. This makes the default safe regardless.

## [0.25.2], 2026-08-12

### Security

- **`nanoid` advisory GHSA-2v37-7h3g-55p8 (high) cleared in the two demo apps.** 0.25.1 cleared it in
  `login-app` only, but the audit matrix covers four directories and the release gates on all of them, so
  `demos/custom-server/login-app` and `demos/sample-app/frontend` still held the publish. Lockfile-only
  (`nanoid` 3.3.16 to 3.3.18); all four now report zero.

## [0.25.1], 2026-08-12

### Fixed

- **Release builds no longer fail restore when the runner's .NET SDK drifts.** `packages.lock.json` is committed
  for every project and CI restores in locked mode, but the workflows asked `setup-dotnet` for `10.0.x`. The SDK
  injects `Microsoft.NET.ILLink.Tasks` into trimmable projects at a version tied to the SDK patch, so a newer
  runner SDK failed restore with NU1004 (this broke the v0.25.0 release with no code change). `global.json` now
  pins the SDK exactly (10.0.110, `rollForward: disable`) and both workflows pass the same version.

### Security

- **`nanoid` advisory GHSA-2v37-7h3g-55p8 (high) cleared in `login-app`.** A lockfile-only update; the advisory
  was published after the last green run and the audit job has no exception for it.

## [0.25.0], 2026-08-12

### Added

- **`IBffRefreshLockStore`: a session store may supply the BFF's cross-replica refresh lock itself, and a
  deployment that has no lock at all is now reported at startup.** 0.23.0 gave the TypeScript BFF
  `acquireRefreshLock` / `releaseRefreshLock` on its session store and left .NET with the route it already
  had, `ILeaseProvider`. That left the two BFFs in one product disagreeing about where the lock lives, and
  left the .NET side with no answer for the host this actually affects: the default store is backed by
  `IDistributedCache`, which has **no set-if-absent**, so the library cannot build the lock out of the one
  primitive a multi-instance BFF is already required to have. A host on Redis can, in about as many lines
  as `SET NX PX` takes, and now has somewhere to put it. `BffRefreshCoordinator` accepts either route and
  prefers `ILeaseProvider` when both are present, not because it is better, but so a host that registered
  one keeps running on the backend it has been running on.

  A separate interface rather than optional members on `IBffSessionStore`, because a default interface
  method is indistinguishable from an override at runtime and the difference here is between a real lock
  and a silent no-lock. Implement it on the same class (`class MyStore : IBffSessionStore,
  IBffRefreshLockStore`) and a type test finds it. Not breaking: a store that does not implement it behaves
  exactly as before.

  The diagnostic is the other half, and the more important one. The hazard (two replicas redeeming the
  same rotating refresh token, the IdP reading the second redemption as replay, the whole grant family
  revoked, the user signed out everywhere under ordinary concurrent load) was already documented in
  detail, in XML remarks on `AddAuthagonalBff` and on the coordinator, and 0.23.0 added it to both READMEs.
  That is the wrong medium: a remark reaches whoever reads the source and the failure belongs to whoever
  ships the deployment, who is following the README's multi-instance advice precisely when they hit it.
  `BffRefreshGateWarning` says it at boot when the session store looks shared and no lock is supplied:
  the same treatment this project has given every other guarantee the code describes and the configuration
  does not provide (the plaintext-signing-key, null-audit-logger, publish-ahead and undeclared-proxy
  warnings). The BFF refresh gate was the one that kept the silent degrade.

  "Looks shared" is an inference and is deliberately biased: the default store over an `IDistributedCache`
  that is not the in-memory one (swapping that cache is the documented way to go multi-instance), or any
  custom `IBffSessionStore` at all (nobody writes one to run a single process). A false positive is one log
  line on a host that can ignore it; a false negative is silence in front of the failure. The store is
  resolved inside a scope, not through constructor injection, because a hosted service is built from the
  root provider: the shape that once stopped every tenant-scoped host from starting at all.

  The third remedy stays named rather than tested for, since it is configuration on an identity provider
  that need not be this process: a non-zero `Auth:RefreshTokenReuseGraceSeconds`, which serves the
  successor idempotently instead of revoking. Worth restating that it is off in the pairing this repository
  ships (`AuthOptions.RefreshTokenReuseGraceSeconds` is `0`, strict) so a host that reads the README,
  registers a shared cache and stops there has neither of the two things standing between it and this.

  Nine tests. Non-vacuity checked by reverting: dropping the store lock from the coordinator's gate fails
  two, and bypassing the shared-store detection fails the one that keeps the warning off a single-process
  host, which is the test that stops it becoming noise.

## [0.24.0], 2026-08-07

A restore-path data defect, and three capabilities the 0.22.0/0.23.0 hardening removed and did not put back.

The defect is the one to read first if you have restored anything from a backup: every integer column came
back as a double, the restore reported success, and the rows it wrote could not be read into a typed entity
afterwards. On the Users table that meant a restored account could not be loaded at all. Re-restoring the
same archive on this version repairs the rows.

The three capabilities are a set. Each guard was right about what it protected and wrong about the user it
left holding the failure: two resolved the answer from this library's own lists, which say nothing about the
deployment they run in, and the third handed an error page to someone who had done nothing but click a link.

### Changed

- **Fixed: a restore turned every integer column into a double, and the rows it wrote could not be read
  back.** `RestoreService` picked the narrowest CLR type for a JSON number with a conditional chain:
  `TryGetInt32(out var i32) ? i32 : TryGetInt64(out var i64) ? i64 : element.GetDouble()`. A conditional
  expression takes the best common type of its branches, and the best common type of `int`, `long` and
  `double` is `double`, so the Int32 branch was widened before it was ever boxed. Every integer column in
  every restored row came back as `Edm.Double`.

  Nothing about the restore looked wrong: the values were all correct and it reported zero errors. The
  damage appeared the next time anything read one of those rows into a typed entity, as
  `InvalidCastException: Unable to cast object of type 'System.Double' to type 'System.Int32'` out of the
  Tables binder. On the Users table the int column is `AccessFailedCount`, so a restored user could not be
  loaded at all: the restore appeared to succeed and had in fact made every account it touched unreadable,
  at precisely the moment somebody was depending on a restore working.

  Both converters carried the chain: the annotated `@v` format every current backup writes, and the legacy
  inference path kept for older archives. Both now call one helper written as statements, so each `return`
  converts to `object` independently and no unification can reoccur. Restoring an affected archive again
  repairs the rows. A test already covered the column and asserted
  `Assert.Equal(42L, Convert.ToInt64(restored["Count"]))`, with a comment calling the width difference
  "ambient SDK/service behavior": it is not, a boxed `int` written straight to a `TableEntity`
  round-trips as Int32, and `Convert.ToInt64` accepts a `Double`. The assertion was tolerating the defect it
  existed to catch; it now asserts the type.

- **An IdP-initiated SAML sign-in is now restarted as SP-initiated instead of refused.** 0.22.0 made
  `AllowUnsolicitedResponses` default to false, which is correct: an unsolicited assertion carries no
  `InResponseTo`, so nothing ties it to the browser it arrives in, and every §4.1.4.3 rule is satisfied by an
  assertion the attacker obtained legitimately for their own account at the same IdP. But the person who
  meets that refusal is a user who clicked their IdP's app tile, and what they get is an error.

  The assertion is still discarded, never consumed. The ACS now redirects to `/saml/{connectionId}/login`,
  which issues a fresh AuthnRequest bound to that browser; the user is already authenticated at the IdP, so
  it answers immediately and the round trip is invisible. Whoever ends up signed in is whoever the IdP names
  in the NEW exchange, so nothing an attacker planted survives the bounce. The IdP's `RelayState` rides
  across as the return URL, so the tile's deep link is not lost.

  This is the same remedy the documentation already recommended configuring at the IdP (Okta's "Login
  initiated: App Only" with a login URL, Entra's sign-on URL), performed server-side so it works without
  every administrator finding that setting, and on the IdPs that do not have it. One-shot per browser: an IdP
  that answers the AuthnRequest with another unsolicited response is refused with `error=saml_unsolicited`
  rather than bounced again, so a misconfigured IdP cannot produce a redirect loop. `AllowUnsolicitedResponses`
  is unchanged and still opts a connection into accepting the assertion as it stands.

### Added

- **`BackupOptions.KnownTables` / `RestoreOptions.KnownTables`: the host's table universe.** 0.22.0 made
  backup refuse a `--tables` value outside `BackupDefaults.Tables`, and restore refuse an archive naming one,
  so that an archive cannot choose which tables a restore writes. The set was hardcoded to this library's own
  list, which made both unusable by any host that archives its own tables in the same sweep: Authagonal Cloud
  carries a support desk, an audit family, billing counters and GDPR erasure queue in every per-tenant table
  set, and an entire control plane (`Tenants`, `ShardMetadata`, the blog, the CRM) this library has never
  heard of. Every backup it took and every archive it had already written were refused. Null still means
  `BackupDefaults.Tables`, so nothing changes for a host that has not declared one; the set must still be
  supplied by the caller and is never derived from the archive, which is the whole of the property. The two
  halves have to agree: an archive written under a wider declaration restores only through a restore that
  declares the same one.

- **`IInteractiveCorsOriginPolicy`: a host may vouch for origins on `/api/auth/*`.** 0.22.0 stopped pooling
  client-registered origins outside the protocol surface and stopped granting `AllowCredentials` on the
  interactive auth API at all, on the reasoning that the surface is driven by the login app on the same origin
  and needs no CORS grant. That is true of this library's own deployment shape and false for a host that lets
  a tenant serve its OWN login screen and post to this server from it, where the cross-origin call IS the
  feature. Implement the interface to answer for origins the host has independently established a
  relationship with: a verified custom domain, an explicit per-tenant opt-in, a same-site check. The default
  (`DenyInteractiveCorsOriginPolicy`) refuses everything, so the closed posture is unchanged for every host
  that does not register one, and a grant covers only the origin that asked rather than widening the pooled
  list.

## [0.23.0], 2026-08-05

Found by a blind review pass: a different method over the same tree, asking what is MISSING rather than what
is wrong in a changed line. Six of these are cases where an earlier fix was recorded as closed but was inert,
unreachable, or applied on one of several sibling paths.

### Breaking

- **`IBackupTarget` gains `GetLastFullBackupIdAsync` / `SetLastFullBackupIdAsync`.** Implementors of the
  interface must add them. `BackupManifest.ParentBackupId` was serialized into every manifest, covered by the
  manifest MAC and read on the recovery path, and written by nothing, so the message that exists to name an
  incremental's chain root rendered as "Restore the parent full ('')". `FileSystemBackupTarget` records it in a
  `.lastfull[-scope]` file beside the watermark, scoped the same way. No archive format change: the field was
  always there.

- **`@authagonal/login` moves `react`, `react-dom` and `react-router` from `dependencies` to
  `peerDependencies`** (`^19.0.0` / `^19.0.0` / `^8.0.0`). Install them alongside the package. The library build
  already externalized all three, so this makes the manifest agree with the build, and stops npm nesting a
  second React under the package, which produced "Invalid hook call" and "useNavigate() may be used only in the
  context of a `<Router>` component" from correctly-written host applications.

- **`BrandingContext`'s default value is now `undefined` rather than the defaults object.**
  `useBranding()` still always returns a `BrandingConfig`, so nothing that consumes it changes; only code
  reading `useContext(BrandingContext)` directly sees the new type. The distinction is what lets `AuthLayout`
  tell "nothing provided branding" from "something provided the defaults", so it can load `branding.json`
  itself, which the published README and `docs/branding.md` both describe, without a second fetch in the app
  that already did it.

- **`AuthLayout`'s `children` prop is now optional**, falling back to `<Outlet />` so the component works as
  the react-router layout route its README documents. The previous required prop meant the published quick
  start did not typecheck, and rendered an auth card with an empty content area.

- **`ProxyDecision` in `@authagonal/bff` gains a `forwarded` field**, and both adapters' internal
  `forwardProxy` take it. Source-breaking only for code constructing a `ProxyDecision` by hand.


- **`SamlRedirectBinding.Verify` takes an optional logger** and now enforces the IdP certificate's validity
  window. A retired signing certificate that previously verified a redirect-binding message is refused.
  Source-compatible; behaviour-breaking only for a connection whose pinned certificate has expired, which is
  the defect.

- **`IGrantStore` gains `RemoveBySessionAsync`, and `PersistedGrant` gains `SessionId`.** Implementors of
  either must add them; no data migration is required (Azure Table and the SQL/Dynamo attribute bags are
  schemaless, and old rows read back a null `SessionId`, which is never matched by a session-scoped removal).

- **`SamlEndpoints`' two logout handlers and `AuthEndpoints`' two session-revocation handlers take more
  dependencies**, and `SessionTermination.NotifyAndRevokeAsync` gains an optional `IRevokedTokenStore`.
  Source-breaking only for a caller invoking these internals directly.

- **HashiCorp Vault Transit JWT signing was never implemented and is no longer advertised.** Registering
  `VaultTransitCryptoProvider` never affected token signing: `ProtocolKeyManager` always signs with the key in
  `ISigningKeyStore`. The claim is withdrawn from the README and four doc pages, and a host that registered the
  provider now gets an Error at startup saying so. `VaultTransitClient` and the three related types are kept:
  they are the right building block for a Vault-backed `IFieldCipher` or `IIndexTokenizer`, which is what
  `docs/extensibility.md` now shows. **If you believed your signing key was in Vault, it was not**: it was
  generated locally and persisted to your primary data store, in the clear unless an `IFieldCipher` was
  registered.

- **An agent client's tokens are bounded on every grant.** A client with an `AgentProfile` that obtains a
  token through `authorization_code`, `refresh_token` or `device_code` now receives its ceiling as
  `authorization_details` (with `ask` policies degraded to deny, since those grants have nobody to ask) and is
  clamped to `MaxTokenLifetimeSeconds`. An agent whose ceiling grants nothing unattended is refused with
  `unauthorized_client`. Previously those grants minted with no authority claim at all, which every resource
  server reads as **unrestricted**.

### Security

- **Signing-key publish-ahead was dead code whenever `Auth:KeyRotationEnabled` was on.** Its window was
  measured against the key's expiry (one day) while rotation retires the key at `KeyRotationLeadTimeDays`
  (14 by default), so the key was deactivated thirteen days before the window opened and a brand-new key was
  minted and made the signer in the same call: the exact outcome publish-ahead exists to prevent, with both
  JWKS endpoints still sending `max-age=3600` on the strength of it. The window is now a margin on top of the
  rotation lead time. `AuthagonalProtocolOptions.KeyRotationLeadTimeDays` is new and the Server host mirrors
  `Auth:KeyRotationLeadTimeDays` into it. A lead time too large for the key lifetime is now refused with an
  error naming the maximum instead of silently promoting the key rotation just retired.

- **Publish-ahead was also a permanent silent no-op under `NeverLeaseProvider`**, which
  `Cluster:RunLeaderElection=false` and all three `Use*Bus` helpers install container-wide. Now logged, plus
  `SigningKeyPublishAheadWarning` at startup for the permanent case.

- **Logout, deactivation, deletion, SCIM deprovisioning, password reset, admin MFA reset and the cluster's
  own back-channel fan-out deleted grant rows without revoking the access tokens minted under them.** Access
  tokens are self-contained ES256 JWTs, so for up to `AccessTokenLifetimeSeconds` (30 minutes on the defaults),
  a disabled, deleted or signed-out subject's token still passed the JwtBearer scheme, still returned their
  claims from `/connect/userinfo`, and still reported `active: true` from `/connect/introspect`. Nine call
  sites now route through `GrantRevocation`, which exists precisely to make revocation do both halves.
  `MfaAdminEndpoints` logged and audited "sessions invalidated" while rotating only the cookie security stamp.

- **`/connect/userinfo` never checked `IsActive`**, so the OP's own endpoint served a deactivated user's full
  scoped claim set.

- **Both SAML single-logout legs signed out the cookie and nothing else**: no RP notified, no grant revoked.
  An IdP-initiated `LogoutRequest` is an offboarding signal; it reached one cookie.

- **Azure: the environment prefix came back as part of the model's identity on six stores.** Nine entities set
  an identity field from the raw `PartitionKey`; `Strip` was applied at two. Outside the live env a
  read-modify-write therefore targeted `{env}|{env}|{key}` and reported success while changing nothing,
  so revoking trust in a compromised IdP (replacing its `MetadataXml`, clearing `AllowUninvitedJit`, trimming
  `AllowedDomains`) silently did nothing, group-to-role mapping never applied at all, and SCIM group updates
  forked the row and burned the per-client quota. `ToModel` now requires the partitioner, which turned a
  convention into a compiler check and surfaced three more unstripped read paths.

- **The BFF believed whatever the discovery document said** (.NET and TypeScript). `issuer` from the document
  became `ValidIssuer` and `jwks_uri` from the same document supplied the verification keys, so anyone able to
  answer the metadata URL could mint an id_token for any `sub` and be issued a BFF session. The issuer is now
  bound to the configured authority per OIDC Discovery §4.3, and an https authority refuses a plaintext
  endpoint the document names. The private-network authority topology stays supported.

- **AWS rate-limit rows were never reclaimed:** the increment wrote `_ttl` while the provisioner enables TTL
  on `ttl`. Enabling `Auth:DurableRateLimiting` turned unauthenticated request volume into unbounded permanent
  storage, on the one backend with no sweeper for those rows.

- **Grant reconciliation deleted live grants that raced the store's two-write path.** A five-minute retention
  margin off `GrantEntity.CreatedAt`, and the sweep is leader-gated.

- **"Log out other devices" ended the OP cookie and nothing else.** The refresh token the relying party on that
  device already held kept rotating for the client's whole absolute refresh lifetime, and no relying party was
  notified, so a user who lost a laptop was told every other device was signed out while the thief retained RP
  access. Revoking one session's grants was previously inexpressible; see the `RemoveBySessionAsync` note above.

- **SCIM group `externalId` was never validated**, while being the raw PartitionKey of the group external-id
  index. An unstorable value failed *after* the group row was durably written, so each connector retry left an
  unreachable orphan counting against `Auth:MaxScimGroupsPerClient`, and once the orphans reached the cap, every
  create was refused and role grants driven by group membership stopped working with no recovery through the SCIM
  API. Validated on create, replace and PATCH now.

- **A SCIM credential's email-domain bound is settable and documented.** `POST /api/v1/scim/tokens` accepts
  `allowedEmailDomains`; it is intersected with `Scim:Clients:{clientId}:AllowedEmailDomains`, so a token can
  narrow an operator's bound but never widen it. Previously the control existed only as that configuration key,
  which no document mentioned and the token-minting endpoint could not write, so the documented onboarding
  produced an unrestricted directory-wide credential, and a SCIM-created user is written email-confirmed.
  Unchanged default: no bound anywhere is still unrestricted, but minting one now logs a warning.

- **The device-code grant dropped the federated session clamp, `RevalidateOnRefresh` and `sid`.** A device
  approved through a federated session kept minting tokens for the client's full absolute refresh lifetime after
  that session ended, never re-asked the upstream on rotation, and received an id_token with no `sid` while
  back-channel logout sent it the browser's.

- **The GDPR data export could save the login page as the user's data.** `exportMyData()` checked only
  `response.ok`, and `MapFallbackToFile` answers an unimplemented route with 200 and the SPA's own HTML. It now
  verifies the content type. The endpoints themselves are served by Authagonal Cloud, which `docs/index.md` now
  states rather than listing GDPR self-service as a library feature.

- **`/Groups` is cursor-paginated, and `pagination.index` is now `false`.** That flag had been wrong in both
  directions: `false` while `/Groups` paged only by `startIndex`, then `true`, which was a lie about `/Users`,
  which refuses `startIndex > 1` with a 400, so a client that selected index paging provider-wide aborted its
  user sync after 100 users. It is a provider-level claim (draft-ietf-scim-cursor-pagination §4 has no
  per-endpoint qualifier), so the only honest value is one that holds for every collection. `/Groups` still
  accepts `startIndex`; it is simply no longer advertised. A truncated filtered group scan now returns a
  `nextCursor` instead of being indistinguishable from an empty result (an empty page WITH a cursor means keep
  going), and `count=0` / a negative `count` behave as on `/Users` (RFC 7644 §3.4.2.4).

- **A refresh chain outlived the permission it was granted under.** The refresh path re-applied the per-user
  role gate but never re-checked the client's own `AllowedScopes`, so removing a scope from a client refused new
  authorization requests while every existing refresh chain kept re-minting it for up to 30 days.

- **Every Duende-migrated client sat on the permissive resource-indicator reading.** The migration engine
  creates clients and never set `AudiencesDeclared`, so anyone able to drive an authorization request could name
  any absolute URI as `resource` and receive a token whose `aud` was that string. Now set after the ApiResource
  flattening determines the declaration, with the count of clients that end up declaring nothing reported.

- **`MfaPolicy.Required` was not enforced on device approval**, so a user with no second factor could approve a
  device for a client that demands one, and that grant mints tokens for 30 days.

- **Both MFA-enrolment completions minted a bare cookie**: no `mfa_authenticated` marker (so the authorize
  endpoint signed the user straight back out and demanded a second code) and no parked federation state, which
  cost a federated user `saml_name_id`, the IdP session bound and every `federated:*` claim on first enrolment.

- **The OIDC callback's non-MFA sign-in dropped the upstream IdP's session bound.** Both siblings applied it.

- **Three hand-built cookies took `Secure` from `Request.IsHttps`**, including the MFA-enrolment token (which
  is a full sign-in credential): the posture the session cookie's own configuration rejects. One shared
  decision now.

- **SCIM group `externalId` uniqueness was never enforced**, although the index and `FindByExternalIdAsync`
  exist on all four providers; a connector retry after a lost response created a duplicate that later
  `externalId eq` filters resolved to arbitrarily.

- **`GET /scim/v2/Groups/{id}` discarded its projection**, returning the full membership to a caller that had
  excluded it.

- **The entire SCIM write surface fired no `IAuthHook` and wrote no audit row**, while `IAuthHook`'s own docs
  name `"scim"` as an origin it receives. Writes now fire hooks and audit through a new `ScimActor`, which
  attributes to the provisioning client and token rather than to a person.

- **Admin user creation performed no email validation**, while both sibling creation paths refused the same
  values, and the address becomes a storage key written after the profile row.

- **Nothing collected `MfaChallenges`, `UpstreamRefreshTokens` or `RevokedTokens` on Azure Table**, the default
  backend; DynamoDB expires all three natively and `SqlExpiryReaper` covers all three. A parameterised
  `TableExpirySweepService` now does, leaving rows with no stated expiry alone.

- **Server-side session rows persisted the whole authentication ticket in cleartext**, including the upstream
  IdP's refresh token and all user PII, with no `IFieldCipher`: in the deployment where the operator is told
  PII is encrypted at rest.

- **The at-rest encryption backfill had no driver.** `ReindexUserAsync`, `EnumerateUserIdsAsync` and
  `MigrateProvisioningAppsAsync` were implemented on every provider and called by nothing, so registering an
  `IFieldCipher` never rewrote an existing row. `AtRestBackfillService` runs it, opt-in via
  `Auth:AtRestBackfillEnabled`, on the leader, once per process.

- **The incremental backup watermark was one value per output directory**, so a second tenant's first
  `--prefix` run inherited another tenant's and produced an archive covering one interval. Scoped by prefix and
  table set now.

- **A `--tables` value outside the backup set produced an archive that could never be restored**: restore's
  allowlist rejects it, after the backup was written, hashed and signed. Refused up front.

- **The backup KEK and manifest HMAC key were argv-only**, so a Kubernetes CronJob spec contained both in
  plaintext. Both tools now read `BACKUP_ENCRYPTION_KEY` and `BACKUP_MANIFEST_KEY`.

- **The TypeScript BFF had no cross-replica refresh single-flight and never enforced absolute session expiry.**
  `IBffSessionStore` gains optional `acquireRefreshLock`/`releaseRefreshLock` mirroring the .NET
  `ILeaseProvider` design, and `sessionLifetimeSeconds` is now enforced by the library rather than trusted to
  the store. Both BFF READMEs state the lease requirement a multi-instance deployment needs.

### Fixed

- **`GET /admin/migration/status` was mapped by nobody.** Documented twice as the way to read the migration
  report and reachable from nowhere, so the documented dry-run cutover answered 404: indistinguishable from
  its own `IdentityAdmin` policy refusing the caller. Call `app.MapAuthagonalDuendeMigration()`;
  `docs/migration.md` now says so, and an enabled migration whose endpoint is unmapped warns at startup. Its
  handler also relied on binding inference, which threw at map time unless `AddAuthagonalDuendeMigration` had
  already run.

- `HandleAuthorizationCode` and `HandleRefreshToken` never mapped `ProtocolTokenException`, so a protocol
  error on either path surfaced as a 500.

- **The login SPA has a test runner.** `@authagonal/login` shipped with none, which left `resolveRedirect`
  (the third implementation of an open-redirect guard whose other two are table-tested) with no coverage at all,
  and made the GDPR export's content-type guard untestable. vitest + jsdom, 32 tests, and a CI job in
  `audit.yml` alongside the `bff-lib` one. Test files are excluded from the published tarball.

### Fixed: the 22 low findings, in five batches

- **`roles` and `groups` rode the access token with no scope gate**, while the id_token gated the same two and
  both userinfo endpoints gate them at read time. `scope=openid profile` released the subject's full role and
  group membership to whatever resource server received the token.

- **The refresh grace-window retry minted from a frozen snapshot.** The normal rotation path re-reads the user
  store on every refresh, where deactivating an account or revoking a role takes effect. The grace path minted
  from the snapshot and did neither. It now re-resolves the subject and re-applies the role gate while still
  replaying the same successor grant.

- **`Authagonal.Protocol`'s token endpoint never invoked `IAuthHook.OnTokenIssuedAsync`**: the hook documented
  as "throw to reject the token issuance", in the package an integrator embeds precisely to keep their own
  policy in the loop. Its `subjectId` is documented as always null there, with the reason.

- **`POST /api/v1/scim/tokens` accepted an unbounded `expiresInDays`**, so a large value threw out of
  `DateTimeOffset.AddDays` and became a 500 with no field named and no audit row. Bounded at 3650 days.

- **`RevalidateOnRefresh` degraded to nothing in silence** when the upstream held no refresh token, so an
  opted-in offboarding control was a no-op at no log level.

- **The migration runner's leadership watchdog never terminated after a successful run**, so `ExecuteAsync`
  never completed and a 10-second poll ran for the process lifetime on a pod with no work left.

- **`Authagonal.Migration` was the only shipped package with no `IsTrimmable`** and the only one serializing
  through the reflection-based resolver, so a trimming host got an assembly nobody had trim-analyzed, and the
  first casualty was the migration's own report. A source-generated context now covers all four sites; the
  project compiles with zero IL warnings.

- **The Node BFF stripped forwarding metadata and never re-asserted it**, unlike the .NET proxy its own comment
  cites. A missing `X-Forwarded-For` is not neutral: the upstream falls back to the TCP peer, so every user of
  the SPA becomes one address and a per-IP rate limit becomes per-deployment. Express asserts `req.ip` (which
  honours the host's `trust proxy` setting); a new `clientIp` option supplies it where a Web `Request` has no
  socket.

- **`welcomeTitle` and `welcomeSubtitle` were read by no component**: typed, defaulted, documented in seven
  locales and translated into ten. They now render in the layout header when a tenant sets one; there is
  deliberately no default greeting, and the unreachable i18n keys are gone.

- **The boot-payload contract was documented as the one form the CSP blocks.** Two comments told a host to
  inline `window.__AUTHAGONAL_BOOT__`; the SPA reads a `<script type="application/json">` element, and this
  host's own CSP (`default-src 'self'`, no `unsafe-inline`, no nonce) refuses the assignment form.

- **The SCIM `documentationUri` pointed at `{issuer}/docs/scim`**: a route nothing serves, so
  `MapFallbackToFile` answered it with 200 text/html: the login page, to an administrator following the link
  their provisioning UI surfaced. It now points at the documentation site.

- **`OidcProviderConfig.RedirectUrl` was required by the admin API and by config seeding, and read by
  nothing.** Both legs of the federation flow derive the callback from the issuer, because it has to be on the
  origin the browser is on. Neither writer refuses now; a value that is not the derived one is logged as
  ignored. `POST /api/v1/oidc/connections` without `RedirectUrl` succeeds, and seeding without it no longer
  throws at startup.

- **The SQL and DynamoDB change writers omitted the authoritative key columns** their own summaries claimed to
  mirror. The composite sort key is `"{pk}|{sk}"` and a '|' in the partition key makes splitting it ambiguous,
  so every row was one a reader has to guess at. Both now write `origPk`/`origSk`. Upsert coverage was one
  store of four on both backends, and the role-mapping stores took no change writer at all while every sibling
  on the same registration line did.

- **`SqlGrantStore` recorded its deletes after performing them**, contradicting the F24e ordering the Azure
  store documents as a contract, on all four paths. And `RemoveBySubjectCoreAsync` deleted the
  `GrantsByExpiry` row while recording only two of the three, so a revoked grant's expiry-index row came back
  from every incremental restore: from the one path that revokes in bulk.

- **Seven documentation pages described behaviour the code was changed away from**, each in seven locales:
  `docs/saml.md` on IdP-initiated SSO (off by default, and the option that enables it was in no document),
  unsigned LogoutRequests (refused outright) and RSA-1.5 key transport (refused as a Bleichenbacher/ROBOT
  oracle); `docs/scim.md` on soft delete (a tombstone, and the GET is a 404), `totalResults` (omitted while
  incomplete, which is the defect the docs prescribed), a 422 that is a 400, and a filter subset the same page
  contradicted; `docs/localization.md` on eleven locales including a Klingon one that ships nowhere; the CORS
  section, which claimed considerably more than the path-scoped provider does; and `/_internal/*` as reachable
  from private source addresses, when the guard authorizes nobody without `Cluster:Secret`.
  `Cluster:AllowLoopbackWithoutSecret` and `Cluster:RunLeaderElection` are now documented: the first is the
  only way to restore the old behaviour and was findable only by reading the source.

Fifty-six tests across the five batches, and each batch was probed by reverting its fixes: 6 of 9, 4 of 7,
4 of 14, 12 of 22 and 4 of 4 fail without them. Four conventions are now enforced over their whole set rather
than the case that was found, because every one of these was a one-of-N omission: every packable project must
declare `IsTrimmable`; every module the login build externalizes must be a peer dependency; every `Cluster:*`
option must appear in the configuration reference; and no locale's documentation may advertise a locale the
build does not ship.

## [0.22.1], 2026-08-04

### Changed

- **Release and image-rebuild workflows pin the Trivy version.** The v0.22.0 release published its NuGet and npm
  packages and then failed in the `docker` job before any scan ran: `setup-trivy` resolved its default to
  `v0.64.1`, a release that no longer exists upstream, and the download exited 1. `release.yml` and
  `rebuild-images.yml` now set `version:` explicitly, so the scanner moves only when someone edits that line. No
  library or runtime change.
- **The v0.22.0 images are not covered by this fix.** That tag keeps the old workflow, so its server image was
  not published by the tagged release. `rebuild-images.yml` can rebuild the server image for a `ref`; the
  migration and demo images are release-only, so a patch tag is the way to publish all five.

## [0.22.0], 2026-08-04

### Breaking

- **IdP-initiated SAML sign-in is refused unless a connection opts in.**
  `SamlProviderConfig.AllowUnsolicitedResponses` defaults to **false**, and stored rows written before this
  release read false, so a connection that relies on the user clicking your app's tile in their Okta / Entra /
  ADFS dashboard stops working until it is turned on, per connection, via
  `PUT /api/v1/saml/connections/{id}` or the `SamlProviders:*` seed.

  A user who starts at your app and is redirected out to the IdP and back is unaffected. Only the tile breaks.

  Why it cannot stay on by default: an unsolicited response carries no `InResponseTo`, so there is no pending
  request and no browser to tie it to. Every §4.1.4.3 rule is satisfied by an assertion the attacker obtained
  legitimately for their OWN account at the same IdP (issuer, destination, recipient, audience, signature,
  first-sighting of the assertion id all pass) so anyone with an account at that IdP could establish *their*
  session in *your* user's browser. This release also binds the SP-initiated path to the initiating browser
  with a `saml_request` cookie, and that binding is worth nothing while the same assertion replays with
  `InResponseTo` removed. The two halves only work together.

  Most IdPs can point the tile at the SP's login URL instead of firing an unsolicited assertion (Okta's
  "Login initiated: App Only" with a login URL, Entra's "sign-on URL") which keeps the tile working and makes
  the flow SP-initiated. That is the recommended configuration regardless. A refused response logs
  `saml_unsolicited` naming the connection, so an upgrade tells you which connections are affected rather than
  leaving you to find out from a ticket.

- **`SamlRedirectBinding.Verify` takes the expected message parameter.**
  `Verify(rawQuery, "SAMLRequest" | "SAMLResponse", certs)`. Source-breaking for a caller outside this
  package. It used to choose for itself with `Find("SAMLRequest") ?? Find("SAMLResponse")`, so a caller that
  had decoded `SAMLResponse` got a signature verified over an appended, unrelated `SAMLRequest`: an attacker
  kept a captured, correctly-signed request triple intact and simply appended a forged response. It now also
  refuses a query carrying both messages (Bindings §3.4.4.1 permits exactly one) or a duplicate of the
  message, `SigAlg`, `Signature` or `RelayState`.

- **`IGrantStore` gains `TryUpdateDataIfUnconsumedAsync`.** Source-breaking for an external implementer; every
  bundled backend (Azure Table, SQL, DynamoDB) implements it, so a deployment using one of those is
  unaffected.

  It replaces a grant's `Data` **only while the grant still exists and is un-consumed**, and returns `false` on
  a lost race. The refresh grace window used `StoreAsync`, an unconditional full-row upsert, to append the
  access-token jti it had just minted; the instance written carries `ConsumedAt = null`, and on DynamoDB and
  SQL it also dropped the top-level `consumedAt` guard attribute that `TryMarkConsumedAsync` conditions on. A
  consume or delete landing between the read and the write was silently undone: a revoked grant came back and
  replay detection stopped seeing its marker. Implement with your backend's conditional-write primitive and
  return `false` rather than retrying; it must never insert.

- **Restore no longer applies a `SigningKeys` file unless asked.** `RestoreOptions.IncludeSigningKeys`
  defaults to false, mirroring `BackupOptions.IncludeSigningKeys`, and `RestoreResult.SkippedSigningKeys`
  reports when a file was skipped. Restore also refuses any archive naming a table outside
  `BackupDefaults.Tables` instead of creating it. A restore that was relying on the archive to bring signing
  keys back must now pass the flag.

- **A BFF exchange route with an unrecognised constraint fails at startup.**
  `AuthagonalBffOptions.Validate` throws, and the matcher throws as a backstop. Previously an unknown
  constraint made the route never match, and a non-matching exchange route makes `ProxyAsync` attach the
  session's **primary, un-downscoped** access token, so a typo silently removed the downscoping. Supported
  constraints are `BffExchangeRoute.SupportedConstraints`.

- **`GrantReconciliationService` takes an `EnvPartitioner`.** Source-breaking only for a host constructing it
  by hand. It rebuilt the keys `TableGrantStore` writes without one, so under any non-live env prefix every
  subject-bearing grant looked orphaned and was deleted; the sweep is also bounded to its own env's partitions
  now.

- **Access tokens carry the scope-released OIDC §5.4 claims.** `email`, `email_verified`, `given_name`,
  `family_name`, `name`, `locale`, `phone_number` and `org_id`, under the same scope gates the id_token uses,
  because `Authagonal.Protocol`'s `/connect/userinfo` answers from the presented access token by design and had
  nothing to answer with, returning `sub` alone while discovery advertised the full set. Nothing is released
  for a scope the client was not granted, and `AlwaysIncludeUserClaimsInIdToken` is deliberately **not**
  honoured here: it is an id_token opt-out. Access tokens are correspondingly larger, and a resource server
  now sees exactly what the user consented to.


- **`IMfaStore` gains `TryUpgradeRecoverySecretAsync`.** Source-breaking for an external implementer of the
  interface; every bundled backend (Azure Table, SQL, DynamoDB) implements it, so a deployment using one of
  those is unaffected.

  It rewrites a recovery credential's protected secret **only while that credential is still unconsumed**,
  and returns `false`, skip the rewrite, when it is gone, already consumed, or was written by someone else
  first. The recovery-verification path upgrades every legacy unsalted-SHA-256 digest it touches, for the
  user's whole set, from a snapshot taken *before* verification. Persisting that snapshot with an
  unconditional upsert put `IsConsumed` back to `false` for any code a concurrent request had spent in the
  meantime, so a single-use bypass of the entire second factor was usable twice, reopening the race
  `TryConsumeRecoveryCodeAsync` exists to close, from inside the same request handler.

  There is deliberately no unconditional "update the secret" on the interface: the guard is the whole point.
  Implement it with your backend's conditional-write primitive (ETag, version compare-and-set, conditional
  expression) and return `false` on a lost race rather than retrying. It must not stamp `LastUsedAt`: the
  upgrade sweeps the user's whole recovery set, so stamping marks every code as used because one of them was.

- **`IMfaStore` gains `TryRecordWebAuthnUseAsync` and `TryActivateCredentialAsync`.** Source-breaking for an
  external implementer; every bundled backend (Azure Table, SQL, DynamoDB) implements both, so a deployment
  using one of those is unaffected.

  Both are conditional writes that replace a blind `UpdateCredentialAsync` of a snapshot, and both must
  return `false` rather than inserting when the credential is gone: an unconditional upsert re-creates a
  row an administrator revoked mid-request, and the handler then completes the sign-in it was revoking.
  `TryRecordWebAuthnUseAsync` raises the sign counter and stamps `LastUsedAt` only while the stored counter
  has not already passed the value; implement the comparison as `<=`, not `<`, because a sign count of zero
  means the authenticator implements no counter (WebAuthn §6.1.1) and reports zero forever, so a strict
  increase would refuse every assertion from that hardware. `TryActivateCredentialAsync` writes the name and
  nothing else: a conditional write that carries fields it does not own is a blind write wearing a guard.

- **`/connect/*` now returns HTTP 400 `invalid_request` with `"TLS is required at the OAuth endpoints"`.**
  If your deployment started answering that after upgrading, this is why, and there are two one-line fixes.

  RFC 6749 §3.1 and §3.2 require TLS at the authorization and token endpoints. Nothing enforced it before:
  a plaintext exchange handed anyone on the network path the authorization code, the client secret in the
  `Authorization: Basic` header, and the access and refresh tokens that came back. `/connect/authorize`,
  `/connect/token`, `/connect/userinfo`, `/connect/par`, `/connect/revocation`, `/connect/introspect`,
  `/connect/endsession`, `/connect/deviceauthorization` and `/connect/register` now refuse a non-https
  request. `/health`, the internal endpoints, the admin and SCIM APIs, discovery and JWKS are **not** gated.

  The scheme is read *after* forwarded-header processing, so **the cause is almost always that the scheme
  never reached the server**, not that TLS is missing:

  - **You terminate TLS at a proxy or ingress but never call `UseForwardedHeaders`.** The request arrives at
    Kestrel as plain http and there is nothing to correct it. `Authagonal.Server`'s `UseAuthagonal()` calls
    it for you; a host that builds its own pipeline (including one embedding `Authagonal.Protocol` directly)
    must call it itself, and needs it anyway for `Secure` cookies and correct absolute URLs.
  - **Your proxy has not been declared.** `X-Forwarded-Proto` is honoured only from a proxy named in
    `ForwardedHeaders:KnownProxies` / `ForwardedHeaders:KnownNetworks`. Declaring it is the fix, and an
    undeclared proxy's scheme claim is a claim any caller could have made.

    A private address is **not** a declaration. The fallback trust set (loopback + RFC1918, see the
    `/_internal/backchannel-logout` fix below) adjusts the **client IP** only: it is a guess about
    topology, and this library ships on nuget.org and cannot see the network it was deployed onto. On a
    flat LAN, a shared VPC or a shared container bridge, every neighbouring workload holds a private
    address and could assert `https` over a request that arrived in cleartext. A best-effort client IP
    still beats the framework's empty-set behaviour of believing every caller; a best-effort *scheme*
    would be a security gate resting on an inference, so it is not offered.

    If your proxy has no fixed address (a Kubernetes ingress, a rotating load balancer, a platform that
    will not tell you the hop's CIDR) declare `ForwardedHeaders:KnownNetworks: ["0.0.0.0/0", "::/0"]`.
    That states the assumption you are already relying on (nothing but the proxy can reach this process)
    somewhere it can be reviewed, instead of leaving the library to infer it from an address range.
  - **You genuinely serve the protocol surface over plain http**: a laptop, a demo, a test host. Set
    `Auth:AllowInsecureHttp` (env `Auth__AllowInsecureHttp=true`). The server logs a warning at startup
    whenever it is on. Never set it in production. For a host that embeds `Authagonal.Protocol` without
    `Authagonal.Server`, the equivalent is `AuthagonalProtocolOptions.AllowInsecureHttp`; when you use
    `AddAuthagonal()` the config key is propagated for you, so one switch governs the whole surface.

  `Authagonal.Protocol` embedders are affected even though they compose their own pipeline. In
  `Authagonal.Server` the gate is middleware over the whole `/connect/*` prefix; in `Authagonal.Protocol` it
  is a filter on the four routes that package owns (`/connect/authorize`, `/connect/token`,
  `/connect/userinfo`, `/connect/par`) attached where each route is declared, precisely so it cannot be
  lost by a host that never had a middleware slot for it. Mapping an endpoint individually rather than
  through `MapAuthagonalProtocolEndpoints` does not opt out of it.

  The shipped `docker-compose.yml`, the demo compose file and the custom-server demo all serve http and all
  set the opt-in explicitly. `dotnet run --project src/Authagonal.Server` now defaults to the `https` launch
  profile; the `http` profile carries the opt-in.

- **Server-initiated outbound fetches no longer use the ambient HTTP proxy, and refuse internal addresses
  at the socket.** Two config keys exist for the deployments this affects: `Auth:AllowedInternalTargets` and
  `Auth:AllowOutboundProxy`.

  The outbound SSRF guard now resolves the target and refuses every private, loopback, link-local and
  otherwise internal ADDRESS at connect time, on every redirect hop (see the Security section below for
  why a URL check cannot do this). Two consequences an operator can see:

  - **An internal destination you fetch on purpose is now refused.** An IdP reachable only over a private
    network, a provisioning app in the same cluster. List it in `Auth:AllowedInternalTargets`:
    `idp.corp.internal` (that host and whatever it resolves to), `*.corp.internal` (any host under the
    suffix), `10.4.0.0/16` or `10.4.1.7` (that network or address, under any name). It applies to the
    upstream SAML metadata fetch, upstream OIDC discovery (including the `token`, `userinfo` and `jwks_uri`
    endpoints that document names) and provisioning callbacks: the paths where the URL came from *your*
    configuration or admin API. It deliberately does **not** reach a client-registered `jwks_uri` or
    back-channel logout URI, where an internal host is never a deployment, so widening a federation target
    cannot also open the cloud metadata service to an anonymous `/connect/token` request. A malformed CIDR
    entry fails at startup rather than silently permitting nothing.

  - **If your egress requires a proxy, those fetches now fail.** The guard is attached to
    `SocketsHttpHandler.ConnectCallback`, and with a proxy in effect .NET invokes that callback with the
    *proxy's* endpoint and never the target's, so the check would pass on the proxy every time and permit
    everything. It would fail open in precisely the networks most likely to have a proxy, so the clients
    that carry the guard set `UseProxy = false`. `Auth:AllowOutboundProxy` sends the operator-configured
    fetches (SAML metadata, OIDC discovery, provisioning callbacks) back through the proxy, accepting that
    only the URL check remains for them. It does **not** reach the client `jwks_uri` fetch or back-channel
    logout delivery: those targets are registrant-chosen and reachable from anonymous requests, so there is
    no switch. A network that must proxy those needs an SSRF-filtering egress gateway, not a bypass.
    `UseAuthagonal()` logs a warning at startup when it finds `HTTPS_PROXY`/`HTTP_PROXY`/`ALL_PROXY` set,
    because otherwise the symptom is "SSO stopped working" with nothing pointing at the cause.

  The BFF's two clients (`AuthagonalBff`, `AuthagonalBffProxy`) are **not** guarded and use the proxy as
  before. `BffUpstream.TargetBaseUrl` is host configuration whose own documented example is
  `https://api.internal.acme.com`, the token client talks to the authority that host configured, and
  `BffProxy` already refuses any composed target that left the configured upstream authority, so a caller
  cannot steer those requests and there is nothing for an address check to add. Email delivery (`Resend`)
  is likewise unguarded and unaffected: its target is a compile-time constant.

### Security: the rest of the diff-scoped pass (27 clusters, 0 refuted)

Every actionable finding the diff-scoped review produced is now closed. Each fix was verified non-vacuous by
reverting it and watching a specific test fail.

**Signature and assertion handling**

- The SAML redirect-binding verifier chose its own message, so a captured correctly-signed `SAMLRequest` with a
  forged `SAMLResponse` appended verified and was acted on. See Breaking.
- The SAML ACS matched `InResponseTo` against **any** outstanding request row and accepted responses carrying
  none. `/saml/{id}/login` now sets a browser-bound `saml_request` cookie (`SameSite=None`, because the
  HTTP-POST binding is a cross-site form POST that Lax withholds cookies from), compared **before** the row is
  consumed so a cross-browser POST cannot burn the victim's pending login.
- Expired IdP signing certificates validated assertions indefinitely: `NotBefore`/`NotAfter` were never
  consulted at load or at validation. Trust still comes from metadata pinning, not a chain; expiry is now
  honoured with the same 5-minute skew the assertion checks use, so a rollover still works and a frozen
  certificate set does not.
- `id_token_hint` at `/connect/endsession` accepted **any** JWT this server signed, including access tokens.
  One issuer, one ES256 key, no `typ` pin, and the client was read from `client_id`: an access-token claim.
  The hint is what skips the confirmation interstitial, and that interstitial is the CSRF boundary because the
  session cookie is `SameSite=Lax`. Now pinned to `typ: JWT`, rejecting payloads carrying `client_id` or
  `events`, with the client taken from a single `aud`.
- `private_key_jwt` assertions were replayable for 60 seconds past `exp`: the single-use ledger entry expired at
  the assertion's own `exp`, while the validator accepts it for `ClockSkew` beyond that. The ledger now covers
  the whole acceptance window.

**Consent and authority**

- `GET /consent/info` built the consent card entirely from the caller's own `client_id` and `scope`, and
  `POST /consent` treated the server's offer record as optional, so a crafted link rendered the IdP's own
  consent card for a real client with an attacker-chosen permission list, and recorded a five-year grant behind
  it. Both halves now require a live `consent_offer`, and granted scopes are intersected with the offered set.
- `prompt=consent` was validated as supported and then read at exactly one site, inside
  `if (client.RequireConsent)`: false for every admin-created and config-seeded client. Now honoured
  independently, satisfied once per request via a single-use marker (an unconditional re-prompt is an infinite
  redirect loop between authorize and consent, which is what a `RequireConsent` client already got).
  `Authagonal.Protocol`, which has no consent surface, answers `consent_required` instead of ignoring it.
- Agent re-consent replaced the stored floor instead of narrowing it, and the consent screen was never told
  what had already been granted, so it pre-ticked the whole ceiling and one click silently restored a
  deliberately narrowed grant. `/consent/agents/{id}/info` now returns the floor.
- `locations` used ordinal set intersection in the meet but prefix containment in enforcement, so narrowing a
  location to a sub-resource **annihilated** the grant instead of narrowing it: the ordinary way an agent asks
  for less than its ceiling. The meet uses the same containment relation and keeps the more specific side;
  genuine disjointness still drops the grant.
- Opaque (uninterpretable) constraints were silently skipped in the only branch a caller can reach, while being
  emitted into the token verbatim: restrictive to anyone reading it, unrestricted in fact. They deny now, as
  the docs already claimed.

**Credentials and secrets**

- `ISecretProvider` name sanitisation was not injective: characters folded to `-`, the input was truncated
  **before** sanitising, and hyphens were trimmed. With `UseUpstreamSubjectAsUserId` the user id is the raw
  upstream `sub`, so two federated users could share one stored TOTP seed and the later enrolment silently
  overwrote the earlier. `SecretNameSanitizer` appends a hash of the original whenever the rewrite loses
  information, and leaves an already-valid name untouched so existing secrets still resolve.
- The MFA enrolment token (the sole identity the enrolment endpoints accept, and one that yields a full
  session on completion) travelled in a URL. The federated path put it in a `Location` header and a real
  request line, and therefore in history, `Referer` and access logs. Now an `HttpOnly` cookie for the federated
  path and router state (with a sessionStorage reload fallback) for the password path;
  `GET /api/auth/mfa/status` reports `forced` so the page no longer infers it from the query string.
- Revoking a `RefreshTokenUsage.ReUse` client's refresh token killed none of its access tokens: the ReUse
  branch never recorded the jti it minted, and a ReUse token never rotates, so it is precisely the grant that
  accumulates them all.
- Signing-key rollover published nothing ahead: a `kid` first appeared in JWKS at the instant it started
  signing, while peers cached keys and both JWKS endpoints sent `max-age=3600`. The successor is now minted a
  day early and stored inactive-but-published, then promoted, which is what the cache headers already claimed.

**Storage, clustering and operations**

- `Cluster:Enabled=false` made the node a permanent **non**-leader: standalone mode passed
  `Timeout.InfiniteTimeSpan`, a *negative* TimeSpan, so the deadline landed in the past while the log announced
  permanent leadership. Every leader-gated job (signing-key generation, the expiry reaper, grant
  reconciliation) silently never ran.
- The leadership deadline was computed **after** the lease round trip, overshooting the backend's real expiry
  by the call's latency: the inverse of what the parameter documentation asserted, and worst exactly when the
  lease store stalls.
- `UseAzureStorageBus` / `UseAwsDynamoBus` / `UseSqlBus` are documented for nodes that must never hold
  leadership and left the always-granting in-process lease in place, so such a node became leader on its first
  tick. They install `NeverLeaseProvider` now, and `Cluster:RunLeaderElection` makes the same choice reachable
  from configuration.
- All three cluster event buses keyed rows on the **publisher's** clock, so one fast node pushed every
  consumer's cursor into the future and every event published by a correctly-clocked node for the next Δ sorted
  below it and reached nobody: silently. Future-dated rows are now delivered but do not advance the cursor,
  de-duplicated, and logged.
- `GrantReconciliationService` deleted every subject-bearing grant outside the live env. See Breaking.
- A compensating revert after a failed email claim was an unconditional full-row write of a stale snapshot: it
  undid concurrent writes (`IsActive`, `SecurityStamp`, `RolesJson`, the password hash, an active lockout) and,
  because Upsert inserts, **resurrected** accounts deleted mid-request. Now conditional on the ETag / version
  that call wrote, and update-only.
- `ProviderSeedService` rebuilt SAML connections from scratch on every boot, writing `SpCertificate`,
  `SignAuthnRequests`, `NameIdFormat`, `MetadataXml` and `IconUrl` back as null, destroying the SP keypair and
  reverting admin-set request signing. Both halves are read-merge-write now.
- The SQL keyset continuation token was `base64($"{pk} {sk}")` split on the first space, so a partition key
  containing one made `GET /api/v1/users` page forever. Length-prefixed now.
- The hosted Duende migration recorded `Completed` even when passes failed, and that marker permanently blocked
  the retry. `CompletedWithErrors` does not block, and the run logs at Error.
- A failed provisioning Confirm deprovisioned the user from **every** app they had ever been provisioned into,
  not just the ones that transaction confirmed, so adding an app and failing removed the user from the apps
  they already had.
- The provisioning admin API read and wrote a store the orchestrator never consulted, so apps created or edited
  through `/api/v1/provisioning/apps` never took effect. `StoreProvisioningAppProvider` is the default whenever
  a store is registered.

**Availability and quotas**

- The client-secret throttle was keyed on `client_id` alone and counted every request, correct secret or not,
  so thirty anonymous requests a minute naming a public identifier took a confidential client's entire token
  issuance offline. Keyed per (client, source) now; see the note in `ClientAuthentication` on why no
  client-wide cap replaces it.
- `/connect/deviceauthorization` and `/connect/par` had no source dimension either, so one caller could
  disable device login for a whole fleet. Both are per-source first, per-client as the aggregate ceiling.
- The PAR `request_uri` expired 90 seconds after the push while the record must survive the entire interactive
  login, so any real PAR flow broke and the error surfaced to the end user mid-login. The push→first-authorize
  hop keeps its 90 s; the record is extended once, to an absolute deadline, on first pickup.
- `/connect/par` stored every submitted field with no bound: Kestrel's 30 MB body and 1024 form values, all
  serialised into one row, from a client authenticating on a bare `client_id`. Now 32 KB / 64 fields / 8 KB per
  value, refused with 413.
- The BFF accumulated per-login correlation cookies without bound (cookie-bomb 431 against the SPA origin) and
  SCIM group PATCH paid unbounded quadratic cost before refusing it.

**Conformance and correctness**

- `ServiceProviderConfig` advertised cursor pagination provider-wide while `/Groups` implemented only index
  paging, so a client built against the advertisement could never read past the first page of groups. `/Groups`
  accepts `cursor` and returns `nextCursor`, and `index` is advertised truthfully.
- `Authagonal.Protocol`'s `/connect/userinfo` returned `sub` and nothing else. See Breaking.
- `PUT /api/v1/agents/{clientId}` reset an omitted `mode` to `delegated` (the field deciding which delegation
  machinery the agent may use) on an endpoint whose other four fields all preserve on omission.
- Nothing in this repository ever ran `dotnet test`. `build.yml` runs the suite on push, PR and
  `workflow_call`; all three publishing jobs gate on it (`publish-nuget` previously declared no `needs:` at
  all), and `ReleaseGateConventionTests` walks the `needs:` graph so the next publishing job cannot skip it.

### Fixed: test infrastructure that hid real defects

- `InMemorySamlProviderStore.Clone` was a hand-written field list four fields behind the model, so
  `ChallengeMfaAfterLogin`, `ProvisioningAttributeParams`, `AllowUninvitedJit` and the new unsolicited flag were
  dropped on every read: any test configuring one asserted against the default. It is a serialisation
  round-trip now.
- `AuthagonalTestFactory` registered no `IProvisioningAppStore`, which is why the admin surface needed a bespoke
  host and why the store-backed provisioning provider was never exercised.

### Security: four medium findings from the diff-scoped pass

- **The admin audit trail was a no-op in every default deployment, silently.** Every admin write calls
  `audit.LogAsync(...)` and a convention test keeps it that way, but `IAuditLogger` binds to `NullAuditLogger`
  by default, no implementation is bundled, and no provider package supplies one. So on a self-hosted install
  none of those rows exist: MFA reset and credential removal, minting a token as another user, set-password,
  deletion, identity linking, SCIM token creation, SSO connection changes, role and scope edits. The comments at
  those call sites assert the opposite as accomplished fact. A startup warning now says so at boot rather than
  leaving it to be discovered during an incident. A warning and not a refusal to start: running without an audit
  sink is legitimate for an evaluation or single-operator deployment.

- **`PATCH /scim/v2/Groups` paid an unbounded quadratic cost before refusing it.** The membership cap was
  enforced on the *result*, so the work was already done. `AddGroupMembers` does Contains-then-Add against a
  `List` per element and `RemoveGroupMembers` does a linear `Remove`, both quadratic in the ids the caller
  supplies, and nothing bounded the operation count either. One authenticated request could pin a core and the
  refusal at the end cost the caller nothing. Both the operation count and the supplied member count are now
  checked first.

- **Correlation cookies accumulated without limit (cookie-bomb DoS against the SPA origin).** `/bff/login` is an
  unauthenticated GET that appends a cookie with a fresh per-login name, and the callback deletes only the one
  whose state it presented. The rest lived out their 15-minute expiry at ~400 bytes each; Kestrel's 32 KB header
  limit means on the order of 80 outstanding cookies make every subsequent request to the origin fail with 431:
  self-inflicted by hitting a public endpoint repeatedly, and not clearable without manually deleting cookies.
  Capped at 8 in flight, oldest evicted first, which still leaves room for the concurrent logins these
  per-login cookies exist for.

- **`POST /api/auth/confirm-email` was an unthrottled account-existence oracle (partially closed).** The token is
  `base64(stamp || email || exp)` with no MAC, so the address is attacker-chosen and the stamp can be garbage,
  and the handler branched three ways on real account state, two of them differing only in wording. Those two are
  now byte-identical, and the endpoint is throttled per source.

  **Not fully closed, deliberately.** The third outcome ("this address exists and is already confirmed") still
  answers 200, because that is the double-click / back-button / second-device case and the useful answer; an
  earlier round closed the same oracle on the GET page and left this one. It cannot be fixed by rewording, since
  the 200 *is* the information. The root enabler is the missing MAC: sign the token and only a recipient of the
  email can pose the question at all, after which answering honestly is safe. That is a token-format migration
  with in-flight links to carry, so it is not bundled here.

### Security: MFA after a federated login threw away every federation binding

- **Enabling MFA on a federated tenant quietly disabled single logout for its enrolled users (high).**
  When a federated user has MFA enrolled, `FederatedMfaFlow.MaybeChallengeAsync` returns a redirect, so the
  SAML/OIDC callback returns **before** it builds its sign-in principal. Every federation binding was added only
  on the fall-through path below that point: `saml_connection`, `saml_name_id`, `saml_name_id_format`,
  `saml_session_index`, `session_max_exp` (from SAML `SessionNotOnOrAfter` or the OIDC session claim), the
  IdP-bounded cookie `ExpiresUtc`, the upstream refresh token with its `IUpstreamRefreshTokenStore` seeding, and
  the `federated:*` claim passthrough.

  The session was then established instead by `/api/auth/mfa/verify`, which signs in through
  `CookieSignInHelper.SignInAsync`: a helper that mints only `sub`, `email`, `name`, `security_stamp`, a
  **fresh** `sid`, `auth_time`, `org_id` and `mfa_authenticated`. So for exactly the federated users who had a
  second factor:

  - **Single logout stopped working.** SLO matches a session by `saml_name_id`, which was gone, so an
    IdP-initiated logout could not find the session to end. Turning on MFA turned off SLO.
  - **The IdP's session bound was discarded**, so the local session outlived the authentication behind it:
    the opposite of what federating to an IdP means.
  - **The upstream refresh token was stranded**, seeded under the callback's `sid` while the cookie carried a new
    one, so nothing would ever look it up again.
  - **`federated:*` claims vanished** from every token issued to those users.

  Both callbacks now settle the `sid` and assemble the federation claims **above** the MFA decision, and park
  them against the challenge as a short-lived `PendingFederatedSession`; `/api/auth/mfa/verify` consumes that and
  signs in with the claims merged, the parked `sid` reused and the IdP's cookie bound applied. Parked state is
  bound to its subject, single-use, and expires with the challenge; the merge is additive only for claim types
  the helper does not mint itself, so parked state cannot displace `sub` or `mfa_authenticated`.

  Stored as a grant rather than as new columns on `MfaChallenge`: that model is mapped by four storage providers
  and the Azure one env-prefixes its `ChallengeId`, which is a lot of surface for state wanted for two minutes.
  A password login parks nothing and that path is unchanged.

  Nothing in the suite exercised the federated-MFA path, which is why this shipped.

### Security: the two sign-out paths disagreed about what "logged out" means

- **`POST /api/auth/logout` notified no relying party and revoked no grant (high).** Its entire body was an
  upstream-session cleanup and a cookie `SignOutAsync`. It built no Logout Token, rendered no front-channel URI,
  and never called `RemoveBySubjectAsync(subjectId, PersistedGrantTypes.SessionBound, …)`.
  `/connect/endsession` did all three.

  This is the path that matters most, because it is the one the OP's own login app's Sign out button invokes,
  so for most users, signing out left every relying party believing they were still present, and left the
  refresh tokens, authorization codes, device codes and pushed-authorization requests minted for that session
  in the store and usable. Meanwhile discovery advertises `backchannel_logout_supported`,
  `frontchannel_logout_supported` and both `*_session_supported` flags unconditionally, and
  `docs/configuration.md` promises "a signed logout token (JWT) to each client's registered URI", describing
  the path that did it and not the one users take.

  The collect-notify-revoke block is now `SessionTermination`, called by both. Extracted rather than duplicated
  for the reason this review keeps rediscovering: a rule implemented twice is a rule about to be fixed once.
  Every hardening already in that block now applies to both paths by construction: the outbound-URL check on
  both URI kinds (loopback permitted for the browser-side iframe fetch, refused for the server-side POST), the
  two-minute token lifetime, the explicit `TokenType` so a logout token cannot be presented as a subject token,
  and session-bound-only revocation so signing out does not silently discard the user's stored consents.

  `POST /api/auth/logout` now returns `frontchannel_logout_uris` for the caller to load, because a front-channel
  logout is by definition performed by the user's browser and a JSON endpoint has no page to render them into.

### Security: an agent could switch off its own approval gate

- **A client-supplied `action_policies` entry counted as an administrator's decision (high).**
  `AuthoritySet.MergeSameType` records a policy for an action when the meet is not `Auto` **or** when either
  operand carried an explicit entry: deliberately, because `ApplyHighRiskDefaultsAsync` reads *absence* as
  "apply the profile default", so an administrator who marks a high-risk action `auto` must not have that
  decision erased.

  But in a delegated exchange the operands include the client's own `authorization_details` request, and nothing
  filtered `action_policies` out of it: `AuthorityJson.TryParse` treats the member as first-class, which is
  exactly why `FindUngrantedConstraint` (the guard that stops a client contributing members the ceiling never
  defined) never inspected it. So an agent put `"action_policies": {"transfer": "auto"}` in its own request,
  that was recorded as an explicit decision, and the high-risk default skipped the action: the human-approval
  gate on the riskiest actions, switched off by the party it exists to gate.

  `Intersect` now takes policy provenance. A non-authoritative operand (the request, or a subject token's own
  claim) may still **raise** a policy (`Auto` → `Ask` → `Deny`), because that only narrows; it cannot create
  the explicit-entry marker that suppresses the default.

### Security: four more highs: an MFA bypass, an unauthenticated logout endpoint, a spendable challenge, a resettable throttle

- **`/_internal/backchannel-logout` treated loopback as a credential (high).** With `Cluster:Secret` unset (the
  shipped default), the guard authorised on a loopback source address, and loopback is exactly what this
  project's own **mandatory** deployment shape produces: the installation and configuration docs require a
  TLS-terminating reverse proxy in front of Authagonal, and a proxy on the same host (`proxy_pass
  http://127.0.0.1:8080`, IIS/ANCM, `network_mode: host`) connects to Kestrel *from* 127.0.0.1. The raw-peer
  capture faithfully records that real peer, so the guard saw 127.0.0.1 for every request the proxy forwarded,
  internet-originated ones included. The route is anonymous, antiforgery-disabled, and revokes every grant for
  an arbitrary subject, so unauthenticated mass session revocation for any user, plus a probe for whether a
  subject had sessions at all. The earlier fix stopped trusting forwarded headers and stopped accepting RFC1918
  on the reasoning that "a source address is not a credential", then kept one source address as a credential.

  It now fails closed: no `Cluster:Secret` means 404 for everyone, with `Cluster:AllowLoopbackWithoutSecret` as
  an explicit development opt-in and a startup diagnostic naming whichever state applies. Nothing in the product
  calls these endpoints, so the closed default breaks no shipped flow: pod-to-pod callers are on different
  addresses and already needed the secret.

- **`MfaPolicy.Required` was never enforced at `/connect/authorize` (high).** It was evaluated in exactly two
  places, the password-login handler and the federated MFA flow, and both derived the client, and therefore
  the policy, from the `returnUrl` **query parameter**. Absent or naming another client, the policy fell back
  to Disabled and a full session cookie was signed with no second factor. The authorize endpoint had a step-up
  guard, but it keyed only on `MfaEnabled: true` and never read `client.MfaPolicy`. So the enrolled case was
  covered regardless of `returnUrl`, and the enrolment-forcing case (the documented "force enrollment for
  users without MFA") rested entirely on an attacker-controllable value: an unenrolled user reached a Required
  client with a password-only session by arriving without the parameter. Now enforced at the authorize endpoint,
  where the client comes from the validated request rather than a query string, with `interaction_required`
  under `prompt=none`.

- **An MFA challenge could be spent six times over (high).** `TableMfaStore.ConsumeChallengeAsync` read the
  entity then issued an unconditional delete, and the Azure SDK documents that overload as "should not fail
  because the entity does not exist", so every concurrent caller that got past its own read also got a
  successful delete and the challenge back. Eight concurrent consumes returned **six** non-null. That is the
  anti-replay guard on the second factor. SQL and DynamoDB were already atomic.

  Worth recording precisely, because the obvious fix is wrong: a *conditional* delete does not close it either.
  Azurite answers a conditional delete of an already-deleted row with success, so the delete's status cannot be
  the arbiter, while a stale-ETag delete against a row that still exists **is** refused with 412, so the
  precondition itself works. The claim is now a compare-and-set `UpdateEntityAsync` marking the challenge
  consumed, which every loser fails with 412 because the row is still there to compare against; the delete
  follows as best-effort cleanup. Eight concurrent consumes now return one.

- **Every security throttle on a node could be reset remotely (high).** `InProcessRateLimiter` is one
  process-wide dictionary with a hard entry cap, and at the cap it evicted the oldest tenth **ordered by window
  Start**, while eviction hands the evicted key a fresh budget. Window lengths differ by call site, so a
  one-hour password-reset-per-IP window that began five minutes ago sorted older than a one-minute SAML-ACS
  window created a second ago, with 55 minutes still to run: a flood of short-lived keys evicted the long
  security windows and kept itself. The flood was reachable unauthenticated, because `POST
  /saml/{connectionId}/acs` built its limiter key from the raw route segment *before* looking the connection up.
  Eviction now prefers windows closest to lapsing naturally, so an actively-held limit is the last thing
  dropped, and the ACS handler resolves the connection first, bounding the key space to connections that exist.

### Security: two more places a write reverted someone else's decision

- **`PUT /api/v1/clients/{id}` reset every omitted field to the model default (high).** The handler bound a
  whole `OAuthClient` and wrote it, so any JSON property the body left out arrived at its declared default and
  was persisted: `Enabled` back to **true**, `MfaPolicy` to Disabled, `RequireConsent` and
  `RequirePushedAuthorizationRequests` to false, `JwksJson`/`JwksUri` to null (killing private_key_jwt), and
  every URI, scope and origin list to empty. Exactly two fields were special-cased (`ClientSecretHashes` and
  `AudiencesDeclared`, the latter with a comment explaining this very hazard) and about forty were not.

  No attacker required: an operator disables a compromised client to cut it off, and the next rename, logo-URL
  change, admin-console save that posts only the fields it renders, or scripted bulk update turns it back on and
  removes the MFA requirement from its users. Nothing in the response or the audit row said anything had changed.

  Absent and explicitly-default are indistinguishable once JSON is bound to a non-nullable record, so the merge
  happens at the node level, before binding, which also means no per-property list to fall out of date, that
  being the failure mode it replaces. PUT is now a merge rather than a replace, the same choice
  `ClientSeedService` makes and for the same reason. The format validators are each gated on their own input
  having been supplied, so a client whose STORED hash or redirect URI predates the validator that now rejects it
  is still editable: otherwise the fix would have made those clients unmaintainable, with an error naming a
  field the operator never sent.

- **The Azure store left the security stamp in cleartext (high).** `TableUserStore` encrypts a hard-coded
  column list, and `SecurityStamp`, `PendingPasswordHash` and `RolesJson` were not on it. The SQL and AWS
  providers encrypt the whole serialized document, so the shared provider-parity tests could never have caught
  it, and the existing PII coverage asserted only the Tier-1 fields.

  The stamp is not ordinary PII. The email-confirmation / passwordless-claim token is
  `base64("{stamp}||{email}||{exp}[||pc=…]")` and carries **no MAC**: the confirm-email handler's own comment
  says the stamp is the only thing authorising the state change. So the adversary `IFieldCipher` exists to stop
  (read access to the store, no Vault key: a leaked read-only role, a copied backup, a snapshot, a support
  export) could mint one: set `EmailConfirmed` on any account without ever holding the mailbox (the gate JIT
  federation and `email_verified` rely on) and complete a staged self-service claim on a passwordless
  SSO/SCIM-provisioned account. `RolesJson` is authorization state, useful for choosing whom to target.

  `ExternalId`, `OrganizationId` and `Locale` stay in cleartext deliberately: the first two are query and index
  keys, which would need blind indexes as `Email` has, and the third is a language tag. Legacy plaintext rows
  keep reading and are re-written encrypted on their owner's next profile write.

### Security: a deleted account's identity and credentials did not die with it

- **A deleted account's second factors authenticated the next account at that id (high).**
  `IMfaStore.DeleteAllCredentialsAsync` had exactly one caller in the whole product: the admin MFA-reset
  endpoint. Neither `DELETE /api/v1/profile/{userId}` nor SCIM `DELETE /scim/v2/Users/{id}` touched the MFA
  store, so a deleted account's TOTP secret, recovery-code hashes, WebAuthn public keys and WebAuthn
  credential-id index rows all survived, keyed on the user id.

  The id comes back two ways: the admin create endpoint accepts a caller-supplied `UserId`, and the SCIM create
  path reclaimed a tombstoned row. The reclaim asserted in a comment that "nothing the deleted account held
  survives": false for the second factor, and `POST /api/auth/mfa/passwordless/complete` never consults
  `MfaEnabled`: it resolves the account from the credential. So an attacker who had enrolled a passkey kept a
  way in across the exact remedy an incident responder reaches for (delete the account, re-create it) with no
  password, no email and no session. `AccountArtefactPurge` now removes credentials and group memberships on
  every delete path, and again on reclaim for rows tombstoned by an earlier version.

- **SCIM group membership survived the delete too (high, no attacker required).** `DeleteUserAsync` never
  removed the departing user from any group, and `RetainOwnedMembersAsync` deliberately *keeps* tombstoned
  members because they still carry the owning client id. An offboarded address re-issued months later to a
  different person therefore inherited every group the departed employee still occupied, including role-mapped
  ones, so the new user silently received roles no administrator granted, with no record of the assignment.

- **A re-provisioned address inherited the departed user's OIDC `sub` (high).** The reclaim kept the tombstoned
  row's `id`, which RFC 7643 §3.1 requires to be "a stable, non-reassignable identifier" and which this server
  uses as the subject. At every relying party the new person *was* the old one (their documents, their
  permissions, their audit identity) with nothing in the IdP recording that the human had changed. A reclaim
  now deletes the tombstone (which releases the email-index entry it owned) and creates a fresh resource with a
  new id. Nothing asserted the reuse, which is why it survived: the existing re-creation test checked only that
  the create succeeded.

- **One wrong password permanently destroyed a DynamoDB account's password hash (high).** `ReadUserAsync`
  treated the presence of the single `failedCount` marker as proof that the entire promoted login-state group
  was authoritative, including `pwd`, and both login stamps CREATE `failedCount` on a row that lacks it while
  writing no `pwd`: the failed-login stamp materialises the group deliberately, and the success stamp carries
  `pwd` only on a rehash. So one login attempt published `PasswordHash = null`, and the login path forces a
  failed verify whenever the stored hash is empty. The account could never log in again, and forgot-password
  issues no reset for an account with no local password, so self-service recovery was closed as well:
  unauthenticated, one request per victim, permanent. The user's own *correct* password was equally sufficient
  to trigger it.

  Rows arrive without the promoted group from a restore, which writes raw rows, so this lands precisely when an
  operator can least absorb it. `SqlUserStore` refuses the partial stamp with a comment naming this exact
  failure mode; the Dynamo store never learned it. The overlay now consults each attribute individually, which
  also **repairs** rows already damaged rather than only preventing new damage, and the failed-login stamp
  completes the group instead of half-writing it.

### Breaking: `IClientStore` gains `TryUpgradeSecretHashAsync`

Not source-breaking: the default returns `false`, so an external implementer keeps compiling and simply leaves
legacy client-secret hashes on their legacy format (which `LegacySecretHashWarning` already reports).

It rewrites ONE entry of `ClientSecretHashes` to a stronger format, and only while the stored entry is still the
one that was verified and nothing else about the record has changed. The upgrade previously re-read the client,
mutated the hash list, and wrote the WHOLE record back with an unconditional upsert, comparing only the entry at
`index` as it stood at the re-read, so any administrative write landing between that read and the write was
reverted wholesale: the hash list (undoing a secret rotation, so a rotated-out secret kept working), `Enabled`
(re-enabling a client an admin had just disabled), scopes, redirect URIs. The losing write was always the
administrator's, and the attacker did not need to observe the rotation: the throttle permits 30 authentications
a minute per client, which is enough to hold the window open.

Implement it with your backend's conditional primitive and return `false` on a lost race rather than retrying:
authentication has already succeeded, so a skipped upgrade costs nothing but a repeat attempt next call. Azure
Table implements it with ETag CAS over the whole row. The SQL and DynamoDB client stores do **not**: their rows
carry no version attribute, so they stay on the default and leave legacy hashes in place. That is strictly safer
than the unconditional write they did before, but it is not parity.

### Security: the client-secret verification path

- **A correct credential answered HTTP 500 on any tenant-scoped host (high).**
  `PasswordHasherClientSecretVerifier` is registered `TryAddSingleton`, so the provider it holds is the ROOT
  provider, and `GetService<IClientStore>()` against the root throws for a store registered `AddScoped`, which
  is how every multi-tenant host registers it. The resolution sat *outside* the `try`, so the exception escaped
  `VerifyAsync` after the presented secret had already verified: correct `client_credentials` answered 500
  instead of a token, on `/connect/token`, `/par`, `/introspect`, `/revocation` and `/deviceauthorization`. It
  was permanent (the upgrade could never complete, so every retry repeated it) and triggered by the legitimate
  credential rather than by an attacker. This is the defect `LegacySecretHashWarning` had (it stopped
  tenant-scoped hosts from starting until it resolved inside a scope) reintroduced one file over. Nothing in
  the suite registered the store as scoped, which is why it shipped; now something does.

- **An unbounded bcrypt cost factor was an anonymous, uncancellable CPU burn (high).** Every other
  imported-cost lever was bounded and bcrypt had none: recognition was a four-character prefix test, so
  `$2a$31$…` passed the admin API's hash validator and reached `BCrypt.Verify`. Cost is a base-2 exponent and
  the library accepts up to 31: 2^31 key expansions, pinning one thread-pool thread per request for days. Any
  unauthenticated caller who knows the `client_id` triggers it; a few dozen requests take the provider down for
  every tenant. Bounded at cost 15 now, checked at the write *and* at verification, so a hash stored before the
  bound existed fails closed instead of burning the CPU.

- **A malformed bcrypt hash was a permanent 500 for that principal (medium).** Both verifiers caught only
  `SaltParseException`, and against the pinned library `$2a$1` and `$2b$` throw `IndexOutOfRangeException`,
  `$2a$xy$…` throws `FormatException`, and `$2a$11$short` throws `ArgumentOutOfRangeException`. None was caught,
  so every authentication for that client, including its own legitimate one, returned 500 forever, with a
  stack trace to an anonymous caller wherever developer exception pages are on. The validator's own doc comment
  described fixing exactly this for the empty-string case while the bcrypt-shaped variants passed. Now
  structurally validated, and the catch is broad because a stored hash that cannot be parsed must never fault a
  request.

  `BcryptHashFormat` in Core is the single rule, shared by the Protocol package's `BCryptClientSecretVerifier`
  and the Server host's `PasswordHasher`. They had the identical defect and could not see each other, which is
  how a fix to one would have left the other.

- **The number of secret hashes was unbounded (medium).** The format of each entry was validated and the count
  was not, while the verifier derives every entry on each failed authentication with no early exit. Work per
  request is `count × per-hash cost` with `count` caller-chosen: 1,000 entries at the permitted 1,000,000
  PBKDF2 iterations is minutes of thread-pinning CPU per anonymous token request, 30 of which are allowed per
  minute per client. Capped at 8: well past what rotation needs.

- **`Auth:Pbkdf2Iterations` above 1,000,000 silently wrote unverifiable hashes (high).** The write path was
  uncapped and the verify path capped, at different values: `VerifyPbkdf2V2` refuses a recorded count above
  1,000,000, correctly, since that value drives an uncancellable derivation reachable from an anonymous
  request, but the bound applied to this server's own fresh hashes too. Only a floor was validated at startup,
  so `Auth__Pbkdf2Iterations=2000000` (or a fat-fingered `6000000` for the documented 600,000) came up healthy
  and then wrote hashes it rejects on read: those users could never log in and each attempt incremented the
  lockout counter, and every DCR-issued and seeded client secret became permanently `invalid_client`. Fixing
  the configuration afterwards does not repair it: the cost lives in each stored blob. A validated ceiling now
  makes it a refusal to start, naming the value.

### Security: the retention path: what a rollup may read, what it must sign, what a scoped restore may delete

Three defects with one shape: a check that existed on one path and not on its sibling.

- **A scoped restore executed other envs' deletes (high).** `RestoreService` learned to scope the data apply
  to `CleanEnvPrefix`; `ApplyTombstonesAsync` was left unscoped. `BackupTombstonesAsync` filters the change log
  on `Timestamp` alone (`BackupOptions` has no env filter) so on a shared sandbox table set the
  `_tombstones` file holds every env's deletes, with the `{env}|` prefix intact in the `OrigPK` column it
  writes as `PartitionKey`. An operator restoring `sandbox-1` by the documented procedure therefore deleted
  rows from `sandbox-2..N`, and unlike `MergeService.IsDeleted` this path has no recreate or timestamp guard,
  so rows a sibling created *after* the backup went too: unrecoverable, because they are not in the archive
  being restored. Deleting a revocation record also resurrects a revoked token. Now scoped, with the declined
  deletes reported as `RestoreResult.TombstonesSkippedOtherEnv` rather than silently executed.

- **The rollup wrote an unsigned manifest (high).** `MergeToTargetAsync` had no manifest key and never called
  `ManifestAuthentication.Sign`, so the retained copy was the one that could not be authenticated, while
  `RollupAndCleanAsync` deletes the signed full and incrementals. The operator's only route back was
  `AllowUnauthenticatedManifest`, which downgrades the archive to hashes sitting in a plain JSON file beside
  the data on the same target: exactly the circularity `ManifestMac` exists to remove. Every rollup test in the
  suite passed `AllowUnauthenticatedManifest = true`, which is what made the gap invisible.

- **The rollup verified nothing about what it read (high).** It consulted `FileHashes` for no input and hashed
  its output fresh, so the new manifest vouched for whatever the merge happened to find. Archives are plaintext
  JSONL by default: an attacker with write access edits `Users.jsonl` in yesterday's full, leaves the manifest
  alone, and the next scheduled rollup writes the tampered bytes into a new snapshot with correct hashes over
  them, then deletes the original. Verification is now unconditional wherever the input's own manifest records
  a hash, and needs no key, so the cloud host (which signs `_manifest.sig` with Vault Transit and recomputes
  the hashes from whatever is on the target before signing **those**) is covered with no caller change. A file
  the manifest lists but the store no longer holds is an error rather than an empty read. `VerifiedRead` is now
  shared by both readers, because a check only one of them performs is the defect this class keeps producing.

- **Three tables were missing from the backup set (high).** `BackupDefaults.Tables` describes itself as "all
  Authagonal data tables" and omitted `AgentProfiles`, `UserRoles` and `UpstreamRefreshTokens`: the last
  already named in `SecretBearingTables` as though it were in the archive, which is how the omission hid.
  None of the absences was fail-safe. `AgentProfiles` holds the agent's authority ceiling, mode, delegation
  depth and high-risk default, and every gate that enforces them lives inside `if (agentProfile is not null)`;
  so after any rebuild-from-backup the agent client authenticated with its restored secret and its exchange
  took the unprofiled path: no consent requirement, no ceiling intersection, no approval parking, no depth
  budget, no `act` chain for audit to see. Closed as a class: a convention test compares the set against the
  tables the provider actually creates, and every exclusion is named with its reason.

### Security: federated account squatting, closed at the step that actually mattered

- **Adoption inherited the squatter's login binding (high).** Both hosts gated JIT and adoption on whether the
  connection owns the email's domain. That is a real check and it never fires during the attack:

  1. The attacker configures a connection they operate, `AllowedDomains` left empty so nothing restricts the
     address it may assert, JIT on.
  2. They federate once asserting `ceo@acme.com` with `email_verified: true`: a claim chosen by whoever runs
     the upstream, which here is them. The unverified-email gate passes. The domain-routing gate passes too,
     because Acme has not onboarded and the domain has no row. An account is minted bearing that address with
     `EmailConfirmed = true` and the attacker's `(provider, subject)` binding attached.
  3. Acme onboards. Their connection genuinely *is* the authority for `acme.com`, so on the real user's first
     login every gate agrees and the account is adopted, carrying the squatter's binding with it. The
     attacker signs in through their own connection and is the CEO.

  The unasked question was never "does this connection own the domain" but "who else can already sign in to
  this account". `FederationAdoptionPolicy` asks it, for both hosts: a connection that is the established
  authority for the domain (routing table, or an administrator's `AllowedDomains`) **evicts** foreign
  connection bindings instead of inheriting them; a connection that is not the authority is refused rather
  than allowed to evict a rival's binding.

  Eviction rather than refusal, deliberately: refusing would hand an attacker a permanent denial of service
  over any address they squatted first. Social logins (`google`, `github`, …) are never evicted: they are not
  connection-scoped, nobody can make Google assert an address they do not control, and removing a user's own
  social login because their employer later onboarded SSO would be a self-inflicted lockout.

  Comments on both hosts asserted this was already closed. They have been corrected, since a comment claiming
  a gate closes an attack it cannot see is how this survived two rounds of review.

### Security: an authority that permitted nothing minted a token that permitted everything

- **`authorization_details: []` evaluated as UNRESTRICTED at every resource server (critical).** Five links,
  each defensible alone:

  1. `ConstraintValue.Meet` collapses two disjoint string sets to an empty `StringSet`, and *any* kind
     mismatch to `Nothing`.
  2. `AuthoritySet.MergeSameType` stored that met value and left `Actions` populated, so `Intersect` kept the
     grant. It already dropped a grant with disjoint `locations`; the constraint case was missed.
  3. Every emptiness guard on the mint path counted `Grants`, which still held that grant, and
     `PolicyFor` reported its actions grantable, because it does not consult constraints at all.
  4. `AuthorityJson.ToNode` then dropped the grant, correctly: emitting a positive grant carrying a
     non-standard denial marker reads as *permitted* to any spec-conforming resource server. Dropping the last
     grant leaves `[]`, and `!string.IsNullOrEmpty("[]")` is true, so the claim was written.
  5. A JWT-to-ClaimsPrincipal conversion flattens an array claim into one claim per element, so an empty array
     yields **zero** claims, and `AuthorityEvaluator.FromPrincipal` reads zero claims as `Unrestricted`,
     deliberately, so that coarse scope-based tokens keep working.

  So the narrowest possible grant produced the broadest possible token. Link 5 is not a bug and has not
  changed; it is why `[]` must never be minted, and why omitting the claim instead would be no safer.

  Reachable with one request: an agent naming `"max_amount": "unlimited"` against a ceiling that caps it
  numerically was enough. The sharpest path needs no attacker input at all: in unattended
  `client_credentials` mode `ask` degrades to deny, so an agent whose ceiling is *entirely* approval-gated
  (the most careful configuration an admin can write) had every grant dropped and received an unrestricted
  token from its own valid credentials. That path had no emptiness guard of any kind.

  Fixed in three layers, each independently sufficient for the paths it covers: a constraint that meets to
  nothing now drops the grant in `Intersect` exactly as disjoint locations do (restoring the never-widen
  invariant for in-process consumers too); both mint paths ask `AuthorityJson.SerializesToNothing` (the
  question put to the **wire form**, since serialization is where the authority is lost) and refuse with
  `invalid_authorization_details` / `unauthorized_client`; and the single mint choke point throws rather than
  sign an empty array, for the next caller that forgets.

### Fixed: the admin API was unreachable, and admin-secret rotation was a silent no-op

- **Configuration may seed the administrative scope again.** Reserving `authagonal-admin` against *every*
  write path (including the two config seeders) locked deployments out of their own admin API.
  `docs/admin-api.md` ("Bootstrapping the first admin token") documents a config-seeded
  `client_credentials` client carrying that scope as the only way to mint an admin token, and the
  `IdentityAdmin` policy admits nothing else; with the seeders refusing that descriptor, a fresh install
  could never reach `/api/v1/*` at all.

  The second consequence was worse than the first, because it looked like success. The seeders log at
  `Error` and **skip** the descriptor, so an operator rotating a suspected-compromised admin secret ("a
  config change + restart", per that same page) wrote no new hash, and the credential they believed they
  had revoked went on authenticating indefinitely. Every signal they could check agreed the rotation had
  worked, including the admin API still answering, because it was still answering to the old secret.

  The reservation is real and unchanged on every path a *caller* can reach: the admin API, dynamic client
  registration and `POST /api/v1/token` all still answer `403 forbidden_scope`. Configuration is the trust
  root rather than a caller: whoever writes the `Clients:` section can already set `AdminApi:Scope`,
  replace the signing keys or repoint the store, so refusing it there bought nothing. A scope entry
  containing whitespace is still refused everywhere, on its own merit: one stored entry that becomes two
  scopes on the wire means the client does not say what it appears to say.

  Two tests asserted the lockout as intended behaviour, which is why it shipped, and the only coverage of
  the admin surface writes its client straight into `IClientStore`, bypassing the seeder, so the documented
  bootstrap was never exercised end to end. It is now, through a real host.

### Security: audit remainder

An independent audit of the info-severity fixes found ten of twenty-eight only partially closed. Two
(`azp` multi-audience, the login timing oracle) were closed immediately; these are the rest, plus one
adjacent defect the audit found while checking a finding it had already passed.

- **SAML Single Logout was a forced-logout gadget.** The NameID binding only compared when a NameID was
  present, so a `LogoutRequest` carrying none skipped the comparison entirely and signed the browser out.
  Unsigned requests are accepted when the session belongs to the connection, `/saml/{id}/slo` is an
  anonymous GET, and every request carries a fresh ID so the replay cache never fires, which made
  `<img src="…/slo?SAMLRequest=…">` on any page a repeatable logout of every visitor on that connection.
  An absent or encrypted identifier is now a refusal (Core §3.7.1 makes it mandatory), the subject
  comparison is unconditional, and a session the connection did not establish (including any local
  password session, which has no `saml_name_id`) is no longer that IdP's to end. `NotOnOrAfter` is now
  honoured when the IdP states one, and SP-initiated logout state no longer shares a key namespace with
  pending AuthnRequest IDs.

- **Published SAML metadata contradicted the login path.** `AuthnRequestsSigned` was computed from
  `SignAuthnRequests` alone, while the login path signs when there is an SP key AND (the connection forces
  it OR the IdP's own metadata declares `WantAuthnRequestsSigned`). A connection with `SignAuthnRequests`
  unset, talking to an IdP that wants signed requests, signed every AuthnRequest while publishing
  `AuthnRequestsSigned="false"`, to the administrator configuring against that document. Both logout legs
  also silently sent unsigned when the SP private key would not load; they now refuse, as the login path
  already did.

- **`bff-lib` pinned no signature algorithms.** The .NET BFF pinned its inbound `id_token` and logout-token
  algorithms; the TypeScript package did not, on either call. jose refuses to resolve a key for `HS*` or
  `none`, so this was a guarantee borrowed from a dependency rather than held by this code: the same
  reasoning the .NET pin was added under. Both now pin the identical asymmetric set. The .NET logout
  consumer also now sets `RequireSignedTokens` and `ValidateIssuerSigningKey` explicitly, which the
  callback set and it inherited weaker defaults for.

- **The provisioning-app quota re-count was eventually consistent on DynamoDB.** The cap is enforced by
  counting after the write; `DynamoProvisioningAppStore.GetAllAsync` omitted `consistentRead`, so two
  concurrent creates could each write and each count against a replica that had seen neither, keeping both
  rows and exceeding a paid boundary exactly as before the fix. Now strongly consistent, matching every
  other correctness-critical read in that provider. The compensating delete is audit-logged.

- **`RestoreMode.Clean` scoped the wipe but not the import.** `CleanEnvPrefix` bounded which rows were
  deleted and then applied the data file wholesale, and `BackupOptions` has no env filter, so a backup
  from a shared sandbox table set contains every env's rows and restoring one env wrote all its siblings
  back in. The apply is now scoped to the same prefix and reports what it skipped. Clean with no prefix
  refuses rather than printing a warning to `Console.Error` that no host process surfaces;
  `AllowCleanAllEnvs` is the explicit opt-out for a genuinely single-env table set.

- **The repeated-parameter check never saw the query string on the PAR leg.** Once a `request_uri` is
  present the parameter source becomes the pushed payload, so `?request_uri=A&request_uri=B` resolved
  first-wins, unrefused and unlogged, while the proxy, WAF or log pipeline in front of the server parsed
  the same query its own way. The query is now scanned on both legs, in both hosts.

- **The security stamp was compared with an ordinal compare on a third path.**
  `GET /api/auth/confirm-email` is anonymous and unthrottled, and the stamp is the whole of the
  authorisation on a token that carries no MAC. Two sites were fixed when this was first reported; this one
  post-dated that sweep. A convention test now covers the class rather than the instance, since no
  behavioural test can distinguish a constant-time compare from a short-circuiting one.

- **The Server host's userinfo never required the `openid` scope**: the defect its Protocol-host twin was
  fixed for. The comment above the validation parameters asserted the requirement; nothing enforced it, so
  a pure-OAuth access token read the endpoint and got `sub` back. Per-claim scope gates kept the residue to
  subject disclosure rather than PII.

### Security

- **Every outbound SSRF guard was a text check, and a hostname is not text the attacker has to be honest
  about.** `logout.attacker.test` passes every literal-address and internal-suffix rule and then answers
  with `169.254.169.254`. The guards ran where a URL was accepted (an admin write, a dynamic client
  registration) and the name was resolved later, by something else, on behalf of whoever owns it.

  Resolving at the write would not have fixed it, in two directions at once: an attacker can answer
  truthfully at registration and differently at delivery, and pinning what was resolved then goes stale for
  entirely ordinary reasons (failover, autoscaling, a CDN, a reclaimed address), at which point this server
  would be POSTing logout tokens carrying `sub` and `sid` to whoever inherited the address.

  So the check now runs at the socket, per connection: resolve, refuse **every** returned address that is
  internal (not merely the first, because a name answering with one public and one private address is the
  rebinding attack compressed into a single response) and then connect to an address that was actually
  checked rather than handing the name back to the socket, which would reopen the window between the two
  lookups. Because a redirect is a new connection, it re-runs on every hop for free.

  The URL checks stay. One refuses a bad URL early, where the error is attributable to whoever typed it; the
  other refuses a bad address late, where no lie about DNS can help. Which clients carry the socket check,
  and what a proxy does to it, is a per-client decision documented in the Breaking section above and pinned
  by tests: it belongs on a target a *registrant* chose and needs an operator escape hatch on a target the
  *operator* chose.

- **The origin guard covered four routes, not the whole interactive surface, and this file said otherwise.**
  The device-grant entry above originally asserted the device endpoints were the only interactive POSTs
  missing `InteractiveOriginGuard`. A diff-scoped review pass found that was false. Also unguarded, and all
  cookie-authenticated with antiforgery disabled: **`POST /consent`** (the primary OAuth consent grant, which
  writes the grant *and* the offered-scope set that suppresses future prompts), `DELETE /consent/grants/{id}`,
  `DELETE /consent/agents/{id}`, `POST /api/auth/logout`, `PATCH /api/auth/profile`, both session-revocation
  routes, and the entire `/api/auth/mfa/*` setup group.

  The sharpest is `POST /api/auth/mfa/recovery/generate`. It binds **no request body**, so a
  `fetch(url, {method:'POST', credentials:'include'})` sends no `Content-Type` and is a *CORS-simple* request:
  the browser issues no preflight and the request **executes whatever the CORS policy says**: only the
  response is withheld. It deletes the victim's recovery codes and issues ten new ones. Destroying the
  recovery path is the damage even unread; with a credentialed CORS grant the attacker reads the codes, and
  each satisfies `/api/auth/mfa/verify`.

  The guard is now an endpoint filter (`RequireOwnOrigin`) applied to groups rather than a call to remember,
  and a convention test fails the build on any cookie-authenticated state-changing route without it, with
  anonymous and client-authenticated routes listed explicitly, and reasons. `DELETE /consent/grants/{id}` was
  confirmed live before the fix: the cross-origin DELETE returned `204 No Content`.

- **`AllowedCorsOrigins` granted a credentialed cross-origin policy on every path, and the shipped image
  seeded it.** Client-registered origins were correctly scoped to `/connect/` and `/.well-known/`; the
  operator's list was returned verbatim for every path, with `AllowCredentials`, so the exact sink that
  scoping exists to protect, `POST /api/auth/mfa/recovery/generate` returning plaintext recovery codes, stayed
  readable by any listed origin. And `src/Authagonal.Server/appsettings.json` shipped
  `"AllowedCorsOrigins": ["http://localhost:3000"]`, which `.dockerignore` re-admits into the published
  image, so a deployment that never set the key granted a credentialed origin to anything the victim's
  browser reached on port 3000.

  `AllowCredentials` is now granted per path and never on `/api/auth/`, `/api/v1/`, `/scim/`, `/consent` or
  `/approvals`; those surfaces are first-party and need no CORS grant. The shipped default is empty, with the
  localhost origin moved to `appsettings.Development.json`, which is excluded from the image.

- **#205: the highest-impact admin writes left no audit record.** Four groups produced no row at all: MFA
  reset and credential removal (stripping a second factor is the first thing an attacker with an admin
  credential does), `POST /api/v1/token` (which mints a token AS another user; the strongest impersonation
  primitive in the product, on a subject who never agreed to it), nine writes on the user admin endpoints
  including set-password, unlock, delete, confirm-email and identity linking, and the provisioning "test this
  app" probe (which makes the server send a request carrying that app's API key and returns the response body
  to the caller). Some logged a `Warning`, which is not a trail: the shipped log configuration decides whether
  it survives, nothing indexes it by subject, and there is nowhere to query. All now record an attributable
  row, and a convention test fails the build on the next admin write that does not.

- **#192: a `workflow_dispatch` free-text input was interpolated into a shell script.**
  `rebuild-images.yml` did `ref="${{ inputs.ref }}"`, which substitutes before bash parses, so a value like
  `v1.0.0"; curl … | sh; "` would run on a runner holding the registry credentials. It now travels through the
  environment. The sibling workflows had been fixed; this one was missed. Every workflow was swept for the
  same shape.

- **#288: the load-test harness defaulted to a literal client secret and a live host.** `tests/load/helpers.js`
  fell back to `"load-test-secret"` and to the public demo deployment's URL, so an unparameterised run pointed
  a load generator at a real service and authenticated to it with a credential published in a public
  repository. The secret is now required with no default, and the base URL defaults to localhost.

- **The Server host's `Clients:*:Audiences` seed setting is new, and both seeders now apply one policy.**
  There are two seeder classes because `ProtocolSeedService` ships in `Authagonal.Protocol`, which is embedded
  without `Authagonal.Server`, so the classes stay two and the rule became one (`ClientSeedPolicy`). Both now
  refuse the administrative scope, a scope entry that is not a single token, and an audience list that is not
  within the documented caps and absolute; both mark a client as having declared its audiences when it names
  any. Previously the audience half existed in one seeder and not the other, and the Server host's had no
  audiences field at all, which made configuration the one write path that could still put an unbounded or
  non-absolute value into a signed token's `aud`.

  A malformed audiences list is now logged at `Error` and that client is SKIPPED, rather than throwing and
  taking the host down, matching what both seeders already did for the two scope rules.

- **`/connect/userinfo` answered the same request two different ways depending on which host served it.** A
  valid access token without the `openid` scope got `403 insufficient_scope` from `Authagonal.Protocol` and
  `401 invalid_token` from `Authagonal.Server`, because the Server host resolved the subject and looked up the
  user BEFORE checking the scope, and a `client_credentials` token has no subject at all. `invalid_token`
  tells a client its token is bad, so a conforming client refreshes, receives a token with the same scopes,
  and loops. The scope check now runs first on both, which also stops a user-store read for a token that was
  never entitled to the endpoint.

- **An undeclared scope on `client_credentials` answered `invalid_grant` instead of `invalid_scope`.** RFC 6749
  §5.2 distinguishes them for a reason: `invalid_grant` says the grant is bad, `invalid_scope` says the grant
  is fine but the client asked for something it does not hold, and only the second tells the client what to
  change. The code was derived by string-matching the exception message and only the token-exchange handler
  carried the match, so its sibling fell through to the generic answer. Scope rejections now carry the code
  explicitly. A test had asserted `invalid_grant` and thereby pinned it.

- **`LegacySecretHashWarning` prevented any multi-tenant host from starting.** It took `IClientStore` as a
  constructor dependency, and a hosted service is constructed from the ROOT provider during
  `Host.StartAsync`, so on a host whose stores are resolved per tenant-scoped request the construction threw
  and the process never came up. Its own try/catch could not help, because the failure happened before
  `StartAsync` was entered. It now resolves the store inside a scope, the shape `PlaintextSigningKeyWarning`
  and `UseAuthagonal`'s email-sender diagnostic already used, so an unavailable store costs the diagnostic
  and nothing else.

- **The cluster rate-limit sweep could not keep up with what it was cleaning, and gave up at the first
  throttle.** Only 404 and 412 were handled per row, so any other `RequestFailedException`, including the 429
  the very flood being swept produces on that table, escaped and abandoned the whole pass until the next
  tick: the one condition under which retention matters stopped the sweep. Deletes were also issued one round
  trip at a time against a table an anonymous endpoint fills at request rate. Now the expiry predicate is
  applied server-side, deletes run 16 at a time, a failing row is counted and skipped, and the interval is a
  minute rather than five. A row carrying no `ExpiresAt` is no longer collected: the store writes that
  property on every path, so no writer produces one.

- **A rate-limit bucket key built from caller input could fail forever, and the fail-open needed no outage
  to reach.** Keys reached the backend verbatim as a partition key, and Azure Table forbids `/ \ # ?` and
  control characters there, so `POST /saml/a%23b/acs` produced a key the store rejected with 400 on every
  attempt, permanently, each one logged at Error and allowed through. Keys are now sanitised, with a hash of
  the original appended whenever the rewrite changed anything so two sources cannot be folded into one budget.

- **Turning on `Auth:DurableRateLimiting` silently changed which keys share a budget.** The in-process
  limiter matched keys case-INsensitively while every durable backend matches ordinally, so two keys differing
  only in case were one budget before the switch and two after it. Nothing was exploitable at the current call
  sites, but that made their safety an accident of a comparer two layers away. The in-process limiter is now
  ordinal, matching the backends; callers that want case-folding do it at the call site.

- **A rate-limit budget could silently reset itself.** Bucket retention was two windows, which for the
  five-second poll limiters is five seconds of tolerance for clock skew between the sweeping leader and the
  incrementing node: ordinary drift for pods without tight NTP. The leader collected live buckets and the
  budget restarted from zero with no error and no log line. Retention now has a ten-minute floor whatever the
  window, and the Azure store logs a warning if it ever has to recreate a swept-away bucket anyway.

- **Seeded clients could not declare their audiences, and the Server host's seeder had no audiences field at
  all.** `ResourceAudiencePolicy` reads a client that has declared none as the legacy "may name any absolute
  URI" case, and configuration was the one write path that could neither set the flag nor run the validator,
  so a config-seeded client kept the permissive reading with no way to tighten it, and operator config was the
  only route left for putting an unbounded or non-absolute value into a signed token's `aud`. Both seeders now
  validate the list and mark it declared, and `Clients:*:Audiences` exists. The protocol seeder also no longer
  overwrites a stored list with an empty one, which used to revert an admin PUT on every restart while the
  monotonic declared-flag survived, leaving a client that declares audiences and has none, able to name no
  resource at all.

- **A cancelled outbound connect was reported as a connection failure**, retried against every remaining
  address on an already-cancelled token first; an empty DNS answer was reported as the SSRF refusal, sending
  operators chasing a firewall rule for a resolution failure; and the `allowLoopback` parameter's
  documentation named a caller that does not exist and does not use the class. All three corrected.

- **`WWW-Authenticate` escaping did not hold the guarantee its comment claimed.** The challenge helpers
  replaced only the double quote, under a comment saying escaping "keeps that true of the next one somebody
  adds". A description ending in a backslash escapes the closing quote (RFC 9110 §5.6.4 quoted-pair) and a
  CR/LF is refused by Kestrel's header validation, so a refusal would have answered 500. Every caller passes a
  fixed literal today; the escaping now covers both cases, so the next one can rely on it.

- **A failed device denial left the device polling until expiry.** The `user_code` is consumed before the
  denial is recorded (deliberately, so a late deny cannot erase a consumed marker) but a failure between the
  two destroyed the code without recording anything, and nobody could retry either the deny or the approve.
  The device then polled `authorization_pending` for its full remaining lifetime, which is the outcome the
  endpoint exists to prevent. A failed denial now consumes the device code instead, so the device gets a
  terminal error.

- **Two more sites in the confirm-email rebase.** The provisioning-rejection path still resolved its row
  through `FindByEmailAsync` (the attacker-supplied half of the token, through the mutable email index) so
  if the address moved during the round-trip and another account came to own it, that OTHER user had their
  staged credential dropped and their security stamp rotated, signing out all their sessions. And
  `EmailConfirmed = true` was stamped onto whatever address the re-read row held, though the token proved only
  one; an address changed mid-flight was vouched for, and `/connect/userinfo` then asserted
  `email_verified=true` for it. Both now use the stable key and refuse a mismatch.

- **The socket SSRF guard omitted 100.64.0.0/10, 198.18.0.0/15 and IPv6 `fec0::/10`.** The resolved-address
  check is the last line of defence (no URL check runs against a resolved address) so whatever it omits is
  the bypass list. RFC 6598 shared address space is not exotic: `100.100.100.200` is the Alibaba Cloud
  metadata service, `100.64.0.0/10` is the pod/service CIDR on EKS clusters using secondary CIDRs, and it is
  the whole of Tailscale's range. A registrant-supplied `jwks_uri` or back-channel logout URI on a hostname
  resolving into any of those reached internal services. All three ranges are now refused.

- **Every outbound call failed permanently on a host with IPv6 disabled.** The socket was constructed
  *outside* the try block in the connect callback, so `socket(AF_INET6)` returning `EAFNOSUPPORT`, a host or
  container booted with `ipv6.disable=1`, escaped the candidate loop instead of falling through to the next
  validated address. DNS still returns the AAAA record on such a host and RFC 6724 ordering puts it first, so
  every request to every dual-stack host died on the first candidate while a reachable A record sat next in
  the list. .NET's own connect path, which this callback replaces, falls through; this was a regression
  introduced with the guard, not inherited behaviour. Cancellation now also stops the loop rather than being
  retried against every remaining address.

- **`TurnstileVerifier` ran on the framework default handler.** 100-second timeout and up to 50 automatic
  redirects, on a client reached from anonymous `POST /login` and `/register` that fails closed, so a stalled
  connection to Cloudflare held a request slot for 100 seconds *and* rejected the login, which is exactly the
  amplifier the 10-second timeouts elsewhere were added to remove. It is a *typed* client, registered through
  a different overload, which is how it escaped a hardening test that enumerated only the named ones. Now
  bounded and non-redirecting, and in that test's list.

- **Token exchange kept its own copy of the resource rule, and the copy was the defective one.** Two in-code
  comments asserted all three sites read `ResourceAudiencePolicy`; grep found two. The exchange path still
  used the bare `Uri.TryCreate(…, UriKind.Absolute)` check that the shared policy exists to replace, and on
  Unix that *succeeds* for a bare path, because the runtime infers a `file:` scheme. A client whose stored
  `Audiences` held a bare path (a row predating the policy, or one a config seeder wrote without it) could
  exchange with `resource=/admin` and receive a tenant-signed token whose `aud` was `/admin`. The RFC 8693
  `audience` list got no shape check at all, only membership. Both now go through the policy.

  Fixing that surfaced a second, pre-existing defect: `TokenGrantHandlers` derived the OAuth error *code* by
  string-matching the exception message (`"Resource '"`), and the shared policy's message begins lowercase,
  so the `client_credentials` path had already been silently answering `invalid_grant` where RFC 8707
  requires `invalid_target`, with no test noticing. Both paths now throw a typed `ProtocolTokenException`, so
  the code no longer depends on prose.

- **A slow rate-limit counter store took logins down.** `DurableRateLimiter`'s documented posture (a store
  failure must not take authentication with it) only ever covered a store that *throws*. There was no
  timeout, and the login handler makes two of these checks on the hot path, so multi-second store latency
  blocked every login for twice that while the fail-open never fired, because nothing had failed. The store
  call is now bounded at two seconds, and exceeding it takes the same fail-open path as an unreachable store.

- **A deleted account could be resurrected by a confirmation in flight.** `ConfirmEmailAsync` re-reads the
  row after its provisioning round-trip and previously fell back to `?? user`, the pre-round-trip instance,
  and `GetAsync` returns null only when the row is *gone*. So a delete landing during that round-trip (SCIM
  deprovision, admin delete, GDPR erasure) made the handler write the stale instance, and `UpdateAsync`
  CREATES the row when absent on all three persistent providers: the erased account came back with
  `EmailConfirmed = true` and, on the claim path, the claimant's promoted password; no concurrency guard
  consulted, nothing logged. Erasing an account while its owner had a verification link open un-erased it.
  The handler now writes nothing and reports the link as no longer valid.

- **A passwordless claim's staged profile was destroyed rather than applied.** The same rebase applied the
  claimed first/last name and custom attributes to the in-memory user before the round-trip, then carried
  only the credential fields onto the re-read row while nulling `PendingClaimJson` in the same breath, so
  the claimed profile was unrecoverable afterwards. The failure path already reloaded a clean copy "so none
  of the staged profile persists", which is only meaningful if the success path persists it. It now does.

- **The device grant's approve and deny endpoints had no cross-origin protection.** Both are
  cookie-authenticated with antiforgery disabled, and `SameSite=Lax` withholds the session cookie from a
  cross-*site* request but not from a same-site cross-*origin* one, so on the ordinary `idp.acme.com` beside
  `app.acme.com` deployment, any XSS or hostile script on a sibling origin could `fetch()` these endpoints
  with `credentials:'include'` and a `user_code` of its choosing. Approve grants the attacker's device in the
  victim's name and records a consent grant; deny cancels the victim's own device authorizations. They are
  the third consent-granting interactive POST in the server and were (as first claimed here, wrongly)
  "the only ones missing" `InteractiveOriginGuard`: the approvals and agent-consent endpoints have carried it since it was written,
  for exactly this threat. Both now check it, ahead of their rate limiter so a cross-origin script cannot
  spend the victim's approval budget on its way to being refused.

- **The cluster-wide rate limiter failed open under the load it exists to bound, on Azure.** With
  `Auth:DurableRateLimiting` on and the Azure backend, the increment is an ETag compare-and-set retried
  against a single row: the most contended row in the system by design, since every request against one
  budget targets it. Exhausting the retry budget threw an ordinary store exception, and `DurableRateLimiter`
  treats a store it cannot reach as an outage and allows the request. So contention read as unavailability:
  raising concurrency *lifted* the bound instead of tripping it, and an attacker grinding a device
  `user_code` or a client secret with enough parallel connections had the excess waved through un-counted.
  Azure Table also throttles a hot single-entity partition with 429/503, neither of which was retried, so the
  first throttled response took the same path.

  Three changes. Retries are now spaced with full-jitter backoff, so losers stop colliding on the same tick;
  429/503 and the transient server-side classes are retried rather than propagated; and exhausting the budget
  raises a distinct `RateLimitContentionException` that the limiter fails **closed** on. The fail-open posture
  for a genuinely unreachable store is unchanged and deliberate (refusing every request would turn a storage
  blip into a total authentication outage) which is precisely why the two cases had to be told apart. Note
  that hundreds of simultaneous callers on one budget still cannot all settle (a single-row CAS admits one
  winner per round trip, whatever the backoff); they are now refused, which is the limiter working. DynamoDB
  (`ADD`) and SQL (single-statement upsert) settle in one statement and never had this path. The Azure
  counter store also had no tests; it does now.

- **A revoked second factor could be resurrected by the request that was being revoked.** Three MFA paths
  finished by writing a whole credential row back from a snapshot read earlier in the handler:
  TOTP enrolment confirm, WebAuthn during MFA verification, and passwordless passkey sign-in.
  `UpdateCredentialAsync` is an unconditional upsert on every provider, so if an administrator called
  `DeleteAllCredentialsAsync` in between, the write re-created the deleted credential, and each handler
  then went on to set `MfaEnabled` and issue a session cookie. The TOTP path had a second defect in the
  same line: it persisted the snapshot's `LastTotpStep`, which is the value from *before* the conditional
  step claim above it, so it could move the step back past a concurrent verification and return a spent
  code to play for the rest of its window. The WebAuthn paths had the analogous one: the sign counter is
  clone detection and must only rise, and a captured value could move it down past a concurrent
  assertion's. All three now go through conditional store operations that refuse rather than insert.

  The comment above the TOTP write asserted that carrying the claimed step made it safe. It is worth
  recording that a fix's own comment is not evidence: this was the third time in this review that a defect
  and its cause arrived in the same commit.

- **On the Azure provider, no non-live environment enforced the MFA attempt cap or challenge anti-replay.**
  `MfaChallengeEntity.ToModel` set `ChallengeId` from `PartitionKey`, and the stored partition key is
  `EnvPartitioner.PK(challengeId)`, so a challenge read back on an environment named anything other than
  live carried `env|challengeId`. Both things the verify handler does with that value re-apply the prefix:
  the failed-attempt increment landed at `env|env|challengeId`, a row nothing reads, so the five-attempt
  ceiling on a 10^6 TOTP space never fired; and `ConsumeChallengeAsync` deleted that same phantom and left
  the real challenge in place, so a challenge stayed redeemable for its full lifetime after a successful
  verification. `MfaCredentialEntity.ToModel` had the same shape, one consequence milder: a lost write
  rather than a lost guarantee. Invisible on the live environment, where the prefix is empty and
  `PK(x) == x`, which is why every test passed over it. The store now strips the prefix on the way out, the
  way `TableUserStore` already did.

- **Every per-source quota was shared by the whole deployment on three of five endpoints.** Login and the
  SAML ACS keyed their rate limiter on the raw TCP peer address, which behind a reverse proxy is that proxy
  for every request, so the login cap (30 attempts per 5 minutes by default) was a single budget for every
  user of the server, and any anonymous caller could spend it and hold everyone at `429`, repeatably. This
  was true whether or not the proxy was declared, i.e. on a correctly configured deployment. Forgot-password
  had the opposite defect: it keyed on `Connection.RemoteIpAddress`, which is whatever `X-Forwarded-For` said
  whenever the immediate peer sits in the default-trusted private ranges, so its cap (the only bound on a
  caller walking an address list and having this server mail each one from your verified sending domain)
  could be minted afresh per request by varying one header. Registration and dynamic client registration
  already did the right thing; these three were sibling call sites of that fix.

  All five now key through `InternalEndpointGuard.SourceQuotaKey`, which decides on one rule: the forwarded
  client IP when the operator declared the proxy that supplies it, and the raw peer otherwise. A convention
  test fails the build on the next site that derives a quota source any other way, because no behavioural
  test can catch it: the correct and the broken key are indistinguishable in a host with no
  forwarded-headers pipeline.

  **If you have not declared your proxy, those quotas are still shared, and that is not fixable in code.**
  Whether the rightmost forwarded hop was written by a proxy or by the caller is exactly what
  `ForwardedHeaders:KnownNetworks` / `KnownProxies` states and what nothing else can reveal; folding the
  forwarded value in regardless would restore the per-request bypass above. The startup warning for an
  undeclared proxy now names this consequence explicitly instead of talking only about `X-Forwarded-Proto`.

- **The https requirement on an OIDC connection stopped at the discovery URL.** The document is the trust
  anchor, so it was required to be https and bound to its own `issuer`, and then the endpoints it *named*
  were re-validated for SSRF only. The SSRF guard permits `http` by design, because scheme policy belongs to
  the caller, so the document got to name a plaintext `jwks_uri` (the keys every upstream `id_token` is
  validated against), `token_endpoint` (this connection's client secret and the authorization code),
  `userinfo_endpoint` (the access token), or `authorization_endpoint` (where the user's own browser is sent).
  Each is a full compromise of the connection to anyone on the network path, reached from a document served
  over TLS. All four now require https, enumerated in one loop rather than checked three-at-a-time, since
  three-of-four is how the sibling gets missed. An IdP that publishes a plaintext endpoint in an otherwise
  https document will now fail to connect; that document was describing an insecure exchange.

- **Resolving redirects by hand had silently dropped .NET's refusal of an https→http downgrade.**
  `SafeOutboundHttp` follows hops itself so it can re-run the SSRF guard on each one, the whole point, but
  it re-imposed only that guard, and the guard permits `http`. So an https metadata or JWKS URL answering
  `302 Location: http://…` was followed onto the network in cleartext, on precisely the fetches whose
  responses are trust anchors. A scheme downgrade mid-redirect is now refused outright.

- **Any authenticated user could reach the full admin API by changing the case of a scope name.** Three
  components disagreed about scope-name comparison: the client allow-list matched case-INsensitively so
  `Admin` passed, `IScopeStore` point-reads the exact name so a case variant looked *unregistered*, and
  `ScopeRoleGate` deliberately leaves unregistered scopes alone, while the `IdentityAdmin` policy then
  matched the minted claim case-insensitively and honoured it. Scope tokens are case-sensitive (RFC 6749
  §3.3), so a variant is simply an unknown scope and is now refused at the authorize endpoint; the
  entitlement gate additionally resolves against the whole registered set so it fails closed on its own.
  **Breaking:** a client sending a differently-cased scope than the one registered now gets `invalid_scope`.

- **An embedded space in a scope name was a permanent admin backdoor.** `AllowedScopes` is joined into a
  space-delimited `scope` string on the wire, so an entry like `"authagonal-admin x"` was one opaque string
  to the reservation's whole-string comparison but two scopes to every consumer that splits. The check now
  splits each entry, lives in one place (`AdminScopeReservation`) used by all three write paths, and
  whitespace in a scope name is refused outright. `ClientSeedService` had **no** reservation check at all,
  so configuration could hand a client the scope the admin API and DCR both refuse to grant.

- **Token exchange accepted any JWT this server signs as `subject_token`.** All four mint sites shared one
  issuer, one key and the default `typ: JWT`, so an id_token or a back-channel logout token was exchanged
  for a live access token carrying the victim's `sub` and roles. Worse, neither carries a `jti`, so the
  0.20.0 revocation check silently degraded to a no-op and `RevocationEndpoint` (which requires `client_id`
  and `jti`) could not revoke them at all: there was no operator remedy short of rotating signing keys.
  Access tokens now carry RFC 9068 `at+jwt` and the exchange pins `ValidTypes`, with claim-shape checks on
  top so tokens minted before the header existed keep working through their remaining lifetime. The same
  pin closes cross-JWT confusion at userinfo and introspection. Logout tokens are typed `logout+jwt` and
  given an explicit 2-minute expiry instead of inheriting IdentityModel's 60-minute default.
  **Note for resource servers:** any validator with a strict `typ` allow-list must accept `at+jwt`.

- **`/_internal/backchannel-logout` was remote unauthenticated mass session destruction.** With
  `Cluster:Secret` unset the guard fell back to "the source address looks private", reading
  `Connection.RemoteIpAddress`, which `UseForwardedHeaders` has already overwritten from the
  client-supplied `X-Forwarded-For`. The forwarded trust set defaulted to EMPTY, which means *every* caller
  is a trusted proxy, so any internet client could claim `10.0.0.1` and revoke every grant for an arbitrary
  subject. The guard now reads the raw peer captured before forwarded headers are applied, accepts loopback
  only (a private-range address is not a credential), and the trust set defaults to the loopback/RFC1918
  ranges with a startup warning to pin the real CIDR. That default governs `X-Forwarded-For` alone:
  `X-Forwarded-Proto` is honoured only from a proxy the operator declared, because the scheme decides
  whether `/connect/*` answers at all and "the peer looks private" is a guess a library cannot verify.

- **The SAML EncryptedAssertion path was a decryption oracle against the SP private key.** RSA-PKCS#1 v1.5
  was accepted, `Pkcs1` sat in a catch-all fallback that tried paddings in turn rather than honouring the
  declared algorithm, CBC used default PKCS7 padding, and the exact `CryptographicException` message was
  returned to an anonymous, unauthenticated, unthrottled caller. That is Bleichenbacher/ROBOT plus a CBC
  padding oracle, and the SP keypair is minted for *every* connection whether or not the IdP encrypts, so
  it was armed by default everywhere. v1.5 is refused, the declared OAEP digest is honoured, every
  decryption failure returns one constant message, and the ACS is rate-limited. Also removed the
  pre-signature "quick parse" that used a second, unhardened reader (`XmlDocument.LoadXml`, DTD processing
  enabled): a ~1 KB document of nested internal entities expanded to gigabytes before any signature check.
  Both parses now share one hardened loader, with a size cap.
  *Found while fixing:* .NET's `EncryptedXml.Encrypt(element, cert)` uses v1.5, so the project's own test
  fixture had only ever exercised the vulnerable algorithm.

- **A token-exchange client with no agent profile dictated the `authorization_details` the AS signed.**
  `ReadAuthorityClaim` returns `Unrestricted` when the subject token has no authority claim, the universal
  case, and `Unrestricted.Intersect(x)` returns `x` verbatim, so the client's request *became* the signed
  claim. Any client holding the exchange grant could mint issuer-signed fine-grained authority that no
  admin ceiling, consent record or user interaction ever produced. A client with nothing to attenuate now
  gets `invalid_authorization_details`.

- **The credentialed CORS policy applied to every endpoint.** The provider ignores `policyName` and
  `UseCors()` supplies none, so any origin a client registered could read authenticated responses from the
  cookie-authenticated interactive-auth API, including `POST /api/auth/mfa/recovery/generate`, which
  returns plaintext recovery codes. Client-registered origins are now honoured only on the OAuth protocol
  surface; everything else uses operator configuration. Dynamic registration no longer accepts an arbitrary
  origin list either: origins are derived from the registrant's own validated https redirect URIs.

- **A nested-parenthesis SCIM filter killed the worker process.** The filter parser's mutual recursion had
  no depth bound, and a `StackOverflowException` cannot be caught in .NET: it terminates the process,
  taking down every tenant on that pod from one request. Depth (~20) and total length (1024) are now bounded
  and surface as `400 invalidFilter`.

- **Passwordless passkey sign-in did not require user verification.** It was marked `mfa_authenticated` and
  documented as strong auth, but UV was `Preferred` and the resulting flag was never inspected, so an
  assertion proving only possession of an unlocked device satisfied an MFA-required policy. Passwordless now
  requires UV (Fido2 enforces it during assertion); the second-factor path keeps `Preferred`, where a
  password was already presented.

- **SAML bearer confirmation was entirely fail-open, and replay retention ignored assertion validity.**
  Every part of `SubjectConfirmation` was checked only "if present", so an assertion with none at all was
  accepted. That is not just conformance: `SubjectConfirmationData/NotOnOrAfter` is the SHORT bound (minutes
  at Entra/Okta/Google) while `Conditions/NotOnOrAfter` is ~an hour, so losing it left an assertion
  acceptable long enough to outlive the replay cache and be replayed. Bearer confirmation with `Recipient`
  and `NotOnOrAfter` is now required (an unparseable timestamp fails rather than skipping the check), and
  the replay record is retained for at least the assertion's own acceptability window. Only the SQL provider
  expired these rows; Azure and DynamoDB keep them indefinitely and were never exposed.

- **Federated account squatting, and SCIM as a takeover primitive.** JIT provisioning did not gate on
  `email_verified`, so anyone able to configure a self-service IdP could pre-create `ceo@acme.com`; when
  Acme's real connection was added, the genuine user's first login adopted that account along with the
  attacker's still-valid `(issuer, subject)` binding. JIT now refuses an unverified email and refuses a
  domain that `ISsoDomainStore` routes to a different connection. Separately, SCIM could mint a
  **pre-verified** account for any address, and `/auth/forgot-password` would then issue a reset for it
  (`ResetPasswordAsync` sets `PasswordHash` unconditionally) so repointing a bound account's email
  converted into authenticating as the real user's `sub` at every relying party, bypassing the upstream IdP.
  SCIM now validates the address and honours an optional per-client domain allow-list, and no reset is
  issued for an account with no local password.

- **A passwordless-account claim link promoted whatever was staged at click time.** Two claimants both send
  a verification link to the same (real owner's) inbox; the link asserted only "this address is verified",
  so the owner clicking their *own* link promoted the later claimant's password. The link is now bound to
  the credential staged when it was issued and refuses to promote a different one.

- **MFA verification had no per-account failure counter, and the per-challenge one could be raced.**
  `FailAttemptAsync` read `Attempts` from a snapshot and wrote it back with a blind full-row upsert in every
  provider (no ETag, no version column, no atomic increment on `IMfaStore`), so concurrent guesses shared one
  value, and an attacker could mint a fresh challenge whenever the budget ran out, making "5 guesses per
  challenge" no bound at all. Verification now goes through the same durable, atomically-incremented,
  cluster-wide lockout counter as the password step, plus a per-subject rate limit; success resets it.
  **Breaking:** the 5th wrong MFA code now locks the account (HTTP 423) rather than only burning the
  challenge.

- **The device-flow approval screen showed nothing about what was being approved.** With
  `verification_uri_complete` pre-filling the code, approval was one click on an opaque prompt: RFC 8628
  §5.4's remote-phishing shape, where an attacker starts a device flow, sends the victim the complete URI,
  and the victim authorises the attacker's device against their own account. A new authenticated,
  rate-limited `GET /api/auth/device/info` returns the requesting client and the scopes that would actually
  be granted (post-entitlement-gate), and the login app now requires an explicit confirmation showing both.

- **An MFA challenge was accepted as an MFA enrolment token, so the password alone was enough to take
  over an enrolled account.** Login returns an `MfaChallenge` id in two very different situations ("you
  have a second factor, prove it" and "you have none, enrol one") and the record carried nothing to tell
  them apart. `MfaSetupEndpoints.ResolveUserIdAsync` accepted any live challenge in `X-MFA-Setup-Token`
  and returned its `UserId` as an authenticated identity, with no session and no check of which kind it
  held. Four sinks made that exploitable, all reachable with a correct password and no second factor:

  - `POST /recovery/generate` returned ten fresh recovery codes **and deleted the victim's real ones**;
    one code then satisfied `/verify` and signed a cookie carrying `mfa_authenticated`.
  - `POST /webauthn/setup` + `/webauthn/confirm` enrolled an attacker-controlled passkey, which survived
    a victim password reset (reset rotates the security stamp and clears grants but touches no MFA
    credential): persistent takeover, not a one-shot bypass.
  - `POST /totp/confirm` was a second TOTP acceptance path with **no attempt counter at all** and no
    replay-ledger write: wrong codes were free guesses against a 10⁶ space, a code already burned at
    `/verify` was still accepted here, and success issued a session.
  - `/verify` accepted *unconfirmed* `TOTP (pending)` / `WebAuthn (pending)` rows as live factors, and
    those rows had no expiry: an abandoned enrolment left a permanent, self-service-invisible factor.

  `MfaChallenge` now carries an `MfaChallengePurpose` (`Verify` / `Enrol` / `PasswordlessDiscovery`) set
  at every mint site and enforced at every consumer. `Verify = 0` so a row written by a previous
  deployment reads back as the least-privileged case. Additionally, and independently of the
  discriminator: `/recovery/generate` now requires a real session, `/totp/confirm` is rate-limited and
  counts failures against the challenge budget and burns the accepted step, pending rows expire after 30
  minutes, and a challenge with an empty `UserId` is refused outright (`/passwordless/begin` minted one to
  anonymous callers, and the callers' `userId is null` guard let an empty string through). Each layer is
  independently sufficient for most sinks, verified by disabling them one at a time.

- **`--dry-run --mode clean` deleted everything, for real.** `CleanTableAsync` ran before the `DryRun`
  check that guarded the writes, so the flag whose entire purpose is to make a restore safe was the most
  destructive option the tool offered. Now gated like every other mutation.

- **A clean restore of an incremental destroyed every unchanged row.** The manifest has always recorded
  `Mode: "incremental"`; nothing read it. Emptying the table and then applying a delta leaves only the
  delta. Refused now, with the correct sequence in the error; `AllowCleanFromIncremental` overrides.

- **A clean restore wiped sibling envs sharing the physical table.** Sandbox envs are keyed
  `{env}|{natural}` in shared tables, and the wipe was unscoped. New `--clean-env` scopes it to one env's
  PartitionKey range; the bound uses `char.MaxValue` rather than `~`, so keys containing non-ASCII
  characters are inside the range instead of being silently skipped.

- **A concurrent login silently reverted administrative writes (Azure provider).**
  `RecordSuccessfulLoginAsync` read the user entity and wrote it back with an unconditional full-entity
  `Replace`, so anything an admin changed between the read and the write was discarded, not just the
  login columns but `IsActive` (undoing a SCIM deprovision), `MfaEnabled` (undoing an enrolment, which
  login gates on), `RolesJson` (undoing a role revocation), `PasswordHash` and `SecurityStamp`. An
  attacker who keeps authenticating controls one side of that race. Now ETag-conditional with retry,
  mirroring `RecordFailedLoginAsync` directly below it.

- **Nine of every ten recovery codes were dead, and the tenth worked ten times.** All ten were protected
  under one secret-provider name, and `ISecretProvider.ProtectAsync` treats `name` as the storage key, so
  each call overwrote the last and every reference resolved to the final hash. Now keyed per code.
  `ProtectAsync`'s contract documents that `name` must be unique per distinct value.

- **`IUserStore.CreateAsync` silently overwrote an existing account on the SQL and DynamoDB providers.**
  Azure has always failed closed via `AddEntityAsync` (409) while SQL used `INSERT … ON CONFLICT DO
  UPDATE` and DynamoDB a plain `PutItem`, so a create on an existing id replaced that account's password
  hash, roles, MFA flag and email. Both are insert-only now (`PutIfAbsentAsync` /
  `attribute_not_exists(pk)`). The one call site that does not generate its own id is OIDC JIT federation
  with `UseUpstreamSubjectAsUserId`, where the id is the upstream `sub`.
- **Failed logins are held to a fixed wall-clock floor (default 250ms), closing a user-enumeration
  timing oracle.** The no-such-user path already verified against a dummy hash so it wouldn't return
  instantly, but the dummy is always the native PBKDF2 format at the configured cost while a real
  account holds whatever format it arrived in: a Duende-migrated deployment stores ASP.NET Identity V3
  blobs verified at the iteration count embedded in the blob (10,000 for older ASP.NET Identity,
  210,000 for .NET 8), and a bcrypt import costs whatever its cost factor was. Neither equals the
  dummy, and the upgrade to the native format only happens after a *successful* login, so unrehashed
  accounts keep their foreign cost indefinitely. Against a 10,000-iteration migration a wrong password
  on an existing account came back an order of magnitude faster than one on an address that doesn't
  exist, which reads account existence straight off the latency and defeats the uniform
  `invalid_credentials` response. Matching the cost is unachievable when the verifier dispatches on the
  stored hash; matching the clock is, and it stays correct as formats change. Configurable via
  `Auth:FailedLoginMinimumMilliseconds` (`0` disables); raise it if you hold hashes more expensive than
  the floor, which a one-time warning now tells you about.
- **WebAuthn §7.2 step 6 (user-handle ownership) was stubbed out, never performed.** The ownership
  callback handed to Fido2NetLib was a hardcoded `true`, so the library asked the question on every
  assertion and the answer was always yes, and the passwordless endpoint never read
  `response.userHandle` at all, resolving the account solely from the credential-id index. Not a way in
  on its own: the index is authoritative and the signature is checked against that owner's key. But the
  handle is precisely the tiebreaker the spec puts there for the case where the index is ambiguous or
  has been repointed, and it was absent. The callback now compares the handle against the account the
  caller established (the challenged user for second-factor verification, the credential's indexed
  owner for discoverable login) and `/api/auth/mfa/passwordless/complete`, where the spec makes the
  handle mandatory, refuses an assertion without one (`401 user_handle_required`) or with one naming
  another account.
- **WebAuthn §7.1 step 22 (credential-id uniqueness) was disabled, and the compensating check was
  TOCTOU.** The uniqueness callback was likewise hardcoded `true`. The cross-user half was
  re-implemented in the enrolment endpoint, but as a read followed by an unconditional write, so two
  registrations of the same credential id could both pass it and the second repointed the index,
  redirecting passwordless login for that credential at whoever wrote last. Nothing at all rejected the
  *same* user re-registering an identical credential id: that produced a second credential row sharing
  one credential id, with its signature counter reset to the attestation's, and verification then picked
  whichever row enumerated first, possibly the stale, lower-counter one, silently weakening clone
  detection. Deleting either row removed the index entry both depended on. The callback now consults the
  store, and the index row is claimed with an insert-if-absent write (Azure `Add`/409, DynamoDB
  conditional put, SQL `ON CONFLICT DO NOTHING`) before the credential is created, so exactly one
  registration of a credential id can win. A duplicate is refused with `409
  credential_already_registered` whoever it belongs to.

### Changed

- **Breaking (custom `IMfaStore` implementations):** `StoreWebAuthnCredentialIdMappingAsync` is replaced
  by `TryStoreWebAuthnCredentialIdMappingAsync`, which returns `false` when the credential-id index row
  is already claimed. There is deliberately no unconditional write left on the interface: that row is
  what makes a credential id resolve to exactly one account, and a read followed by a write cannot
  establish that. Every bundled backend already had the underlying primitive.

### Fixed

- **Device flow: a `user_code` typed without the dash is now accepted (RFC 8628 §6.1).** Codes are
  displayed as `WDJB-MJHT` and the grant was keyed on exactly that, while entry only uppercased and
  trimmed. So `WDJBMJHT`, `WDJB MJHT` and `WDJB–MJHT` (the em dash a mobile keyboard's smart
  punctuation produces) were all rejected as invalid codes. Entry now strips everything outside the
  31-character alphabet before lookup and the grant is keyed on that same separator-free form; the dash
  survives only in the displayed `user_code` and in `verification_uri_complete`. The login app's code
  field formats as you type, so it submits the canonical form either way. No security impact, but each
  rejected variant spent one of the ten attempts per minute the brute-force limiter allows, so a user
  hunting for the right punctuation could lock themselves out of an approval that was valid all along.
- The `user_code` brute-force limiter (ten attempts per minute per subject) has a regression test:
  eleven wrong codes in one authenticated session, `429` on the eleventh, and a valid code presented
  after the budget is spent refused too. The guard was correct but unpinned behind a documented
  security claim. Both the endpoint and the docs now record that the default `InProcessRateLimiter`
  counts per node, so a multi-replica deployment needs the global limit enforced at the edge.

## [0.21.0], 2026-07-30

### Added

- **`Authagonal.SqlProvider`: self-hosted storage on PostgreSQL or SQLite.** The full
  `Authagonal.Core.Stores` surface, clustering (`ILeaseProvider`, `IClusterEventBus`) and the
  DataProtection key ring, with no cloud account, emulator or managed service. Reference the package and
  call `AddAuthagonalPostgres(…)` / `AddAuthagonalSqlite(…)` before `AddAuthagonal()`: the same
  contract as `Authagonal.AwsProvider`. Nothing else changes: `Authagonal.Server` does not reference it,
  so an Azure- or AWS-only application never pulls in Npgsql or the SQLite native binaries.

  Tables mirror the Azure and DynamoDB layouts one-for-one and are created on startup if absent, so a
  backup taken on one backend restores onto another.

  Every operation that must not race is a single statement: `DELETE … RETURNING` for single-use
  redemption (authorization codes, MFA challenges, OIDC state, SAML request ids),
  `UPDATE … WHERE consumedAt IS NULL` for refresh rotation, `UPDATE … WHERE version = @v` with retry
  for the lockout counter, `INSERT … ON CONFLICT DO NOTHING` for SAML assertion replay detection, and a
  conditional upsert for the leader-election lease. One test suite runs over both dialects.

  On PostgreSQL the key columns are pinned to `COLLATE "C"`. The key scheme is byte-ordinal throughout
  (prefix bounds, env-partition ranges, the grant expiry sweep, keyset paging) and a database created
  with a linguistic collation (`en_US.UTF-8` and ICU locales are the common defaults) orders
  punctuation and case differently, which would have made those scans silently return the wrong rows:
  expired grants never reaped, prefix search missing matches. The suite runs against an ICU-collated
  database to keep the pin honest.

  Neither engine expires rows the way DynamoDB TTL does, so `SqlExpiryReaper` sweeps the transient
  tables (SAML replay, OIDC state, MFA challenges, upstream refresh tokens, the revocation list).
  Grants stay with `IGrantStore.RemoveExpiredAsync`, which owns all three of their tables and the
  matching tombstones.

## [0.20.0], 2026-07-27

An RFC-by-RFC security review, prompted by outside comments on SCIM and SAML. Each item below was
checked against its RFC and the known CVE classes for that area; where a defence already existed it was
left alone and pinned by a test rather than rewritten. Every fix marked as a defect has a regression
test that fails against the previous release.

### Security

- **A revoked access token could be exchanged for a fresh, unrevoked one (RFC 8693).** Revocation was
  enforced at the resource server, at userinfo and at introspection, but the token-exchange path never
  consulted the revoked-token list. A revoked token still verifies and is still inside its `exp`
  (cutting a token short before expiry is the entire point of revoking one) so it was dead at every API
  and alive at `/connect/token`: hand it over as `subject_token`, receive a live successor. Revoking in
  response to a compromise ended the token's use against resources while leaving it able to mint
  replacements. Any client holding the exchange grant could do it.
- **PKCE accepted `plain` for clients not marked `RequirePkce` (RFC 7636).** The S256 requirement sat
  inside that check, so a client opting into PKCE *voluntarily* got no method validation, and RFC 7636
  §4.3 makes a missing method mean `plain` as well. `plain` offers nothing against the attack PKCE
  exists for: the challenge IS the verifier. **Breaking:** `plain` is refused everywhere now, and the
  token endpoint no longer defaults a missing method. Discovery has only ever advertised S256.
- **SAML signature verification: two structural gaps.** Only the first `Reference` was checked against
  the signed element's ID, and a document with duplicate IDs left `#id` ambiguous: the URI string check
  and `CheckSignature`'s own resolution could select different elements, which is the precondition for
  every classic wrapping attack. Both refused now.
- **Device flow (RFC 8628).** `user_code` was drawn with `byte % 31`, which is biased; generation is
  unbiased now. Code entry is rate-limited per §5.1 (ten attempts per minute per subject).
- **Algorithm pinning** across every inbound-token path: SAML signature and digest methods, client
  assertions (RFC 7523), upstream `id_token`s, BFF back-channel logout tokens, and token exchange.
  Measured honestly: .NET already refused the specific hostile inputs we could construct, so these are
  policy made explicit rather than holes closed. They keep the guarantee a property of this code.
- **BFF back-channel logout tokens now require a recent `iat`.** A logout token carries no `exp`, so
  without a freshness bound one stayed valid indefinitely: capture a legitimate token, replay it after
  the user signs back in, and they are logged out again, repeatably.

### Added

- **RFC 9207: the authorization response names its issuer.** A client configured against several
  authorization servers could not tell which one a code came back from, and that ambiguity is the
  mix-up attack. `iss` is now returned and `authorization_response_iss_parameter_supported` advertised.
  Additive; clients that ignore it are unaffected.

### Added

- **SCIM: the full RFC 7644 §3.4.2.2 filter grammar.** All ten comparison operators (`eq ne co sw ew gt
  ge lt le`) plus `pr`, `and`/`or`/`not` with parenthesised grouping, value paths
  (`emails[type eq "work"].value`), sub-attributes (`name.givenName`) and URN-prefixed attribute paths.
  Previously one `attribute eq|co "value"` term was understood, against three attributes.
  - **Why it mattered beyond the missing features:** SCIM's ServiceProviderConfig has no way to
    advertise a *partial* filter capability, so `filter.supported = true`, which this provider has
    always returned, is a claim to the whole grammar. Anyone evaluating the integration could read the
    discovery document, try `userName sw "a"`, and find the claim did not hold.
  - Filters are evaluated against the resource as it is serialized to the client, so sub-attributes and
    multi-valued attributes work without a bespoke field map and a filter can only ever match on
    something the caller can see. `userName eq` / `externalId eq` keep their indexed point-lookup fast
    path; everything else is evaluated over a bounded paged scan, since PII is encrypted at rest and
    only reachable through blind indexes.
  - `ScimFilterParser` moves to `Authagonal.Server.Services.Scim` and now returns a parsed expression
    tree; `ScimFilterEvaluator` evaluates it. **Breaking** for any host that called the old
    `Services.ScimFilterParser` directly (its `Parse`/`Matches`/`MatchesGroup` are gone).

### Fixed

- **SCIM: a filter we cannot represent is now refused with `400 invalidFilter` instead of silently
  answering a different question.** `ScimFilterParser` supported one `attribute eq|co "value"` term, but
  its value check only looked at the first and last character, so a compound filter
  (`userName eq "a@x.com" and active eq "true"`) parsed as `userName eq` with the rest of the
  expression embedded in the value. That matched nobody and returned an **empty list**, which a
  provisioning agent asking "does this user exist?" reads as "no", and answers by creating a duplicate.
  A filter naming an attribute we do not index (`active eq "true"`) failed the same way.
  - The value must now be exactly one quoted string with no unescaped interior quote, and the attribute
    must be one the matcher can actually evaluate (`ScimFilterParser.UserFilterAttributes` /
    `GroupFilterAttributes`). Both list endpoints answer `400` with `scimType: invalidFilter` per
    RFC 7644 §3.4.2.2, naming the supported grammar.
  - New `TryParse` reports Absent / Unsupported / Parsed, because "no filter" and "a filter I cannot
    read" are opposite answers. The lenient `Parse` is retained for embedding hosts.

### Verified, unchanged

Recorded so they are not re-audited: comment truncation (CVE-2017-11427/11428) does not apply because
text is read with `InnerText`, which concatenates exactly what canonicalization signs, now pinned by a
test building that payload. Parser-differential (CVE-2025-25291/25292) and DigestValue-hoisting
(CVE-2024-45409) do not apply: one parser throughout, and signature material comes only from the
direct-child signature element. Certificates are pinned from metadata and never taken from `KeyInfo`.
Authorization codes are atomically single-use and bound to client and redirect URI. `redirect_uri`
matching is component-wise exact. TOTP rejects replay within a step. WebAuthn pins origin and RP ID and
rejects signature-counter regression.

## [0.19.0], 2026-07-27

### Changed

- **Breaking: `GET /api/auth/confirm-email` no longer confirms anything.** It now renders a small one-click page
  (no script, since the auth-host CSP forbids inline script) and the button posts a form to
  `POST /api/auth/confirm-email`, which does the confirmation. Mail scanners (Defender for Office Safe Links,
  Proofpoint, Mimecast), link prefetchers and chat unfurlers fetch every URL in inbound mail, so the old GET
  consumed the single-use token and the real user arrived to "this link has already been used". Scanners do not
  submit forms. Callers that drove the GET programmatically must `POST` instead; the JSON contract of the POST
  is unchanged.
- **Confirmation is idempotent.** A replayed token on an already-confirmed account reports success rather than
  an error, because the link's assertion is still true. A pending passwordless claim is excluded: promoting a
  staged credential needs the live security stamp, so that case still fails.

### Fixed

- **Verification emails sent by the admin API pointed at a route that could never work.** The link targeted
  `/api/v1/profile/confirm-email`, which is `POST`-only and behind `RequireAuthorization("IdentityAdmin")`,
  while a clicked link is an anonymous `GET`. Those emails now link to the public `/api/auth/confirm-email`,
  which accepts the identical token format.

## [0.18.0], 2026-07-27

### Changed

- **`@authagonal/login` depends on `react-router` v8 instead of `react-router-dom` v7.** BREAKING for
  consumers: `react-router-dom` leaves the dependency tree entirely (v8 removes the package and ships
  one), so an application importing from `react-router-dom` must move its own imports to
  `react-router`. Every symbol this UI uses (`BrowserRouter`, `Routes`, `Route`, `Link`, `Navigate`,
  `useNavigate`, `useSearchParams`) is on the main `react-router` entry; only `RouterProvider` and
  `HydratedRouter` moved to `react-router/dom`, and this declarative-mode UI uses neither. The React
  floor rises to 19.2.8 (v8 requires 19.2.5+); Vite was already 8.
  - **Why now:** react-router 7.12.0 through 8.2.0 is covered by GHSA-qwww-vcr4-c8h2 (an RSC-mode CSRF
    bypass), fixed only in 8.3.0. Nothing here runs RSC mode, so the advisory is a version gate rather
    than an exposure, but while this package depended on `react-router-dom ^7.13.2` it held every
    consumer inside the range, and no consumer could clear its own `npm audit` from its own side.

## [0.17.5], 2026-07-27

### Added

- **`GET /api/v1/profile/{userId}` reports what a support console needs to diagnose a login.** The response now
  includes `accessFailedCount`, `isActive`, `roles` and `hasPassword`. `hasPassword` is presence only (the hash
  never leaves the store) and distinguishes "has forgotten the password" from "has never had one and signs in
  with SSO", which call for opposite advice.

## [0.17.4], 2026-07-27

### Added

- **The admin API exposes the user directory.** New routes on the existing `/api/v1/profile` group:
  `GET /api/v1/profile/search?q=&maxResults=` (prefix search over the email and name indexes),
  `GET /api/v1/profile/by-email?email=` (exact lookup, `404` if absent),
  `GET /api/v1/profile?organizationId=&count=&continuationToken=` (cursor-paged listing), and
  `POST /api/v1/profile/exists` (the subset of up to 500 supplied `userIds` that exist, with `truncated: true`
  if the request was trimmed). Each is a thin call onto a store method that already existed.
- **Two support actions that had no route.** `POST /api/v1/profile/{userId}/set-password` sets a password
  subject to the password policy and revokes every refresh token and rotates the security stamp.
  `POST /api/v1/profile/{userId}/unlock` clears the lockout and the failed-attempt count.

### Fixed

- **`PUT /api/v1/profile` no longer silently discards `isActive` and `emailVerified`.** The request model named
  neither, so a blocked user stayed enabled and a force-verified address stayed unverified, with a `200` each
  time. Both are honoured now (`emailConfirmed` is accepted under the alias `emailVerified`), and deactivating
  an account revokes its refresh tokens and rotates the security stamp so the block does not wait for the next
  login.

## [0.17.3], 2026-07-27

### Added

- **"Who holds this role" is now a query.** `GET /api/v1/roles/{roleName}/users?maxResults=200` returns
  `{ roleName, members }`, each member carrying `userId`, `email`, `firstName`, `lastName` and their full
  `roles`. Roles were only a list on the user, which answers "what does this person hold" but not "who holds
  this" without reading every account. It is backed by a new `UserRoles` reverse index in the Azure Table
  provider (`UserRoleEntity`, one row per membership, partitioned by role name in the clear since a role name is
  an operator-chosen identifier, not personal data), maintained on every user write path with
  write-before-delete and diffed on update.
- **`IUserStore.ListUsersInRoleAsync` and an honest failure mode.** A store with no such index throws
  `NotSupportedException` rather than returning an empty list, and the route answers `501 not_supported`,
  because an empty answer would read as "nobody administers this". An unknown role is `404 role_not_found`.
  Accounts written before the index existed are not listed until `IUserStore.ReindexUserAsync` runs for them; it
  now upserts a user's role memberships without removing any.

## [0.17.2], 2026-07-27

### Added

- **Roles, and their members, can be seeded from configuration.** A `Roles` array (`Name`, `Description`,
  `Members` as email addresses) is applied at startup by `RoleSeedService`, alongside clients, scopes and
  providers. This matters once a scope is gated with `AllowedRoles`: a scope gated on a role that nothing
  creates is gated against everybody, including the operator who configured it, and it fails silently because
  the scope is simply never granted. Seeding is additive and idempotent and never removes a role or revokes a
  membership, so a role granted through the admin API survives the next restart. A member with no account yet is
  skipped with a warning and retried on the next boot. Documented in `docs/configuration.md`.

## [0.17.1], 2026-07-27

### Added

- **The admin register route can create an identity without provisioning it.** `POST /api/v1/profile/` (register
  user) accepts `skipProvisioning: true` (admin-only, default `false`). It is for a first-party app that is
  itself a provisioning target and is part-way through setting a user up: provisioning there would send the app
  its own `Try` for a half-built user, carrying only the attributes that survived the round trip, and it would
  either reject it or provision the user twice. Callers that do not send the flag see no change.

## [0.17.0], 2026-07-26

### Added

- **A scope can name the roles entitled to it.** `Scope.AllowedRoles` (also on the admin scope API,
  `ScopeEntity` and `ScopeSeedConfig`) lists the roles a user must hold to be granted the scope. `AllowedScopes`
  on a client says what an application may ask for, which is settled before anyone logs in; `AllowedRoles` says
  who may have it, which is only decidable once the subject is known. A user holding none of the listed roles
  has the scope dropped from the grant rather than refused, so one application can serve staff and everyone
  else, and the token response echoes the reduced `scope`. A request in which every scope is dropped fails with
  `access_denied`.
- **The gate runs on every path that mints a token for a human.** It applies at `/connect/authorize` (before
  consent, so the screen never offers a scope that cannot be granted), at the device flow's approval step, and
  on every refresh, which is the only place revoking a role can take effect. Token exchange needs no gate of its
  own because it can only downscope within the subject token, and client-credentials grants have no subject and
  are untouched. The gate is `IScopeRoleGate` / `ScopeRoleGate`.
- **Existing scopes are unchanged.** An empty `AllowedRoles` (every existing scope) is ungated. Seeding from
  configuration can add or change `AllowedRoles` but cannot clear it; `PUT` the scope with an explicit empty
  array to remove a gate. Documented in `docs/scopes.md`.

## [0.16.5], 2026-07-26

### Fixed

- **Collapsible consent groups look collapsible.** The group header expanded on click with no visible cue and an
  arrow cursor. It now shows a chevron that rotates when open, the chevron and the item count sit inside the
  button so the whole row right of the checkbox is the click target, and the cursor is a pointer.

## [0.16.4], 2026-07-26

### Fixed

- **`Scope.Group` is now persisted by the Azure Table store.** 0.16.3 carried `Group` through the model, both
  seeders and `/consent/info`, but `ScopeEntity` enumerates its columns and dropped the value on write and never
  read it back, so every scope returned `group: null`. Nothing logged and nothing failed, and the feature was
  inert for anyone on 0.16.3. The DynamoDB store serialises the whole model and was never affected.
- **The admin scope API can set a group.** Create and update on the scope endpoints now carry `group`; they had
  the same omission.

## [0.16.3], 2026-07-26

### Added

- **Scopes can be filed under headings on the consent screen.** `Scope.Group` (also `OidcScopeDescriptor.Group`
  and `ScopeSeedConfig.Group`) names a heading. Scopes that share one appear under it with a single checkbox
  that grants or declines the lot, and the box goes indeterminate when only some are ticked. The heading lists
  its contents even while collapsed, and expanding is for granting part of a group. A scope with no group stands
  alone as before, and grouping is presentation only: it never affects what is requested or granted. `Group` is
  returned in `scopeDetails` from `/consent/info`, and `ScopeSeedService` preserves a stored value when the seed
  omits it.

## [0.16.2], 2026-07-25

### Fixed

- **`Scopes__N__Emphasize` and `Scopes__N__Required` now take effect from configuration.** 0.16.1 carried these
  fields through `ProtocolSeedService`, but the `Scopes` configuration section is read by `ScopeSeedService`,
  whose `ScopeSeedConfig` had neither, so the two settings bound to nothing and were dropped silently while
  display names still arrived. Both are nullable, so an omitted flag preserves the stored value rather than
  resetting it.

## [0.16.1], 2026-07-25

### Added

- **The consent screen shows the wording scopes were registered with.** `OidcScopeDescriptor` gains
  `Description`, `Emphasize` and `Required`, and `ProtocolSeedService` now copies them into the scope store (the
  descriptor had none of these fields, so nothing a product configured could reach the consent UI).
  `/consent/info` resolves each requested scope through `IScopeStore` and returns a new `scopeDetails` array
  (`name`, `displayName`, `description`, `emphasize`, `required`) alongside the existing `scopes` names, so a
  login app built against an earlier host keeps working.

### Changed

- **The invented-label fallback is gone.** The consent screen used to build labels from the shape of the scope
  string, which produced "View your search" for a scope registered as "Search drawings and documents" and buried
  the read/write distinction. It now shows the registered display name, then built-in translations for the
  standard OIDC scopes (so a product need not register `openid`), then the raw name as a last resort. Emphasised
  scopes are weighted, descriptions appear beneath, and a scope registered as `Required` is locked like
  `openid`.

## [0.16.0], 2026-07-25

### Added

- **Users can approve a subset of the requested scopes on the consent screen.** Each scope is a checkbox, ticked
  by default, and only the ticked scopes are posted. `openid` is locked, because without it no `id_token` is
  issued. API scopes with no translation render as readable text ("View and change your tracked records")
  instead of the raw scope string. New strings are translated in all ten login-app locales.
- **The grant is narrowed to the user's answer instead of looping.** `ConsentData` gains `OfferedScopes`,
  recording what was offered next to what was granted, derived server-side from the authorize URL rather than
  trusted from the request body. `/connect/authorize` previously required every requested scope to be consented
  and re-prompted otherwise, which would have sent a client that always asks for its full set back to consent
  forever. It now prompts again only for a scope the user has never been shown, and the token response echoes
  the narrowed `scope` (RFC 6749 section 3.3). Grants written before this release have no `OfferedScopes` and
  fall back to the granted set, which reproduces the old behaviour.

## [0.15.3], 2026-07-25

### Changed

- **Dynamically registered clients now require consent.** `POST /connect/register` creates clients with
  `RequireConsent = true`. Previously they defaulted to `false`, so a user signing in to a self-registered
  client silently granted whatever scopes it had chosen (observed with an MCP client that registered with 13
  scopes including write access and never prompted the user). A self-registered client is the least vetted
  client in the system, so the consent screen is the only human check on it.
- **Existing dynamic clients are not changed.** The flag is set at registration, so a client that enrolled
  before this release keeps `RequireConsent = false` until it re-registers.

## [0.15.2], 2026-07-25

### Fixed

- **An empty audience list now means "unset", not "deny every resource".** `/connect/authorize` rejected
  `resource=` (RFC 8707) with `invalid_target` for any client whose `Audiences` list was empty. A dynamically
  registered client has no way to declare audiences (RFC 7591 has no such field), so none of them, and therefore
  no MCP client, could name the MCP server as the resource. A client with no declared audiences may now name any
  resource; a client that does declare them is still held to its allowlist at all three checks (authorize,
  code-grant token, token exchange). The `resource` value only narrows `aud`, and the resource server still
  validates that `aud` addresses itself.

## [0.15.1], 2026-07-25

### Added

- **Authorization-server metadata is also served at the RFC 8414 path.**
  `GET /.well-known/oauth-authorization-server` now returns the same document as
  `/.well-known/openid-configuration` (OIDC discovery is a superset of RFC 8414 metadata, so nothing diverges).
  OAuth-only clients, including MCP clients, which are told to try the RFC 8414 path first and are not obliged
  to fall back to OIDC discovery, could not discover a host that answered only the OIDC path.

## [0.15.0], 2026-07-25

### Added

- **The token-exchange transformer is told which client the subject token was issued to.**
  `ITokenExchangeSubjectTransformer.TransformAsync` receives a new `TokenExchangeContext` whose
  `SubjectClientId` is the `client_id` of the token being exchanged. The existing `client` argument is the
  client performing the exchange, which is a broker whenever a service exchanges a token it was handed, so a
  host could not previously attribute the action to the application the user actually authorised. The value
  comes from the subject token's validated claims (every Authagonal-issued token carries `client_id`), so it is
  not caller-asserted.

### Changed

- **Breaking: `ITokenExchangeSubjectTransformer.TransformAsync` gains a `TokenExchangeContext context`
  parameter** before the `CancellationToken`. Implementors must add it. The context is a separate record rather
  than a property on `OidcSubject`, because `OidcSubject` is persisted in auth codes and refresh tokens and is
  also built by hosts, where "the client that obtained the subject token" has no meaning.

## [0.14.0], 2026-07-24

### Added

- **Agentic auth: the building blocks for delegating a user's authority to AI agents** (docs:
  `docs/agentic-auth.md`). Every delegated token obeys
  `effective = admin ceiling ∩ user consent ∩ task request ∩ subject-token authority`, and authority
  only ever narrows per hop.
  - **Authority algebra** (`Authagonal.Core.Authority`): `AuthoritySet`/`AuthorityGrant`, a typed,
    RFC 9396-shaped (`authorization_details`) model with per-action `auto`/`ask`/`deny` policies and
    shape-typed constraints (allowlists ∩, numeric caps min, boolean gates AND; unknown members are
    preserved verbatim and fail closed). One `Intersect` implements the invariant everywhere;
    `AuthorityEvaluator` is the resource-side check. Property-tested never-widen.
  - **Agent registration** (`AgentProfile` + `IAgentProfileStore`, Table Storage + DynamoDB stores,
    auto-provisioned `AgentProfiles` table): a profile on a confidential client sets mode
    (delegated/service/both), the ceiling, sub-delegation depth, a token-lifetime cap, and the
    high-risk default (applied to `IConnectorCatalog`-flagged actions). Admin CRUD at
    `/api/v1/agents` incl. an `effective-grant` (ceiling ∩ consent) preview.
  - **Composite delegation** on the existing RFC 8693 exchange: a profiled client's exchange mints
    `sub` = user, `act` = agent (nested per hop, `actor_token` now accepted as corroboration), and an
    `authorization_details` claim carrying the intersection; introspection emits both; lifetime is
    additionally clamped by the profile. Sub-delegation requires depth budget from every actor already
    in the chain and attenuates by construction. Clients without a profile are untouched, though
    `authorization_details` now narrows plain exchanges too.
  - **Agent consent (the floor)** at `/consent/agents` (`agent_consent` grants): per (user, agent),
    stored pre-intersected with the ceiling and re-intersected at every mint, so admin narrowing takes
    effect immediately; revocation stops the next mint. No consent → `consent_required`.
  - **Just-in-time approvals**: an `ask`-policy action parks the exchange on
    `authorization_pending` + `approval_id` with device-flow poll semantics (`slow_down`,
    `access_denied`, `expired_token`; TTL `ApprovalLifetimeSeconds`, default 300). Users resolve at
    `GET /approvals` / `POST /approvals/{id}`; approvals are atomically single-use and bound to the
    request shape *and current policy state* (a ceiling edit invalidates instead of minting stale
    authority).
  - **Capability tickets** (`ICapabilityTicketService`): the ws-ticket generalized, opaque,
    short-TTL, atomically single-use handles over the grant store's conditional delete (closes the
    cache get-then-remove replay window). The BFF ws-ticket keeps its shared-cache contract.
  - **BFF authority chokepoint**: `BffUpstream.RequiredAuthority` ("type:action" pairs) makes the
    proxy evaluate the outgoing bearer's `authorization_details` before forwarding (403 on failure;
    never anonymous). `Authagonal.Bff` now references `Authagonal.Core`.
  - **Delegation-aware audit**: new default-interface `IAuthHook` members:
    `OnTokenIssuingAsync` (rich pre-mint gate), `OnDelegationMintedAsync` (full actor chain),
    `OnApprovalRequested/ResolvedAsync`, `OnAgentConsentChangedAsync`,
    `OnCapabilityTicketRedeemedAsync`. Existing hooks compile unchanged.
  - **`private_key_jwt` client authentication** (RFC 7523) for agent workloads:
    `OAuthClient.JwksJson`/`JwksUri` (nullable columns on both providers), assertion validation with
    `iss`=`sub`=`client_id`, token-endpoint audience, ≤10-min `exp`, and single-use `jti` replay cache
    over `IRevokedTokenStore`; advertised in discovery alongside
    `authorization_details_types_supported` (from the connector catalog).

## [0.13.4], 2026-07-24

### Changed

- **Duende migration writes the high-volume passes (users, external logins, MFA, refresh tokens) with
  bounded concurrency** instead of one-at-a-time. Table storage has no referential integrity and these
  entities are independent, so each pass now reads its rows sequentially then fans the writes out via
  `Parallel.ForEachAsync`, bounded by the new `Migration:MaxDegreeOfParallelism` (default 32) to stay
  under Azure Table's per-account throughput ceiling and off hot shared index partitions. A latency-
  bound ~51k-user migration drops from tens of minutes to a few. Counts stay exact (`Interlocked`);
  set the bound to 1 for the old sequential behaviour.

## [0.13.3], 2026-07-24

### Added

- **`Authagonal.Migration`: one-time Duende IdentityServer → Authagonal migration.** A new packable
  library carrying the migration engine, a leader-gated hosted runner, and CLI support (SqlClient stays
  in this package, out of every runtime consumer). `DuendeMigrationEngine` copies users (with claim
  folding: given_name/family_name/company/org_id onto first-class fields, email claims dropped, the rest
  to custom attributes), external logins, roles, scopes (ApiScopes + IdentityResources), clients
  (secrets tagged `SHA256$`/`SHA512$` by digest length, expired skipped), API-resource flattening,
  SAML/OIDC providers, SSO domains, MFA credentials (AuthenticatorKey + recovery codes), and optional
  refresh tokens; each pass idempotent and report-and-skip. `AddAuthagonalDuendeMigration(configuration)`
  wires a `BackgroundService` that runs the engine exactly once per configured `Version` (a
  `MigrationState` marker enforces run-once), gated on cluster leadership so a RollingUpdate's transient
  two-pod overlap can't double-run it; `DryRun` produces the full validation report without writing.
  `GET /admin/migration/status` exposes the marker + last report. Ids are preserved verbatim and host
  provisioning callbacks never fire for migrated users. The old `tools/Authagonal.Migration` console is
  renamed `tools/Authagonal.Migration.Cli` and now drives the shared engine.
- **`PasswordHasher` verifies tagged `SHA256$`/`SHA512$` client-secret digests** (fixed-time compare),
  so Duende-migrated client secrets authenticate. `TotpService.Base32Decode` (tolerant) and
  `RecoveryCodeService.HashForStorage` are exposed for the migration's MFA pass.

## [0.13.2], 2026-07-24

### Fixed

- **Mid-journey registrations/claims resume their journey after the verification click.** The
  flow's `returnUrl` now rides the verification token (optional 5th segment, security-stamp
  integrity like the rest) and is re-emitted on the `email_confirmed` login landing, so a
  registration or passwordless claim that began from an invite-accept continuation returns to
  the accept link after sign-in (including through the MFA "Not now" skip), instead of losing
  the returnUrl across the email hop and stranding on the account card with the invite never
  redeemed. Sanitization unchanged: the login page honors it only via resolveRedirect
  (same-origin or registered-app origins). Older 3/4-segment tokens stay valid.

## [0.13.1], 2026-07-23

### Fixed

- **`{param:guid}` constraint on BFF `ExchangeRoutes` patterns.** Version-prefixed APIs whose
  binding segment is positional (`/{apiver}/{project_id:guid}`) need the capture gated on GUID
  shape; without it a broad pattern captures literal-segment routes ("/v1/user/profile") and
  wrongly demands an exchange for them (403). Unknown constraints never match. The LAST
  placeholder names the exchange parameter; earlier ones act as positional wildcards.

## [0.13.0], 2026-07-23

### Added

- **`ITokenExchangeSubjectTransformer`**: host seam on the RFC 8693 exchange path for
  context-bound tokens (e.g. project/workspace tokens). Invoked after the subject is rebuilt from
  the validated subject token and scopes are narrowed, before the mint: the host validates any
  non-standard request parameters (now forwarded down from the token endpoint) against its own
  authority, forces binding claims via `AdditionalClaims`, and may SHORTEN the token lifetime
  (never lengthen; the service re-clamps to the subject token's expiry). Rejection surfaces as
  `invalid_target`. No-op default; register your own ahead of `AddAuthagonal`.
- **BFF context-token machinery**: `ITokenClient.ExchangeTokenAsync` (RFC 8693 with extension
  params); `AuthagonalBffOptions.TicketExchangeParams`, allowlisted `/ws-ticket` query params
  that bind the ticket to an EXCHANGED downscoped token instead of the session's primary access
  token (denied exchange → 403, no ticket); `AuthagonalBffOptions.ExchangeRoutes`, proxy routes
  (`/projects/{project_id}` style, one placeholder, prefix-matched) whose upstream calls ride a
  context-bound exchanged token, cached per (session, binding) for the token's lifetime.

### Fixed

- Token-exchange `resource`/`audience` rejection paths now have test coverage (`invalid_target`).

## [0.12.0], 2026-07-23

### Added

- **RFC 8693 token exchange** (`grant_type=urn:ietf:params:oauth:grant-type:token-exchange`) on both
  the Protocol and Server `/connect/token` endpoints, advertised in discovery. A client with the
  `token-exchange` grant presents one of this server's own access tokens as `subject_token` and
  receives a downscoped access token: requested scopes must sit inside both the subject token's
  scopes and the client's allowed scopes (no request → the intersection, minus `offline_access`);
  the exchanged token's lifetime never exceeds the subject token's remaining lifetime; custom
  claims are re-gated by the NEW scope set's `UserClaims` whitelists; `resource`/`audience` narrow
  `aud` to values pre-registered on the exchanging client. No refresh token is ever issued from an
  exchange, actor tokens are rejected (`invalid_request`), and client-credentials tokens (no `sub`)
  cannot be exchanged. Response carries `issued_token_type` per the RFC. Intended for minting
  short-lived tokens bounded to a narrow context (e.g. a single project) from a primary session
  token.
- **`AllowUninvitedJit` and `IsExternalConnection` are settable via `OidcProviders` config**, so
  config-seeded connections can opt into uninvited JIT provisioning / the external trust tier
  without the admin API.

## [0.11.0], 2026-07-23

Hardening + correctness release from the v0.10.0→HEAD review. New public surface (see Added) makes
this a minor bump.

### Security

- **BFF open redirect via backslash closed.** `SanitizeReturnUrl` accepted `/\evil.com`: browsers
  normalize `\`→`/`, turning it into a protocol-relative off-site redirect. It now mirrors ASP.NET
  `Url.IsLocalUrl` (a `/`-prefixed path is local only if the second char is neither `/` nor `\`),
  closing the `/login`, `/logout`, and `/logout-callback` return-URL sinks.
- **`prompt=login` is now enforced and no longer loops under PAR.** A pushed-authorization request
  carrying `prompt=login` looped until the `request_uri` expired without ever issuing a code, and an
  existing session could otherwise satisfy the prompt without re-authenticating. Sessions record
  `auth_time`, and `/connect/authorize` honors `prompt=login` only when the session is newer than the
  request (`auth_time >= request CreatedAt` for PAR), signing out any stale session first.
- **Passwordless-account claims can no longer mutate the victim account before verification.** A
  claim's profile/custom-attributes are STAGED and applied only when the fresh verification email is
  clicked; custom-attribute keys are whitelisted via `AuthOptions.ClaimAllowedAttributeKeys` (empty =
  allow all). Previously, knowing a federated account's email was enough to rename it and inject
  attributes that ride the real owner's tokens.
- **Upstream-federated refresh no longer mass-terminates sessions on a config fault.** Only an
  `invalid_grant` from the upstream revokes the local session; a rotated/misconfigured client secret
  (`invalid_client`) or other 4xx is treated as transient and the session survives.
- **Connection trust tier.** An OIDC connection can be marked external (`IsExternalConnection`); the
  first-party-only flags (`UseUpstreamSubjectAsUserId`, `AutoLinkExistingByEmail`) are then neutralised
  even if set, so a misconfiguration can't hand an external IdP an account-takeover lever. Defaults to
  first-party; existing connections are unchanged.
- **`auth_time` is now minted on every sign-in** (password, OIDC, SAML). It was advertised in discovery
  and the token passthrough allowlists but never set, so id_tokens never carried it.

### Added

- **`IUpstreamRefreshTokenStore`**: a durable per-`(user, connection, session)` store for the upstream
  federated refresh token, so every RP grant in a session reads and rotates one shared token instead of
  pinning a login-time cookie copy that dies after the upstream one-time-rotates it. Azure Table +
  DynamoDB implementations, token encrypted at rest. Only active when `RevalidateOnRefresh` is on.
- **`AllowUninvitedJit` on OIDC connections** (default off), matching the existing SAML flag:
  self-service auto-provisioning of an uninvited allowed-domain user, tagged with `federated_connection`.
- **`AuthOptions.ClaimAllowedAttributeKeys`**: whitelist for the custom-attribute keys a passwordless
  claim may carry onto the account.
- **BFF ws-ticket redemption:** `WsTicketKey` is now public and `TryRedeemWsTicketAsync` ships the
  single-use get-then-delete (documenting the residual replay window).
- **`login_hint` is forwarded to OIDC upstreams** on the straight-to-IdP prefill path (previously only
  SAML honored it).

### Fixed

- **MFA credential deletion propagates storage faults** instead of swallowing them; the WebAuthn
  credential-id parse is extracted to a shared `MfaCredential.TryGetWebAuthnCredentialId`.
- **TableTicketStore lifecycle:** 404-swallow on removes (no more 500 on a double logout/revoke race),
  expired sessions hidden from listings, and a lazy sweep of a user's expired sessions on new-session store.
- **Registered-app absolute returnUrls** are honored on the login-app skipMfa / sso_required / MFA-setup
  paths (they were silently dropped to `/`).
- **`ReprovisionAsync` gets a default interface implementation** so adding it no longer source-breaks
  external `IProvisioningOrchestrator` implementors.
- **`accountCreated` / `emailVerified` translated** into all locales (were English-only via fallback).
- BFF proxy prefix match respects segment boundaries; admin bulk MFA-status runs bounded-parallel and
  reports truncation; admin OIDC `InteractionPath` requires a leading `/`; plus comment/casing/doc nits.

### Changed

- **Removed the Klingon (`tlh`) novelty locale.**
- **Consumer product names removed** from XML doc comments and the NuGet `<Authors>` package metadata.
- **Federation JIT gate extracted** to a shared `FederationJitPolicy` used by both the OIDC and SAML
  callbacks, so the two protocols can't drift.
- **Release tooling:** CHANGELOG backfilled (0.10.11–0.10.29); `tag.sh` now gates on `dotnet build`/
  `dotnet test` + the login-app typecheck before tagging, and accepts an explicit version; line endings
  normalised to LF.

## [0.10.29], 2026-07-23

### Security

- **Passwordless-account claims re-prove inbox ownership (breaking).** Registering the email of an
  existing federated (credential-less) account no longer sets a usable password immediately: the
  credential is staged and only activated once the account's own email-verification link is clicked.
  Knowing a federated user's email can no longer be turned into an immediate sign-in as that user.

## [0.10.28], 2026-07-23

### Added

- **Registration abort-shielding.** Registration and downstream provisioning run to completion even
  if the browser disconnects mid-request, so an account can't be left half-provisioned.
- **Straight-to-IdP for hinted SSO-domain emails.** An authorize request whose `login_hint` email
  belongs to an SSO-governed domain redirects directly to that IdP instead of the login card.

### Fixed

- `TestProvisioningOrchestrator` implements `ReprovisionAsync`: a test-double gap (missed in
  0.10.24) that left the test project non-compiling for 0.10.24–0.10.27.

## [0.10.27], 2026-07-23

### Fixed

- Client seeding binds `InitiateLoginUri`, `ClientUri`, and `IsDefaultApplication`.

## [0.10.26], 2026-07-23

### Fixed

- Login `continueDestination` falls back to the tenant default application when none is specified.

## [0.10.25], 2026-07-23

### Added

- **Registered-app return URLs.** Absolute returnUrls for registered applications are honored
  (resolved via `resolveRedirect`), plus email-verified / account-created notices on the login app.

## [0.10.24], 2026-07-22

### Added

- **Reprovision on passwordless-account upgrade.** An account claimed via passwordless upgrade is
  re-provisioned downstream (`ReprovisionAsync`) so the downstream app sees the claim's signup
  context (e.g. org name), which a plain re-provision would skip.

## [0.10.23], 2026-07-22

### Added

- **`AllowPasswordlessAccountClaim`** (opt-in, default off): registering the email of an existing
  credential-less (federated/JIT) account claims it by setting a password and provisioning, instead
  of returning the enumeration-neutral duplicate response. (Superseded by the 0.10.29
  re-verification gate.)

## [0.10.22], 2026-07-22

### Fixed

- **MFA credential deletion clears its WebAuthn index row**: no stale credential-id → user pointers.

## [0.10.21], 2026-07-22

### Added

- **Bulk MFA-enrollment status endpoint** for admin directory badges.

## [0.10.20], 2026-07-22

### Added

- **Invite-vouched email verification.** A provisioning handler can vouch an email as verified,
  skipping the verification email; and the signed-in "dead-end" card now offers a continue path.

## [0.10.19], 2026-07-22

### Fixed

- Register-page password checklist updates live and disappears once the policy is satisfied.

## [0.10.18], 2026-07-22

### Fixed

- **Per-login BFF correlation cookie.** Concurrent logins no longer clobber each other's correlation
  state: the cookie is keyed per login `state`.

## [0.10.17], 2026-07-22

### Fixed

- Persist OIDC connection `InteractionPath` in the Azure table entity (0.10.15 regression).

## [0.10.16], 2026-07-22

### Fixed

- Fill missing `consent` / `grants` / `mfaTooManyAttempts` login-app translations.

## [0.10.15], 2026-07-22

### Added

- **OIDC connection `InteractionPath`.** Render a login-app interstitial (e.g. a share-link
  name/terms form) before `idp_hint` federation.

## [0.10.14], 2026-07-22

### Fixed

- Localize password-policy rule labels on the register page.

## [0.10.13], 2026-07-22

### Added

- **`AllowUninvitedJit`** (SAML): auto-provision an uninvited domain user on SSO login when the
  connection opts in.

## [0.10.12], 2026-07-22

### Added

- **`prompt=login` at the authorize endpoint.** Honor the OIDC `prompt=login` request to force
  re-authentication. (Enforcement and the PAR-loop fix landed later: see [0.11.0].)

## [0.10.11], 2026-07-21

### Added

- **Upstream-federated refresh.** Optionally revalidate a federated session against its upstream IdP
  on token refresh (`RevalidateOnRefresh`).
- **Provisioning attributes through federation.** Carry invite/provisioning context (whitelisted
  params) through federation into JIT provisioning (invite-only).

### Fixed

- Federation loop-breaker reads the live query; a hard auth failure returns `access_denied` to the
  relying party.

## [0.10.10], 2026-07-21

### Added

- **BFF `/logout` accepts an allowlisted `returnUrl`** (same allowlist as `/login`). It is carried
  through the RP-initiated `end_session` round trip via `state`, so it survives the auth host
  clearing its SSO cookie, and echoed back onto a new registered `{BasePath}/logout-callback`
  endpoint, which re-validates and redirects. Enables "abandon the current session, then land back
  here" flows (e.g. a signed-in user opening a guest share link that must be claimed as a different
  identity). The callback URL must be registered as a `post_logout_redirect_uri` for the BFF client.

## [0.10.9], 2026-07-21

### Added

- **`AutoLinkExistingByEmail` on OIDC federation connections** (default off): link a federated
  identity to an existing local account matched by email even without AllowedDomains vouching.
  For trusted first-party connections whose email assertions are inbox-verified (share-link
  providers, where the downstream host pre-creates the local account itself).

### Fixed

- **Federation failure redirect loop**: a failed federation round bounced back to `/connect/authorize`
  with error params appended, which re-federated on the idp_hint forever ("too many redirects").
  The authorize endpoint now returns the federation error to the relying party's validated
  redirect_uri per OAuth.

## [0.10.8], 2026-07-21

### Fixed

- **Protocol: `AdditionalClaims` now ride the id_token as well as the access token.** For an
  embedded provider federating into a full Authagonal host, the id_token is what the downstream
  host reads claims from (`federated:*` capture): access-token-only claims like a share-link
  token vanished at the federation boundary.

## [0.10.7], 2026-07-21

### Fixed

- **Protocol: authorize now runs the configured `AuthenticationScheme` explicitly.** It previously
  only inspected the default-scheme-populated `HttpContext.User`, so a host whose registered scheme
  is not its default (e.g. an API host with a bearer-stack default registering a purpose-built
  scheme for the embedded provider, like a share-link handler) could never authenticate: every
  authorize went straight to the scheme's challenge. The resolved principal is also what the
  subject resolver now receives.

## [0.10.6], 2026-07-21

### Added

- **Bff: `AllowAnonymousProxyRequests`** (default off): the token-injecting proxy forwards
  session-less (or dead-session) requests to the upstream WITHOUT an Authorization header instead of
  rejecting them with 401, classic SPA semantics where the API's own auth decides, so
  `[AllowAnonymous]` endpoints (share-link fetch/peek) work signed-out while protected endpoints
  still return their own 401. The anti-forgery header remains required.

## [0.10.5], 2026-07-21

### Fixed

- **Bff: array claims survive `/bff/user`**: repeated id_token claim types (`roles`, `groups`)
  are now space-joined into the session claim map; previously only the first value survived, so a
  multi-role user lost everything after their first role.

## [0.10.4], 2026-07-21

### Changed

- **`OidcSubject` is now a `record`** (was a sealed class; same shape, adds value equality). Lets a
  host DECORATE the registered `IOidcSubjectResolver` and overlay fields with a `with` expression,
  e.g. enriching subjects with live org context from an external system of record on every
  authorize/refresh, without hand-copying (and silently dropping) the remaining fields.

## [0.10.3], 2026-07-21

### Added

- **Per-connection MFA challenge control** (`ChallengeMfaAfterLogin`, SAML + OIDC connections,
  default `true`): whether users are still routed through the LOCAL MFA challenge after this
  connection authenticates them (F42). `false` = the tenant trusts the upstream IdP's own MFA as
  the second factor: federation signs the session in `mfa_authenticated` without a local
  challenge. Threaded through config seed, admin create/update DTOs and the Azure/Dynamo stores
  (persisted in the negative, so pre-existing rows keep challenging).
- **`Scopes[]` config seeding** (`ScopeSeedService`): register custom scopes (name, display name,
  `UserClaims`, discovery visibility) from configuration at startup, mirroring `Clients[]`; they
  appear in `scopes_supported` and are ready for per-scope claim release.
- **`BackchannelLogoutUri` on `Clients[]` seed entries**: config-seeded clients can now register a
  back-channel logout endpoint (previously only dynamic registration could), e.g. a BFF's
  `/bff/backchannel-logout`.

## [0.10.2], 2026-07-21

### Added

- **Bff: websocket tickets** (`AuthagonalBffOptions.WsTicketsEnabled`, off by default): `GET
  {BasePath}/ws-ticket` mints a short-lived (default 30s), single-use ticket bound to the session's
  refreshed access token, stored in the shared distributed cache under `agbff:wst:{ticket}`. A browser
  websocket handshake can't carry a bearer or custom headers, so the SPA fetches a ticket (anti-forgery
  header required), puts it on the connect URL, and the API host exchanges + deletes the cache key to
  authenticate the socket. Requires a shared cache (Redis): the in-memory default can't serve another
  process. The ticket must never be written to client storage: fetch, connect, drop.

## [0.10.0], 2026-07-20

### Added

- **One BFF can serve many tenants.** `AuthagonalBffOptions.TenantQueryParam` (`tenantQueryParam` in
  `@authagonal/bff`) switches the BFF into multi-tenant mode: `/bff/login?<param>=acme` selects the tenant, a
  registered `IBffTenantResolver` returns a `BffTenantConfig` (`TenantKey`, `Authority`, `ClientId`,
  `ClientSecret`, `Scope`) for it, and the key is stored on the session (`BffSession.TenantKey`) so refresh and
  logout re-resolve the same tenant. The correlation cookie carries the key through the login handshake.
- **Back-channel logout resolves the tenant from the token issuer.** `IBffTenantResolver.ResolveByIssuerAsync`
  (`resolveByIssuer` in Node) maps the `iss` of a logout token to a tenant, since a back-channel request carries
  no session cookie. OIDC metadata and signing keys are now cached per authority in `BffOidcConfig`, so many
  tenants do not share one discovery document.
- **Single-tenant hosts are unaffected.** The default `StaticBffTenantResolver` returns the one configured
  tenant, and `Authority`, `ClientId` and `ClientSecret` are only required when `TenantQueryParam` is unset. The
  Node package `@authagonal/bff` mirrors the .NET seam (`IBffTenantResolver`, `BffTenantConfig`,
  `StaticBffTenantResolver`, `tenantResolver`).

### Changed

- **`ITokenClient` and `BffOidcConfig.GetAsync` take the resolved tenant.** `ExchangeCodeAsync`, `RefreshAsync`
  and `RevokeAsync` gain a leading `BffTenantConfig tenant` parameter, and `BffOidcConfig.GetAsync` takes an
  `authority`. This only affects hosts that implement or call these internals directly; configuring the BFF
  through `AuthagonalBffOptions` is unchanged.

## [0.9.1], 2026-07-19

### Added

- **Opt-in server-side session self-management.** A new `IUserSessionRegistry` seam (Core) lets a host that
  registers an `ITicketStore` also let users list and revoke their own sessions. `/api/auth/sessions` (GET,
  DELETE, revoke-others) lights up when a registry is registered and is inert otherwise; the cookie
  `SessionStore` is wired through a `PostConfigure` opt-in. The account page gains an "Active sessions" section
  that hides when the tenant does not track sessions.

### Changed

- **BREAKING: JIT provisioning now defaults off, and the SAML admin DTOs use the positive flag.** New OIDC and
  SAML connections default to JIT off. The OIDC admin create DTO gains `JitProvisioningEnabled` (previously it
  never set the flag, so new OIDC connections were stuck off and could not be enabled), and the SAML create and
  update DTOs move from `DisableJitProvisioning` to `JitProvisioningEnabled`. Existing stored rows keep
  provisioning through the entities' negative-form column (the Core `DisableJitProvisioning` alias), so there is
  no backfill and nothing stops working.
- **`@authagonal/bff` package metadata** (version, `exports`, `files`) pinned from the initial publish. The
  published version is still driven by the release tag.

## [0.9.0], 2026-07-18

### Added

- **`@authagonal/bff`, the Node twin of `Authagonal.Bff`.** The same protocol (confidential OIDC client,
  server-side session, httpOnly cookie) as Express and Next adapters, wired into `release.yml` as a parallel npm
  publish job.
- **Token-injecting proxy.** `{basePath}/api/**` forwards to configured upstreams with the session's refreshed
  access token attached as a bearer, the session cookie stripped and path and query preserved; it requires the
  anti-forgery header. In .NET it is `BffProxy` with an `Upstreams` option; in Node it is a shared
  `authorizeProxy` with native streaming forwards in both adapters.
- **Browser client.** `@authagonal/bff/client` (`createBffClient`: CSRF fetch, `login`, `logout`, `getUser`,
  `apiFetch`) and `@authagonal/bff/react` (`useUser` hook; React is an optional peer).

## [0.8.2], 2026-07-18

### Fixed

- **Back-channel logout sent nothing on multi-tenant hosts.** The emit resolved the grant, client and key stores
  from a background scope, which has no tenant context, so resolution threw and was swallowed. Grants and
  clients are now resolved and the logout tokens signed synchronously in the request, with only the HTTP POSTs
  fired in the background (they need just the singleton `IHttpClientFactory` and the built tokens).

## [0.8.1], 2026-07-18

### Fixed

- **Host startup crash on the email-config diagnostic.** `UseAuthagonal`'s "no email sender configured" warning
  resolved `IEmailService` from the root provider, which threw for integrators whose `IEmailService` is
  tenant-scoped and crashed the host on boot. It now resolves inside a scope and swallows failures; the
  diagnostic is best effort and never blocks startup.

## [0.8.0], 2026-07-18

### Added

- **`Authagonal.Bff`, a Backend-for-Frontend for SPAs.** A confidential OIDC client that runs the
  authorization-code and PKCE flow server-side, keeps access and refresh tokens in a server-side session, and
  exposes only an httpOnly cookie to the browser. Includes login, callback, user and logout routes,
  single-flight rotation-aware refresh, and an OIDC back-channel-logout consumer. The host seams are
  `IBffSessionStore` (a distributed-cache implementation ships), `ICookieProtector` and `ITokenClient`. Wired
  into the solution and `release.yml`.

### Fixed

- **Back-channel logout never sent a logout token.** The `end_session` emit ran in a `Task.Run` using the
  request's service provider after the response returned, so the disposed scope threw `ObjectDisposedException`,
  which was swallowed. The singleton `IServiceScopeFactory` is now captured first (a multi-tenant gap remained,
  fixed in 0.8.2).

## [0.7.11], 2026-07-16

### Added

- **`ShowOnLogin`** on OIDC federation connections (default `true`): when `false`, the connection is
  reached only via an explicit `idp_hint` and is **not** rendered as a "Continue with {name}" button on
  the login page. For a bounded, machine-triggered connection such as a share-link / guest-OIDC provider
  a login button makes no sense. Threaded through config seed + the Azure Table store; persisted in the
  negative (`HiddenFromLogin`) so existing stored connections default to shown. The `/api/auth/providers`
  payload now filters on it alongside the existing domain-routed check.

## [0.7.10], 2026-07-16

### Added

- **`UseUpstreamSubjectAsUserId`** on OIDC federation connections: when set, a JIT-provisioned federated
  user's local id is the upstream `sub` rather than a fresh GUID, so a trusted first-party connection
  (e.g. a share-link / guest-OIDC provider) keeps the local `sub` equal to the downstream RP's own user
  id. Threaded through config seed + Azure/Dynamo stores. Do NOT enable for arbitrary external IdPs.
- OIDC provider config seed now honours `JitProvisioningEnabled`, `UseUpstreamSubjectAsUserId`,
  `PassthroughParams` and `SessionExpClaim` (previously dropped by `ProviderSeedService`).

### Changed

- **JIT provisioning is now OFF by default.** Renamed the per-connection `DisableJitProvisioning`
  (negative sense) to `JitProvisioningEnabled` (positive) on `OidcProviderConfig` / `SamlProviderConfig`,
  keeping `DisableJitProvisioning` as an inverting alias for back-compat. The stored column/blob is
  unchanged, so existing STORED connections keep their behaviour (an old `DisableJitProvisioning=false`
  reads back as JIT-on): only the C# default flips, which affects config-seeded connections. A
  connection must now explicitly opt in to auto-provisioning of unknown federated users.

## [0.7.9], 2026-07-16

### Added

- **AWS provider parity**: `DynamoUserStore` now implements the full modern `IUserStore` surface: PII document encryption + blind-index lookup keys via the `IFieldCipher`/`IIndexTokenizer` seams (with plaintext dual-read and reindex/migration backfills), native cursor paging, id/login-state enumeration for retention sweeps, email-domain search, and attribute-only login stamps. New `AddAuthagonalAwsStorage(...)` one-call composition (DynamoDB + Secrets Manager + S3 DataProtection). The AWS lane is now covered by DynamoDB-Local integration tests (stores, crypto, clustering).
- **Email auto-wire**: the built-in Resend sender activates when `Email:ResendApiKey` is configured; `UseAuthagonal` warns at startup when mail would be discarded while the confirmed-email login gate is on.

### Fixed

- **Back-channel logout never notified relying parties**: the logout-token `events` claim used an anonymous object, which the JWT handler cannot serialize (IDX11025); the per-client catch swallowed the failure, so every RP was counted as failed and no request was ever sent. Both the internal fan-out and end-session mints are fixed and now covered by tests that observe the real HTTP fan-out.
- **Admin token mint issued a refresh token unconditionally**: `POST /api/v1/token` now issues one only when `offline_access` is requested and the client allows offline access.
- `appsettings.json` shipped dead SendGrid email keys; replaced with the real `Email:ResendApiKey`/`SenderEmail`/`SenderName`.

### Documentation

- Full refresh of the GitHub Pages docs against the current source, with the CHANGELOG backfilled from 0.4.1 and the dead `Authagonal.Storage` package references corrected to `Authagonal.AzureProvider`.
- All six non-English locales (de, es, fr, pt, vi, zh-Hans) brought to full parity with the English docs.

## [0.7.8], 2026-07-15

### Added

- **Logo background per theme**: `lightLogoBg` and `darkLogoBg` in branding put a background behind the logo. Unset leaves it as before.

### Fixed

- **Back to sign in from the MFA challenge**: the link led to a wrong path and lost the return URL.

## [0.7.7] – [0.7.8], 2026-07-15

### Fixed

- **MFA challenge burn**: a wrong TOTP/recovery/WebAuthn code no longer consumes the one-time challenge; the code is validated first and the challenge is consumed only on success, with a bounded retry budget (5 attempts) before it burns. Fixes the "first typo traps you on the MFA page" bug.
- **MFA page escape**: the hosted MFA challenge page has a persistent "Back to sign in" link, and its back-links preserve the return URL.

### Added

- **Login logo background chip**: optional per-mode (`lightLogoBg`/`darkLogoBg`) background behind the login logo so white/transparent artwork stays visible on light cards. Non-regressive when unset.

## [0.7.6], 2026-07-15

### Fixed

- **AWS provider package restores again**: its `Microsoft.Extensions` abstraction references now float on `10.*`, fixing a package downgrade error that failed packing and publishing.

## [0.7.5] – [0.7.6], 2026-07-15

### Fixed

- **Login-page CSP**: the server-inlined boot payload is now a non-executable `<script type="application/json">` tag (no longer blocked by `script-src`), and `font-src 'self' data:` allows inlined font subsets.
- **Packaging**: `Authagonal.AwsProvider` floats its `Microsoft.Extensions.*.Abstractions` references on `10.*`, fixing the NU1605 that blocked the whole NuGet publish. Note: the v0.7.5 NuGets were never published because of that failure (only npm went out), use v0.7.6 as the effective release.

## [0.7.4], 2026-07-15

### Added

- **Encrypted SAML assertions and signed requests**: a SAML connection created through the admin API gets its own SP keypair, used to decrypt assertions (AES-GCM is not supported) and to sign requests when the IdP or `SignAuthnRequests` asks. Earlier connections have no keypair.
- **SAML single logout**: `/saml/{id}/logout` and `/saml/{id}/slo` handle SP and IdP initiated logout, and SP metadata publishes the logout endpoints and certificates.

## [0.7.3] – [0.7.4], 2026-07-14 → 07-15

### Added

- **SAML vendor-quirk readiness**: pasted-metadata support with a condensing parser (vendor metadata routinely exceeds storage limits), friendly-name + OID attribute aliases, multi-valued group attributes, per-connection `NameIdFormat` (including ADFS-safe omission), signature-failure metadata refetch, and the post-login return URL riding the stored AuthnRequest instead of RelayState.
- **SAML SP keypair**: per-connection self-signed SP certificate: signed AuthnRequests (auto-enabled when the IdP wants them), `EncryptedAssertion` decryption (RSA-OAEP/1.5 + AES-CBC/3DES; AES-GCM is not supported by .NET's `EncryptedXml` and reports a clear error), and SP metadata publishing signing + encryption key descriptors.
- **SAML Single Logout**: SP-initiated `/saml/{id}/logout` and IdP-initiated `/saml/{id}/slo` (Redirect + POST bindings), with session-bound safety for unsigned IdP logout requests.

## [0.7.2], 2026-07-13

### Changed

- **BREAKING: custom grant stores must add `TryMarkConsumedAsync`**: `IGrantStore` gains it with no default implementation.

### Security

- **Refresh tokens and device codes are single use under concurrency**: the grant is consumed atomically.
- **OIDC needs an allowed domain to attach to an existing account**: the connection's `AllowedDomains` must include the email's domain, and `email_verified` alone is no longer enough.
- **Federated sign-in honours local MFA**: SAML and OIDC users who are enrolled in or required to use MFA now get the local challenge or setup.
- **Open redirects closed**: return URLs containing a backslash are rejected, and authorize errors no longer redirect to an unregistered `redirect_uri` for a missing, unknown or disabled client.
- **Tighter OIDC and SAML handling**: state is bound to the browser and used once, userinfo must match `sub`, only standard scopes are sent upstream, and SAML metadata is cached per metadata URL.
- **MFA recovery code hashes are encrypted at rest**: through `ISecretProvider`, and existing codes still verify.

### Fixed

- **Protocol and provisioning fixes**: fast device token polling gets `slow_down`, SCIM group PATCH handles member removal and replacement, SSO icon URLs are saved in Table Storage, and removing expired grants writes backup tombstones.

## [0.7.1], 2026-07-12

### Added

- **"Your data" on the account page**: users can download their data or request account deletion, with a 30 day cancel link. The library server does not serve the two endpoints it calls (`/api/v1/account/export` and `/api/v1/account/erasure`), so the host must.

## [0.7.0] – [0.7.2], 2026-07-12 → 07-13

### Added

- **Cursor-paged user listing**: `IUserStore.ListPageAsync`/`ListByScimClientPageAsync` with native continuation tokens; SCIM listing uses cursor pagination and SCIM `eq` filters resolve via blind-index point lookups.
- **`IUserStore.EnumerateLoginStatesAsync`**: a non-PII login-state stream for retention sweeps.
- **GDPR "Your data"**: self-service data export and account-deletion request on the hosted account page.

### Security

- **OIDC/federation + grant-store hardening (F32–F48)**: atomic grant consumption (`TryMarkConsumedAsync`), recovery-code encryption at rest, open-redirect fixes (backslash bypass; disabled/unknown-client redirect guard on both authorize endpoints), upstream-IdP scope filtering, federated logins now route MFA-enrolled users through the MFA challenge, device-flow `slow_down`, OIDC state atomicity + subject consistency checks, and tombstone-first expired-grant removal.

## [0.6.6], 2026-07-12

### Fixed

- **Restore keeps column types**: backups record type annotations, so strings that look like GUIDs or dates restore as strings.
- **Restore applies deletions**: tombstones are applied after the data, so deleted rows do not come back. This is on by default through `RestoreOptions.ApplyTombstones`.
- **Changes near a backup boundary are not missed**: incremental backups allow a 5 minute clock skew margin, tombstones are written before the delete, and their time comes from the storage clock.

## [0.6.5], 2026-07-12

### Added

- **Caller-chosen backup id**: merge and rollup take an optional `newBackupId`.

### Fixed

- **Missing tables are now backed up**: email domains, email local-part prefixes, SCIM group role mappings and provisioning apps were not in the default backup set, and are now in it and in the change-logged sets.

## [0.6.4], 2026-07-12

### Fixed

- **Incremental backup keeps keys containing `|`**: such keys were split in the wrong place, silently dropping rows and writing wrong tombstones. The change log now stores both keys in their own columns.

## [0.6.3], 2026-07-11

### Fixed

- **Novelty locale left out of default language pickers**: Klingon (`tlh`) is listed only when `branding.languages` names it, and `?lng=tlh` still works. The account page picker now honours `branding.languages`.

## [0.6.2], 2026-07-11

### Added

- **Login boot payload can be inlined**: the login app uses `window.__AUTHAGONAL_BOOT__` (branding and providers) when a host puts it in the page, and `AuthEndpoints.BuildProvidersResponseAsync` is public to build it.

### Changed

- **Faster provider list**: its two reads now run concurrently.

## [0.6.1], 2026-07-10

### Added

- **Full-scan backup backstop**: `BackupOptions.WatermarkOverride` lets a host schedule a full scan to catch changes the change log missed, and the manifest records which tables used the change log.

### Fixed

- **Merges no longer drop recreated rows**: a tombstone is applied during merge or rollup only if it is not older than the row, so a row deleted and then created again survives.

## [0.6.0] – [0.6.6], 2026-07-10 → 07-12

### Added

- **Change-log-driven incremental backups**: stores write every mutation to a change-log so incremental backups point-read changed rows instead of full-table scans. Opt-in via `BackupOptions.ChangeLoggedTables`; a daily full-scan backstop guarantees coverage. Includes the F24 restore-chain correctness cluster: exact EDM type round-trips, restores apply tombstones, a clock-skew margin on incremental filters, and tombstone-first delete ordering in every store.
- **Server-inlinable login boot payload**: the host can inline branding + providers as a JSON script tag to save a round-trip.

### Changed

- **BREAKING: `ITombstoneWriter` → `IChangeWriter`**: the change-log seam gained upsert capture (`WriteUpsertAsync`/`WriteUpsertBatchAsync`) and was renamed. Implementations and registrations must follow.

## [0.5.1], 2026-07-10

### Changed

- **Storing a grant with no key throws**: `TableGrantStore.StoreAsync` now raises `ArgumentException`.

### Security

- **Used refresh tokens could be replayed**: with the Table Storage grant store, since 0.4.30 the consumed marker was never saved on rotation, so an old refresh token stayed usable.

### Fixed

- **Device sign-in and refresh retries work again**: with the Table Storage grant store, since 0.4.30 an approved device stayed `authorization_pending`, and a refresh retried within the grace window got an empty refresh token.

## [0.5.0] – [0.5.1], 2026-07-10

### Changed

- **BREAKING: OIDC endpoint plumbing deduplicated into `Authagonal.Protocol`**: discovery/JWKS/OAuth-error models moved to `Authagonal.Protocol.Endpoints`; embeddable hosts map them via `MapAuthagonalProtocolEndpoints`.

### Fixed

- **Grant re-key on re-store**: fetched grants are re-keyed before persisting, restoring device approval + refresh rotation (the store never persists the plaintext handle).

## [0.4.41], 2026-07-10

### Changed

- **Fewer round trips with encryption on**: blind index tokens for a profile write, delete or search are computed in one batch, as is login encryption, and search point reads run in parallel.

## [0.4.40], 2026-07-07

### Added

- **Provisioning app API keys encrypted at rest**: `TableProvisioningAppStore` takes an optional `IFieldCipher`, and `MigrateProvisioningAppsAsync` backfills existing keys, with a dry run.

## [0.4.39], 2026-07-07

### Added

- **External logins encrypted at rest**: with a tokenizer and cipher, external login rows are keyed by token and the provider key and display name are encrypted. `IUserStore.MigrateUserLoginsAsync` backfills existing rows, with a dry run.

## [0.4.38] – [0.4.41], 2026-07-07 → 07-10

### Added

- **Encryption backfills**: legacy plaintext `UserExternalIds` index rows re-keyed; `UserLogins` and provisioning-app API keys encrypted at rest with backfills.

### Changed

- **Perf**: blind-index tokenization + login encryption batched into single Vault round-trips.

## [0.4.37], 2026-07-06

### Added

- **The originating app is remembered through sign-up and password reset**: register and forgot-password take a return URL, email confirmation leads back to that app after sign-in, and the reset page offers a link to continue to it.

## [0.4.36], 2026-07-06

### Fixed

- **Back to app button is styled**: on the account page it asked for a button variant that does not exist, and now uses the secondary style.

## [0.4.35], 2026-07-06

### Added

- **Back to app from hosted pages**: clients gain `InitiateLoginUri` and `IsDefaultApplication`, the new `GET /api/auth/apps` lists them for a signed-in user, and the account page links back to them.

### Changed

- **Client home URLs are validated**: the admin API rejects a `client_uri` or `initiate_login_uri` that is not absolute HTTPS (HTTP is allowed for loopback).

### Fixed

- **Language pickers list every locale**: they are now built from the locale registry. The footer picker was missing Hindi and Afrikaans, and the account page was also missing Arabic.

## [0.4.34], 2026-07-06

### Added

- **`IAuthHook.OnMfaVerifyFailedAsync`**: fires when a TOTP code, recovery code or WebAuthn assertion fails, including passwordless passkey sign-in. The default does nothing.

## [0.4.33], 2026-07-05

### Added

- **Email starts-with search under tokenization**: an index of email local-part prefixes restores it for the part before the `@` when the host passes the new table to the store. Existing users need `ReindexUserAsync`.

## [0.4.32], 2026-07-05

### Changed

- **Email domain index is spread across 16 buckets**: writes for one large domain no longer land in a single partition. Searches still read the older unbucketed rows.

## [0.4.31], 2026-07-04

### Added

- **`IUserStore.RecordSuccessfulLoginAsync`**: login records success through it, and `TableUserStore` writes only the authentication columns instead of decrypting and re-encrypting the whole user.

### Changed

- **Batched field encryption**: `IFieldCipher` gains `ProtectManyAsync` and `ResolveManyAsync`, so a user's personal fields can be handled in one Vault round trip.

## [0.4.30], 2026-07-03

### Security

- **Raw token handles are no longer stored**: the Table Storage grant store stops persisting the handle, so grants read back have an empty `Key`.
- **Grant data can be encrypted at rest**: the Table Storage and DynamoDB grant stores encrypt it when given an `IFieldCipher`. Existing plaintext grants still read.

## [0.4.29], 2026-07-03

### Added

- **`IUserStore.EnumerateUserIdsAsync`**: a paged stream of user ids for running backfills. The default implementation yields nothing.

### Changed

- **Faster name index writes**: they now run concurrently.

### Fixed

- **One undecryptable user no longer fails a user list**: `ListAsync` and `ListByScimClientAsync` skip the row and return the rest.

## [0.4.28], 2026-07-03

### Fixed

- **A failed user update no longer strands the user**: `UpdateAsync` writes the new email, domain and name index rows before deleting the old ones. Before, a failure part way could leave the user unfindable or unable to sign in.

## [0.4.27], 2026-07-03

### Fixed

- **Creating a Vault HMAC key works**: the request now sends the key size. It previously returned a server error, which broke email lookup and login with tokenization on.

## [0.4.26], 2026-07-03

### Added

- **Blind indexes for user lookups**: when the host supplies an `IIndexTokenizer` to `TableUserStore`, the email and external id indexes are keyed by token, not plaintext, and existing plaintext index rows are still read. `VaultTransitClient` gains keyed HMAC, single and batched.
- **Encrypted email and names**: with an `IFieldCipher` on `TableUserStore`, email, normalized email, first name and last name are also encrypted at rest. `IUserStore.ReindexUserAsync` backfills existing users.
- **Search by email domain and name prefix**: `IUserStore.SearchByEmailDomainAsync` is new, implemented by `TableUserStore` only (other stores return nothing), and name prefixes of 2 to 16 characters are searchable through tokenized indexes. The domain index needs its table passed to the store.

### Changed

- **Email prefix search stops under tokenization**: with an index tokenizer configured, email lookup is exact match only.

## [0.4.25], 2026-07-03

### Added

- **Field encryption seam for user profile data**: when the host supplies an `IFieldCipher` to `TableUserStore`, phone, company name and custom attributes are encrypted at rest. Existing plaintext rows still read, and the default cipher changes nothing.

## [0.4.24], 2026-07-03

### Fixed

- **Symmetric Vault Transit keys can be read**: reading an `aes256-gcm96` key no longer fails to deserialize, which broke the key-exists check and ensure-key for these keys.

## [0.4.23] – [0.4.37], 2026-07-03 → 07-06

### Added

- **PII encryption at rest (searchable)**: Vault Transit (`aes256-gcm96`) field encryption behind the `IFieldCipher` seam for user PII and grant data, with keyed-HMAC blind indexes (`IIndexTokenizer`) for email, first/last-name prefixes, external IDs, email domain, and email local-part prefix, exact search over encrypted data, with lazy migration and an `ReindexUserAsync` backfill. Index updates write-before-delete so a Vault hiccup can't lock out logins.
- **Back to app**: client home URIs + a default application, so hosted pages (account, verification, reset) can send the user back to the right app; the originating client is threaded through verification + reset emails.
- **`OnMfaVerifyFailedAsync`**: auth-hook event for failed MFA/passkey verification.

### Fixed

- **Language pickers**: derive from the locale registry (hi/af/ar were missing).

## [0.4.22], 2026-07-02

### Added

- **Passwordless passkey sign-in**: the login page offers a saved passkey through the email field's autofill, backed by `/api/auth/mfa/passwordless/begin` and `/complete`.

### Security

- **SSO-routed users cannot use local passkeys**: for an email domain routed to an identity provider, passwordless sign-in answers `409 sso_required` and passkey enrolment `400 sso_managed`.

## [0.4.21], 2026-07-02

### Added

- **Multiple passkeys**: the setup page offers to add another passkey after the first.

### Changed

- **Passkeys require TOTP first**: passkey enrolment is refused with `400 totp_required_first` until the user has a confirmed authenticator app. The MFA challenge now defaults to TOTP.

## [0.4.20], 2026-07-02

### Fixed

- **Passkey setup and passkey login challenge**: both failed with a 500 while serializing the WebAuthn options.
- **Half-finished enrolments**: pending TOTP or passkey setups are no longer offered at login, and a failure to build passkey options no longer blocks sign-in with another factor.

## [0.4.19], 2026-07-01

### Changed

- **MFA setup hidden when MFA is off**: `/api/auth/mfa/status` returns `offered`, and when every client's `MfaPolicy` is `Disabled` the account and setup pages no longer offer voluntary enrolment.

### Fixed

- **Passkeys on multi-host servers**: the WebAuthn relying-party ID and origin come from each request's host instead of the configured `Issuer`, and `IFido2` is no longer registered in the container.

## [0.4.18], 2026-07-01

### Added

- **Manage account button**: the already-signed-in screen links to the account page.

## [0.4.17], 2026-07-01

### Added

- **Two-factor setup from the account page**: a Security section links to `/login/mfa-setup`.

## [0.4.16], 2026-07-01

### Added

- **Signing with a chosen Transit key version**: Vault Transit signing uses the key's `KeyVersion` rather than always the latest, which allows publish-ahead rotation. `VaultTransitClient.SignAsync` gains a `keyVersion` parameter, so an override must be updated.

## [0.4.15] – [0.4.22], 2026-07-01 → 07-02

### Added

- **Passkeys (WebAuthn)**: passwordless passkey login via conditional mediation, multiple passkeys per user, passkey enrollment gated behind TOTP, per-request relying-party config (multi-tenant-safe), and tenant-policy gating on self-service setup.
- **Edge-cacheable discovery**: `Cache-Control` on the OIDC discovery + JWKS documents.
- **Publish-ahead key rotation**: sign with a specific Transit key version.

## [0.4.14], 2026-06-28

### Added

- **Auth-hook events for self-service changes**: `OnMfaEnrolledAsync`, `OnMfaCredentialRemovedAsync`, `OnRecoveryCodesRegeneratedAsync` and `OnPasswordChangedAsync` (fired by password reset). All are no-ops unless implemented.

## [0.4.13], 2026-06-27

### Added

- **Hindi and Afrikaans**: the login app ships `hi` and `af` translations. The built-in language picker does not list them yet.

## [0.4.12], 2026-06-27

### Added

- **Per-theme branding colours**: `darkPrimaryColor`, `lightBg`, `lightCardBg`, `darkBg` and `darkCardBg` set the login page's colours for light and dark mode separately.

## [0.4.11], 2026-06-27

### Fixed

- **`branding.darkMode` applied**: it now sets the login page's default theme (`off` light, `auto` follows the system, `force` dark). A visitor's own choice still wins.

## [0.4.10], 2026-06-25

### Changed

- **A password reset confirms the email**: completing a reset marks an unconfirmed address as confirmed and fires `OnEmailConfirmedAsync`.

### Fixed

- **Email verification link**: `/api/auth/confirm-email` now answers `GET` as well as `POST`, so clicking the emailed link confirms the address and redirects to the login page.
- **Password-reset link**: the emailed link points at `/login/reset-password`, where the page is, instead of a blank page.

## [0.4.9], 2026-06-25

### Added

- **`Turnstile` export**: `@authagonal/login` now exports the `Turnstile` component and `TurnstileProps`.

## [0.4.8], 2026-06-25

### Added

- **`extraRoutes` on the login app**: a host can pass its own routes to `App`, rendered inside the same layout as the auth pages.

## [0.4.7], 2026-06-24

### Added

- **Relaxing the confirmed-email login gate**: a host can set `ITenantContext.RequireConfirmedEmailForLogin` to `false` (default `true`) per tenant, and `IAuthHook.OnEmailConfirmedAsync` fires when a user confirms their address.

## [0.4.6] – [0.4.14], 2026-06-24 → 06-28

### Added

- **Provider branding on the login screen**: icons + SAML connections surfaced on the hosted login page.
- **Per-tenant email-confirmation login gate** + an email-confirmed auth-hook event.
- **`extraRoutes` seam**: the host owns product routes inside the hosted login app.
- **Per-theme branding**: `darkMode`, `darkPrimaryColor`, and per-theme background/card colours.
- **Locales**: Hindi and Afrikaans added to the hosted auth pages.
- **Auth-hook events** for self-service MFA + password changes.

### Fixed

- **Email verification links**: served on GET (were POST-only) and the reset-password link prefix corrected.

## [0.4.5], 2026-06-23

### Added

- **Arabic**: the hosted pages are translated, and the document direction switches to right-to-left when it is selected.

### Changed

- **Language picker**: the row of language buttons is now a single dropdown.

## [0.4.4], 2026-06-23

### Added

- **Account page**: a signed-in user can edit their name, company, phone and preferred language at `/login/account`.
- **SCIM `preferredLanguage`**: stored as the user's locale (falling back to `locale`) on create, replace and patch, and returned on the user resource. A replace that sends neither clears it.

## [0.4.3], 2026-06-23

### Added

- **User locale**: `AuthUser.Locale` is stored by both providers, settable at registration, password reset and through the admin user API, editable by the signed-in user at `GET`/`PATCH /api/auth/profile`, and issued as the `locale` claim under the `profile` scope.

## [0.4.2], 2026-06-23

### Fixed

- **Doubled card on consent and grants**: those pages no longer wrap themselves in a second `AuthLayout`.
- **Docker image builds**: the Dockerfiles, solution file and migration tool point at `Authagonal.AzureProvider`, so they build again after the rename.

## [0.4.1] – [0.4.5], 2026-06-21 → 06-23

### Added

- **User locale (preferred language)**: stored on the profile, editable on the new self-service account page, mapped from SCIM `preferredLanguage`, and used for localized email.
- **Arabic translation + RTL support** on the hosted login pages.

### Fixed

- **Storage→AzureProvider rename** completed across build files, tests, and `tag.sh`.
- **Login layout**: consent/grants pages no longer double-wrap `AuthLayout`; the "Powered by Authagonal" footer renders again.

## [0.4.0], 2026-06-17

### Added

- **AWS backend provider**: `Authagonal.AwsProvider` implements all stores and clustering on AWS (DynamoDB / S3 / Secrets Manager). The storage backend is now selectable: run on Azure Table Storage or AWS.

### Changed

- **`Authagonal.Storage` → `Authagonal.AzureProvider`**: the Azure Table Storage implementation moved to a provider-named package alongside `Authagonal.AwsProvider`. Update package references and service registration accordingly.

## [0.3.19], 2026-06-17

### Security

- **Account enumeration**: disabled or unconfirmed accounts are now reported only after a correct password, and an unknown email now costs a password hash, as a wrong password does. `OnLoginFailedAsync` now fires for unknown emails too, with reason `user_not_found`; a locked account still answers `423` first.
- **Registering a taken email**: `/register` returns the same `201` as a new account instead of `409`, and the owner is emailed through the new `IEmailService.SendAccountExistsEmailAsync`. The built-in `EmailService` sends it, but the default `NullEmailService` and custom implementations that do not add it send nothing.
- **Password-reset and lockout limits**: reset emails are capped per address (3 per 60 minutes by default), and the Azure user store counts failed logins atomically (`IUserStore.RecordFailedLoginAsync`), so parallel guesses no longer overwrite each other's count.
- **Token audience**: when `Audience` or `Audiences` is configured, the server's bearer authentication rejects tokens for any other audience. Unconfigured, any audience is still accepted.

## [0.3.18] – [0.3.19], 2026-06-17

### Security

A second hardening pass:

- **Login & registration enumeration resistance**: responses no longer reveal whether an account exists.
- **Password-reset rate limiting**: per-email limit to prevent email-bombing.
- **Atomic lockout counter**: closes a parallel brute-force bypass.
- **Token audience validation**: issued tokens are validated against the configured `Audience(s)`.
- **Auth-hook ordering**: `IAuthHook`s now run *before* the session is established.

## [0.3.17], 2026-06-17

### Fixed

- **Very narrow screens**: the hosted login layout keeps a minimum width of 320px and scrolls sideways, where the card used to collapse.

## [0.3.16], 2026-06-17

### Fixed

- **Login page accessibility**: the auth pages have a `main` landmark, higher-contrast grey text and controls, and larger tap targets for the language and theme buttons.

## [0.3.15], 2026-06-16

### Fixed

- **Login sub-pages under `/login`**: the login app's router is mounted at `/login`, so `/login/consent` and the other sub-routes render and no longer redirect back to sign in. Clients that require consent can complete sign-in.

## [0.3.14] – [0.3.17], 2026-06-16 → 06-17

### Fixed

- **Accessibility**: `main` landmark, WCAG AA contrast, tap-target sizing, and a sensible min-width on the hosted login layout.
- **Login routing**: login-app router mounted at basename `/login` so sub-routes resolve.
- **Backup**: don't dispose the hash before reading it.

## [0.3.13], 2026-06-15

### Fixed

- **SCIM user listing with a very large count**: listing all users no longer overflows the Azure Table page size and fails with a 500.

## [0.3.12], 2026-06-15

### Added

- **SCIM group to role mapping**: a user's token roles are now their own roles plus those mapped to their SCIM groups, through the new `IScimGroupRoleMappingStore`; with no mappings, nothing changes. `AddAuthagonal` registers the in-memory store even with Azure Table storage, so a host that wants mappings kept registers its own store first.

## [0.3.11], 2026-06-15

### Fixed

- **Turnstile blocked by the CSP**: when a Turnstile site key is configured, the Content-Security-Policy now allows `challenges.cloudflare.com` scripts and frames. Before, the widget never loaded and the gated forms could not be submitted.

## [0.3.10], 2026-06-15

### Changed

- **Clearer captcha error**: the login, register, forgot-password and reset-password pages show a translated "Verification failed" message when Turnstile verification fails.

## [0.3.9], 2026-06-15

### Added

- **Turnstile on password reset**: when Cloudflare Turnstile is configured, the forgot-password and reset-password endpoints and pages require a token and answer `400 captcha_failed` without one.

## [0.3.8] – [0.3.13], 2026-06-15

### Added

- **Cloudflare Turnstile**: opt-in CAPTCHA on login, registration, forgot-password, and reset-password; CSP allowance when configured; dedicated `captchaFailed` message across all login-app locales.
- **SCIM group → role mapping**: resolved at token issuance.

### Fixed

- **SCIM**: fixed user-listing overflow when fetching all users.

## [0.3.7], 2026-06-15

### Fixed

- **SAML signature verification on Linux**: responses are verified against the certificate's RSA or ECDSA public key, fixing RSA-SHA256 signatures from Entra ID that failed to verify.

## [0.3.6], 2026-06-14

### Fixed

- **SAML sign-in with Entra ID**: the `AuthnRequest` no longer carries a `Subject` element, which Entra rejects. The login hint still travels as the `login_hint` query parameter.

## [0.3.5], 2026-06-14

### Changed

- **Clustering is pluggable**: gossip and multicast peer discovery are replaced by `IClusterEventBus` and lease-based leader election, with an Azure Storage backend chosen through the new `configureClustering` argument of `AddAuthagonalCore`. The default is in-process, where every node considers itself leader.
- **Rate limits are per node**: counters are no longer shared between nodes, so enforce any global limit at the edge.

### Removed

- **Gossip endpoint and settings**: `/_internal/cluster/gossip` and the `Cluster` multicast, internal URL, gossip, discovery and peer-staleness settings are gone.

## [0.3.4] – [0.3.7], 2026-06-13 → 06-15

### Added

- **Pluggable event-bus clustering**: replaced gossip-based clustering with a pluggable event-bus architecture.
- **Admin registration**: custom user IDs, pre-confirmation, and extended attributes on admin-created users.

### Fixed

- **SAML (Entra)**: fixed RSA-SHA256 signature verification on .NET/Linux; removed the unsupported SAML `Subject` from `AuthnRequest`.
- **Build**: fixed a CS0433 break by bumping Azure.Identity to 1.21.0; net10.0 Docker publish.

## [0.3.3], 2026-05-31

### Added

- **More exports from `@authagonal/login`**: `ConsentPage`, `DevicePage`, `GrantsPage`, the `register` API call and the `RegisterResponse` type can now be imported by a host.

## [0.3.2], 2026-05-30

### Added

- **`Authagonal.Server` targets net9.0**: the server package now builds for net9.0 as well as net10.0, with the matching JwtBearer package version for each.

## [0.3.1] – [0.3.3], 2026-05-30 → 05-31

### Added

- **User registration & OAuth screens**: login-app gains self-service registration plus OAuth consent and device-authorization pages.
- **Multi-framework**: net9.0 and net10.0 target support.
- **`example.com` auto-confirm config** and **WebAuthn credential-uniqueness** enforcement; expanded security regression tests.

### Security

Hardening from a full security review (the "top 8"):

- **MFA always challenges**: enrolled users are always challenged; closes a path where MFA could be bypassed.
- **Federation account-takeover prevention**: upstream logins now require `email_verified` and enforce the provider's `AllowedDomains` before linking or provisioning, preventing takeover via unverified or out-of-domain emails.
- **SAML assertion replay fix**: incoming SAML assertions are checked against the replay cache so a captured assertion cannot be re-submitted.
- **SCIM group isolation**: SCIM group access is scoped to the requesting client, closing a cross-client IDOR.
- **Admin scope reservation**: the admin scope (`AdminApi:Scope`) can no longer be granted to an OAuth client nor issued through the impersonation endpoint, preventing privilege persistence.
- **Forwarded-header trust config**: `ForwardedHeaders:ForwardLimit` / `KnownNetworks` / `KnownProxies` control which proxy hops may set the client IP, so `X-Forwarded-For` can't be spoofed to forge the IP used for rate limiting and lockout.
- **Internal-endpoint authentication**: `/_internal/cluster/gossip` and `/_internal/backchannel-logout` require the `X-Cluster-Secret` header when `Cluster:Secret` is set, and otherwise only accept loopback / private source IPs.
- **Backup signing-key exclusion + restore integrity**: the `SigningKeys` table is excluded from backups by default (`Backup:IncludeSigningKeys` to opt in), and restores verify file SHA-256 hashes against the manifest before writing.

## [0.3.0], 2026-05

### Added

- **JIT provisioning control**: just-in-time user provisioning on federated login is now configurable.
- **Partial SAML connection updates**: `PUT /api/v1/saml/connections/{connectionId}` supports partial updates of SAML provider configuration.

## [0.2.6]

### Added

- **Client admin API**: runtime CRUD for OAuth clients under `/api/v1/clients`, guarded by an `IClientScopeGuard` so callers can only grant scopes they are entitled to. Secret hashes are never returned.
- **Provisioning app admin API**: runtime CRUD for downstream provisioning apps under `/api/v1/provisioning/apps`, with a configurable per-deployment quota (`IProvisioningAppQuota`) and a `/test` connectivity check.

## [0.2.5]

### Fixed

- **JWT signature encoding**: corrected signature encoding for issued tokens.

### Changed

- **Release workflow**: optimized the build/release pipeline.

## [0.2.4], 2026

### Changed

- **Vault Transit ES256**: refactored the HashiCorp Vault Transit signing integration for proper ES256 (ECDSA P-256) support.

## [0.2.3]

### Changed

- Version bump across packages and demos.

## [0.2.2]

### Changed

- **ES256 signing**: migrated JWT signing from RS256 (RSA-2048) to ES256 (ECDSA P-256).
- **`@authagonal` package scope**: npm packages published under the `@authagonal` scope; added TypeScript type annotations.

## [0.2.1]

### Changed

- **Table store partitioning**: integrated the environment-aware partitioner into the table stores for sandbox table isolation.

## [0.2.0]

### Added

- **Pushed Authorization Requests (PAR, RFC 9126)**: clients can POST authorize parameters to `/connect/par` and receive a short-lived `request_uri`. Per-client enforcement via `RequirePushedAuthorizationRequests`. See [PAR](par).
- **OIDC federation**: extended upstream OIDC federation: upstream claim propagation, scope forwarding, and upstream session caps.

## [0.1.100], 2026-04-26

### Fixed

- **Docker build includes `Authagonal.Protocol`.** The `Dockerfile` copies the Protocol project so the
  multi-project restore resolves.

## [0.1.99], 2026-04-26

### Changed

- **Package metadata** moves from the DrawboardLtd GitHub organization to `authagonal`, and the NuGet READMEs
  cover `Authagonal.Protocol` and the new user lifecycle hooks. The `Authagonal.Protocol` README gains a quick
  start and federation claim passthrough documentation.

## [0.1.98], 2026-04-26

### Added

- **User lifecycle hooks.** `IAuthHook.OnUserUpdatedAsync(userId, email, updatedVia)` and
  `OnUserDeletedAsync(userId, email, deletedVia)` (plus `RunOnUserUpdatedAsync` / `RunOnUserDeletedAsync` on
  `AuthHookExtensions`) are notification-only callbacks. The admin user endpoints invoke them after updating or
  deleting a user. `NullAuthHook` implements them as no-ops; custom `IAuthHook` implementations must add both
  methods.

### Changed

- **npm package renamed `@authagonal/login`** (was `@drawboard/authagonal-login`) and published with npm
  provenance instead of a token. The repository URL moves to `https://github.com/authagonal/authagonal`.
  `Authagonal.OidcProvider` is removed from release packaging.

## [0.1.97], 2026-04-25

### Added

- **OIDC federation routing and claim propagation.** An unauthenticated authorize request carrying `idp_hint` is
  routed to the matching federation login endpoint. Claims from the upstream OIDC IdP are carried as per-session
  federation claims, emitted on issued tokens under the same scope-gated rules as custom attributes, and
  preserved across refresh rotations without being written to the user record. Downstream request scopes are
  forwarded to the upstream IdP so claims stay consistent.
- **`OidcProviderConfig.PassthroughParams`.** A whitelist of query parameters on the original `/authorize`
  request that is forwarded to the upstream IdP's authorize URL (for example a one-shot `link_token` for
  share-link federation). Empty by default; the standard scope, state, nonce and PKCE parameters are always
  forwarded.
- **`IOidcSubjectResolver`** in `Authagonal.Protocol` gains the federation-claim members, and
  `UserStoreOidcSubjectResolver` supplies them.

## [0.1.96], 2026-04-25

### Added

- **Environment-aware storage partitioning.** `EnvPartitioner` prefixes partition keys with `{env}|` in non-live
  environments, and every Table Storage store uses it when building and querying keys, so several sandbox
  environments can share one per-tenant sandbox table set without data leakage. `ITenantContext.Env` (default
  `live`, constant `ITenantContext.LiveEnv`) names the environment. Live tables are bit-exact unchanged.
- **Downstream organization and attributes from TCC provisioning.** A provisioning app's Try response may return
  `OrganizationId` and `CustomAttributes`; they are merged into the user before tokens are generated and
  persisted. `CustomAttributes` supplied at registration are passed through.
- **Provisioning timeouts.** `ProvisioningApp.TryTimeoutSeconds` sets the Try-phase timeout (default 60
  seconds); Confirm, Cancel and Deprovision use a fixed 10 second timeout so a slow downstream app cannot block
  sign-up.

### Changed

- **`Authagonal.Storage` multi-targets `net9.0` and `net10.0`.**

## [0.1.95], 2026-04-22

### Added

- **`Authagonal.Protocol` package.** A dependency-free OIDC/OAuth protocol layer replaces the OpenIddict-based
  `Authagonal.OidcProvider` removed in this release: authorize, token, userinfo, discovery and JWKS endpoints,
  PKCE validation, signing key management and `ProtocolTokenService` behind `IProtocolTokenService`. Configured
  through `AuthagonalProtocolOptions` (`Clients`, `Scopes`, `EnableDiscoveryEndpoints`,
  `SigningKeyLifetimeDays`, `RefreshTokenReuseGraceSeconds`, `AuthenticationScheme`), with client secrets
  verified through `IClientSecretVerifier`.
- **Pushed Authorization Requests (RFC 9126).** `POST /connect/par` in `Authagonal.Protocol`, and
  `OAuthClient.RequirePushedAuthorizationRequests` to require it per client.
- **`OAuthClient.DeviceCodeLifetimeSeconds`** (default 300) configures the device code lifetime.

### Changed

- **`Authagonal.Core` and `Authagonal.Protocol` multi-target `net9.0` and `net10.0`.**

### Removed

- **`Authagonal.OidcProvider`** (the OpenIddict wrapper from 0.1.93 and 0.1.94), replaced by
  `Authagonal.Protocol`.
- **`ITokenService`** is removed from `Authagonal.Core`.

## [0.1.94], 2026-04-21

### Added

- **OIDC provider end-session endpoint** with cookie clearance and post-logout redirect handling.
- **Structured subject rejection.** `IOidcSubjectResolver` can return an `OidcSubjectResult` that rejects with
  `login_required`, `consent_required`, `account_selection_required` or `access_denied`.
- **Session cap enforcement** across authorization code and refresh token rotations in the OIDC provider, so
  federated sessions cannot be extended past their upstream expiration.

### Changed

- **`Authagonal.OidcProvider` is added to the NuGet release workflow.**

## [0.1.93], 2026-04-21

### Added

- **`Authagonal.OidcProvider` package.** A lightweight OIDC provider library built on OpenIddict for hosts that
  want `authorization_code` + PKCE without the full Authagonal server: `AddAuthagonalOidcProvider` with
  `AuthagonalOidcProviderOptions`, automatic client seeding from configuration (`OidcClientSeeder`), authorize,
  token and userinfo endpoint handlers, configurable token lifetimes and session cap enforcement on refresh
  tokens. The host supplies user identity through the `IOidcSubjectResolver` extension point. (Replaced by
  `Authagonal.Protocol` in 0.1.95, so this package only existed in releases 0.1.93 and 0.1.94.)

## [0.1.92], 2026-04-21

### Added

- **Refresh token reuse grace window.** `Auth:RefreshTokenReuseGraceSeconds` is an opt-in retry-race tolerance:
  when greater than 0, a consumed refresh token presented within that window is treated as an idempotent retry
  and its successor tokens are re-delivered instead of triggering replay revocation. Rotation changes from
  consume-first to issue-first to make the retry idempotent.
- **Upstream session cap.** `OidcProviderConfig.SessionExpClaim` names an upstream `id_token` claim (Unix
  seconds) that caps the lifetime of the local session established through federation. The cap is carried on the
  authorization code and into issued refresh tokens, and persists through rotation, so a refresh token cannot
  outlive the upstream IdP session.

### Changed

- **Breaking default: `RefreshTokenReuseGraceSeconds` defaults to 0** (was 10). Any reuse of a consumed refresh
  token now revokes the family unless a grace window is configured. Clients that sometimes retry a refresh with
  the same token (typically mobile apps on flaky connections) need the window set explicitly.

## [0.1.91], 2026-04-20

### Added

- **User search by first and last name prefix.** Two new index tables (`UserFirstNames`, `UserLastNames`,
  entities `UserFirstNameEntity` / `UserLastNameEntity`) are written when a user is created or renamed, cleaned
  up on rename and removed on user delete. User search now runs the email, first-name and last-name prefix
  lookups in parallel. `BackupDefaults.Tables` includes the two new tables, and the migration tool's store
  factory creates them. Existing users are not indexed until they are next updated.

## [0.1.90], 2026-04-20

### Added

- **Refresh token expiration strategy per client.** `OAuthClient.RefreshTokenExpiration` is `Absolute` (default;
  every rotation keeps the original issuance window and the token expires at the original creation time plus
  `AbsoluteRefreshTokenLifetimeSeconds`) or `Sliding` (the window extends by
  `SlidingRefreshTokenLifetimeSeconds` on each rotation, capped at the absolute ceiling). The original issuance
  time is carried through rotations to hold the cap.
- **Client metadata on the consent screen.** `OAuthClient.Description`, `ClientUri` and `LogoUri` are returned
  by the consent endpoint and shown on the login SPA's consent page.
- **Disable a client.** `OAuthClient.Enabled` (default `true`); a disabled client is refused at authorize
  (`unauthorized_client`, "Client is disabled") and at the token endpoint.
- **`OAuthClient.BackChannelLogoutSessionRequired`** (default `true`) is persisted on the client record.

## [0.1.89], 2026-04-18

### Changed

- Package version bump with test coverage only: 281 lines of `AuthorizeEndpointTests` for the RFC 8707 behaviour
  added in 0.1.88 (URI format, registration, rejection, audience narrowing, refresh-token resource subsets). No
  source changes.

## [0.1.88], 2026-04-18

### Added

- **RFC 8707 resource indicators.** `/connect/authorize` accepts one or more `resource` parameters. Each must be
  an absolute URI without a fragment and must appear in the client's `Audiences`, otherwise the request fails
  with `invalid_target`. The resources are stored on the authorization code (`AuthorizationCode.Resources`),
  validated again at the token endpoint, narrow the access token's `aud` to the requested resources (falling
  back to the client's configured audiences when none are requested), and are preserved through refresh token
  rotation and client credentials grants. `ITokenService.CreateAccessTokenAsync`, `CreateRefreshTokenAsync`,
  `HandleRefreshTokenAsync` and `HandleClientCredentialsAsync` gain an optional `resources` argument.

### Security

- **`System.Security.Cryptography.Xml` is pinned to 9.x** in `Authagonal.Server` to avoid the vulnerable 8.0.2
  transitive version (GHSA-37gx-xxp4-5rgx and GHSA-w3x6-4m5h-cxqf).

## [0.1.87], 2026-04-18

### Changed

- **Documentation.** New guides for scope management, dynamic client registration and front-channel logout, and
  a dark-mode section in the branding guide. The release commit also back-filled CHANGELOG entries for 0.1.82 to
  0.1.86. No source changes in this range (the commit message lists the features themselves, which are already
  described by those entries).

## [0.1.86], 2026-04-17

### Added

- **Dark mode**: login app supports light, dark, and system theme preferences. System color scheme is detected via `prefers-color-scheme` and user selection persists across browser sessions. New `useDarkMode` hook drives the theme toggle; all UI primitives (Alert, Button, Card, Input, Label, Separator) and pages (Login, Register, Consent, Device, Grants, MfaSetup, ResetPassword) updated with dark-mode styling. Tenant branding CSS variables still override theme defaults.

### Changed

- **Grant storage**: `GrantByExpiryEntity` partitioning refined for more reliable TTL sweeping of expired grants.

## [0.1.85], 2026-04-17

### Added

- **OAuth scope management**: admin CRUD endpoints under `/api/v1/scopes` backed by a new `ScopeEntity` table. Scopes defined at runtime are advertised by the discovery document and available to the consent screen alongside built-in scopes. New `IScopeStore` / `TableScopeStore` abstractions.
- **Dynamic client registration (RFC 7591)**: `POST /connect/register` endpoint allows OAuth clients to self-register at runtime. Gated by `Auth:DynamicClientRegistrationEnabled` (default off) and advertised via `registration_endpoint` in the discovery document when enabled.
- **Front-channel logout (RFC 7711)**: `EndSessionEndpoint` now supports front-channel logout URIs with configurable session requirements per client. Logs out of the authorization server and notifies registered clients via the browser.
- **Token revocation tracking**: access tokens can be invalidated before their natural expiry. New `IRevokedTokenStore` / `TableRevokedTokenStore` back a persistent revocation list consulted by the introspection endpoint. `RevokedTokens` table added to backup defaults.
- **Custom user attributes**: `AuthUser` gained a `CustomAttributes` dictionary for tenant-specific user metadata.
- **Client audience**: `OAuthClient` gained an `Audience` field that flows into issued access tokens.

### Changed

- **Discovery document**: now advertises custom scopes and the registration endpoint dynamically based on configured state.

## [0.1.84], 2026-04-16

### Fixed

- **`TokenResponse` JSON serialization**: registered in `AuthagonalJsonContext` so token endpoint responses serialize correctly under Native AOT.

## [0.1.83], 2026-04-16

### Added

- **Table Storage backup whitepaper**: `docs/whitepaper-table-storage-backup.md` documents the backup strategy: full/incremental runs, tombstone tracking for deletes, merge/rollup operations, and restore procedures.

### Fixed

- **Auth request DTO JSON serialization**: registered `LoginRequest`, `RegisterRequest`, `ConfirmEmailRequest`, `ForgotPasswordRequest`, `ResetPasswordRequest`, `MfaVerifyRequest`, `TotpConfirmRequest`, and `WebAuthnConfirmRequest` in `AuthagonalJsonContext` for AOT compatibility.

## [0.1.82], 2026-04-15

### Added

- **SAML assertion replay detection**: IdP-initiated SAML flows now check incoming assertions against a replay cache (`SamlReplayCache`), rejecting re-submitted assertions.
- **Absolute session expiration**: sessions now enforce a 7-day hard cap regardless of sliding renewal.
- **Constant-time SCIM token comparison**: `ScimBearerAuthenticationHandler` uses constant-time comparison on token hashes to prevent timing attacks.

### Changed

- **Password reset tokens**: reset flows now use single-use persisted grants instead of the user security stamp, enabling explicit invalidation and preventing token reuse.
- **PBKDF2 iterations increased**: password hashing cost raised in `AuthOptions`.
- **Refresh token grace period reduced**: shorter window for accepting a refresh token after rotation.
- **SCIM endpoints scoped to client**: SCIM requests are now scoped to the requesting OAuth client with per-client rate limiting, preventing cross-client enumeration.
- **Consent data error handling**: improved logging and error paths when persisted consent data is malformed.

## [0.1.81], 2026-04-14

### Fixed

- **`required` properties removed from the client and provider config models.** `OAuthClient`,
  `OidcProviderConfig` and `SamlProviderConfig` use empty-string defaults instead of `required` members, which
  the source-generated JSON serializer used for Native AOT cannot populate. Code that constructed these models
  with object initializers keeps compiling; the compiler no longer forces the properties to be set.

## [0.1.80], 2026-04-14

### Added

- **Server startup test.** `ServerStartupTests` builds the host to catch dependency-injection lifetime errors
  like the one fixed here.

### Changed

- **`WebAuthnService`, `IProvisioningAppProvider` and `IProvisioningOrchestrator` are scoped** (previously
  singletons), so they can depend on per-request or per-tenant stores.

## [0.1.79], 2026-04-14

### Changed

- **Admin endpoint responses are typed DTOs** (users, MFA admin, consent). Error responses use a shared
  `ErrorInfoResponse` DTO across endpoints, and `ExternalLoginInfo` is renamed `ExternalLoginDto`. This range
  also includes the 0.1.78 work (no `v0.1.78` tag exists).

### Fixed

- **AOT serialization fixes.** Nullable `UpdatedAt` fields fall back to `CreatedAt` when null, recovery codes
  are returned as a `List`, and explicit `IResult` casts keep `TypedResults.Json` compatible with
  source-generated serialization.

## [0.1.77], 2026-04-14

### Changed

- **Endpoint responses are strongly-typed DTOs.** Anonymous response objects across the admin (roles, SCIM
  tokens), auth, consent, device authorization, MFA setup and logout endpoints are replaced by DTOs
  (`ResponseModels.cs`) returned with `TypedResults.Json` and registered in `AuthagonalJsonContext`, for Native
  AOT serialization. JSON shapes are unchanged.

## [0.1.76], 2026-04-14

### Changed

- **Breaking: `OidcDiscoveryDocument` is renamed `DiscoveryResponse`.** Only hosts that referenced the type from
  0.1.75 are affected.

## [0.1.75], 2026-04-14

### Changed

- **Discovery and JWKS responses are typed DTOs.** `/.well-known/openid-configuration` and the JWKS endpoint
  return `OidcDiscoveryDocument`, `JwksDocument` and `JwkKey` through `TypedResults.Json`, registered in
  `AuthagonalJsonContext`, so they serialize under Native AOT. The wire format is unchanged.
  (`OidcDiscoveryDocument` is renamed in 0.1.76.)
- **Documentation** for the consent screen, device authorization grant, token introspection, back-channel
  logout, Vault Transit signing, Resend, login UI CSS variables and backup integrity hashes is brought up to
  date. The release commit also back-filled CHANGELOG entries 0.1.67 to 0.1.74.

## [0.1.74], 2026-04-10

### Changed

- **Request DTOs as classes**: all request DTOs converted from records to classes for Native AOT compatibility.

## [0.1.73], 2026-04-10

### Changed

- **`ScimPatchOperation.Op` optional**: `Op` property on `ScimPatchOperation` is now optional, improving compatibility with SCIM clients that omit it for replace operations.

## [0.1.72], 2026-04-10

### Fixed

- **Card UI imports**: added missing Card component imports in login-app pages.

## [0.1.71], 2026-04-10

### Fixed

- **Unused imports**: removed unused imports across login-app source files.

## [0.1.70], 2026-04-10

### Added

- **Native AOT support**: enabled IL trimming and source-generated JSON serialization across all packages (`Authagonal.Server`, `Authagonal.Core`, `Authagonal.Storage`, `Authagonal.Backup`). `AuthagonalJsonContext`, `StorageJsonContext`, and `BackupJsonContext` provide trim-safe serialization for 40+ types. `EnableRequestDelegateGenerator` and `EnableConfigurationBindingGenerator` enabled for minimal API AOT compatibility.

### Changed

- **Slimmed NuGet dependencies**: removed unused packages and resolved a security vulnerability.

## [0.1.69], 2026-04-09

### Added

- **OAuth consent screen**: clients with `RequireConsent: true` prompt users to approve requested scopes before issuing an authorization code. Consent decisions are persisted (5-year TTL) and re-prompted only when new scopes are requested.
  - `GET /consent/info`, returns client name and requested scopes for the consent page.
  - `POST /consent`, records the user's allow/deny decision.
  - `GET /consent/grants`, lists all applications the user has authorized.
  - `DELETE /consent/grants/{clientId}`, revokes consent for a specific application.
  - `ConsentPage` and `GrantsPage` added to the login SPA with full i18n support.
- **Backup integrity verification**: `BackupManifest` now includes a `FileHashes` dictionary (SHA-256) populated during backup creation and verified during restore.
- **Enhanced login UI customization**: added `data-auth` attributes to all login form elements for CSS targeting and test automation. New CSS custom properties: `--auth-bg`, `--auth-card-bg`, `--auth-radius`, `--auth-font`, `--auth-heading`.

## [0.1.68], 2026-04-09

### Changed

- Package version bump.

## [0.1.67], 2026-04-09

### Changed

- **Email service: SendGrid → Resend**: the built-in `EmailService` now uses the [Resend](https://resend.com) API instead of SendGrid. Configuration keys changed from `Email:SendGridApiKey` to `Email:ResendApiKey`. The `IEmailService` interface is unchanged, custom implementations are unaffected.

## [0.1.66], 2026-04-09

### Added

- **OIDC/SAML provider configuration properties**: `OidcProviderConfig` and `SamlProviderConfig` models extended with new properties. OIDC and SAML endpoints updated to support provider-level configuration.

### Changed

- Upgraded `Authagonal.Server` and `Authagonal.Storage` to 0.1.66.

## [0.1.65], 2026-04-09

### Added

- **OIDC Back-Channel Logout**: implements Back-Channel Logout 1.0. When a user logs out, Authagonal sends logout tokens to each client's registered `BackChannelLogoutUri` (fire-and-forget).
- **OAuth 2.0 Token Introspection**: `POST /connect/introspect` (RFC 7662) allows resource servers to verify token validity and retrieve claims. Authenticated via client credentials.
- **`BackChannelLogoutUri` on `OAuthClient`**: new optional property for registering a client's back-channel logout endpoint.
- **Comprehensive test coverage**: new test suites for admin SSO endpoints, OIDC SSO flow, SAML flow, SCIM discovery endpoints, and token introspection. Added `OidcMockHandler` and `SamlTestHelper` test utilities.

### Changed

- Discovery endpoint now advertises `introspection_endpoint` and `backchannel_logout_supported`.
- `EndSessionEndpoint` sends back-channel logout notifications to all clients with a registered logout URI.

## [0.1.64], 2026-04-09

### Added

- **Admin role endpoint tests**: full CRUD and assign/unassign coverage.
- **Admin SCIM token endpoint tests**: create, list, and revoke token coverage.
- **Device authorization flow tests**: end-to-end device code grant coverage.
- **Token edge case tests**: expired tokens, invalid grants, scope handling.
- **End session tests**: logout and session cleanup coverage.

### Fixed

- **SCIM pagination offset**: `startIndex` now correctly zero-indexed internally, fixing off-by-one in paginated SCIM list responses.

### Changed

- **`VaultTransitClient` testability**: removed `sealed` modifier and made methods `virtual` so the client can be mocked in tests.

## [0.1.63], 2026-04-09

### Changed

- **Span-based signing**: `VaultTransitSignatureProvider` now overrides the `Sign(byte[], int, int)` span-based method for more efficient memory handling and better P/Invoke interop support.

## [0.1.62], 2026-04-08

### Added

- **HashiCorp Vault Transit integration**: `VaultTransitClient`, `VaultTransitCryptoProvider`, `VaultTransitSecurityKey`, and `VaultTransitSignatureProvider` enable remote cryptographic key signing via Vault's Transit secrets engine. Allows JWT signing without local private key access.

### Changed

- **PBKDF2 iterations**: reduced from 100,000 to 50,000 to balance security with performance.

## [0.1.61], 2026-04-08

### Fixed

- **Unused `react-i18next` imports removed from `DevicePage`** in the login app. Package versions bumped to
  0.1.61.

## [0.1.60], 2026-04-08

### Added

- **OAuth Device Authorization Grant**: implements RFC 8628 for input-constrained devices (smart TVs, CLIs, IoT).
  - `POST /connect/deviceauthorization`, initiates a device flow, returns `device_code`, `user_code`, and `verification_uri`.
  - Device code approval page, authenticated users enter the user code to authorize the device.
  - `urn:ietf:params:oauth:grant-type:device_code` grant type on the token endpoint, devices poll until the user approves.
- **Device authorization UI**: `DevicePage` added to the login SPA for user code entry and approval.
- Discovery endpoint now advertises `device_authorization_endpoint`.

## [0.1.59], 2026-04-08

### Changed

- **Auto-confirm `@example.com` emails**: user registration automatically confirms email addresses ending with `@example.com`, simplifying demo and test workflows.

## [0.1.58], 2026-04-08

This release is a re-cut of 0.1.57 with package version bumps. See [0.1.57] for the full feature list.

## [0.1.57], 2026-04-08

### Added

- **Auto-provisioning on all creation endpoints**: TCC provisioning now triggers when users are created via admin API, self-service registration, SAML SSO, OIDC SSO, and SCIM. If any provisioning app rejects the user in the Try phase, the user is deleted and the endpoint returns `422`.
- **`IProvisioningAppProvider`**: new extensibility point for resolving available provisioning apps dynamically. Default `ConfigProvisioningAppProvider` reads from `appsettings.json`. Override to resolve apps per-tenant or from an external source.
- **`SigningKeyOps` utility**: extracted signing key operations (generate, rotate, build JWKS) into a reusable static class. Enables both single-tenant `KeyManager` and multi-tenant wrappers to share key logic.
- **`RegisterPage` and `App` exports**: `@drawboard/authagonal-login` now exports the built-in registration page and a standalone `App` component with full routing for consumers who want the complete SPA.
- **Enter key SSO check**: email field on the login page accepts Enter to trigger SSO domain check (no longer requires tab/blur).
- **Load testing framework**: k6-based test suite (`tests/load/`) with smoke, stress, and soak tests targeting the demo deployment. GitHub Actions workflow runs smoke after every deploy and soak daily.
- **`Authagonal.Backup` NuGet package**: backup library now published to nuget.org alongside Server, Core, and Storage.

### Changed

- **Multi-tenant dependency resolution**: `IClientStore`, `IScimTokenStore`, and `IUserProvisionStore` now resolved from `HttpContext.RequestServices` for per-request tenant isolation. `IKeyManager` supports scoped registration for per-tenant signing keys.
- **`AddAuthagonalCore()` / `AddAuthagonal()` split**: `AddAuthagonalCore()` registers services safe for both single and multi-tenant hosts. `AddAuthagonal()` adds the full single-tenant stack (stores, KeyManager, background services). Multi-tenant hosts call `AddAuthagonalCore()` and register their own equivalents.
- **Conditional background services**: `GrantReconciliationService` and `SigningKeyRotationService` only register in single-tenant mode. Multi-tenant hosts manage these per-tenant.
- **Demo login pages**: `AcmeLoginPage` and `RegisterPage` refactored to use the library's UI components (`Button`, `Input`, `Label`, `Alert`, `CardTitle`, `CardFooter`) instead of the old pre-Tailwind CSS classes.

## [0.1.56], 2026-04-08

### Added

- **Enter key triggers the SSO check.** Pressing Enter in the login email field runs the SSO domain check when
  the address is valid.

## [0.1.55], 2026-04-07

### Added

- **`RegisterPage` and a standalone `App` component** are exported from `@drawboard/authagonal-login`, so
  consumers can mount the registration page or the full routing-enabled login application.

## [0.1.54], 2026-04-07

### Changed

- **`AddAuthagonal` is split.** `AddAuthagonalCore` registers the services a multi-tenant host needs, and
  `AddAuthagonal` is the single-tenant entry point that adds the singleton-dependent infrastructure. The
  `multiTenant` parameter added in 0.1.50 is removed in favour of this split.
- **`TccProvisioningOrchestrator` resolves `IUserProvisionStore` from the request scope** instead of by
  constructor injection.

## [0.1.53], 2026-04-07

### Fixed

- **`DynamicCorsPolicyProvider` and `ScimBearerAuthenticationHandler` resolve `IClientStore` and
  `IScimTokenStore` from the request scope** instead of by constructor injection, so a multi-tenant host's
  per-tenant stores are used for CORS decisions and SCIM bearer authentication.

## [0.1.52], 2026-04-07

### Fixed

- **JWT bearer validation supports a scoped `IKeyManager`.** `IKeyManager` is resolved per request through
  `IHttpContextAccessor` (now registered) instead of being captured once, so a multi-tenant host with a scoped
  key manager validates bearer tokens against the right tenant's keys.

## [0.1.51], 2026-04-07

### Changed

- Package version bump (`Authagonal.Server`, `Authagonal.Storage` and `@drawboard/authagonal-login` set to
  0.1.51). No source changes in this range.

## [0.1.50], 2026-04-07

### Changed

- **Multi-tenant mode is an explicit `AddAuthagonal` parameter** instead of being detected from keyed services.
  The single-tenant background services, `KeyManager` and `SigningKeyRotationService` are registered according
  to that mode. (Superseded in 0.1.54 by the `AddAuthagonalCore` split.)

## [0.1.49], 2026-04-07

### Fixed

- **Single-tenant background services are conditional.** `TokenCleanupService`, `GrantReconciliationService`,
  `ClientSeedService` and `ProviderSeedService` are registered only for single-tenant hosts, so multi-tenant
  deployments (such as authagonal-cloud) no longer try to register them.

## [0.1.48], 2026-04-06

### Fixed

- **`GrantReconciliationService` is only registered when keyed `TableClient` services exist**, so a multi-tenant
  host that supplies its own stores no longer gets a reconciliation service it cannot construct.

## [0.1.47], 2026-04-06

### Changed

- **Demo sample client is a public client.** The sample OAuth client in the custom-server demo no longer
  requires a client secret (`appsettings.json`). Package versions bumped to 0.1.47.

## [0.1.46], 2026-04-06

### Changed

- **Demo login pages use the package UI components.** The custom-server demo's `AcmeLoginPage` and
  `RegisterPage` replace custom CSS with the `Button`, `Input`, `Label`, `Alert`, `CardTitle`, `CardFooter` and
  `Separator` components exported by `@drawboard/authagonal-login`. No library API change.

## [0.1.45], 2026-04-06

### Added

- **k6 load tests.** `tests/load` holds smoke, stress and soak suites with shared helpers, and a `load-test.yml`
  workflow runs smoke tests after a release, stress tests on demand and soak tests daily. The demo server gains
  a `load-test` OAuth client.

### Changed

- **`Authagonal.Backup` is packed in the release pipeline.**

## [0.1.44], 2026-04-06

### Changed

- **Signing key operations extracted into `SigningKeyOps`.** Key generation, rotation checks
  (`CheckAndRotateAsync`), RSA parameter serialization, signing credentials and JWKS building move from
  `KeyManager` into a reusable static class so cloud and multi-tenant `IKeyManager` implementations can share
  them. `KeyManager` and `SigningKeyRotationService` delegate to it. Behaviour is unchanged.

## [0.1.43], 2026-04-06

### Added

- **Automatic signing key rotation.** `SigningKeyRotationService` is a hosted service that periodically checks
  whether the active signing key is approaching expiry and rotates it. Only the cluster leader rotates, to avoid
  concurrent key generation. It is off by default: set `Auth:KeyRotationEnabled` to `true`.
  `Auth:KeyRotationCheckIntervalMinutes` (default 360) sets the check interval and
  `Auth:KeyRotationLeadTimeDays` (default 14) sets how far ahead of expiry a new key is created.
  `KeyManager.ForceRefreshAsync` reloads keys from storage so the new key is picked up as soon as the old one is
  deactivated.

## [0.1.42], 2026-04-06

### Fixed

- **npm package CSS**: login-app now imports `styles.css` as a side effect in the entry point, so Vite emits `dist/index.css` in library mode. Fixed export map to point to `dist/index.css`.
- **npm package types**: swapped build order to `vite build && tsc -b` so Vite's `emptyOutDir` doesn't wipe TypeScript declaration files.

## [0.1.41], 2026-04-06

### Added

- **`Authagonal.Backup` library.** `BackupService`, `RestoreService`, `MergeService` and `RollupService` with
  `BackupOptions` (`Tables`, `TablePrefix`, `Incremental`, `Gzip`, `DryRun`) and `RestoreOptions` (`Tables`,
  `TablePrefix`, `Mode`, `DryRun`; `RestoreMode` is `Upsert`, `Merge` or `Clean`). Storage is abstracted behind
  `IBackupSource` / `IBackupTarget`, with file-system implementations. `BackupDefaults.Tables` lists the 20 data
  tables and excludes the transient `SamlReplayCache` and `OidcStateStore` tables. Each backup writes a
  `BackupManifest` (backup id, mode, watermark, parent backup id, per-table counts, tombstone count).
- **Incremental backups with tombstones.** `ITombstoneWriter` (`WriteAsync`, `WriteBatchAsync`) records deletes
  in a `Tombstones` table, and `TableTombstoneWriter` is wired into the Table Storage stores (users, clients,
  grants, MFA, SSO domains, providers, SCIM, roles, signing keys, provisions), so an incremental backup, which
  filters on the table `Timestamp` watermark, also captures deletions.

### Changed

- **`Authagonal.Backup` and `Authagonal.Restore` tools are rebuilt on the library**, replacing the 0.1.7
  stand-alone implementation.

## [0.1.40], 2026-04-05

### Changed

- Package versions bumped to 0.1.40; the custom-server demo consumes a local package tarball with the new
  dependencies (`i18next`, `tailwind-merge`, `lucide-react`, `class-variance-authority`).

### Fixed

- **Stylesheet export path.** The `@drawboard/authagonal-login` styles export points at `dist/index.css` instead
  of `styles.css`.

## [0.1.39], 2026-04-05

### Changed

- **Login package styles are a side effect import.** `login-app/src/index.ts` imports its stylesheet as a side
  effect so consumers get the styles without a separate import. Package versions bumped to 0.1.39.

## [0.1.38], 2026-04-05

### Changed

- **Compiled library**: `@drawboard/authagonal-login` now ships compiled JS + CSS in `dist/` instead of raw TypeScript source. Consumers no longer need Tailwind or the Vite build toolchain.

## [0.1.37], 2026-04-05

### Changed

- **`@drawboard/authagonal-login` ships compiled output.** The package previously exported raw TypeScript that
  used `@/` path aliases, which broke any consumer that did not configure the same aliases. It now builds as an
  ES module library (`dist/index.js` plus type declarations) with React externalized, and its `exports` point at
  `dist/`. `vite.config.ts` is the library build and the new `vite.spa.config.ts` builds the standalone SPA.
- **Server image builds the standalone SPA.** The `Dockerfile` runs `build:spa` instead of the library build.

## [0.1.36], 2026-04-05

### Changed

- Package version bump (server, demo and `@drawboard/authagonal-login` set to 0.1.36). The release commit
  repeats the 0.1.35 message about multi-hook support and `ClusterNode`; the range carries no source changes.

## [0.1.35], 2026-04-05

### Changed

- Package version bump (server, demo and `@drawboard/authagonal-login` set to 0.1.35). The release commit
  message describes multi-hook support and `ClusterNode`, but that code is already in the 0.1.33 range and this
  range carries no source changes.

## [0.1.34], 2026-04-05

### Changed

- Package version bump (server, demo and `@drawboard/authagonal-login` set to 0.1.34). The release commit
  carries no source changes.

## [0.1.33], 2026-04-05

### Added

- **Role-based access control.** `Role` (`Id`, `Name`, `Description`, `CreatedAt`, `UpdatedAt`), `IRoleStore`
  and a role admin API: `GET/POST /api/v1/roles/`, `GET/PUT/DELETE /api/v1/roles/{roleId}`,
  `POST /api/v1/roles/assign`, `POST /api/v1/roles/unassign` and `GET /api/v1/roles/user/{userId}`. `AuthUser`
  gains a `Roles` list.
- **Roles and SCIM groups in tokens (opt-in).** `OAuthClient.IncludeGroupsInTokens` (default `false`) makes the
  token service emit the user's roles and SCIM groups, and the userinfo endpoint reflects them for clients that
  opt in.
- **`AuthUser.LastLoginAt`** is recorded on every successful sign-in.
- **`IAuditLogger`.** `LogAsync(actor, action, entityType, entityId, detail)` is called from the admin and auth
  endpoints so a host can record an audit trail. `NullAuditLogger` is the default.
- **Multiple `IAuthHook` implementations.** Endpoints take `IEnumerable<IAuthHook>` and run every registered
  hook in registration order through the new `AuthHookExtensions` (`RunOnUserAuthenticatedAsync`,
  `RunOnUserCreatedAsync`, `RunOnLoginFailedAsync`, `RunOnTokenIssuedAsync`, `RunResolveMfaPolicyAsync`,
  `RunOnMfaVerifiedAsync`). `RunResolveMfaPolicyAsync` threads the policy through each hook in turn.
- **Cluster node identity and leader election.** `ClusterNode` is extracted as the identity primitive (it was
  buried in `DistributedRateLimiter`) and `ClusterLeaderService` elects the lowest node id among live gossip
  peers as leader. `ClusterDiscoveryService` and `ClusterGossipService` use `ClusterNode` directly.

### Changed

- **`IRateLimiter` and the cluster services are reworked** to sit on `ClusterNode`; hosts that implement
  `IRateLimiter` or reference the gossip types directly should rebuild against this release.

## [0.1.32], 2026-04-01

### Added

- **`ITenantContext`.** Issuer resolution moves behind this interface so a multi-tenant host can supply
  per-tenant configuration. `DefaultTenantContext` serves single-tenant deployments by reading the issuer from
  configuration, and endpoints use the injected context instead of reading `IConfiguration["Issuer"]` directly.
- **`IKeyManager`.** Signing key management is extracted behind an interface so a host can plug in a per-tenant
  key strategy.
- **Tailwind-based login UI.** The login SPA is rebuilt on Tailwind CSS with reusable `Button`, `Input`,
  `Label`, `Card`, `Alert` and `Separator` components (CVA variants), `lucide-react` status icons and `@/` path
  aliases. All authentication pages are migrated.

### Changed

- **Storage service registrations use `TryAdd` semantics**, so a multi-tenant host can register scoped
  implementations before the library's defaults.
- **License** changes from proprietary (Drawboard Ltd.) to MIT.

## [0.1.31], 2026-03-31

### Added

- **Self-service registration**: `POST /api/auth/register` endpoint with distributed per-IP rate limiting (5 registrations per IP per hour, configurable).
- **Distributed rate limiting**: CRDT G-Counter shared via gossip protocol across cluster instances.
- **MIT license**: switched from proprietary to MIT.

### Changed

- **Cluster node identity**: each instance generates a random hex node ID at startup for gossip protocol identification.
- **Cluster leader election**: `ClusterLeaderService` elects a single leader among discovered peers for cluster-wide coordination.

## [0.1.30], 2026-03-30

### Added

- **Role-based access control**: `Role` model, `IRoleStore`/`TableRoleStore`, and admin API endpoints at `/api/v1/roles/` for CRUD, assign, unassign, and user-role queries.
- **Multi-tenant abstractions**: `ITenantContext` and `IKeyManager` interfaces for per-tenant configuration and signing key isolation. `DefaultTenantContext` reads from `IConfiguration`.
- **Tailwind CSS**: login SPA migrated from custom CSS to Tailwind. Reusable UI components exported: `Button`, `Input`, `Label`, `Card`, `Alert`, `Separator`, `cn`.
- **Multiple IAuthHook support**: all registered `IAuthHook` implementations now run in registration order via `IEnumerable<IAuthHook>` pipeline.
- **Backup & restore library**: `src/Authagonal.Backup` with `BackupService`, `RestoreService`, tombstone-based delete tracking, merge and rollup for backup compaction.

## [0.1.29], 2026-03-30

### Added

- **SCIM request logging middleware** in `AuthagonalExtensions`, to diagnose SCIM connectivity from identity
  providers.

## [0.1.28], 2026-03-30

### Changed

- **SCIM auth handler debug logging.** `ScimBearerAuthenticationHandler` logs additional detail to help diagnose
  Entra connectivity. No behaviour change.

## [0.1.27], 2026-03-30

### Changed

- **Demo SAML metadata** points at the unified Entra enterprise app that supports both SAML SSO and SCIM
  provisioning (`demos/custom-server/appsettings.json`, `demos/docker-compose.yml`).

### Fixed

- **Ambiguous route for the SCIM base URL.** `/scim/v2` and `/scim/v2/` both matched and conflicted with the SPA
  fallback route (`AmbiguousMatchException`). Only `/scim/v2/` is mapped now.

## [0.1.26], 2026-03-30

### Fixed

- **SCIM base URL handler**: Entra ID hits `/scim/v2` directly during credential validation. Added a handler that returns `ServiceProviderConfig` instead of falling through to the SPA catch-all.

## [0.1.25], 2026-03-30

### Added

- **Entra SAML integration**: configured Entra ID enterprise app for SAML SSO in the demo environment.
- **SAML login hint passthrough**: email entered on the login page is now passed to the SAML IdP via both the `Subject/NameID` element in the AuthnRequest and the `login_hint` query parameter.
- **MFA back navigation**: MFA setup page accepts a `backUrl` parameter, allowing users to return to the originating app after managing MFA settings.
- **Sample app tab UI**: logged-in view now uses horizontal tabs (Profile, API Explorer, Token) with an MFA Settings link.

## [0.1.24], 2026-03-30

### Added

- **SCIM 2.0 provisioning**: full inbound user and group provisioning from enterprise identity providers (Microsoft Entra ID, Okta, OneLogin).
  - `POST /scim/v2/Users`, `GET /scim/v2/Users`, `GET /scim/v2/Users/{id}`, `PUT /scim/v2/Users/{id}`, `PATCH /scim/v2/Users/{id}`, `DELETE /scim/v2/Users/{id}`, user CRUD with soft-delete deactivation.
  - `POST /scim/v2/Groups`, `GET /scim/v2/Groups`, `GET /scim/v2/Groups/{id}`, `PUT /scim/v2/Groups/{id}`, `PATCH /scim/v2/Groups/{id}`, `DELETE /scim/v2/Groups/{id}`, group CRUD with member add/remove via PATCH.
  - `GET /scim/v2/ServiceProviderConfig`, `GET /scim/v2/Schemas`, `GET /scim/v2/ResourceTypes`, SCIM discovery endpoints.
  - SCIM filter support: `eq` on `userName`/`externalId`/`displayName`, `co` on `displayName`.
  - Paginated list responses with `startIndex` and `count`.
- **SCIM token authentication**: per-client static Bearer tokens (stored SHA-256 hashed). Custom `ScimBearer` authentication scheme and `ScimProvisioning` authorization policy.
  - `POST /api/v1/scim/tokens`, generate a SCIM token for a client (returns raw token once).
  - `GET /api/v1/scim/tokens?clientId={id}`, list tokens (metadata only).
  - `DELETE /api/v1/scim/tokens/{tokenId}?clientId={id}`, revoke a token.
- **SCIM group model**: `ScimGroup` with `DisplayName`, `ExternalId`, `OrganizationId`, and `MemberUserIds`. `IScimGroupStore` interface and `TableScimGroupStore` Azure Table Storage implementation.
- **User externalId**: `AuthUser.ExternalId` property for IdP-assigned identifiers. `UserExternalIds` table provides O(1) lookup by `(clientId, externalId)`.
- **IsActive guard**: deactivated users (`IsActive = false`) are rejected at password login, SAML SSO, OIDC SSO, refresh token exchange, and cookie validation.
- **SCIM-triggered TCC provisioning**: SCIM user creation triggers downstream TCC provisioning if the client has `ProvisioningApps` configured.
- **SCIM documentation**: `docs/scim.md` with IdP setup guides (Entra ID, Okta, OneLogin), endpoint reference, and attribute mapping. Localized stubs for de, es, fr, pt, vi, zh-Hans.

### Changed

- **`AuthUser` model**: added `ExternalId`, `IsActive` (default `true`), `ScimProvisionedByClientId` properties.
- **`IUserStore`**: added `FindByExternalIdAsync`, `ListAsync`, `SetExternalIdAsync`, `RemoveExternalIdAsync` methods.
- **`TableUserStore`**: now accepts a `userExternalIdsTable` parameter; implements new `IUserStore` methods.
- **`ServiceCollectionExtensions`**: registers 4 new tables (`UserExternalIds`, `ScimTokens`, `ScimGroups`, `ScimGroupExternalIds`) and 2 new stores (`IScimTokenStore`, `IScimGroupStore`).
- **`AuthagonalExtensions`**: adds `ScimBearer` auth scheme, `ScimProvisioning` policy, wires SCIM endpoints.
- **Cookie validation**: `OnValidatePrincipal` now rejects inactive users.
- **Token refresh**: `HandleRefreshTokenAsync` now rejects deactivated users.

### Fixed

- **QR code test**: `TotpSetup_ReturnsQrCodeAndSetupToken` test assertion updated from SVG to PNG to match actual QR code output format.

## [0.1.23], 2026-03-30

### Changed

- **`Microsoft.Bcl.Memory` dependency** added to `Authagonal.Server`. Package versions bumped to 0.1.23.

## [0.1.22], 2026-03-30

### Changed

- **Terms-of-service acceptance moved to registration.** The checkbox is removed from the custom-server demo's
  login page and required only on its registration page.

## [0.1.21], 2026-03-30

### Fixed

- **Login app TOTP setup state types the manual key.** `MfaSetupPage` adds `manualKey` to its TOTP setup state
  so the Base32 key returned by the setup endpoint (0.1.19) is carried to the manual-entry field.

## [0.1.20], 2026-03-30

### Fixed

- **Pending MFA credentials no longer appear in the setup status.** The MFA setup status endpoint excludes
  credentials still named `TOTP (pending)` or `WebAuthn (pending)` from both the method list and the "MFA
  enabled" determination, so an abandoned setup is not reported as an enrolled factor.

## [0.1.19], 2026-03-30

### Added

- **Manual TOTP entry.** The TOTP setup step returns the secret as a Base32 key so users can type it in when the
  QR code cannot be scanned.
- **"Skip for now" on MFA setup** when setup is not forced (`MfaPolicy` is not `Required`). New strings are
  translated across 7 languages.

### Changed

- **TOTP QR codes are generated as PNG instead of SVG** for broader authenticator-app compatibility.

## [0.1.18], 2026-03-30

### Fixed

- **Orphaned MFA setup credentials broke enrollment.** Pending TOTP and WebAuthn setup credentials left by
  cancelled attempts are now cleaned up when a new setup starts, and the "is TOTP already enrolled" check
  ignores pending credentials, so a user who abandoned setup once can enroll later.

## [0.1.17], 2026-03-30

### Added

- **MFA enrollment prompt after password login.** When the effective MFA policy is `Enabled` and the user has
  not enrolled, `POST /api/auth/login` now includes `mfaAvailable: true` and the `clientId` in its success
  response. The login SPA uses it to offer MFA setup once per user and client (dismissal is remembered in
  `localStorage`), and the user can continue without enrolling. `MfaLoginResponse` in the login package types
  gains `mfaAvailable` and `clientId`.
- **Prompt strings** in 8 languages (en, de, es, fr, pt, tlh, vi, zh-Hans).

## [0.1.16], 2026-03-30

### Added

- **MIT license.** A `LICENSE` file is added and the package metadata declares MIT.

### Changed

- **Demo server MFA policy** is `Required` instead of optional in `demos/custom-server/appsettings.json`.

## [0.1.15], 2026-03-30

### Added

- **MFA documentation** in English and 6 translations (de, es, fr, pt, vi, zh-Hans), with a new Security section
  in the docs navigation and the labels added to every docs locale.

### Changed

- Package versions bumped to 0.1.15 (`Authagonal.Server`, `Authagonal.Storage`, `@drawboard/authagonal-login`).

## [0.1.14], 2026-03-30

### Added

- **Gzip compression for backups.** `Authagonal.Backup` takes an optional `--gzip` flag that writes `.jsonl.gz`
  files, and `Authagonal.Restore` decompresses `.gz` backups automatically. The backup and restore docs (7
  languages) gain compression examples, and Backup & Restore appears in the docs sidebar.

## [0.1.13], 2026-03-29

### Added

- **Backup and restore documentation** in 7 languages (en, de, es, fr, pt, vi, zh-Hans), linked from the docs
  index.
- **`tag.sh`** release helper script.

### Changed

- **Docker builds and deploys run on tags only.** The redundant `docker.yml` workflow (master push and PR) is
  removed because `release.yml` (tag-triggered) already did the same work.

## [0.1.12], 2026-03-29

### Fixed

- **Checkboxes and radios rendered full width.** The login app's global `input { width: 100% }` rule is now
  scoped to exclude checkbox and radio inputs, so the terms-of-service checkbox no longer stretches.

## [0.1.11], 2026-03-29

### Changed

- Package references and the `@drawboard/authagonal-login` version bumped to 0.1.11.

### Fixed

- **Terms-of-service checkbox alignment** in the custom-server demo login page.

## [0.1.10], 2026-03-29

### Changed

- **Node 24 build toolchain.** The release workflow and the Dockerfiles (server image, custom-server demo,
  sample-app frontend) move to Node 24.

### Fixed

- **Deprecated forwarded-header network types.** `AuthagonalExtensions` replaces
  `Microsoft.AspNetCore.HttpOverrides.IPNetwork` / `KnownNetworks` with `System.Net.IPNetwork` /
  `KnownIPNetworks` when trusting forwarded headers, replacing the obsolete types. The trusted range
  (`0.0.0.0/0`) is unchanged.

## [0.1.9], 2026-03-29

### Improved

- **Login UX**: added a "Continue" button after the email field instead of relying on a hidden blur-triggered SSO check. External provider buttons (e.g. Google) now collapse into a compact "Or sign in with..." link once the password field is shown, and can be expanded again by clicking the link.
- **Registration link always visible**: "Don't have an account? Create one" link is now shown below the form at all times, not just after the password field appears.
- **i18n completeness**: added `continue`, `noAccount`, `createAccount`, and `orSignInWith` translation keys across all 8 languages (en, de, es, fr, pt, vi, zh-Hans, tlh).

## [0.1.8], 2026-03-29

### Added

- **Multi-factor authentication**: TOTP (authenticator apps), WebAuthn/passkeys, and recovery codes. MFA is enforced per-client via `MfaPolicy` on the client configuration (`Disabled`, `Enabled`, `Required`).
  - `POST /api/auth/mfa/verify`, challenge verification (TOTP code, WebAuthn assertion, or recovery code)
  - `GET /api/auth/mfa/status`, enrolled methods for the current user
  - `POST /api/auth/mfa/totp/setup` + `POST /api/auth/mfa/totp/confirm`, TOTP enrollment with QR code
  - `POST /api/auth/mfa/webauthn/setup` + `POST /api/auth/mfa/webauthn/confirm`, passkey enrollment
  - `POST /api/auth/mfa/recovery/generate`, generate 10 one-time recovery codes
  - `DELETE /api/auth/mfa/credentials/{id}`, remove an enrolled method
- **MFA admin endpoints**: `GET /api/v1/profile/{userId}/mfa`, `DELETE /api/v1/profile/{userId}/mfa`, `DELETE /api/v1/profile/{userId}/mfa/{id}` for admin MFA management.
- **MFA policy hook**: `IAuthHook.ResolveMfaPolicyAsync` allows per-user/org override of the client's MFA policy. `IAuthHook.OnMfaVerifiedAsync` fires after successful MFA verification.
- **Setup token flow**: when `MfaPolicy=Required` and the user has no MFA enrolled, login returns a setup token. The MFA setup endpoints accept this token via `X-MFA-Setup-Token` header, allowing enrollment before cookie authentication.
- **MFA frontend**: `MfaChallengePage` (TOTP/passkey/recovery code entry) and `MfaSetupPage` (QR code scanning, passkey registration, recovery code generation) added to the login SPA.
- **Demo: self-service registration**: `POST /api/auth/register` endpoint for the demo server, plus a registration page in the demo login app.
- **Demo: user purge**: background service deletes demo users older than 24 hours.
- **Table Storage restore tool**: `tools/Authagonal.Restore/` reads `.jsonl` backups produced by `authagonal-backup` and restores to Table Storage. Supports `upsert`, `merge`, and `clean` modes.

### Changed

- **Login response**: `POST /api/auth/login` may now return `{ mfaRequired, challengeId, methods, webAuthn }` or `{ mfaSetupRequired, setupToken }` instead of setting a cookie directly.
- **Fido2.AspNet** dependency added for WebAuthn credential verification.
- **QRCoder** dependency added for server-side QR code generation.

## [0.1.7], 2026-03-29

### Added

- **Table Storage backup tool.** `tools/Authagonal.Backup` is a CLI that exports every Authagonal table to JSONL
  files. Incremental mode uses the Azure Table Storage `Timestamp` property so only entities modified since the
  last backup are exported. A Dockerfile is included for cron or container use.

## [0.1.6], 2026-03-29

### Added

- **Branding-controlled language picker.** `branding.json` accepts a `languages` array of `{ code, label }`
  entries that decides which languages the login UI offers. When it is absent the standard 7 languages are shown
  (`languages` defaults to `null` in the login app's branding type).
- **Klingon (`tlh`) translation.** A `tlh` locale is bundled with the login app as an easter egg and is shown in
  the demo's picker.

### Changed

- **Release and demo deploy workflows.** The duplicate `deploy-demo` job is removed from `release.yml` (the
  master-push deploy already covers the same commit), and the remaining deploy jobs use the `azure-demo` GitHub
  environment for Azure OIDC federation, because federated credentials cannot match a `refs/tags/v*` wildcard
  subject. `demos/infra/setup.sh` now creates OIDC federated credentials instead of the deprecated `--sdk-auth`
  service principal.

## [0.1.5], 2026-03-29

### Added

- **Integration test suite**: 48 API endpoint tests covering health, discovery/JWKS, auth (login, session, logout, SSO, lockout, password reset), OAuth (client_credentials, authorization code + PKCE, refresh tokens, revocation, userinfo), and admin endpoints (user CRUD, external identity linking). All tests use an in-memory test server with no external dependencies.
- **ASP.NET Identity hash compatibility**: `PasswordHasher` now verifies ASP.NET Identity V3 hashes (PBKDF2 with SHA1/256/384/512, variable iterations and salt sizes). Migrated users are auto-upgraded to the native format on next login.
- **Configurable admin scope**: `AdminApi:Scope` setting (default `authagonal-admin`) controls which JWT scope grants admin access. Set to `projects-identity-admin` for IdentityServer migration compatibility.
- **`NullEmailService`**: no-op email service is now the default. Register a real `IEmailService` (e.g., the built-in SendGrid `EmailService`) before `AddAuthagonal()` to enable email delivery.

## [0.1.4], 2026-03-29

### Added

- **npm package README**: `@drawboard/authagonal-login` now includes a comprehensive README covering installation, quick start, page customization, full API client reference, branding, i18n, and exports.
- **Docs favicon**: documentation site now uses the Authagonal logo as its browser tab icon.

## [0.1.3], 2026-03-29

### Changed

- **Demo consumes published packages**: demo `CustomAuthServer` now references NuGet packages from nuget.org and `@drawboard/authagonal-login` from npm, instead of building from source. The Docker build no longer needs the login-app source tree.
- **CI release workflow**: consolidated `nuget.yml`, `npm.yml`, and tag-triggered Docker builds into a single `release.yml` with proper job ordering: publish NuGet → wait for indexing → publish npm → wait for indexing → build Docker images → deploy. Eliminates the race condition where Docker builds could start before packages were available on registries.
- **Docker workflow**: `docker.yml` now only triggers on `master` branch pushes (tag builds handled by `release.yml`).

## [0.1.1], 2026-03-29

### Fixed

- **i18n module duplication**: consumers importing `useTranslation` from their own `react-i18next` copy got a different instance than the one initialized by the base package. Fixed by re-exporting `useTranslation` from `@drawboard/authagonal-login`.
- **OAuth returnUrl dropped on SSO redirect**: the authorize endpoint generated a full URL as the returnUrl, which was rejected by both client-side `isSafeReturnUrl()` and server-side `SanitizeReturnUrl()` (both require relative paths). Fixed by using a relative path.
- **Language detection not persisting**: added `localStorage` to `i18next-browser-languagedetector` order and caches arrays.
- **OIDC error display**: login page now reads `error` / `error_description` from URL params and displays them.

### Added

- **Localizable branding strings**: `welcomeTitle` and `welcomeSubtitle` in `branding.json` now accept `LocalizedString` (a plain string or a `{ "en": "...", "es": "..." }` object). New `resolveLocalized()` helper resolves the best match for the current language.
- **Sign-out button**: login page detects existing sessions and shows a "Signed in as" view with a sign-out button, instead of showing the login form.
- **NuGet package READMEs**: `Authagonal.Server`, `Authagonal.Core`, and `Authagonal.Storage` now include README files displayed on nuget.org.
- **i18n keys**: added `signedInAs`, `signedInMessage`, `signOut`, `welcomeTitle`, `welcomeSubtitle`, `continueWith`, `or` to all 7 language files.

## [0.1.0], 2026-03-29

### Added

- **Docker packaging**: multi-stage `Dockerfile` builds the React SPA and .NET server into a single image. SPA served as static files from `wwwroot/` on the same origin as the API.
- **`Dockerfile.migration`**: separate image for the SQL Server → Table Storage migration tool.
- **`docker-compose.yml`**: local development setup with Azurite storage emulator.
- **Static file serving**: `UseDefaultFiles()`, `UseStaticFiles()`, and `MapFallbackToFile("index.html")` added to `Program.cs` for SPA hosting.
- **TCC provisioning system**: replaces the single-webhook provisioning with a Try-Confirm-Cancel pattern:
  - N provisioning apps defined in configuration (`ProvisioningApps` section) with callback URLs and API keys.
  - Clients declare which apps they provision into via `ProvisioningApps` field.
  - Provisioning runs at the authorize endpoint, before a code is issued, the user is provisioned into all required apps.
  - Per-user/per-app tracking in the `UserProvisions` table prevents re-provisioning on subsequent logins.
  - Try phase: calls each app's `/try` endpoint with user details, app can approve or reject.
  - Confirm phase: on all-approve, calls `/confirm` on each app to commit.
  - Cancel phase: on any failure, calls `/cancel` on successful tries to clean up.
  - Partial confirm failure: stores provision records for confirmed apps so only failed ones are retried.
- **`IProvisioningOrchestrator`** interface and `TccProvisioningOrchestrator` implementation.
- **`IUserProvisionStore`** interface and `TableUserProvisionStore` for Azure Table Storage.
- **`UserProvisionEntity`**: table entity keyed by `(userId, appId)`.
- **Deprovision on user delete**: `DELETE /api/v1/profile/{userId}` now calls `DeprovisionAllAsync` to notify all downstream apps.
- **Runtime branding**: login SPA reads `/branding.json` at startup for customization without rebuilding:
  - `appName`, header text and browser tab title.
  - `logoUrl`, replaces text header with an image.
  - `primaryColor`, buttons, links, focus rings (via CSS custom properties).
  - `showForgotPassword`, toggle the forgot password link.
  - `customCssUrl`, load additional CSS for deeper styling.
- **CSS custom properties**: primary color exposed as `--color-primary`, used throughout styles via `color-mix()` for hover/focus variants.
- **GitHub Pages documentation site**: overview, installation, quickstart, configuration, branding, provisioning, SAML, OIDC federation, admin API, auth API, and migration guides.
- **`IAuthHook` extensibility point**: lifecycle hooks for authentication events. Implementations are called on login success/failure, user creation, and token issuance. Throw from a hook to abort the operation (e.g., reject a login). Default implementation is a no-op (`NullAuthHook`).
  - `OnUserAuthenticatedAsync`, after password, SAML, or OIDC login.
  - `OnUserCreatedAsync`, after user creation via SSO or admin API.
  - `OnLoginFailedAsync`, on invalid credentials or lockout.
  - `OnTokenIssuedAsync`, when tokens are issued via the token endpoint.
- **Composable extension methods**: `AddAuthagonal()`, `UseAuthagonal()`, `MapAuthagonalEndpoints()` allow hosting Authagonal as a library in any ASP.NET Core application. Override `IEmailService`, `IAuthHook`, `IProvisioningOrchestrator`, or `ISecretProvider` by registering before `AddAuthagonal()`.
- **Demo: custom-server**: shows hosting Authagonal with custom `IAuthHook` (audit logging), custom `IEmailService` (console output), custom branding, and custom endpoints.
- **Demo: sample-app**: shows a client application (ASP.NET API + React SPA) authenticating via Authagonal using OIDC authorization code + PKCE, with protected API calls using JWT bearer tokens.
- **Demo: custom-server frontend**: custom login-app that installs `@drawboard/authagonal-login` as an npm dependency and overrides `LoginPage` (adds Terms of Service checkbox) and `AuthLayout` (adds branded footer), while reusing base `ForgotPasswordPage` and `ResetPasswordPage` as-is.
- **Configurable password policy**: `PasswordPolicy` configuration section controls min length, character requirements. `GET /api/auth/password-policy` endpoint exposes rules dynamically. Frontend fetches policy instead of hardcoding. Password validation now enforced on admin user registration too.
- **SAML/OIDC providers from configuration**: `SamlProviders` and `OidcProviders` config sections seed identity providers on startup (same pattern as `Clients`). SSO domain mappings are registered automatically from `AllowedDomains`.
- **`ProviderSeedService`**: `IHostedService` that seeds SAML and OIDC providers from configuration, with secret protection via `ISecretProvider`.
- **Login-app component library exports**: `@drawboard/authagonal-login` now exports all components, pages, branding hooks, API client, and types via `src/index.ts` with proper `exports` field in package.json. Consumers can `npm install` and import individual pieces.
- **CI/CD**: GitHub Actions workflows for Docker Hub publishing (`drawboardci/authagonal`, `drawboardci/authagonal-migration`) and npm publishing (`@drawboard/authagonal-login`).
- **i18n**: login SPA supports 7 languages (English, Chinese Simplified, German, French, Spanish, Vietnamese, Portuguese) with browser detection and language selector.
- **NuGet packaging**: `Authagonal.Server`, `Authagonal.Core`, `Authagonal.Storage` published to nuget.org.

### Changed

- **CSP header**: changed from `default-src 'none'` to `default-src 'self'; frame-ancestors 'none'; object-src 'none'` to allow the SPA to load resources from the same origin.
- **`OAuthClient` model**: added `ProvisioningApps` list field.
- **`ClientEntity`**: added `ProvisioningAppsJson` column (JSON-serialized string array, same pattern as other list fields).
- **`ServiceCollectionExtensions`**: registers `UserProvisions` table and `IUserProvisionStore`.
- **Authorize endpoint**: now injects `IUserStore` and `IProvisioningOrchestrator`, runs TCC provisioning between auth check and code issuance.
- **Admin `RegisterUser`**: no longer calls provisioning webhook; creates users with a generated GUID. Provisioning happens at authorize time.
- **Admin `DeleteUser`**: calls `IProvisioningOrchestrator.DeprovisionAllAsync` instead of `NotifyUserDeletedAsync`.
- **`Program.cs`**: refactored from inline setup to composable extension methods (`AddAuthagonal`, `UseAuthagonal`, `MapAuthagonalEndpoints`). Now 13 lines.
- **Token endpoint**: fires `IAuthHook.OnTokenIssuedAsync` on successful token issuance.
- **Auth endpoints**: fire `IAuthHook.OnUserAuthenticatedAsync` / `OnLoginFailedAsync`.
- **SAML/OIDC endpoints**: fire `IAuthHook.OnUserCreatedAsync` and `OnUserAuthenticatedAsync`.
- **Admin user endpoint**: fires `IAuthHook.OnUserCreatedAsync` on user registration; now validates password strength.
- **`PasswordValidator`**: refactored from hardcoded constants to accept a `PasswordPolicy` parameter.
- **`ResetPasswordPage`**: fetches password requirements from `GET /api/auth/password-policy` instead of hardcoding rules.
- **Scope rename**: `projects-identity-admin` renamed to `authagonal-admin`.

### Removed

- **`IUserProvisioningService`**: replaced by `IProvisioningOrchestrator`.
- **`UserProvisioningService`**: replaced by `TccProvisioningOrchestrator`.
- **Provisioning in SAML/OIDC flows**: SSO endpoints now just create users in Authagonal without external provisioning calls. Provisioning is deferred to the authorize endpoint where the client (and its required apps) are known.
- **`Provisioning:WebhookUrl` / `Provisioning:ApiKey` config**: replaced by per-app configuration under `ProvisioningApps`.
