---
layout: default
title: Migration
---

# Migration from Duende IdentityServer

The `Authagonal.Migration` package performs a one-time migration from Duende IdentityServer + SQL
Server into Authagonal's stores. The same engine is available two ways:

- **Hosted runner** (recommended): a background service inside your Authagonal host that runs the
  migration once on deploy, gated on cluster leadership, without blocking startup.
- **CLI**: `tools/Authagonal.Migration.Cli`, for local/offline runs against a Table Storage target.

SqlClient lives only in this package, so hosts that don't migrate never inherit it.

## Before you upgrade: finish an unfinished migration

**If a migration run from an earlier release or build stopped, or failed before its MFA pass finished, finish the migration with this release's [CLI](#cli) before the upgraded server takes sign-ins.**

- **Why.** Users that run wrote can have MFA on and no factor yet. Until an MFA pass succeeds, the upgraded server offers such a user a new set-up after their password. Once they complete it, the authenticator in the source is never imported.
- **The hosted runner cannot do this.** It runs in the background of a server that is already listening (by default it starts 30 seconds later). Keep it off while the CLI runs.
- **Are you affected?** You are if the report of your last real run has an `Mfa:` error, or that run never finished. To check an Azure Table Storage target, run this release's CLI with `--DryRun true`: `MfaCredentialsCreated` above `0` means there are factors still to be copied (those of users not yet in the target count too). It also names, in a warning, anyone who already has a factor of their own in place of the source's.

Run the CLI until it exits `0`. If the CLI cannot write your target, because it encrypts PII or is not Azure Table Storage, keep sign-ins away from the upgraded server until the hosted runner has completed without errors. Give the runner a new `Migration:Version`: a release before v0.22.0 could mark a run completed although a pass had failed, and the runner skips a completed version. Whatever your target, it keeps that marker in Azure Table Storage, so it needs `Storage:ConnectionString` or `Storage:TableServiceUri`. On a SQL or DynamoDB host that registers its provider before `AddAuthagonal`, as [Installation](installation) shows, either setting in the server's configuration also moves its Data Protection key ring to Azure Blob Storage, so people already signed in are signed out; if your server does not run with one today, give it only to `AddAuthagonalDuendeMigration`, in an `IConfiguration` of its own that also holds the `Migration` section, and the key ring stays where it is.

## Hosted runner

Add it after `AddAuthagonal` (it depends on the stores, the secret provider, and cluster leadership):

```csharp
builder.Services.AddAuthagonal(builder.Configuration, c => c.UseAzureStorage(blob, table));
builder.Services.AddAuthagonalDuendeMigration(builder.Configuration);

var app = builder.Build();
app.MapAuthagonalEndpoints();
app.MapAuthagonalDuendeMigration();   // GET /admin/migration/status
```

The second `Map` call is required and separate: this package references `Authagonal.Server`, so
`MapAuthagonalEndpoints` cannot reach it. Without it `GET /admin/migration/status` answers 404,
indistinguishable from the `IdentityAdmin` policy refusing you, and the run logs a warning at startup
saying so.

Configure via the `Migration` section:

```json
{
  "Migration": {
    "Enabled": true,
    "DryRun": false,
    "Version": "1",
    "UsersMode": "CreateOnly",
    "MigrateClients": true,
    "MigrateRefreshTokens": false,
    "LeaseWaitMinutes": 10,
    "StartupDelaySeconds": 30,
    "Source": { "ConnectionString": "Server=...;Database=Identity;..." }
  }
}
```

The runner:

1. Waits `StartupDelaySeconds` (seed services finish first; startup is never blocked).
2. Skips if a `Completed`, non-`DryRun` marker already exists for `Version`.
3. Waits up to `LeaseWaitMinutes` to become cluster leader (only one pod runs the migration).
4. Writes a `Started` marker, runs the engine, then a `Completed`/`Failed` marker with the report.

Losing leadership mid-run cancels the engine; the new leader re-runs, safe because every pass is
idempotent. Check progress at `GET /admin/migration/status` (gated by the `IdentityAdmin` policy).

## CLI

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=sql.example.com;Database=Identity;User Id=...;Password=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
  --DryRun true --UsersMode CreateOnly
```

(No `--` separator after the image name.) Or from source:

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  --DryRun true
```

The command line is checked before anything is connected to or written. An argument the tool does not know, an option without its value or a value it cannot read (a switch given something other than `true` or `false`, a mode it does not have) is reported and the tool exits `1`. A switch on its own means `true`, `--dry-run` is the same as `--DryRun`, and names and values ignore case. `--help` lists the options. A dry run writes nothing to the target and creates no tables in it.

## What gets migrated

| Source (SQL Server) | Target | Notes |
|---|---|---|
| `AspNetUsers` + `AspNetUserClaims` | Users + email/name indexes | Ids preserved verbatim. Claim folding: `given_name`→FirstName, `family_name`→LastName, `company`→CompanyName, `org_id`→OrganizationId (xmlsoap variants too); email claims dropped; everything else → custom attributes. Claim types compare ignoring case, so `Company`, `company` and `COMPANY` are one claim and any other claim type, `Industry` for one, is one custom attribute in any case; claims are read in claim-`Id` order and the last row of a type wins. Null password hashes (external-SSO-only users) are fine. When the source `AspNetUsers` has them, the `FirstName`, `LastName`, `DateCreated`, `IsBlocked`, `IsDeleted`, `ChangePassword` and `PhoneNumberConfirmed` columns are carried too (IdentityExpress-style schemas; a plain Duende schema without them migrates as before): a non-empty `FirstName`/`LastName` column wins over the `given_name`/`family_name` claims, a blocked or deleted user is migrated inactive (`IsActive = false`, so they cannot sign in), `DateCreated` becomes the user's creation date (otherwise the migration time), `ChangePassword` makes the user change their password at their first password sign-in, and `PhoneNumberConfirmed` is kept beside the phone number (see below). BCrypt, ASP.NET Identity V2 and ASP.NET Identity V3 (every Microsoft PRF: HMAC-SHA1, SHA256, SHA512) hashes verify unchanged and upgrade to native PBKDF2 on next login. |
| `AspNetUserLogins` | UserLogins | A login the target has on another user stays there, with a warning; of several source rows for one provider and key, one not deleted, then not blocked, then lowest user id wins |
| `AspNetRoles` + `AspNetUserRoles` | Roles + user role links | Role id→name map resolves user assignments |
| `ApiScopes` + `IdentityResources` | Scopes | Existing (seed) names skipped; scope claims copied |
| Duende `Clients` + child tables | Clients | Secrets tagged `SHA256$`/`SHA512$` by digest length (others dropped with a warning); expired secrets skipped; config-seeded clients win (skipped) |
| Duende `ApiResources` | (flattened) | Audiences → migration-created clients; resource claims → migration-created scopes |
| `SamlProviderConfigurations` | SamlProviders + SsoDomains | `AllowedDomains` CSV split into SSO domain records |
| `OidcProviderConfigurations` | OidcProviders + SsoDomains | Same domain splitting |
| `AspNetUserTokens` (`AuthenticatorKey`, `RecoveryCodes`) | MfaCredentials | TOTP secret base32→protected (`duende-totp`); recovery codes hashed (`duende-rc-{n}`); only for a user with `TwoFactorEnabled`; written before the row of a user the run creates; a user already in the target with any confirmed credential is skipped |
| Duende `PersistedGrants` (refresh tokens) | Grants | **Not possible against stock Duende**, see below. Requires `MigrateRefreshTokens` *and* `SourceGrantKeysAreUnhashed`; otherwise skipped with a warning and users re-login. |

### Password change, phone confirmation, claims and column types

These optional `AspNetUsers` columns and claims are read when the source has them; a source without them migrates as before.

- **`ChangePassword` becomes a required password change.** A user whose `ChangePassword` column is set (a `bit`, or an integer type where non-zero is set; a missing column or a NULL is clear) is migrated flagged `PasswordChangeRequired`. The flag does not stop the password from working, it stops the session: at the user's first password sign-in, once the password and any MFA step the user has or must enrol are passed, no session is issued and the sign-in answers `403` with `password_change_required` and a single-use `resetToken`, the same kind of token a forgot-password email carries. The login app takes that answer to its reset page (`/reset-password?p=<token>&reason=password_change_required`), which says why the user is there; setting the new password there clears the flag, and the next sign-in is an ordinary one. Only password sign-ins are gated: SAML, OIDC and passkey sign-ins are not. See [Auth API](auth-api#login).
- **`PhoneNumberConfirmed` comes across** (read like `ChangePassword`) and the admin API returns it beside `phone`: `phoneNumberConfirmed` in the get, list, search, by-email and update answers (see [Admin API](admin-api#users)). Tokens and userinfo do not change: `phone_number_verified` is not emitted.
- **Every claim type whatever its case, `Company` and `Industry` among them.** `Company`, `company` and `COMPANY` all set the user's company name, and every other claim type is one custom attribute whatever its case: `Industry`, `industry` and `INDUSTRY` come across as one (under the spelling of the claim row that was read last).
- **Unreadable flag columns fail the users pass.** A `ChangePassword`, `PhoneNumberConfirmed`, `IsBlocked` or `IsDeleted` column that is neither `bit` nor an integer type fails the users pass and writes no user, rather than migrating users as if the flag were clear.
- **Source column types.** A `DateCreated` of type `datetimeoffset`, `datetime` or `datetime2` is read (`datetime` and `datetime2` carry no offset and are read as UTC), and a source database created with a case-sensitive collation (for example `Latin1_General_100_CS_AS`) migrates with nothing lost. The test suite migrates one of each.

### One email address, one user

Authagonal holds one user per email address, compared without regard to case, and a Duende source can hold several. The users pass gives the address to one of them and skips the rest, with a warning naming both ids:

1. a user already in the target keeps it, unless an `Upsert` moves them to another address;
2. under `CreateOnly` a row already in the target is not rewritten, so it cannot win an address it does not hold there;
3. otherwise a source row that is not deleted beats a deleted one, then not blocked beats blocked, then the lowest id in ordinal order.

A row the target refuses is tried again after the others, for as long as that gets another row written, so under `Upsert` an address that one user has given up reaches the user who has it now, whichever is written first. Two users who have exchanged addresses block each other, and both are reported and left as they were.

For a skipped user with no row in the target, nothing keyed on their id (external logins, MFA, refresh tokens) is written, and each pass counts what it left out as skipped. A skipped user who already has a row keeps it as it is: nothing else the source says about that row, deactivation included, is applied, although their logins, factors and refresh tokens are still copied. The warning says so. A skipped row is a warning, not an error: the run completes and the CLI exits `0`, so read the report's warnings. To give the address to a different row, correct the emails in the source (and delete the holder from the target, if it is already there) and run again.

### Two-factor users

`TwoFactorEnabled` is carried over as `MfaEnabled` whether or not a factor can be copied. Only an authenticator key and recovery codes migrate, and only for a user with two-factor on: ASP.NET Identity makes the key on the first visit to its set-up page, so with two-factor off it may never have been verified, and neither it nor the recovery codes are copied. In ASP.NET Identity, two-factor without an authenticator key usually means email or SMS codes, which have nothing to copy. Turning MFA off for those users would remove a protection they had, so it stays on: at their next sign-in (by password, or through a SAML or OIDC connection that challenges for MFA) they are asked to set up a factor before they get a session, whatever the client's `MfaPolicy`. Until then their first factor alone decides who enrolls.

A user the run creates gets their authenticator key and recovery codes before their row, so the run can write to a target that is already serving sign-ins. The same order applies when `Upsert` turns MFA on for a user already there. If a factor cannot be stored, the row is not written, the users pass fails, and running again completes it. Until the MFA pass at the end reaches them, a user who turns two-factor on in the source while the run is reading users can still have MFA on and no factor, as can one [an earlier run left that way](#before-you-upgrade-finish-an-unfinished-migration).

An `Upsert` rerun does not turn MFA off for a user who has MFA on and a confirmed factor in the target, whatever the source says. So turning two-factor off in the source after such a user was migrated does not reach them; reset it in the target if that is what you want.

**Known limit: accounts an earlier release or build migrated.** Its run copied the key and recovery codes of users with two-factor off, and its `Upsert` rerun could turn MFA off over a factor enrolled in the target. Running this release changes neither. The candidates are the source users with `TwoFactorEnabled` false; `GET /api/v1/profile/{userId}/mfa` shows one that needs attention:

- `enabled` is `false` while `methods` lists a factor whose name does not end in `(pending)`: MFA is off with a factor on file, and a password alone can add a sign-in method.
- `methods` lists the id `duende-totp` or `duende-rc-{n}`: the source's key or a recovery code is on the account, and is accepted as a second factor once MFA is on.

`DELETE /api/v1/profile/{userId}/mfa` removes every factor, turns MFA off and ends the user's sessions; under a `Required` policy they enrol again at their next sign-in. `DELETE /api/v1/profile/{userId}/mfa/{credentialId}` removes one.

The run warns with the number of users it carries over with MFA on and no factor (a factor setup that was never completed does not count as one) and the ids of the first 20 (by id order), so you can tell them beforehand or reset them.

## Options

| Option | Default | Description |
|---|---|---|
| `Enabled` | `false` | Master switch for the hosted runner |
| `DryRun` | `false` | Walk the source and produce the full validation report (id charset/length, duplicate emails, table/column inventory, per-pass counts) without writing. Its user and login counts and collision warnings are those of a real run against the target as it stands, with one exception: a dry run repairs no index, so where a user in the target who is not indexed by email shares an address, it can name the other one as the winner |
| `Version` | `"1"` | Run marker. Bump to re-run a delta sweep. Only a `Completed`, non-`DryRun` marker blocks a re-run |
| `UsersMode` | `CreateOnly` | `CreateOnly` skips existing users; `Upsert` overwrites. **Never `Upsert` post-cutover**: it writes the source over what has changed here since (passwords, lockouts, deactivations, the security stamp, profile fields). MFA stays on for a user with a confirmed factor here. [What it overwrites](#what-an-upsert-rerun-overwrites). |
| `MigrateClients` | `true` | Migrate OAuth clients. Config-seeded clients always win and existing clients are skipped |
| `MigrateRefreshTokens` | `false` | Include active refresh tokens. Requires `SourceGrantKeysAreUnhashed` |
| `SourceGrantKeysAreUnhashed` | `false` | Asserts the source `PersistedGrants.Key` holds handles verbatim. Only true for a fork with a custom grant store |
| `Source:ConnectionString` | *(none)* | Source Duende SQL Server connection |
| `MaxDegreeOfParallelism` | `32` | Bounded write concurrency for the high-volume passes (users, external logins, MFA, refresh tokens). Lower it for small or throttle-prone accounts; `1` is fully sequential |
| `LeaseWaitMinutes` | `10` | Hosted runner: give up waiting for cluster leadership after this long; a later restart retries |
| `StartupDelaySeconds` | `30` | Hosted runner: delay before starting, so seed services finish and startup is not blocked |

## Idempotency & delta sweeps

Every pass is idempotent (skip-if-exists, deterministic MFA ids), so the migration is safe to re-run. A run stopped between writing a user's row and its email index leaves that user unfindable by email until the next run, which indexes them.
Run it days ahead of cutover, then bump `Version` for a final delta sweep close to cutover to pick up
users registered since. Existing records are skipped (or updated under `Upsert`), never duplicated.

Run one migration at a time: not the CLI beside the hosted runner, nor two CLI runs. A run that finds that another has just written a user's row takes back the factors it wrote for that user, which are the other run's too. Its MFA pass copies them again, but if its users pass fails, the user is left with MFA on and no factor.

### What an `Upsert` rerun overwrites

For a user who is already in the target, an `Upsert` rerun replaces the user record with one built from the source. Nothing is merged, so whatever was changed here since is lost:

- **Password**: the source's hash. A password set or reset here is gone, and a user with no password in the source has none afterwards. A password or claim change still waiting for the address to be confirmed is dropped.
- **Security stamp**: the source's, or a new one where the source has none.
- **Lockout and failed count**: the lockout end, whether lockout applies and the failed sign-in count are the source's, so a lockout set here is lifted.
- **Deactivation is undone**: the user is active unless the source has `IsBlocked` or `IsDeleted` set for them.
- **SCIM deletion is undone**: the deletion mark is cleared, and so are the external id and the record of which SCIM client created the user, so that client no longer sees them on the tenant-wide SCIM endpoints.
- **E-mail and its confirmation**: the source's address and `EmailConfirmed`. An account waiting for a directory's [changed address](scim#a-change-of-address) to be proven goes on waiting, unless the source has the address it was last proven for.
- **Profile fields**: first name, last name, company, organization id and custom attributes are those of the source's columns and claims, so a custom attribute added here is removed. The phone number, its confirmation and the required password change are the source's too. The locale and the last sign-in time are cleared, and the creation date is the source's `DateCreated`, or the time of the run.
- **Roles**: those of the source's `AspNetUserRoles`. A role granted here is removed, and one taken away here comes back.
- **An MFA reset is undone**: for a user with two-factor on in the source who has enrolled no factor here since the reset, the source's authenticator key and recovery codes are written again and MFA is turned on. A recovery code already used here works again.

MFA stays on for a user with a confirmed factor here, external logins added here stay, and the run does not write organization memberships.

A `CreateOnly` rerun after such a reset writes those factors back too, but leaves MFA off, and setting up an authenticator app is then answered `409`. Reset the user again to remove them.

A user deleted here is no longer in the target, so a rerun, in either mode, creates them again.

**Do not run the migration again after go-live.** If you have to, first switch off in the source the users who are deactivated or deleted here: set `IsBlocked` or `IsDeleted` where the source has those columns, or take them out of the source, which leaves their record here as it is.

## What is NOT migrated

- **Live refresh tokens, against stock Duende.** Duende's `DefaultGrantStore` never persists a
  refresh-token handle: `PersistedGrants.Key` holds `base64(SHA-256(handle + ":" + grantType))`, and
  the presented handle is hashed again on lookup. The handle is therefore not recoverable from the
  source database, and migrated rows would be permanently unredeemable, which is worse than not
  migrating, because the report counts them as created and the breakage only surfaces at the first
  token refresh after cutover. Plan the cutover around one re-login, or run a dual-read shim during
  the transition window. `SourceGrantKeysAreUnhashed` exists only for a fork whose grant store
  persists handles verbatim, and such a fork also owns translating `PersistedGrants.Data` from
  Duende's `RefreshToken` shape into `RefreshTokenData`.
- **SCIM tokens and groups**, **user provisions**: no Duende equivalent; start empty. If your app already holds the migrated people, it must answer `/try` for them with `alreadyExists: true`, or a failed first provisioning deletes their app account (see [Apps the user already had](provisioning#apps-the-user-already-had)).
- **Signing keys**: not automated. To keep existing tokens valid across cutover, export the RSA
  signing key from Duende and import it into the `SigningKeys` table close to cutover.

## Cutover strategy

Upgrading a deployment where an earlier migration run did not finish? Read [Before you upgrade](#before-you-upgrade-finish-an-unfinished-migration) first.

1. Deploy dark (`Enabled=false`).
2. `Enabled=true, DryRun=true` → restart → review the report at `/admin/migration/status`.
3. `DryRun=false` → restart → verify the marker is `Completed` + spot-check logins.
4. Bump `Version` for the final delta sweep, then repoint clients/BFFs to Authagonal. **Expect one
   forced re-login**, see above.
5. Monitor; rollback = repoint to the untouched Duende deployment.

## NDJSON user import

A second, independent import source in the same `Authagonal.Migration` package: a flat NDJSON file
(one JSON object per line) instead of a live database connection, and users only, no clients, roles,
scopes or federation config. Built for migrating a legacy app's own user table (a hand-rolled
ASP.NET Identity store, a Rails/Devise table exported to bcrypt, a Node app on scrypt, ...) so people
keep logging in with their old password while it is transparently rehashed to native PBKDF2 on their
next successful login, the same lazy-rehash path the Duende importer above relies on.

### Record schema

One JSON object per line. `email` is the only required field; every other field is optional. **Unknown
top-level fields fail that line** (strict by default) unless `--AllowUnknownFields true` is passed.

| Field | Type | Notes |
|---|---|---|
| `email` | string | Required. Must be a plausible email address. Case-insensitive duplicate key. |
| `username` | string | No dedicated `AuthUser` column, stored in `CustomAttributes["username"]`. |
| `givenName` | string | → `AuthUser.FirstName` |
| `familyName` | string | → `AuthUser.LastName` |
| `displayName` | string | No dedicated column, stored in `CustomAttributes["displayName"]`. |
| `emailVerified` | bool | → `AuthUser.EmailConfirmed`. Defaults to `false` when absent. |
| `passwordHash` | string | → `AuthUser.PasswordHash`, stored **verbatim**. Any format `PasswordHasher` recognises on login (bcrypt `$2a$`/`$2b$`/`$2x$`/`$2y$`, ASP.NET Identity V3, scrypt `$s2$`) verifies unchanged and upgrades to native PBKDF2 from there. Not inspected beyond non-empty, a malformed hash simply fails to verify at login, same as it would outside migration. Omit for SSO-only / passwordless users. |
| `roles` | string[] | → `AuthUser.Roles` |
| `organizationId` | string | → `AuthUser.OrganizationId` |
| `attributes` | object (string→string) | Merged into `AuthUser.CustomAttributes` |
| `phoneNumber` | string | → `AuthUser.Phone` |
| `disabled` | bool | → `AuthUser.IsActive = !disabled`. Defaults to active when absent. Switching an existing account off also ends the links it was mailed, see below. |
| `createdAt` | string (ISO 8601) | → `AuthUser.CreatedAt`. Defaults to import time when absent. |
| `externalId` | string | → `AuthUser.ExternalId`, the same field the Duende importer occupies with the source database's user id. |

When `--OnDuplicate update` turns an active account off (`"disabled": true`), the password-reset,
invitation and email-verification links mailed to it stop working, and stay dead if the account is
switched on again: the import gives the account a new security stamp and removes its reset and
invitation grants. Importing the same record again changes neither. Only the links are ended; unlike an
administrator's deactivation, the import does not revoke the account's other grants, such as refresh
tokens.

Example file (5 lines):

```ndjson
{"email":"ada.lovelace@legacy.example.com","givenName":"Ada","familyName":"Lovelace","passwordHash":"$2b$12$KIXQ8N6Qe0m6b6b6b6b6bOQe0m6b6b6b6b6b6b6b6b6b6b6b6b6b6","roles":["admin"],"organizationId":"org-legacy-1","externalId":"42"}
{"email":"bob@legacy.example.com","emailVerified":true,"attributes":{"dept":"eng"},"createdAt":"2019-03-04T00:00:00Z"}
{"email":"carol@legacy.example.com","disabled":true,"phoneNumber":"+61400000000"}
{"email":"dave@legacy.example.com","username":"dave1998","displayName":"Dave K."}
{"email":"erin@legacy.example.com"}
```

### CLI

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- import-ndjson-users \
    --Input ./users.ndjson \
    --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
    --DryRun true \
    --OnDuplicate skip \
    --BatchSize 500 \
    --AllowUnknownFields false \
    --ContinueOnError false \
    --AllowPlaintextPii true
```

Same target (Azure Table Storage) and PII-plaintext gate as the Duende CLI above, this source writes
`AuthUser` rows straight to Table Storage with no host-registered `IFieldCipher`/`IIndexTokenizer`, so
it refuses to run unless `--AllowPlaintextPii true` confirms the target has neither configured (or you
wire `NdjsonUserImportEngine` into the host's own DI container instead, where those seams do resolve).
Unlike the Duende CLI there is no `--AllowPlaintextSecrets` gate: this source never writes MFA TOTP
seeds or OAuth client secrets, only user profile fields and a password hash stored verbatim.

### Options

| Option | Default | Description |
|---|---|---|
| `--Input` | *(required)* | Path to the NDJSON file |
| `--Target:ConnectionString` | *(required)* | Azure Table Storage connection string |
| `--DryRun` | `false` | Parse + validate every line, resolve duplicates against the target, and produce the full report, write nothing |
| `--OnDuplicate` | `skip` | How to treat a line whose email (case-insensitive) already matches an existing user: `skip` (leave it untouched, idempotent), `update` (merge the line's present fields onto the existing user), or `fail` (abort the run outright) |
| `--BatchSize` | `500` | How many lines between progress log lines. Not a write-batching mechanism, `IUserStore` has no bulk API, so every import/update is still one store call |
| `--AllowUnknownFields` | `false` | Accept and ignore top-level JSON properties outside the schema above, instead of failing the line |
| `--ContinueOnError` | `false` | Exit 0 even if one or more lines failed to parse/validate. Does not apply to `--OnDuplicate fail`, which always aborts the run regardless of this flag |

### Summary output & exit codes

The report is printed as JSON: `TotalLines`, `Imported`, `Updated`, `Skipped`, `Failed`, and the first
20 `Failures` (`LineNumber` + `Reason`). Blank lines are not counted anywhere. Exit codes:

- `0`: success (or `--ContinueOnError true` with one or more failed lines)
- `1`: one or more lines failed to parse/validate, and `--ContinueOnError` was not set
- `2`: the run aborted: `--OnDuplicate fail` hit an existing email

A missing required option or an argument the tool does not understand also exits `1`, before anything is connected to.

### Idempotency

The default `--OnDuplicate skip` makes re-running with an unchanged file a no-op the second time:
every line whose email already exists is counted as skipped and nothing is written. `update` is safe to
re-run too (it always re-applies the same fields); `fail` is for a one-shot import that should never
silently collide with existing accounts.

### What is NOT imported

- **Roles, scopes, OAuth clients, federation config.** This source is users only: see the Duende
  importer above if you also need those.
- **MFA credentials, external logins.** Not part of the schema; add them through the standard MFA
  setup / SSO flows after import.
