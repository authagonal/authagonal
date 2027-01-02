using System.IO.Compression;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Authagonal.Backup;

/// <summary>
/// Merges a full backup with incremental backups and tombstones into a single current-state view.
/// Processes one table at a time, and STREAMS the full backup through — only the incremental
/// overlay and the tombstone set are held in memory (both bounded by the change window), so a
/// large tenant's rollup can't balloon the host's memory the way the old whole-table dictionary did.
/// </summary>
public sealed class MergeService(IBackupSource source)
{
    /// <summary>Receives warnings about a merge that carries on; standard error when null.</summary>
    public Action<string>? OnWarning { get; set; }

    /// <summary>
    /// Merges inputs whose modes, order, gaps, sources, table prefixes, table sets and table name spellings have
    /// not been checked, for a chain an operator has checked by hand. Off by default: a merge refuses inputs that
    /// are not a full backup followed by its incrementals, oldest first, with none missing between them, that were
    /// read from different storage accounts or addresses, that record different table prefixes, where an
    /// incremental leaves out a table the chain before it read or was not asked to read the same tables as the
    /// full, or where an input lists a table that an earlier one has in another letter case (the two are merged as two
    /// tables). Whatever this is set to, each input must still be the backup its manifest names, listed once, an
    /// incremental is still refused as the full, and an input that is not encrypted is still refused when an
    /// encryptionKey is given (that is <see cref="AllowUnencrypted"/>'s to lift).
    /// </summary>
    public bool AllowUncheckedChain { get; set; }

    /// <summary>
    /// Takes an input that is not encrypted although an encryptionKey is given, for archives that predate
    /// backup encryption. Off by default, as for a restore: an input whose manifest records no content key is
    /// refused.
    /// </summary>
    public bool AllowUnencrypted { get; set; }

    /// <summary>
    /// Merges a full backup and incrementals into a new full backup written to the target.
    /// <paramref name="newBackupId"/> names the merged backup; null derives a plain timestamp id.
    /// A caller producing a specially-retained snapshot (e.g. a "-weekly") MUST pass the id here —
    /// tagging only the manifest leaves the physical id untagged, so id-based retention/selection
    /// (which lists blob prefixes, not manifests) still treats it as an ordinary daily full.
    /// Passed or derived, it may not be the id of an input, ignoring case.
    /// </summary>
    /// <param name="encryptionKey">
    /// The key-encryption key the SOURCE backups were written with, and the one the merged output is
    /// written with.
    /// </param>
    /// <remarks>
    /// Required when any input is encrypted: without it the merge cannot read them, and — worse — a
    /// rollup that silently produced a PLAINTEXT snapshot from encrypted inputs would be a downgrade
    /// performed by the retention job itself, on the copy that outlives everything else.
    /// </remarks>
    /// <param name="manifestKey">
    /// The HMAC key the source backups' manifests were signed with, and the one the merged manifest is signed
    /// with. Supplying it also turns on verification of every input file against its own manifest's hashes.
    /// </param>
    /// <remarks>
    /// Two halves, and they belong together. The merged manifest previously carried no MAC at all, so a
    /// rolled-up snapshot was unrestorable without <c>AllowUnauthenticatedManifest</c> — and since
    /// <c>RollupAndCleanAsync</c> then DELETES the signed full and incrementals, the retention path turned
    /// every authenticated backup into an unauthenticated one and the operator's only way back was to accept
    /// hashes sitting in a plain JSON file beside the data on the same target. That is precisely the
    /// circularity <c>ManifestMac</c> exists to remove.
    /// <para>
    /// Signing the output alone would have been worse than useless: the merge verified NOTHING about what it
    /// read, and the output is hashed fresh, so the new manifest vouches for whatever the merge happened to
    /// find. An attacker with write access to the target edits <c>Users.jsonl</c> in yesterday's full — a
    /// password hash, say — leaves the manifest alone, and tonight's rollup writes the tampered bytes into a
    /// new snapshot with correct hashes and a valid MAC over them, then deletes the original. The tamper
    /// becomes indistinguishable from legitimate content, authenticated by the deployment's own key.
    /// </para>
    /// </remarks>
    public async Task<BackupManifest> MergeToTargetAsync(
        string fullBackupId,
        IReadOnlyList<string> incrementalBackupIds,
        IBackupTarget target,
        bool gzip = true,
        CancellationToken ct = default,
        string? newBackupId = null,
        byte[]? encryptionKey = null,
        byte[]? manifestKey = null)
    {
        var inputs = await PrepareSourcesAsync(fullBackupId, incrementalBackupIds, encryptionKey, manifestKey, writesBackup: true, ct);

        byte[]? outputContentKey = null;
        string? wrappedOutputKey = null;
        if (encryptionKey is { Length: > 0 })
        {
            outputContentKey = BackupEncryption.NewContentKey();
            wrappedOutputKey = BackupEncryption.WrapKey(outputContentKey, encryptionKey);
        }

        var allTables = CollectTableNames(inputs, fullBackupId, incrementalBackupIds);
        // A backup can hold a file for a table its manifest does not name; its rows are carried.
        allTables.UnionWith(inputs.FileTables.Values.SelectMany(tables => tables));
        var tombstones = await LoadTombstonesAsync(inputs, incrementalBackupIds, ct);

        var backupStart = DateTimeOffset.UtcNow;
        var backupId = newBackupId ?? backupStart.ToString("yyyyMMdd-HHmmss");
        // Before anything is written. Ignoring case, as a file system may.
        if (incrementalBackupIds.Prepend(fullBackupId).Contains(backupId, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"'{backupId}' is the id of one of the inputs, so the output would be written over it. "
                + "Pass another newBackupId. Nothing was written.");

        var manifest = new BackupManifest
        {
            BackupId = backupId,
            BackupTimestamp = backupStart,
            Mode = "full",
            Compressed = gzip,
            // Where the data ends, which is earlier than BackupTimestamp. The next merge checks its
            // incrementals against this.
            Watermark = incrementalBackupIds
                .Select(id => inputs.Manifests[id].BackupTimestamp)
                .Append(BackupChain.DataTime(inputs.Manifests[fullBackupId]))
                .Max(),
            // The full's own: what an incremental records proves nothing about the full.
            TablePrefix = inputs.Manifests[fullBackupId].TablePrefix,
            Source = inputs.Manifests[fullBackupId].Source,
            // The full's own too. Rows of a table it was not asked for are not all here, whatever an
            // incremental was asked for, so a later chain must still be held to this list.
            RequestedTables = inputs.Manifests[fullBackupId].RequestedTables,
            WrappedContentKey = wrappedOutputKey,
        };

        long totalEntities = 0;

        foreach (var tableName in allTables)
        {
            tombstones.TryGetValue(tableName, out var tableTombstones);

            // Output opens lazily on the first surviving row, so an empty table writes no file —
            // same behaviour as the old dictionary merge.
            StreamWriter? writer = null;
            GZipStream? gzipStream = null;
            Stream? encryptingStream = null;
            HashingStream? hashingStream = null;
            Stream? outputStream = null;
            string? fileName = null;

            // Hashed on the way out, exactly as BackupService does.
            //
            // This reimplemented the write path with a plain GZipStream/StreamWriter and computed no
            // hash, so every merged manifest carried an empty FileHashes — and RestoreService gates
            // the whole verification step on that dictionary being non-empty. So a rolled-up backup
            // restored entirely unverified, and the only signal was a line on Console.Error from
            // inside a library. Rollups are the documented long-term-retention path, and
            // RollupAndCleanAsync then DELETES the hashed full and incrementals: after a rollup the
            // only surviving copy of the data was the one that could not be checked.
            var count = await MergeTableAsync(
                inputs, fullBackupId, incrementalBackupIds, tableName, tableTombstones,
                openWriter: async () =>
                {
                    var ext = gzip ? ".jsonl.gz" : ".jsonl";
                    fileName = $"{tableName}{ext}";
                    outputStream = await target.OpenWriteAsync(backupId, fileName, ct);
                    hashingStream = new HashingStream(outputStream);
                    Stream sink = hashingStream;
                    if (outputContentKey is not null)
                    {
                        encryptingStream = BackupEncryption.Encrypt(hashingStream, outputContentKey, fileName, leaveOpen: true);
                        sink = encryptingStream;
                    }
                    // leaveOpen on both layers so disposing the writer does not cascade into the hash
                    // before GetHashHex reads it — same reason, and the same shape, as BackupService.
                    if (gzip)
                    {
                        gzipStream = new GZipStream(sink, CompressionLevel.Optimal, leaveOpen: true);
                        writer = new StreamWriter(gzipStream, System.Text.Encoding.UTF8, bufferSize: 8192, leaveOpen: true);
                    }
                    else
                    {
                        writer = new StreamWriter(sink, System.Text.Encoding.UTF8, bufferSize: 8192, leaveOpen: true);
                    }
                    return writer;
                }, ct);

            if (writer is not null) await writer.DisposeAsync();
            if (gzipStream is not null) await gzipStream.DisposeAsync();
            // Before the hash is read: this writes the terminator frame.
            if (encryptingStream is not null) await encryptingStream.DisposeAsync();
            if (hashingStream is not null)
            {
                // writer + gzip are disposed, so every byte has flushed through the hash.
                if (fileName is not null) manifest.FileHashes[fileName] = hashingStream.GetHashHex();
                await hashingStream.DisposeAsync();
            }
            if (outputStream is not null) await outputStream.DisposeAsync();

            // A table the full captured is listed even when the chain leaves it empty, as a backup lists it:
            // that is what tells a Clean restore to empty it.
            if (count == 0 && !inputs.Manifests[fullBackupId].Tables.ContainsKey(tableName)
                && !inputs.FileTables[fullBackupId].Contains(tableName)) continue;
            manifest.Tables[tableName] = new TableBackupInfo
            {
                EntityCount = count,
            };
            totalEntities += count;
        }

        manifest.TotalEntities = totalEntities;
        manifest.DurationSeconds = (DateTimeOffset.UtcNow - backupStart).TotalSeconds;

        // Last, so the MAC covers the completed manifest including every file hash — same order as
        // BackupService. Without this the retained snapshot was the one copy that could not be authenticated.
        if (manifestKey is { Length: > 0 })
            ManifestAuthentication.Sign(manifest, manifestKey);

        await target.WriteManifestAsync(backupId, manifest, ct);

        return manifest;
    }

    /// <summary>
    /// Merges full + incrementals and streams the result to a callback as a JSONL stream per table.
    /// The callback is invoked (lazily — only for tables with at least one surviving row) with the
    /// table name and a live read stream, which is the callback's until its task completes: what it has not read by
    /// then is skipped.
    /// </summary>
    /// <remarks>
    /// Input files are checked against the hashes their manifests record. Manifests are not authenticated, and
    /// encrypted backups cannot be read: use the overload that takes the keys. The inputs are held to the same
    /// chain checks as <see cref="MergeToTargetAsync"/> holds them to.
    /// </remarks>
    public Task MergeToCallbackAsync(
        string fullBackupId,
        IReadOnlyList<string> incrementalBackupIds,
        Func<string, Stream, Task> onTable,
        CancellationToken ct = default)
        => MergeToCallbackAsync(
            fullBackupId, incrementalBackupIds, onTable, encryptionKey: null, manifestKey: null, ct);

    /// <summary>
    /// <see cref="MergeToCallbackAsync(string, IReadOnlyList{string}, Func{string, Stream, Task}, CancellationToken)"/>
    /// for sources that are encrypted or signed.
    /// </summary>
    /// <param name="encryptionKey">
    /// The key-encryption key the source backups were written with; required when any of them holds an encrypted
    /// file. When given, every input has to be encrypted, one with no data file included (see
    /// <see cref="AllowUnencrypted"/>). The callback receives plaintext.
    /// </param>
    /// <param name="manifestKey">
    /// The HMAC key the source manifests were signed with. When given, each must verify under it.
    /// </param>
    /// <remarks>
    /// A file is checked when its table is reached, so the callback may already have been given earlier tables
    /// when a later file is refused. Discard what it was given if this throws.
    /// </remarks>
    public async Task MergeToCallbackAsync(
        string fullBackupId,
        IReadOnlyList<string> incrementalBackupIds,
        Func<string, Stream, Task> onTable,
        byte[]? encryptionKey,
        byte[]? manifestKey,
        CancellationToken ct = default)
    {
        var inputs = await PrepareSourcesAsync(fullBackupId, incrementalBackupIds, encryptionKey, manifestKey, writesBackup: false, ct);

        var allTables = CollectTableNames(inputs, fullBackupId, incrementalBackupIds);
        // A backup can hold a file for a table its manifest does not name; its rows are carried.
        allTables.UnionWith(inputs.FileTables.Values.SelectMany(tables => tables));
        var tombstones = await LoadTombstonesAsync(inputs, incrementalBackupIds, ct);

        foreach (var tableName in allTables)
        {
            tombstones.TryGetValue(tableName, out var tableTombstones);

            // The consumer reads a Pipe the merge writes into — nothing is buffered beyond the pipe's
            // window. The consumer task starts on the first surviving row (empty tables never invoke
            // the callback, matching the old behaviour).
            Pipe? pipe = null;
            Task? consumer = null;
            StreamWriter? writer = null;
            try
            {
                await MergeTableAsync(
                    inputs, fullBackupId, incrementalBackupIds, tableName, tableTombstones,
                    openWriter: () =>
                    {
                        var opened = pipe = new Pipe();
                        consumer = Task.Run(async () =>
                        {
                            // Completing the reader releases a writer waiting on it, so a consumer that stops
                            // reading cannot stall the merge: what it leaves unread is discarded.
                            try { await onTable(tableName, opened.Reader.AsStream()); }
                            finally { await opened.Reader.CompleteAsync(); }
                        }, CancellationToken.None);
                        writer = new StreamWriter(pipe.Writer.AsStream(), System.Text.Encoding.UTF8);
                        return Task.FromResult(writer);
                    }, ct);

                if (writer is not null)
                    await writer.DisposeAsync(); // flush + complete the pipe writer → consumer sees EOF
            }
            catch (Exception ex)
            {
                // Fault the pipe so the consumer unblocks, then swallow its secondary failure —
                // the merge exception is the one worth surfacing.
                if (pipe is not null) await pipe.Writer.CompleteAsync(ex);
                if (consumer is not null) { try { await consumer; } catch { /* secondary */ } }
                throw;
            }

            if (consumer is not null)
                await consumer;
        }
    }

    /// <summary>What one run read from its inputs. Each run has its own, so merges sharing this service cannot mix.</summary>
    private sealed class Inputs(bool authenticated)
    {
        /// <summary>Whether a manifest key was given, so every manifest here has been verified.</summary>
        public bool Authenticated { get; } = authenticated;

        /// <summary>Unwrapped content key per backup id.</summary>
        public Dictionary<string, byte[]> ContentKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>Manifest per backup id.</summary>
        public Dictionary<string, BackupManifest> Manifests { get; } = new(StringComparer.Ordinal);

        /// <summary>The tables each backup holds a data file for.</summary>
        public Dictionary<string, HashSet<string>> FileTables { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Reads each input's manifest, authenticates it when a <paramref name="manifestKey"/> is given, unwraps
    /// its content key, and checks the chain the manifests describe. Both forms of the merge read their sources
    /// through this.
    /// </summary>
    private async Task<Inputs> PrepareSourcesAsync(
        string fullBackupId, IReadOnlyList<string> incrementalBackupIds,
        byte[]? encryptionKey, byte[]? manifestKey, bool writesBackup, CancellationToken ct)
    {
        // Content keys are per backup, so each input has its own — resolved once here rather than per
        // file, and the merged output gets a fresh one of its own.
        var inputs = new Inputs(manifestKey is { Length: > 0 });
        var unlisted = new List<(string Id, string FileName)>();
        // In the order given, repeats included, which the maps on inputs do not keep.
        var chain = new List<(string Id, BackupManifest Manifest)>();
        foreach (var id in incrementalBackupIds.Prepend(fullBackupId))
        {
            var sourceManifest = await source.ReadManifestAsync(id, ct);
            var files = await source.ListFilesAsync(id, ct);

            // A mistyped id looks like this. Merging without it would drop its window from the result, and a
            // rollup that cleans up would then delete the inputs it was given.
            if (sourceManifest is null && files.Count == 0)
                throw new InvalidOperationException(
                    $"Backup '{id}' was not found: the source holds no manifest and no files for it. "
                    + "Nothing was changed.");

            if (sourceManifest is null)
                throw new InvalidOperationException(
                    $"Backup '{id}' has no manifest, so neither its contents nor its place in the chain can be " +
                    "checked. Refusing to merge it. The manifest is written last, so a backup without one did not " +
                    "finish: " + (id == fullBackupId
                        ? "start from another full backup."
                        : "leave it out of the list. Its run did not move the watermark, so the next incremental " +
                          "covers the same window."));

            // Every input's manifest is kept, whether or not a manifestKey was supplied, because the FILE
            // HASHES it records are useful on their own: there is no reason to read a file unverified when its
            // own manifest says what it should hash to. Deployments that authenticate manifests out of band —
            // the cloud host signs `_manifest.sig` with Vault Transit rather than an HMAC key here — get the
            // per-file check with no caller change, which matters because that host recomputes the hashes from
            // whatever is on the target and then signs THOSE. Without verifying the inputs, its signature
            // attests to the tamper.
            inputs.Manifests[id] = sourceManifest;
            chain.Add((id, sourceManifest));

            // The MAC is the separate question — is the manifest itself authentic — and only a key answers it.
            // Refusing rather than warning is the point: the merged output is the copy that outlives its
            // sources, so this is the last moment at which anyone can still tell.
            if (manifestKey is { Length: > 0 } && !ManifestAuthentication.Verify(sourceManifest, manifestKey))
                throw new InvalidOperationException(
                    $"Backup '{id}' manifest failed authentication, so nothing it records can be trusted. " +
                    "Refusing to merge it.");

            // The full decides which tables the result records as captured, empty ones included. An incremental
            // records every table it saw no change in as empty.
            if (id == fullBackupId
                && string.Equals(sourceManifest.Mode, "incremental", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Backup '{id}' was given as the full backup but its manifest says it is an incremental. "
                    + "Refusing to merge it.");

            inputs.FileTables[id] = files.Select(DataFileTable).OfType<string>().ToHashSet(StringComparer.Ordinal);

            // Looked for across every input before the merge writes anything.
            foreach (var fileName in files)
            {
                if (!IsBackupContent(fileName) || sourceManifest.FileHashes.ContainsKey(fileName)) continue;
                if (MustBeListed(inputs, id, fileName)) throw Unlisted(id, fileName);
                unlisted.Add((id, fileName));
            }

            foreach (var fileName in sourceManifest.FileHashes.Keys)
            {
                if (IsBackupContent(fileName) && !files.Contains(fileName))
                    throw Missing(id, fileName);
            }

            // Rows the manifest records and no file holds would be left out without a word.
            foreach (var (table, info) in sourceManifest.Tables)
            {
                if (info.EntityCount > 0
                    && !files.Contains($"{table}.jsonl.gz") && !files.Contains($"{table}.jsonl"))
                    throw new InvalidOperationException(
                        $"Backup '{id}' manifest records {info.EntityCount} row(s) for '{table}' and the backup "
                        + "holds no data file for it. Refusing to merge it: the result would omit those rows.");
            }

            if (sourceManifest.TombstoneCount > 0
                && !files.Contains("_tombstones.jsonl.gz") && !files.Contains("_tombstones.jsonl"))
                throw new InvalidOperationException(
                    $"Backup '{id}' manifest records {sourceManifest.TombstoneCount} delete(s) and the backup holds "
                    + "no tombstone file, so the deletes are missing. Refusing to merge it: deleted rows would come "
                    + "back.");

            if (string.IsNullOrEmpty(sourceManifest.WrappedContentKey))
            {
                if (encryptionKey is not { Length: > 0 }) continue;

                if (!AllowUnencrypted)
                    throw new InvalidOperationException(
                        $"An encryptionKey was supplied but backup '{id}' is not encrypted. Set AllowUnencrypted " +
                        "if it predates backup encryption; otherwise treat the archive as substituted. " +
                        "Refusing to merge it.");

                TombstoneRules.WriteWarning(OnWarning,
                    $"AllowUnencrypted is set: backup '{id}' is not encrypted and is merged as it is.");
                continue;
            }

            if (encryptionKey is not { Length: > 0 })
            {
                // The callback form writes no backup, so it needs the key only when there is a file to read.
                if (!writesBackup && !files.Any(IsBackupContent)) continue;
                throw new InvalidOperationException(
                    $"Backup '{id}' is encrypted but no encryptionKey was supplied to the merge. Without it " +
                    "the inputs cannot be read, and a rollup would write a plaintext snapshot from encrypted ones.");
            }

            inputs.ContentKeys[id] = BackupEncryption.UnwrapKey(sourceManifest.WrappedContentKey, encryptionKey);
        }

        // As for a restore, a data file that need not be listed still has to name a table of the backup set. It also
        // has to be one the merge reads: a restore applies 'Users.jsonl.bak' as Users rows, and the merge would not.
        var known = new HashSet<string>(
            inputs.Manifests.Values.SelectMany(m => m.Tables.Keys).Concat(BackupDefaults.Tables),
            StringComparer.OrdinalIgnoreCase);
        foreach (var (id, fileName) in unlisted)
        {
            if (!fileName.StartsWith('_') && (DataFileTable(fileName) is not { } table || !known.Contains(table)))
                throw Unlisted(id, fileName);
        }

        BackupChain.Validate(chain, checkOrder: !AllowUncheckedChain);
        if (AllowUncheckedChain)
        {
            // Only a key asks an input to be encrypted, and AllowUnencrypted takes one that is not.
            var stillRefused = encryptionKey is { Length: > 0 } && !AllowUnencrypted
                ? " (an unencrypted input is still refused)"
                : "";
            TombstoneRules.WriteWarning(OnWarning,
                "AllowUncheckedChain is set: the modes of these backups, their order, the gaps between them, " +
                "where they were read from, their table prefixes, their table sets, the tables they were asked to " +
                "read and the letter case of their table names are not checked, and a table named in two cases is " +
                $"merged as two tables{stillRefused}: {string.Join(", ", chain.Select(i => i.Id))}.");
        }
        else
        {
            if (BackupChain.UncheckedOriginWarning(chain) is { } origin)
                TombstoneRules.WriteWarning(OnWarning, origin);
            if (BackupChain.UncheckedTablesWarning(chain) is { } tables)
                TombstoneRules.WriteWarning(OnWarning, tables);
        }

        return inputs;
    }

    /// <summary>A file the merge or a restore would take rows or deletes from.</summary>
    private static bool IsBackupContent(string fileName)
        => fileName is "_tombstones.jsonl" or "_tombstones.jsonl.gz"
            || !fileName.StartsWith('_') && RestoreService.ExtractTableName(fileName) is not null;

    /// <summary>The table whose rows the merge reads from this file, or null if it reads none from it.</summary>
    private static string? DataFileTable(string fileName)
    {
        var table = fileName.StartsWith('_') ? null : RestoreService.ExtractTableName(fileName);
        return fileName == $"{table}.jsonl" || fileName == $"{table}.jsonl.gz" ? table : null;
    }

    /// <summary>Whether a file may be read from a backup only if the backup's manifest lists it.</summary>
    /// <remarks>
    /// A data file must be listed, as for a restore, when the manifest records hashes, or records a backup that
    /// captured nothing, or was authenticated. A tombstone file only when it was authenticated: older
    /// incrementals recorded no hash for it, and without a key whoever can write the file can write its hash.
    /// </remarks>
    private static bool MustBeListed(Inputs inputs, string backupId, string fileName)
    {
        if (inputs.Authenticated) return true;
        if (fileName.StartsWith('_')) return false;

        var manifest = inputs.Manifests[backupId];
        return manifest.FileHashes.Count > 0
            || manifest.TombstoneCount == 0 && manifest.Tables.Values.All(t => t.EntityCount == 0);
    }

    private static InvalidOperationException Unlisted(string backupId, string fileName)
        => new($"Backup '{backupId}' holds '{fileName}' but its manifest does not list it. Refusing to merge it.");

    private static InvalidOperationException Missing(string backupId, string fileName)
        => new($"Backup '{backupId}' manifest lists '{fileName}' but the store does not hold it. "
            + "Refusing to merge with a missing file: the result would silently omit "
            + (DataFileTable(fileName) is { } table ? $"the rows of '{table}'." : "its rows."));

    /// <summary>Union of table names across the full and every incremental manifest.</summary>
    private static HashSet<string> CollectTableNames(
        Inputs inputs, string fullBackupId, IReadOnlyList<string> incrementalBackupIds)
    {
        var allTables = new HashSet<string>(inputs.Manifests[fullBackupId].Tables.Keys);
        foreach (var incrId in incrementalBackupIds)
            allTables.UnionWith(inputs.Manifests[incrId].Tables.Keys);
        return allTables;
    }

    /// <summary>
    /// The streaming merge core for one table. The incrementals fold into an in-memory overlay
    /// (later incrementals win); the full then streams through line by line — a row superseded by
    /// the overlay or deleted by a tombstone is dropped, everything else passes straight to the
    /// writer. Overlay rows (minus tombstoned ones) are appended last. Row order is not part of the
    /// backup contract (restore upserts row-by-row). Returns rows written; the writer factory is
    /// only invoked when there is at least one row to write.
    /// </summary>
    private async Task<int> MergeTableAsync(
        Inputs inputs,
        string fullBackupId,
        IReadOnlyList<string> incrementalBackupIds,
        string tableName,
        Dictionary<(string PK, string RK), DateTimeOffset?>? tableTombstones,
        Func<Task<StreamWriter>> openWriter,
        CancellationToken ct)
    {
        var overlay = new Dictionary<(string PK, string RK), string>();
        foreach (var incrId in incrementalBackupIds)
        {
            await foreach (var (key, line) in ReadEntitiesAsync(inputs, incrId, tableName, ct))
                overlay[key] = line;
        }

        StreamWriter? writer = null;
        var written = 0;

        await foreach (var (key, line) in ReadEntitiesAsync(inputs, fullBackupId, tableName, ct))
        {
            if (overlay.ContainsKey(key)) continue;                    // superseded by an incremental
            if (TombstoneRules.IsDeleted(key, line, tableTombstones)) continue;       // tombstoned, not recreated
            writer ??= await openWriter();
            await writer.WriteLineAsync(line.AsMemory(), ct);
            written++;
        }

        foreach (var (key, line) in overlay)
        {
            if (TombstoneRules.IsDeleted(key, line, tableTombstones)) continue;
            writer ??= await openWriter();
            await writer.WriteLineAsync(line.AsMemory(), ct);
            written++;
        }

        if (writer is not null)
            await writer.FlushAsync(ct);
        return written;
    }

    /// <summary>Streams a backed-up table's rows as ((PK, RK), jsonLine) without materializing the
    /// table. Auto-detects gzip; yields nothing when the file is absent.</summary>
    /// <summary>
    /// Opens a source file, verified against the hash its OWN backup's manifest records for it.
    /// </summary>
    /// <remarks>
    /// The merge previously read every input with a bare <c>OpenReadAsync</c> and consulted
    /// <c>FileHashes</c> for none of them, while hashing its output fresh — so the new manifest vouched for
    /// whatever the merge happened to find, and the retention job laundered a tampered archive into an
    /// authenticated one.
    /// <para>
    /// A file the manifest LISTS but the store does not hold is an error rather than an empty read. Without
    /// that, deleting a data file from an input silently dropped every row in it: the merge contributed nothing
    /// for that table and the output recorded the smaller, hashed, signed result as correct — a way to remove a
    /// whole table's worth of records that survives every integrity check downstream. This is the gap the
    /// restore path already closes for its own inputs.
    /// </para>
    /// <para>
    /// Verified BEFORE decryption, so the hash covers the bytes on disk — the same order as the restore path,
    /// and the order in which they were written.
    /// </para>
    /// </remarks>
    private async Task<Stream?> OpenSourceAsync(Inputs inputs, string backupId, string fileName, CancellationToken ct)
    {
        string? expectedHash = null;
        var listed = inputs.Manifests.TryGetValue(backupId, out var m)
            && m.FileHashes.TryGetValue(fileName, out expectedHash);

        var stream = await VerifiedRead.OpenAsync(source, backupId, fileName, expectedHash, ct);

        // Also here, for a file that appeared after the inputs were listed.
        if (stream is not null && !listed && MustBeListed(inputs, backupId, fileName))
        {
            await stream.DisposeAsync();
            throw Unlisted(backupId, fileName);
        }

        if (stream is null && listed)
            throw Missing(backupId, fileName);

        return stream;
    }

    private async IAsyncEnumerable<((string PK, string RK) Key, string Line)> ReadEntitiesAsync(
        Inputs inputs, string backupId, string tableName, [EnumeratorCancellation] CancellationToken ct)
    {
        // The ACTUAL file name matters: it is bound into the encryption's associated data, so guessing
        // the compressed variant when the uncompressed one is on disk fails authentication.
        var fileName = $"{tableName}.jsonl.gz";
        var stream = await OpenSourceAsync(inputs, backupId, fileName, ct);
        if (stream is null)
        {
            fileName = $"{tableName}.jsonl";
            stream = await OpenSourceAsync(inputs, backupId, fileName, ct);
        }

        if (stream is null) yield break;

        await using (stream)
        {
            var encrypted = inputs.ContentKeys.TryGetValue(backupId, out var key);
            var plain = encrypted ? BackupEncryption.Decrypt(stream, key!, fileName) : stream;
            await using var decryptScope = ReferenceEquals(plain, stream) ? null : plain;

            // The gzip sniff rewinds, which a decrypting stream cannot do — and does not need to:
            // an encrypted file was written by this code, so its extension is authoritative. The
            // sniff stays for plaintext archives, where it has always covered a mislabelled file.
            Stream readStream;
            Stream? sniffScope = null;
            if (encrypted)
            {
                readStream = fileName.EndsWith(".gz", StringComparison.Ordinal)
                    ? new GZipStream(plain, CompressionMode.Decompress)
                    : plain;
            }
            else
            {
                var buffered = new BufferedStream(plain);
                sniffScope = buffered;
                var header = new byte[2];
                var read = await buffered.ReadAsync(header, ct);
                buffered.Position = 0;
                readStream = read >= 2 && header[0] == 0x1f && header[1] == 0x8b
                    ? new GZipStream(buffered, CompressionMode.Decompress)
                    : buffered;
            }

            await using var decompressScope = ReferenceEquals(readStream, plain) || ReferenceEquals(readStream, sniffScope)
                ? null
                : readStream;
            using var reader = new StreamReader(readStream, System.Text.Encoding.UTF8);

            var rows = 0;
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                string pk, rk;
                using (var doc = JsonDocument.Parse(line))
                {
                    pk = doc.RootElement.GetProperty("PartitionKey").GetString()!;
                    rk = doc.RootElement.GetProperty("RowKey").GetString()!;
                }
                rows++;
                yield return ((pk, rk), line);
            }

            // A file emptied, or cut short at a line end, is still there and still reads, so only counting its rows
            // shows some are gone. A backup records one for each line it writes.
            if (inputs.Manifests.TryGetValue(backupId, out var manifest)
                && manifest.Tables.TryGetValue(tableName, out var info) && rows != info.EntityCount)
                throw new InvalidOperationException(
                    $"Backup '{backupId}' manifest records {info.EntityCount} row(s) for '{tableName}' and "
                    + $"'{fileName}' holds {rows}. Refusing to merge it: the result would not be what was backed up.");
        }
    }

    private async Task<Dictionary<string, Dictionary<(string PK, string RK), DateTimeOffset?>>> LoadTombstonesAsync(
        Inputs inputs, IReadOnlyList<string> incrementalBackupIds, CancellationToken ct)
    {
        var tombstones = new Dictionary<string, Dictionary<(string, string), DateTimeOffset?>>();

        foreach (var incrId in incrementalBackupIds)
        {
            // Verified like a data file. Its content is a list of rows to DELETE from the merged output, so a
            // tampered one removes records of the attacker's choosing from the copy that outlives the sources.
            var tombstoneFile = "_tombstones.jsonl.gz";
            var stream = await OpenSourceAsync(inputs, incrId, tombstoneFile, ct);
            if (stream is null)
            {
                tombstoneFile = "_tombstones.jsonl";
                stream = await OpenSourceAsync(inputs, incrId, tombstoneFile, ct);
            }

            if (stream is null) continue;

            await using (stream)
            {
                var encrypted = inputs.ContentKeys.TryGetValue(incrId, out var key);
                // A listed file came back from OpenSourceAsync as a staged copy that matched its hash.
                if (encrypted && inputs.Manifests[incrId].FileHashes.ContainsKey(tombstoneFile)
                    && !BackupEncryption.HasHeader(stream))
                {
                    // Without an authenticated manifest the hash says nothing about who wrote the file.
                    if (!inputs.Authenticated)
                        throw new InvalidOperationException(
                            $"'{tombstoneFile}' in encrypted backup '{incrId}' is not encrypted, and no "
                            + "manifestKey was supplied, so nothing shows that the backup wrote it and its "
                            + "deletes will not be applied. Supply the manifestKey the backup was signed with, "
                            + "or take a new full backup.");

                    encrypted = false;
                    TombstoneRules.WriteWarning(OnWarning, TombstoneRules.PlaintextWarning(
                        incrId, tombstoneFile, manifestAuthenticated: true));
                }

                var plain = encrypted ? BackupEncryption.Decrypt(stream, key!, tombstoneFile) : stream;
                await using var decryptScope = ReferenceEquals(plain, stream) ? null : plain;

                Stream readStream;
                Stream? sniffScope = null;
                if (encrypted)
                {
                    readStream = tombstoneFile.EndsWith(".gz", StringComparison.Ordinal)
                        ? new GZipStream(plain, CompressionMode.Decompress)
                        : plain;
                }
                else
                {
                    var buffered = new BufferedStream(plain);
                    sniffScope = buffered;
                    var header = new byte[2];
                    var read = await buffered.ReadAsync(header, ct);
                    buffered.Position = 0;
                    readStream = read >= 2 && header[0] == 0x1f && header[1] == 0x8b
                        ? new GZipStream(buffered, CompressionMode.Decompress)
                        : buffered;
                }

                await using var decompressScope = ReferenceEquals(readStream, plain) || ReferenceEquals(readStream, sniffScope)
                    ? null
                    : readStream;
                using var reader = new StreamReader(readStream, System.Text.Encoding.UTF8);

                string? line;
                while ((line = await reader.ReadLineAsync(ct)) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    using var doc = JsonDocument.Parse(line);
                    var table = doc.RootElement.GetProperty("Table").GetString()!;
                    var pk = doc.RootElement.GetProperty("PartitionKey").GetString()!;
                    var rk = doc.RootElement.GetProperty("RowKey").GetString()!;
                    if (!tombstones.TryGetValue(table, out var set))
                    {
                        set = new Dictionary<(string, string), DateTimeOffset?>();
                        tombstones[table] = set;
                    }
                    TombstoneRules.Add(set, (pk, rk), TombstoneRules.ReadDeletedAt(doc.RootElement));
                }
            }
        }

        return tombstones;
    }
}
