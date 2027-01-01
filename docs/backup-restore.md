---
layout: default
title: Backup & Restore
---

# Backup & Restore

Authagonal provides two CLI tools for backing up and restoring Azure Table Storage data. Both are .NET console applications in the `tools/` directory, and both are thin wrappers over the `Authagonal.Backup` NuGet package. Hosts that need scheduled, multi-tenant, or non-filesystem backups can use the library directly (see [Using the library](#using-the-library)).

## Backup

```bash
dotnet run --project tools/Authagonal.Backup -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --output ./backups
```

### Options

| Option | Description |
|---|---|
| `--connection-string <conn>` | Azure Table Storage connection string (or set `STORAGE_CONNECTION_STRING` env var) |
| `--output <dir>` | Output directory (default: `./backups`) |
| `--incremental` | Only back up entities changed since last backup |
| `--tables <t1,t2,...>` | Comma-separated list of tables (default: all Authagonal tables) |
| `--prefix <prefix>` | Table name prefix (for multi-tenant storage) |
| `--gzip` | Compress backup files with gzip (`.jsonl.gz`) |
| `--encryption-key <base64>` | 32-byte AES-256 key-encryption key. Encrypts every data file and the `_tombstones` file. Keep it **outside** the backup target. Also reads `BACKUP_ENCRYPTION_KEY` (prefer that; see below). |
| `--manifest-key <base64>` | ≥32-byte HMAC key. Signs the manifest so restore can prove the recorded hashes were not rewritten with the files. Keep it **outside** the backup target. Also reads `BACKUP_MANIFEST_KEY` (prefer that; see below). |
| `--dry-run` | Show what would be backed up without writing |

Both tools check the whole command line before they connect to anything. An argument they do not know, an option without its value or a value they cannot read (a switch given something other than `true` or `false`, an unknown `--mode`) is reported and the tool exits `1`. A switch on its own means `true`, `--DryRun` is the same as `--dry-run`, names and values of switches and modes ignore case, `--name=value` works as well as `--name value`, and `--help` lists the options.

### Output format

Each backup creates a timestamped directory:

```
backups/
  20260329-120000/          (full backup)
    Users.jsonl
    Clients.jsonl
    Grants.jsonl
    ...
    _manifest.json
  20260329-180000-incr/     (incremental, compressed)
    Users.jsonl.gz
    _tombstones.jsonl.gz
    _manifest.json
```

With `--prefix`, backups are nested one level deeper, under the prefix: `backups/acmecorp/20260329-120000/`.
This is what keeps two tenants' full backups landing in the same `--output` directory in the same
second from colliding. The backup id itself is still a bare `yyyyMMdd-HHmmss[-incr]` timestamp with
one-second resolution and no prefix in it, so without the nesting, two prefixes backed up within the
same second would get the identical id and therefore the identical directory. Point `--input` at the
nested directory to restore from it (`--input backups/acmecorp/20260329-120000`); unprefixed runs are
unaffected and keep the flat layout shown above.

Each `.jsonl` file contains one JSON object per line (one per table entity). With `--gzip`, files are compressed as `.jsonl.gz`. The `_manifest.json` records the backup id, timestamp, mode (`full` or `incremental`), compression, the incremental watermark, per-table entity counts, the tombstone count, which tables (if any) were read via the change-log (`ChangeLogTables`, null means full scan coverage), and SHA-256 file hashes for integrity verification.

Incremental backups also write a `_tombstones.jsonl(.gz)` file recording deletes since the watermark: one line per deleted row with `Table`, `PartitionKey`, `RowKey`, and `DeletedAt`. Restore replays these so deleted rows are not resurrected (see [Tombstone replay](#tombstone-replay)).

Entity values round-trip exactly: each backed-up row carries a `"@v"` format marker and an explicit `"{column}@odata.type"` annotation (`Edm.Guid`, `Edm.DateTime`, `Edm.Binary`, `Edm.Int64`, `Edm.Double`) for every column JSON can't represent unambiguously, so restore writes back the original types rather than stringified or re-inferred values.

### Integrity verification

Each backup manifest includes a `FileHashes` dictionary mapping filenames to their SHA-256 hashes. Restore verifies the whole backup before it changes anything: every file in scope, the tombstone file included, is copied to a temp file, checked against its recorded hash, decrypted, decompressed and parsed line by line, and the rows are then written from those same copies, so the bytes that were checked are the bytes that get written. A file that fails any of these, a data file absent from the manifest, or a manifest-listed file missing from the store refuses the restore with the target untouched, and the message names the file. `--dry-run` runs the same checks. Backups written before integrity hashing existed (no `FileHashes`) cannot be verified and are refused unless `--allow-unverified`. A backup that captured nothing (every table and the tombstone count at zero) writes no file and so has no hash; it restores without that option, and a file found in it is refused as unlisted. A backup id with no manifest and no files is refused as not found, whatever options are set. A backup whose manifest records rows for a table in scope that has no data file is refused in every restore mode, with verification on or off; `--tables` can restore the other tables, unless the manifest also records a hash for the missing file, which refuses the whole restore while verification is on. Merge and rollup refuse such an input too, and also one whose data file for a table recorded with rows holds none. A backup whose manifest records deletes and that holds no tombstone file is refused in the same places, since the deleted rows would otherwise stay; `--tables` does not lift this. `RestoreOptions.ApplyTombstones = false` restores its rows without the deletes (`Authagonal.Restore` has no option for it), unless the manifest records a hash for the missing file and verification is on. Verification can be disabled programmatically via `RestoreOptions.VerifyIntegrity` (default `true`); files are still all read and parsed before anything changes.

Before the first table is touched, every table name the restore would write, `--prefix` included, is checked against Azure's rules (3 to 63 letters and digits, not starting with a digit, and not `tables`), on a dry run too.

Tables are then applied one at a time in the order of the table set (`Users` first), each table's deletes after its rows. If the storage service fails part way through, the error names the tables completed, the one in progress and the ones not started; run the restore again once the cause is fixed. A single row the service rejects (a 4xx response) is counted as an error and the restore goes on. A dry run cannot predict a rejection, so its counts can differ from the real run's: it counts the row as restored, and if the row was deleted and then recreated it leaves out the delete, which the real run applies when the new row is rejected. The temp directory (`TMPDIR`) needs room for all the files in scope at once, at their stored size. The copies hold what the archive holds (ciphertext for an encrypted backup), are removed when the restore ends and, on Linux and macOS but not on Windows, are created readable by their owner only; on Linux and macOS they have no name on disk while open, so a killed process leaves none behind.

### Pass the keys by environment variable, not on the command line

Both tools read `BACKUP_ENCRYPTION_KEY` and `BACKUP_MANIFEST_KEY`, and a scheduled backup should use them.

A flag becomes the process's command line. In Kubernetes that means the CronJob spec literally contains the
base64 KEK and the HMAC key, so anyone with `get`/`list` on cronjobs or pods in that namespace can read both
with `kubectl get cronjob -o yaml`, a far wider set of principals than the holders of the Secret, and one
routinely granted to read-only dashboards and CI service accounts. The same values are visible in
`/proc/<pid>/cmdline` to any process on the node, and in whatever shell history or CI log assembled the
command. `--connection-string` has had an environment path for exactly this reason; the two keys that protect
the archive did not.

```yaml
env:
  - name: BACKUP_ENCRYPTION_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: encryption-key } }
  - name: BACKUP_MANIFEST_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: manifest-key } }
```

A flag still wins if both are set, so an interactive one-off restore needs no change.

Hashes establish that the archive matches the manifest, not that either is authentic: the manifest sits on the same target as the data, so whoever can rewrite `Clients.jsonl.gz` can rewrite the line recording its hash. `--manifest-key` closes that: the backup HMACs the manifest, the restore verifies it, and the key lives somewhere the backup writer cannot reach. **Restore fails closed**: with no `--manifest-key` it refuses rather than warning, and `--allow-unauthenticated-manifest` is the explicit opt-out for archives written before manifest signing.

A manifest records `TablePrefix`, `Source` and `RequestedTables`, and its signature covers them. A version that does not know these properties cannot authenticate a signed manifest that carries any one of them: upgrade whatever restores or merges with a manifest key before, or together with, whatever backs up. Manifests signed by earlier versions still verify.

### Incremental backups

Pass `--incremental` to only back up entities modified since the last successful backup. The tool uses Azure Table Storage's built-in `Timestamp` property for filtering and tracks the high-water mark in a `.lastbackup` file in the output directory.

If no `.lastbackup` file exists, the first incremental run performs a full backup.

Every incremental `Timestamp` filter subtracts a small safety margin (`BackupDefaults.WatermarkSkewMargin`, 5 minutes) before filtering. The watermark comes from the caller's clock while row timestamps are stamped by the storage service, so a mutation committing inside the clock skew would otherwise be missed by this run and every later one. Re-reading the margin costs a few duplicate rows per run, which restore's upsert semantics dedupe.

### Default tables

The backup tool includes all Authagonal tables by default (`BackupDefaults.Tables`):

`Users`, `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `Clients`, `Grants`, `GrantsBySubject`, `GrantsByExpiry`, `SigningKeys`, `SsoDomains`, `SamlProviders`, `OidcProviders`, `UpstreamRefreshTokens`, `UserProvisions`, `OwedCompensations`, `MfaCredentials`, `MfaChallenges`, `MfaWebAuthnIndex`, `ScimTokens`, `ScimGroups`, `ScimGroupExternalIds`, `ScimGroupRoleMappings`, `Roles`, `UserRoles`, `Scopes`, `BrandingSets`, `AgentProfiles`, `ProvisioningApps`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships`, `OrganizationEvents`

`OwedCompensations` holds the compensating deletes a failed [provisioning](provisioning#compensating-deletes-and-owed-deletes) transaction still owes a downstream app.

`AgentProfiles`, `UserRoles` and `UpstreamRefreshTokens` are in the set deliberately: without them a restored deployment is quietly weaker than the one backed up (agent clients lose their ceiling and consent gates, roles are defined but nobody holds them, upstream refresh tokens vanish).

Transient tables (`SamlReplayCache`, `OidcStateStore`, `RevokedTokens`) are excluded by default since their entries are bounded by token lifetimes; include them explicitly with `--tables` if needed. The `Tombstones` change-log table is handled separately by the backup engine and should not be listed.

### Signing keys are excluded by default

The `SigningKeys` table is in the default table list but **filtered out of backups by default** (`BackupOptions.IncludeSigningKeys`, default `false`; the CLI never enables it). For hosts using the local (table-stored) key source, this table holds the JWT signing **private key**, and writing it to a plaintext backup file would let anyone who reads the backup forge tokens. This applies to **every** host: JWT signing is not delegated to Vault Transit, so there is no configuration in which the `SigningKeys` table holds no private key.

> ⚠️ Only opt in via `BackupOptions.IncludeSigningKeys` when the backup target is itself encrypted at rest and access-controlled. The same applies to the rest of the backup: with the default **plaintext** secret provider, backups also contain upstream OIDC client secrets and TOTP / MFA seeds in cleartext. See [Configuration → Secret Provider](configuration#secret-provider).

### `--tables` names tables from the backup set

Only tables in the declared table set (`BackupDefaults.Tables`, or `KnownTables` below) may be named. A table outside it is refused up front rather than
producing an archive the restore would reject. Restore's allowlist is that same set, so an archive naming
anything else could be written, hashed and signed and then never restored. Transient tables (revoked-token
entries, rate-limit counters) are excluded deliberately: they expire on their own, and restoring stale rows
achieves nothing.

## Restore

**Turn sign-ups off while restoring into a live deployment.** The email index and the user profiles are restored from separate tables. A new user whose address is indexed to a user with no profile takes the address over, so an address whose user has not been restored yet can be registered. Block `POST /api/auth/register` in front of the server until the restore finishes, and pause the other things that create users (SCIM provisioning, first sign-in through an identity provider, the admin API).

```bash
dotnet run --project tools/Authagonal.Restore -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --input ./backups/20260329-120000
```

### Options

| Option | Description |
|---|---|
| `--connection-string <conn>` | Azure Table Storage connection string (or set `STORAGE_CONNECTION_STRING` env var) |
| `--input <dir>` | Backup directory to restore from |
| `--mode <mode>` | Restore mode: `upsert` (default), `merge`, or `clean` |
| `--tables <t1,t2,...>` | Comma-separated list of tables to restore (default: all `.jsonl`/`.jsonl.gz` files in backup) |
| `--prefix <prefix>` | Table name prefix (for multi-tenant storage) |
| `--clean-env <env>` | With `--mode clean`, wipe only this env's rows (PartitionKey prefix `<env>|`) |
| `--allow-clean-from-incremental` | Permit `--mode clean` against an incremental backup |
| `--allow-clean-all-envs` | Permit `--mode clean` with no `--clean-env`, emptying the whole table |
| `--encryption-key <base64>` | The 32-byte key-encryption key the backup was written with. Required for an encrypted archive. Also reads `BACKUP_ENCRYPTION_KEY`. |
| `--manifest-key <base64>` | The HMAC key the backup was signed with. **Required** unless `--allow-unauthenticated-manifest`. Also reads `BACKUP_MANIFEST_KEY`. |
| `--allow-unauthenticated-manifest` | Restore without `--manifest-key`, accepting hashes that detect corruption but not tampering |
| `--allow-unencrypted` | With `--encryption-key`, accept a backup that is not encrypted, or the plaintext `_tombstones` file of an older encrypted backup restored without `--manifest-key` (see [Tombstone replay](#tombstone-replay)). Never accepts a plaintext data file in an encrypted backup |
| `--allow-unverified` | Restore a backup whose manifest carries no file hashes at all |
| `--dry-run` | Show what would be restored and cleaned without writing or deleting |

### Restore modes

| Mode | Behaviour |
|---|---|
| `upsert` | Insert or replace each entity. Existing data is overwritten. |
| `merge` | Insert or merge. Existing properties not in the backup are preserved, except on a row the backup records as deleted and then recreated, which is replaced whole: a column only on the target is lost. |
| `clean` | Delete all existing data in each table the backup captured, then restore. |

Gzip-compressed backup files (`.jsonl.gz`) are detected and decompressed automatically; no extra flags needed.

A restore also takes [organization event](organizations#organization-events) versions back with the rest of the data, so every consumer of those events must discard its applied-version marks and [read the current state again](organizations#applying-events-in-a-consumer) before applying more.

A clean restore cleans every table the manifest lists, including one that was empty at backup time and so has no data file, and every table the backup holds a data file for; `--tables` limits which. `SigningKeys` is left alone unless `RestoreOptions.IncludeSigningKeys` is set. A table the manifest does not list and the backup holds no data file for is left alone: one added by a newer version, one left out of the backup with `--tables`, or one that did not exist when the backup was taken. So is a listed table outside this restore's table set (`KnownTables`) that has no data file, with a warning; one that has a data file refuses the whole restore, and `--tables` does not lift that. Restoring an incremental with `--allow-clean-from-incremental` cleans only the tables it has data for. The tables cleaned are printed (`RestoreResult.CleanedTables`), and with `--dry-run` they are printed as `Would clean` and nothing is touched.

### Tombstone replay

Restore applies the backup's `_tombstones` file, each table's deletes after its rows: each recorded key is deleted from the restored tables (`RestoreOptions.ApplyTombstones`, default `true`). An incremental's deletes are as much a part of its state as its upserts; skipping them would resurrect deleted rows, including GDPR-erased ones, when restoring a full plus incrementals sequence. A key that was deleted and then recreated before the backup is in both the data files and the tombstone file; restore keeps it, by the same timestamp rule a rollup applies (see [Rollups](#rollups)). The rule compares the row's timestamp as recorded in that backup's data files, so it needs the key's table to be in the backup. Most stores log a delete just before they carry it out. A row updated between the two, and read by the backup before it is deleted, has a later timestamp than the delete, so it counts as recreated and is restored although the source no longer has it. Restoring the next incremental normally removes it. It may not when the store logs its writes as well (see [Change-log-driven incrementals](#change-log-driven-incrementals)), because the update's entry can replace the delete's in the change-log; and a rollup of the chain keeps the row until the next full backup. Restore holds the deleted keys in memory while it runs, about 220 MB per million of them. Full backups carry no tombstone file. When restoring a full backup followed by incrementals, apply them oldest first so a later recreate lands after an earlier delete. The tombstone file's hash is verified against the manifest like the data files, and in an encrypted backup it is encrypted like them.

Earlier versions wrote the tombstone file of an encrypted incremental in plaintext. Such a file is accepted when it matches the hash in the manifest and the manifest is authenticated (`ManifestKey` supplied and its MAC verified), and is reported as a warning (`RestoreOptions.OnWarning`, `MergeService.OnWarning`, `RollupService.OnWarning`; standard error when unset). Without an authenticated manifest the hash proves nothing, since whoever can write to the backup target can rewrite both. Restore then refuses before it changes anything, unless `RestoreOptions.AllowUnencrypted` (`--allow-unencrypted`) is set, in which case it applies the file with a warning. That option also accepts a backup that is not encrypted at all, so set it only for a backup you know is an old one. The `AllowUnencrypted` of a merge or rollup is only for an input that is not encrypted at all, not for this file: supply the manifest key, or take a new full backup. A data file in an encrypted backup is never accepted in plaintext.

### Exact type round-trip

Rows written with the `"@v"` format marker carry explicit EDM type annotations, so restore reconstructs the exact original column types (`Int64`, `Guid`, `Binary`, `DateTime`, `Double`); an unannotated string is restored as a string. Legacy backup files without the marker fall back to shape-based inference, kept only so old backups remain restorable (inference can mis-type GUID-shaped or date-shaped string columns).

### Exit codes

| Code | Meaning |
|---|---|
| `0` | Success |
| `1` | Error (missing arguments, invalid input) |
| `2` | Partial success (some entities had errors) |

### A host with its own tables: `KnownTables`

`BackupOptions.KnownTables` and `RestoreOptions.KnownTables` (both `string[]?`, null means `BackupDefaults.Tables`) declare the set of tables it is legitimate for an archive of your deployment to name. A host that stores its own data beside Authagonal's and backs the two up as one archive sets it, otherwise every backup naming those tables is refused up front (`BackupService.cs:48`) and every restore refuses the archive (`RestoreService.cs:17,167`).

- The host declares the set ahead of time. It is never derived from the archive, which is the point: an archive does not get to choose which tables a restore writes.
- Pass the **same** set to both options. A backup taken with a wider set restores only through a restore declaring the same one.

### Restoring a full backup and its incrementals

One restore run takes one backup. The order of separate runs is yours to get right: the full first, then every incremental after it, oldest first. A restore cannot tell that a run was left out, repeated or out of order, and nothing can tell that the last incremental is missing. To have a chain checked, merge it first and restore the merged backup (see [What a merge checks](#what-a-merge-checks)). A restore does warn (`RestoreOptions.OnWarning`; standard error when unset) when the manifest names another id than the one it was read under, as for a copied or renamed backup directory, and does not refuse it for that. The restore tool takes the id from the last part of `--input`, so a link such as `latest`, or a volume mounted under another name, gives that warning for a backup that is perfectly good.

## Using the library

The `Authagonal.Backup` NuGet package exposes the same operations programmatically, for background services or custom orchestration:

| Type | Purpose |
|---|---|
| `BackupService` | Runs a full or incremental backup against a `TableServiceClient`, writing to an `IBackupTarget` |
| `RestoreService` | Verifies hashes and writes a backup back into Table Storage |
| `MergeService` | Streams a full backup plus incrementals (and their tombstones) into one current-state view |
| `RollupService` | Folds incrementals into a fresh full backup, optionally deleting the inputs |
| `BackupOptions` / `RestoreOptions` | Per-run configuration |
| `BackupDefaults` | Default table list and change-log presets |
| `IBackupSource` / `IBackupTarget` | Storage abstractions; `FileSystemBackupSource` / `FileSystemBackupTarget` are the built-in implementations. Implement `IBackupTarget` to write to blob storage or elsewhere. |

```csharp
var serviceClient = new TableServiceClient(connectionString);
var target = new FileSystemBackupTarget("./backups");
var options = new BackupOptions { Incremental = true, Gzip = true };
var manifest = await new BackupService(serviceClient, target, options).RunAsync(ct);
```

### Change-log-driven incrementals

Azure Table Storage only indexes `PartitionKey` and `RowKey`, so an incremental backup filtered on `Timestamp` is still a full scan of each table. To avoid that, Authagonal's stores record every mutation in a change-log via the `IChangeWriter` seam (`Authagonal.Core`), implemented for Azure by `TableChangeWriter` (`Authagonal.AzureProvider`). It is one physical table, still named `Tombstones`: PK = the logical table name, RK = `"{pk}|{rk}"`, an `Op` column of `"U"` (upsert) or `"D"` (delete), and authoritative `OrigPK`/`OrigRK` columns (a `|` inside the original PartitionKey makes splitting the composite RowKey ambiguous, so the backup reader trusts the columns and only falls back to the split for legacy rows). Each key holds one row (upsert-replace), so the last operation in a backup window wins.

With the change-log path enabled, an incremental backup enumerates a table's `Op = "U"` change-log entries since the watermark and point-reads each live row instead of scanning the table. The feature is **opt-in and off by default**: `BackupOptions.ChangeLoggedTables` null or empty means every table stays on the scan path, so the mechanism ships inert until a deliberate flip (a deploy can't silently miss rows changed by pre-capture code). Two presets:

| Preset | Contents |
|---|---|
| `BackupDefaults.ChangeLoggedTables` | The tables whose writes are fully change-log captured: `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `ScimGroupRoleMappings`, `ProvisioningApps`, `OwedCompensations`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships` |
| `BackupDefaults.ChangeLoggedTablesWithUsers` | The same set plus `Users`. Users' login-state writes are deliberately not captured (hot path, low value), so this preset is **only safe when you also run the full-scan backstop below** |

The manifest's `ChangeLogTables` property lists which tables a run read via the change-log; null or empty means the run had full scan coverage (a full backup, a plain scan incremental, or a backstop scan).

### Full-scan backstop

Because change-log capture can miss writes (login-state fields, non-store writers, pods running pre-capture code during a deploy), pair change-log incrementals with a periodic full re-scan. Set `BackupOptions.WatermarkOverride` to the timestamp of the last full-coverage scan and leave `ChangeLoggedTables` unset for that run: the incremental then filters on `Timestamp` across the whole window since that scan, picking up anything the change-log never captured. A daily backstop alongside hourly change-log incrementals is a reasonable cadence. Deletes are the one mutation class with no self-heal (a live-row scan cannot see a row that is gone), which is why stores write the delete tombstone **before** deleting the data row.

**A backstop does not replace the incrementals taken before it.** Once the change-log has been purged, do not leave one of them out of the chain, for deletes as well as for login state. A backstop reads the rows that are there when it runs, so of earlier deletes it holds only those whose change-log entries are still there, and of earlier login state only what was written since its watermark. Where the backstop reaches back far enough, a merge accepts it without the incremental before it, and a row deleted before the purge comes back.

All incremental filters, backstop included, subtract `BackupDefaults.WatermarkSkewMargin` (5 minutes) from the watermark; callers that purge the change-log after a backup must bound the purge by the same margin or they delete rows the next run still needs.

### Rollups

`RollupService.RollupAsync` merges a full backup and its incrementals into a new full backup; `RollupAndCleanAsync` additionally deletes the inputs afterwards. The optional `newBackupId` parameter names the result (null derives a timestamp id); a specially retained snapshot (for example a weekly rollup) must pass its id here, since id-based retention lists physical backup ids, not manifests.

A rollup given a backup id with no manifest and no files, full or incremental, is refused as not found before anything is written or deleted. One given an incremental as its full backup is refused the same way.

A rollup refuses a file its manifest does not list, as restore does, before it writes anything. This applies to a data file when the manifest records file hashes, records a backup that captured nothing, or was verified under a `manifestKey`, and to a `_tombstones` file only under a `manifestKey`: older incrementals recorded no hash for it. A data file is what restore takes for one, any file not starting with `_` that has a name before its extension, so a stray `README.md` or `Users.jsonl.bak` is refused. A backup with no hashes and no `manifestKey` may hold unlisted data files, but each must be named `{table}.jsonl` or `{table}.jsonl.gz` for a table of the backup set or of a source manifest. Where both are there for one table, a rollup reads only the `.jsonl.gz`.

During a merge, and when restoring an incremental, tombstones apply with timestamp ordering: a delete removes a captured row only when the row's `Timestamp` does not postdate the tombstone's `DeletedAt` (equal timestamps delete). A key deleted early in the window and recreated later has both a tombstone and a live capture, and the recreated row survives the rollup. Legacy tombstones without `DeletedAt` remove unconditionally.

### What a merge checks

`MergeService` and `RollupService` take a full backup and then its incrementals. Before anything is written they check the manifests:

- every input has a manifest that names the id it was read under, and no id is listed twice;
- the first input is a full backup and every later one an incremental;
- every input was taken with the same table prefix, where the manifests record it. Archives written by earlier versions do not: for those, a merge warns when the incrementals name different full backups in `ParentBackupId`;
- every input was read from the same storage account, by the same address, where the manifests record it (`Source`, a digest of the account endpoint and the table prefix; a merged backup carries its full's). The scheme, a default port, letter case and a SAS token make no difference. An account that has moved, or is now reached by another address, needs a new full backup;
- every incremental covers each table the full backup lists, and each one an incremental before it holds rows of. One taken with a narrower `Tables` says nothing about the changes to the other tables. A table that has been deleted from storage since is missing in the same way, as a run leaves out a table that does not exist: take a new full backup. A change-logged table (see [Change-log-driven incrementals](#change-log-driven-incrementals)) is different: an incremental still lists a deleted one, with no rows, and is not refused. Nor is a table deleted and created again between two backups. In either case the old rows stay in the merge: take a new full backup;
- no incremental was asked to read a table that the full backup was not, or was not asked to read one that it was. A run records the list it was given in `RequestedTables`, whether or not each table exists, with `SigningKeys` only where `IncludeSigningKeys` is on. The full holds nothing of a table it was not asked for, so rows that were there before the incremental's changes begin would be left out. An incremental asked for fewer tables is refused too, as it can stand where a missing incremental of this chain would. That does not make it part of another chain: `IncludeSigningKeys` is no part of the watermark scope, so after it is turned off the next incremental carries the same watermark on. Take a new full backup, and leave such an incremental out of the list only if it belongs to a chain with a full backup of its own. Otherwise the next incremental starts from its watermark: where that one is listed, the merge refuses it for the gap, and where there is none, nothing in the manifests shows that changes are missing. Schedules that differ only in `IncludeSigningKeys` share a watermark, so keep them in separate directories. A table that both were asked for, and that was created after the full, passes;
- no input lists a table that an earlier one has in another letter case (`users` after `Users`): a merge would treat them as two tables, and a deletion recorded under one might not reach rows held under the other. Take a new full backup, and keep the spelling in `--tables` the same on every run;
- incrementals are listed oldest first, by `BackupTimestamp`;
- every incremental records a `Watermark`, which is how far back its changes reach, and nothing is missing in between: it is not later than the `BackupTimestamp` of the one before it (earlier is normal, as for a backstop);
- the first incremental was not taken before the data the full holds, and leaves no gap after it.

A differing `ParentBackupId` is not refused, because a rollup does not change what later incrementals name, and an incremental that starts while a full backup is running names the full before it. A backup made by an earlier version records no `Source` and is not compared, so a chain of such backups is not told apart from one with the same prefix taken from another storage account: keep them in separate stores, with separate manifest keys. A missing last incremental cannot be detected.

The order and gap checks compare the time each backup covers, not what it read. When two runs overlap, or a run fails after writing its manifest, two backups can cover the same time, and the loss of one of them may go unnoticed. If the lost one was the only full scan of `Users` for that time and the other read `Users` from the change-log, login state written then, which a change-log run does not hold (see [Full-scan backstop](#full-scan-backstop)), is missing without a warning. Do not let runs of one chain overlap, and keep each schedule in a directory or table prefix of its own.

Where the full backup records `RequestedTables`, an incremental taken after the set of tables changes cannot be merged onto it: after an upgrade that adds a table to the default set, after a table is added to or removed from `Tables`, or after `IncludeSigningKeys` is turned on or off. Take a new full backup. With the file-system target, a `Tables` list not run there before normally starts a new full backup by itself, as the watermark is kept for each table prefix and list. It does not where the directory holds an unscoped `.lastbackup`, written by runs with neither a table prefix nor a list: a run with no watermark of its own falls back to it, whether or not the host has a table prefix, and takes an incremental. An incremental with fewer tables than its full comes instead from turning `IncludeSigningKeys` off, from giving a host that ran the default set a `Tables` list where that fallback applies, from a table dropped from the default set, from a target that ignores the watermark scope, or from `WatermarkOverride`. A full taken by an earlier version records no list: onto it, an incremental with more tables is merged with a warning, and one without a table that the full lists is still refused. `BackupService` warns through `OnWarning` when an incremental reads a table that the full it follows was not asked for, or does not read one that the full was asked for (or, where the full records no list, one it holds), so that a new full backup can be taken before a merge refuses the two. It does this where it can read that full's manifest: through `ChainSource`, or through the target if that is also a source. The backup tool does this. Where a rollup has deleted that full, it warns only where no full backup there fits, counting those of the same table prefix and storage account and those that record neither, as an earlier version wrote them. The warning names a full only where that full records the run's own table prefix and storage account. A directory can hold other hosts' backups, so for any other full it gives no name and says why. A full with a list fits where it was asked for the same tables. One without a list fits where it holds nothing the incremental does not read and its data does not end before the parent backup was taken. Such a one may be another chain's, left by an earlier version, and then nothing is said although a merge will refuse the incremental with its own full.

A merged or rolled-up backup records its full's `RequestedTables`, not what its incrementals were asked for. A backup made by an earlier version records none, and a chain in which any input lacks it is merged with a warning. Where the full records it, every incremental is still checked for more tables, by its own list or else by the tables it lists, and for fewer only where it records a list. Where the full does not, nothing is refused on this ground, since a table it does not list may just not have existed. What a merge or rollup warned of is not recorded in its result: a rollup that warned when it was made says nothing when it is later merged or restored alone, so read its warnings then.

`Watermark` is only certain for the tables the full lists. For one that first appears after the full, an incremental that was not asked for it could stand in for a missing one that was; the comparison of requested tables closes this only where both the full and the incremental record a list.

Two kinds of input are refused and can be left out of the list. A backup with no manifest did not finish: the manifest is written last, and the watermark moves only after it, so the next incremental covers the same window. A host that builds its list from the ids in the store has to skip these, or every later rollup is refused. And an incremental that started just before the full backup it is listed after: the full and the next incremental hold everything it does. Ids are to the second and sort the full first, so this happens when both are scheduled for the same moment. This does not hold for a rollup: an incremental refused as older than the data of one may hold changes the rollup lacks.

A full backup taken between two incrementals moves the watermark, so a chain cannot run past it: what changed between the last incremental before that full and the full itself is in no incremental. Start the next merge from the newer full.

A merged or rolled-up backup records in `Watermark` where its data ends. Rollups made by earlier versions did not: one is taken to hold data up to the time it was written, so an incremental taken before then is refused, and one missing between the rollup's last input and that time is not detected.

For a chain you have checked by hand, `AllowUncheckedChain` (on both services, off by default) keeps only the first of these checks and the refusal of an incremental given as the full backup, and reports each use through `OnWarning`. That lifts the checks on the modes of the inputs, the table prefix, `Source`, the tables covered and asked for, the letter case of table names, the order and the gaps. It does not lift the refusal of an unencrypted input.

The checks are only as good as the manifests. Pass the manifest key (`manifestKey`; `MergeToCallbackAsync` has an overload that takes it) so each one is authenticated first; without it a manifest is taken as it is found.

With an `encryptionKey`, every input has to be encrypted. One whose manifest records no content key is refused before anything is written or deleted, as a restore refuses it. For archives older than backup encryption, set `AllowUnencrypted` (on both services, off by default): each such input is reported through `OnWarning`, and what is written is encrypted. A rollup whose inputs go back to before encryption was switched on needs it.

A merge or rollup does not write over one of its inputs: an output id equal to an input's, ignoring case, is refused before anything is written, whether it was passed as `newBackupId` or derived from the time (`RollupService` waits for the next second rather than derive an input's id). A backup already under the output id that is not an input is still written over: files of the same name are replaced, and any other file stays where it is, not listed in the new manifest.

`RollupAndCleanAsync` deletes the inputs only after it has read the new backup back and matched it against its manifest: the file hashes, no unlisted data or tombstone file, and the MAC when a manifest key is given. It reads through the source; if the target is another store, set `RollupService.VerifySource` to a source over it.

## Docker

The backup tool ships a Dockerfile (`tools/Authagonal.Backup/Dockerfile`) for running in CI or without installing the .NET SDK:

```bash
docker build -f tools/Authagonal.Backup/Dockerfile -t authagonal-backup .

docker run --rm -v $(pwd)/backups:/backups \
  -e STORAGE_CONNECTION_STRING="..." \
  authagonal-backup --output /backups
```

The restore tool has no image; run it with the .NET SDK (`dotnet run --project tools/Authagonal.Restore`).

## Scheduling backups

For production use, run the backup tool on a schedule (e.g. daily full + hourly incremental):

```bash
# Daily full backup (compressed)
0 2 * * * authagonal-backup --connection-string "$CONN" --output /backups --gzip

# Hourly incremental (compressed), at half past so that it never starts with the full
30 * * * * authagonal-backup --connection-string "$CONN" --output /backups --incremental --gzip
```

Hosts embedding the library typically run hourly incrementals with the change-log path on, a daily full-scan backstop, and periodic rollups to bound the incremental chain.

For the design behind these backups, see [Backing Up Azure Table Storage: A Practical Approach](whitepaper-table-storage-backup).
