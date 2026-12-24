namespace Authagonal.Backup;

public sealed class RestoreOptions
{
    /// <summary>
    /// Tables to restore. If null, restores all tables found in the backup.
    /// </summary>
    public string[]? Tables { get; set; }

    /// <summary>
    /// The host's own table universe — every table it is legitimate for an archive of this deployment to
    /// name. Null means <see cref="BackupDefaults.Tables"/>, which is this library's own set.
    /// </summary>
    /// <remarks>
    /// This is the set the archive is held to: a file naming anything outside it is refused rather than
    /// creating a table. What matters is that the set is declared by the HOST in advance and never derived
    /// from the archive — see <see cref="BackupOptions.KnownTables"/> for why it cannot be this library's own
    /// list, and note that a backup taken with a wider set restores only through a restore declaring the same
    /// one.
    /// </remarks>
    public string[]? KnownTables { get; set; }

    /// <summary>
    /// Table name prefix for multi-tenant storage (e.g. "acmecorp").
    /// </summary>
    public string? TablePrefix { get; set; }

    /// <summary>
    /// Apply a <c>SigningKeys</c> file if the archive carries one. Off by default.
    /// </summary>
    /// <remarks>
    /// Symmetrical with <c>BackupOptions.IncludeSigningKeys</c>, which is also off by default —
    /// <c>BackupService</c> deliberately refuses to write JWT signing private keys unless asked. Restore
    /// honoured no such decision: it derived its destination purely from the archive's file names, so a
    /// <c>SigningKeys.jsonl</c> entry in a hand-made or tampered archive installed signing keys into a live
    /// deployment. One half of a pair of switches is not a switch.
    /// </remarks>
    public bool IncludeSigningKeys { get; set; }

    /// <summary>
    /// Restore a backup that carries no file hashes, when <c>VerifyIntegrity</c> is on.
    /// </summary>
    /// <remarks>
    /// Off by default, and the absence of hashes is a hard failure rather than a warning. It used to
    /// print a line to Console.Error and restore anyway — a library writing to stderr inside a host
    /// process is not a signal anyone sees, and the outcome is a restore that reports success while
    /// having verified nothing. Turn this on deliberately for a genuinely old backup taken before
    /// integrity hashing existed, having decided that unverified data is acceptable.
    /// </remarks>
    public bool AllowUnverified { get; set; }

    /// <summary>
    /// The 32-byte key-encryption key the backup was written with. Required to restore an encrypted
    /// archive.
    /// </summary>
    public byte[]? EncryptionKey { get; set; }

    /// <summary>
    /// Restore a PLAINTEXT archive even though <see cref="EncryptionKey"/> was supplied, or apply the plaintext
    /// tombstone file of an encrypted archive whose manifest is not authenticated.
    /// </summary>
    /// <remarks>
    /// Off by default, and that is the point: a caller who supplies a key has said this deployment's
    /// backups are encrypted, so an archive that is not encrypted is either from before that was true
    /// or has been substituted. Accepting it silently would make the encryption trivially
    /// downgradeable — write a plaintext archive into the target and restore reads it without
    /// complaint.
    /// <para>
    /// Encrypted backups written before tombstone files were encrypted hold a plaintext one. With
    /// <see cref="ManifestKey"/> supplied it is applied without this; otherwise this is required, because the
    /// hash it matches can be rewritten along with the file. A plaintext data file in an encrypted archive is
    /// refused either way.
    /// </para>
    /// </remarks>
    public bool AllowUnencrypted { get; set; }

    /// <summary>
    /// Restore mode: Upsert (default), Merge, or Clean (delete all then restore).
    /// </summary>
    public RestoreMode Mode { get; set; } = RestoreMode.Upsert;

    /// <summary>
    /// If true, parse backup files but don't write anything — and, critically, don't DELETE anything
    /// either. <see cref="RestoreMode.Clean"/> honours this too; a dry run that emptied the target tables
    /// would be the most destructive operation the tool offers.
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Key for verifying <see cref="BackupManifest.ManifestMac"/>. When set, a manifest that carries
    /// no MAC or one that does not verify aborts the restore.
    /// </summary>
    /// <remarks>
    /// Must be held somewhere the backup writer cannot reach. Supplying it is what turns file-hash
    /// verification from a corruption check into a tampering check.
    /// </remarks>
    public byte[]? ManifestKey { get; set; }

    /// <summary>
    /// Restore without a <see cref="ManifestKey"/>, i.e. against a manifest nothing authenticates.
    /// </summary>
    /// <remarks>
    /// Off by default, and the absence of a key is a hard failure rather than a warning — the same
    /// shape as <see cref="AllowUnverified"/> and for the same reason. Authentication that fails OPEN
    /// authenticates nothing: the file hashes sit in the manifest, the manifest sits beside the files
    /// on the same target, and anyone who can rewrite <c>Clients.jsonl.gz</c> can rewrite the one line
    /// that records its hash. Restoring anyway after printing to stderr — inside a host process, or a
    /// pipeline that discards it — reports success having proved nothing, and what a tampered restore
    /// injects is an admin client, an overwritten password hash or a planted signing key.
    /// <para>
    /// Turn this on deliberately for a backup written before manifest signing existed, or one whose key
    /// is genuinely unavailable, having decided that unauthenticated data is acceptable.
    /// </para>
    /// </remarks>
    public bool AllowUnauthenticatedManifest { get; set; }

    /// <summary>
    /// PartitionKey prefix that scopes a <see cref="RestoreMode.Clean"/> wipe, matching
    /// <c>EnvPartitioner</c>'s <c>{env}|</c> scheme (e.g. <c>"sandbox-3|"</c>). When set, Clean deletes
    /// only rows in that env; when null, Clean empties the whole physical table.
    ///
    /// Sandbox envs share one set of tables, so an unscoped Clean restore of one env's backup destroys
    /// every sibling env in the same table. Leave null only when the table holds a single env (the live
    /// tables), where a whole-table wipe is what Clean is expected to mean.
    /// </summary>
    public string? CleanEnvPrefix { get; set; }

    /// <summary>
    /// Permit <see cref="RestoreMode.Clean"/> against a backup whose manifest records
    /// <c>Mode == "incremental"</c>. Refused by default: an incremental contains only the rows that
    /// changed since its watermark, so emptying the table first leaves it holding just that delta — every
    /// unchanged row is destroyed. The correct sequence is a Clean restore of the parent full followed by
    /// Upsert restores of the incrementals. Set this only when you genuinely intend the delta to be the
    /// entire resulting dataset.
    /// </summary>
    public bool AllowCleanFromIncremental { get; set; }

    /// <summary>
    /// Permit <see cref="RestoreMode.Clean"/> with no <see cref="CleanEnvPrefix"/>, emptying the whole
    /// physical table rather than one env's rows. Refused by default: nothing here can tell a
    /// single-env table set from a shared sandbox one, and the failure is unrecoverable in the
    /// direction that matters. Set this when the target tables genuinely hold a single env.
    /// </summary>
    public bool AllowCleanAllEnvs { get; set; }

    /// <summary>
    /// Verify each data file's SHA-256 against the manifest's recorded hash before applying any of
    /// its entities. On (default) true a hash mismatch, a data file absent from the manifest, or a
    /// manifest-listed file missing from the store aborts the restore — preventing a tampered backup
    /// from injecting entities (e.g. an admin client, a reset password hash, or an
    /// attacker-controlled signing key → token forgery), or from removing a file wholesale.
    /// </summary>
    /// <remarks>
    /// Hashes alone establish that the archive matches the manifest, not that either is authentic:
    /// they sit on the same target as the data. <see cref="ManifestKey"/> is what turns this from a
    /// corruption check into a tampering check. Backups written before integrity hashing existed carry
    /// no <c>FileHashes</c> and cannot be verified at all; those are refused unless
    /// <see cref="AllowUnverified"/> says otherwise.
    /// </remarks>
    public bool VerifyIntegrity { get; set; } = true;

    /// <summary>
    /// Apply the backup's <c>_tombstones</c> file after the data files: delete each recorded key from
    /// the restored tables. On by default — an incremental's deletes are as much a part of its state
    /// as its upserts, and skipping them resurrects deleted (incl. GDPR-erased) rows when restoring a
    /// full + incrementals sequence. Only meaningful when restoring incrementals (fulls carry no
    /// tombstone file). Disable to inspect deleted rows deliberately.
    /// </summary>
    public bool ApplyTombstones { get; set; } = true;

    /// <summary>
    /// Receives warnings about a restore that carries on, such as a tombstone file that is not encrypted
    /// inside an encrypted backup. A host passes its logger here; when null they go to standard error.
    /// </summary>
    public Action<string>? OnWarning { get; set; }
}

public enum RestoreMode
{
    /// <summary>Insert or replace each entity.</summary>
    Upsert,
    /// <summary>
    /// Insert or merge (preserve existing properties not in backup), except a row the backup records as deleted and
    /// then recreated, which is replaced whole unless ApplyTombstones is off.
    /// </summary>
    Merge,
    /// <summary>Delete all existing entities before restoring.</summary>
    Clean
}
