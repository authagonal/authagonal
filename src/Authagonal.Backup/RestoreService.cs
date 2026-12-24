using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;

namespace Authagonal.Backup;

public sealed class RestoreService(TableServiceClient serviceClient, IBackupSource source, RestoreOptions options)
{
    /// <summary>
    /// The set the archive is held to. The host declares it; this library's own list is only the default,
    /// because a host that stores its own tables beside Authagonal's archives the two together and
    /// <see cref="BackupDefaults.Tables"/> says nothing about that deployment. See
    /// <see cref="RestoreOptions.KnownTables"/>.
    /// </summary>
    private string[] KnownTables => options.KnownTables ?? BackupDefaults.Tables;

    // https://learn.microsoft.com/en-us/rest/api/storageservices/understanding-the-table-service-data-model#table-names
    private static readonly Regex AzureTableName = new(@"^[A-Za-z][A-Za-z0-9]{2,62}\z");

    public async Task<RestoreResult> RunAsync(string backupId, CancellationToken ct = default)
    {
        var prefix = options.TablePrefix ?? "";
        var files = await source.ListFilesAsync(backupId, ct);
        var result = new RestoreResult();

        BackupManifest? manifest;
        try
        {
            manifest = await source.ReadManifestAsync(backupId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Refused("_manifest.json", ex);
        }

        // A mistyped id looks like this. No option accepts it: there is no backup to accept.
        if (manifest is null && files.Count == 0)
            throw new InvalidOperationException(
                $"Backup '{backupId}' was not found: the source holds no manifest and no files for it. "
                + "Nothing was changed.");

        // A backup that captured nothing wrote no file, so it has no hash to record and nothing to check. Any
        // file found in it is then unlisted, and refused like one.
        var capturedNothing = manifest is not null && manifest.TombstoneCount == 0
            && manifest.Tables.Values.All(t => t.EntityCount == 0);
        var canVerify = options.VerifyIntegrity && manifest is not null
            && (manifest.FileHashes.Count > 0 || capturedNothing);
        if (options.VerifyIntegrity && !canVerify && !options.AllowUnverified)
        {
            // Refused, not warned. This used to print to Console.Error and restore anyway — which
            // inside a host process is a signal nobody sees, and it produced a restore that reported
            // success having checked nothing. Every backup this code writes now carries hashes
            // (merged ones included, which is what made this reachable at all), so reaching here
            // means either a backup older than integrity hashing or a manifest that has lost them.
            throw new InvalidOperationException(
                "Backup has no recorded file hashes, so integrity cannot be verified. Restore with " +
                "VerifyIntegrity disabled, or set AllowUnverified if this is a backup taken before " +
                "integrity hashing existed and unverified data is acceptable.");
        }

        // Authenticate the manifest itself before trusting the hashes in it. Verifying files against
        // a manifest that sits unsigned beside them on the same target detects corruption but not
        // tampering: whoever can rewrite a data file can rewrite its recorded hash too. The key comes
        // from outside the target, so an attacker holding only the backup cannot forge the MAC.
        if (options.ManifestKey is { Length: > 0 } manifestKey)
        {
            if (manifest is null || !ManifestAuthentication.Verify(manifest, manifestKey))
            {
                throw Refused("_manifest.json", new InvalidOperationException(
                    "Backup manifest failed authentication: its MAC is missing or does not verify under " +
                    "the supplied key. The file hashes it carries cannot be trusted, so neither can the " +
                    "backup. Restore without ManifestKey only if you accept unauthenticated data."));
            }
        }
        else if (options.VerifyIntegrity && !options.AllowUnauthenticatedManifest)
        {
            // Refused, not warned — the same correction the AllowUnverified branch above already got.
            // Authentication that fails open authenticates nothing: without a key the hashes only prove
            // the archive matches a manifest that sits beside it on the same target, so an attacker who
            // rewrites Clients.jsonl.gz rewrites its recorded hash in the same breath and the restore
            // reports success. A Console.Error line inside a host process, or a pipeline that discards
            // stderr, is not a decision anybody made.
            throw new InvalidOperationException(
                "No ManifestKey supplied, so the manifest is unauthenticated: its file hashes detect " +
                "corruption but not tampering, because anyone who can rewrite a backup file can rewrite " +
                "the hash recorded beside it. Supply the ManifestKey this backup was written with, or " +
                "set AllowUnauthenticatedManifest if the backup predates manifest signing and " +
                "unauthenticated data is acceptable.");
        }

        // A restore takes one backup, so this is the one part of the chain it can see. Reported and not refused:
        // the id is often a folder's name, and a link, a mount point or "." gives a good backup another one.
        if (manifest is not null && !string.Equals(manifest.BackupId, backupId, StringComparison.Ordinal))
        {
            TombstoneRules.WriteWarning(options.OnWarning,
                $"The manifest of backup '{backupId}' names '{manifest.BackupId}': it was reached through a link, a "
                + "mount point or another spelling of its folder, or it is a copy or a renamed archive. That alone "
                + "does not stop the restore.");
        }

        // Envelope: unwrap the content key, and refuse a downgrade.
        //
        // A caller who supplies an EncryptionKey has said this deployment's backups are encrypted, so
        // a plaintext archive is either older than that or has been substituted for one. Reading it
        // anyway would make the encryption trivially downgradeable — drop a plaintext archive into the
        // target and restore accepts it without a word.
        byte[]? contentKey = null;
        if (options.EncryptionKey is { Length: > 0 } kek)
        {
            if (string.IsNullOrEmpty(manifest?.WrappedContentKey))
            {
                if (!options.AllowUnencrypted)
                    throw new InvalidOperationException(
                        "An EncryptionKey was supplied but this backup is not encrypted. Restore it with " +
                        "AllowUnencrypted if it predates backup encryption; otherwise treat the archive as " +
                        "substituted.");
            }
            else
            {
                try
                {
                    contentKey = BackupEncryption.UnwrapKey(manifest.WrappedContentKey, kek);
                }
                catch (Exception ex)
                {
                    throw Refused("_manifest.json", ex);
                }
            }
        }
        else if (!string.IsNullOrEmpty(manifest?.WrappedContentKey))
        {
            throw new InvalidOperationException(
                "This backup is encrypted but no EncryptionKey was supplied. Provide the same " +
                "key-encryption key the backup was written with.");
        }

        var isIncremental = string.Equals(manifest?.Mode, "incremental", StringComparison.OrdinalIgnoreCase);
        if (options.Mode == RestoreMode.Clean)
        {
            // The manifest has always recorded whether this backup is a full or an incremental; nothing
            // used it. Cleaning before applying an incremental empties the table and then writes back only
            // the changed rows, so every row that did NOT change in the window is destroyed.
            if (isIncremental && !options.AllowCleanFromIncremental)
            {
                // Name the parent when the manifest records one. It always DID read ParentBackupId here and
                // nothing ever wrote it, so this rendered as "the parent full ('')" — omitting the single
                // fact the message exists to supply, to an operator mid-recovery. Archives written before
                // the chain root was recorded still have none, so say so rather than printing empty quotes.
                var parent = manifest?.ParentBackupId is { Length: > 0 } id
                    ? $"parent full ('{id}')"
                    : "parent full (not recorded in this manifest — the chain root is the most recent "
                      + "archive here with no '-incr' suffix)";

                throw new InvalidOperationException(
                    $"Refusing a Clean restore of incremental backup '{backupId}': it contains only rows changed " +
                    $"since {manifest?.Watermark:o}, so cleaning first would destroy every unchanged row. Restore the " +
                    $"{parent} with --mode clean, then the incrementals taken after it, oldest first, up to and " +
                    "including this one, with --mode upsert. " +
                    "Pass AllowCleanFromIncremental to override.");
            }

            // Refuse rather than warn. This used to write to Console.Error — the anti-pattern this same
            // file rejects three screens up, because a library writing to stderr inside a host process
            // is not a signal anyone sees, and the operator who most needs it is the one running this
            // from a pipeline that discards it. The adjacent incremental guard above shows the shape.
            //
            // There is no way to detect a shared table set from here, so the choice is between
            // destroying every env's rows on a maybe and requiring one explicit flag. AllowCleanAllEnvs
            // is that flag: a deployment with one env per table set says so once.
            if (options.CleanEnvPrefix is null && !options.AllowCleanAllEnvs)
                throw new InvalidOperationException(
                    "Refusing a Clean restore with no CleanEnvPrefix: this empties the ENTIRE target table(s), " +
                    "including every other env sharing them. Set CleanEnvPrefix to scope the wipe to one env, " +
                    "or pass AllowCleanAllEnvs if these tables genuinely hold a single env.");
        }

        // A file the manifest lists but the store does not hold is tampering too, and it was invisible:
        // the loops below iterate what the SOURCE offers, so deleting Clients.jsonl.gz outright — or the
        // tombstone file carrying a set of GDPR erasures — produced a restore that verified every file
        // it found and reported success. Detecting removal needs the manifest to be the authority on
        // what should be present.
        if (canVerify)
        {
            var present = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
            var missing = manifest!.FileHashes.Keys.Where(f => !present.Contains(f)).ToList();
            if (missing.Count > 0)
                throw new InvalidOperationException(
                    $"Backup integrity check failed: the manifest lists {missing.Count} file(s) that are not " +
                    $"present in the backup ({string.Join(", ", missing.Take(5))}). The archive is incomplete " +
                    "or has been tampered with. Nothing was changed.");
        }

        // A table that was empty at backup time has no data file, and a Clean restore must still empty it. An
        // incremental's manifest lists the tables it saw no change in, so it never empties anything this way.
        // In every mode, a table recorded with rows and no data file refuses the restore.
        var cleaning = options.Mode == RestoreMode.Clean && !isIncremental;
        List<string> withoutFile = manifest is not null ? TablesWithoutDataFiles(manifest, files, cleaning) : [];
        List<string> emptied = cleaning ? withoutFile : [];

        // Without its tombstone file an incremental restores and the rows it recorded as deleted stay.
        if (options.ApplyTombstones && manifest is { TombstoneCount: > 0 }
            && !files.Contains("_tombstones.jsonl.gz") && !files.Contains("_tombstones.jsonl"))
            throw new InvalidOperationException(
                $"Refusing the restore before anything was changed: the manifest records {manifest.TombstoneCount} "
                + "delete(s) and the backup holds no tombstone file, so the deletes are missing. "
                + "RestoreOptions.ApplyTombstones = false restores its rows without them; the restore tool has "
                + "no option for that.");

        var dataFiles = SelectDataFiles(files, manifest, canVerify, result);
        var tombstones = new Dictionary<string, Dictionary<(string PK, string RK), DateTimeOffset?>>(
            StringComparer.OrdinalIgnoreCase);

        // Everything this restore will apply is staged, hash-checked, decrypted, decompressed and parsed before
        // the target is touched, and what is applied is read from the same staged bytes.
        var staged = new List<(string FileName, string TableName, Stream Content)>();
        try
        {
            // Read before the data files are applied: a key recorded as deleted may also be in this backup's
            // data, recreated after the delete, and applying the data takes those out.
            if (options.ApplyTombstones)
            {
                result.TombstonesSkippedOtherEnv =
                    await LoadTombstonesAsync(backupId, files, manifest, canVerify, contentKey, tombstones, ct);
            }

            foreach (var (fileName, tableName, expectedHash) in dataFiles)
            {
                try
                {
                    var copy = await VerifiedRead.StageAsync(source, backupId, fileName, expectedHash, ct)
                        ?? throw new InvalidOperationException("The backup no longer holds the file.");
                    staged.Add((fileName, tableName, copy.Content));
                    await VerifyRowsAsync(copy.Content, fileName, contentKey, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    throw Refused(fileName, ex);
                }
            }

            await ApplyAsync(prefix, staged, contentKey, emptied, tombstones, result, ct);
        }
        finally
        {
            foreach (var file in staged) await file.Content.DisposeAsync();
        }

        return result;
    }

    /// <summary>
    /// The data files this restore applies, with the hash each must match, in the order of the table set.
    /// </summary>
    private List<(string FileName, string TableName, string? ExpectedHash)> SelectDataFiles(
        IReadOnlyList<string> files, BackupManifest? manifest, bool canVerify, RestoreResult result)
    {
        var selected = new List<(string FileName, string TableName, string? ExpectedHash)>();

        foreach (var fileName in files.Order(StringComparer.Ordinal))
        {
            if (fileName.StartsWith("_")) continue; // Skip metadata files (manifest, tombstones)

            var tableName = ExtractTableName(fileName);
            if (tableName is null) continue;

            // The archive does not get to choose which tables exist.
            //
            // The destination was derived purely from the file name, and RestoreOptions.Tables is null by
            // default (the CLI leaves it unset), so the set of tables written was whatever the archive named
            // — with GetTableClient(prefix + name) + CreateIfNotExists behind it. A hand-made or tampered
            // archive could therefore create and populate any table it liked in the target account.
            if (!KnownTables.Contains(tableName, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Backup integrity check failed: '{fileName}' names table '{tableName}', which is not part "
                    + "of the backup set. An archive does not get to choose which tables a restore writes. "
                    + "A host with tables of its own declares them in RestoreOptions.KnownTables. "
                    + "Nothing was changed.");

            // And it does not get to overturn the backup's own decision about signing keys. BackupOptions
            // .IncludeSigningKeys is off by default and BackupService refuses to write them; restoring one
            // from an archive that carries it anyway installs JWT signing private keys into a live
            // deployment. Both halves of the pair now have to be turned on deliberately.
            if (tableName.Equals("SigningKeys", StringComparison.OrdinalIgnoreCase) && !options.IncludeSigningKeys)
            {
                result.SkippedSigningKeys = true;
                continue;
            }

            if (options.Tables is not null && !options.Tables.Contains(tableName, StringComparer.OrdinalIgnoreCase))
                continue;

            // A file absent from the manifest is treated as tampering.
            string? expectedHash = null;
            if (canVerify && !manifest!.FileHashes.TryGetValue(fileName, out expectedHash))
                throw new InvalidOperationException(
                    $"Backup integrity check failed: '{fileName}' is not listed in the manifest. "
                    + "Nothing was changed.");

            selected.Add((fileName, tableName, expectedHash));
        }

        return [.. selected.OrderBy(f => TableOrder(f.TableName))];
    }

    private int TableOrder(string tableName)
        => Array.FindIndex(KnownTables, t => t.Equals(tableName, StringComparison.OrdinalIgnoreCase));

    private static Exception Refused(string fileName, Exception ex)
    {
        var message = $"Restore refused before anything was changed: '{fileName}' failed verification. {ex.Message}";
        return ex is JsonException ? new JsonException(message, ex) : new InvalidOperationException(message, ex);
    }

    /// <summary>The lines of a staged backup file, numbered from 1. Leaves the staged stream open.</summary>
    private static async IAsyncEnumerable<(int Number, string Line)> ReadLinesAsync(
        Stream staged, string fileName, byte[]? contentKey, [EnumeratorCancellation] CancellationToken ct)
    {
        staged.Position = 0;

        // Decrypt then decompress — the mirror of compress-then-encrypt on the way out.
        Stream plain = contentKey is null
            ? staged
            : BackupEncryption.Decrypt(staged, contentKey, fileName, leaveOpen: true);
        await using var decryptScope = ReferenceEquals(plain, staged) ? null : plain;
        Stream readStream = fileName.EndsWith(".gz")
            ? new GZipStream(plain, CompressionMode.Decompress, leaveOpen: true)
            : plain;
        await using var decompressScope = ReferenceEquals(readStream, plain) ? null : readStream;
        using var reader = new StreamReader(readStream, System.Text.Encoding.UTF8, leaveOpen: true);

        var number = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            number++;
            if (!string.IsNullOrWhiteSpace(line)) yield return (number, line);
        }
    }

    private static async Task VerifyRowsAsync(
        Stream staged, string fileName, byte[]? contentKey, CancellationToken ct)
    {
        await foreach (var (number, line) in ReadLinesAsync(staged, fileName, contentKey, ct))
        {
            OnLine(number, () => DeserializeEntity(line) is { PartitionKey: not null, RowKey: not null }
                ? true
                : throw new InvalidOperationException("No PartitionKey and RowKey."));
        }
    }

    /// <summary>Runs <paramref name="parse"/>, naming the line in whatever it throws.</summary>
    private static T OnLine<T>(int number, Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (JsonException ex)
        {
            throw new JsonException($"Line {number}: {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Line {number}: {ex.Message}", ex);
        }
    }

    private static (string Table, string PK, string RK, DateTimeOffset? DeletedAt) ParseTombstone(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var tableName = root.GetProperty("Table").GetString();
        var pk = root.GetProperty("PartitionKey").GetString();
        var rk = root.GetProperty("RowKey").GetString();
        if (string.IsNullOrEmpty(tableName) || pk is null || rk is null)
            throw new InvalidOperationException("Not a tombstone: no Table, PartitionKey or RowKey.");
        return (tableName, pk, rk, TombstoneRules.ReadDeletedAt(root));
    }

    /// <summary>
    /// Writes the verified backup to the target, one table at a time in the order of the table set: clean,
    /// rows, then that table's deletes.
    /// </summary>
    private async Task ApplyAsync(
        string prefix, List<(string FileName, string TableName, Stream Content)> staged, byte[]? contentKey,
        List<string> emptied, Dictionary<string, Dictionary<(string PK, string RK), DateTimeOffset?>> tombstones,
        RestoreResult result, CancellationToken ct)
    {
        var tables = staged.Select(f => f.TableName)
            .Concat(emptied)
            .Concat(tombstones.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(TableOrder)
            .ToList();

        // Every name before the first table is touched, so a prefix that makes one of them too long changes nothing.
        foreach (var name in tables.Select(table => prefix + table))
        {
            if (!AzureTableName.IsMatch(name) || name.Equals("tables", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Refusing the restore before anything was changed: '{name}' is not a valid Azure table name "
                    + "(3 to 63 letters and digits, not starting with a digit, and not 'tables').");
        }

        for (var i = 0; i < tables.Count; i++)
        {
            try
            {
                await ApplyTableAsync(prefix, tables[i], staged, contentKey, emptied, tombstones, result, ct);
            }
            catch (Exception ex) when (!options.DryRun && !ct.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    $"Restore failed part way through. Completed: {Names(tables.Take(i))}. "
                    + $"In progress (may be partly applied): {tables[i]}. Not started: {Names(tables.Skip(i + 1))}. "
                    + $"Run the restore again once the cause is fixed. {ex.Message}", ex);
            }
        }

        static string Names(IEnumerable<string> names)
            => string.Join(", ", names) is { Length: > 0 } joined ? joined : "none";
    }

    private async Task ApplyTableAsync(
        string prefix, string tableName, List<(string FileName, string TableName, Stream Content)> staged,
        byte[]? contentKey, List<string> emptied,
        Dictionary<string, Dictionary<(string PK, string RK), DateTimeOffset?>> tombstones,
        RestoreResult result, CancellationToken ct)
    {
        var files = staged.Where(f => f.TableName.Equals(tableName, StringComparison.OrdinalIgnoreCase)).ToList();
        var tableClient = serviceClient.GetTableClient(prefix + tableName);
        tombstones.TryGetValue(tableName, out var tableTombstones);

        if (files.Count > 0)
        {
            // Gated on DryRun exactly like the clean, the entity writes and the tombstone deletes: a dry run
            // must not mutate anything, and an ungated clean made `--dry-run --mode clean` the single most
            // destructive command in the tool.
            if (!options.DryRun) await tableClient.CreateIfNotExistsAsync(ct);

            if (options.Mode == RestoreMode.Clean)
            {
                if (!options.DryRun) await CleanTableAsync(tableClient, options.CleanEnvPrefix, ct);
                result.CleanedTables.Add(tableName);
            }

            long restored = 0;
            long errors = 0;
            long skipped = 0;

            foreach (var (fileName, _, content) in files)
            {
                await foreach (var (_, line) in ReadLinesAsync(content, fileName, contentKey, ct))
                {
                    try
                    {
                        var entity = DeserializeEntity(line)!;

                        // Scope the APPLY, not just the wipe. CleanEnvPrefix bounded which rows were
                        // deleted and then imported the file wholesale, so restoring a backup taken
                        // from a shared sandbox table set — BackupOptions has no env filter, so it
                        // contains every env's rows — wrote every sibling env's rows back into the
                        // target. The wipe was scoped and the restore was not, which is the half of
                        // the finding the scoped delete looked like it had closed.
                        if (options.CleanEnvPrefix is not null
                            && !entity.PartitionKey.StartsWith(options.CleanEnvPrefix, StringComparison.Ordinal))
                        {
                            skipped++;
                            continue;
                        }

                        // Recreated after the delete this same backup records, by the rule rollup applies.
                        // The comparison is with the Timestamp in the backup; the target row's is set by
                        // this restore.
                        var key = (entity.PartitionKey, entity.RowKey);
                        var recreated = tableTombstones is not null && tableTombstones.ContainsKey(key)
                            && !TombstoneRules.IsDeleted(key, line, tableTombstones);

                        if (!options.DryRun)
                        {
                            // A recreated row must not inherit columns from the deleted one, so it replaces
                            // even in Merge mode.
                            var mode = options.Mode == RestoreMode.Merge && !recreated
                                ? TableUpdateMode.Merge
                                : TableUpdateMode.Replace;
                            await tableClient.UpsertEntityAsync(entity, mode, ct);
                        }

                        // Only once the new row is in: if the write failed, the delete still applies to
                        // the old one.
                        if (recreated) tableTombstones!.Remove(key);

                        restored++;
                    }
                    // A row the service rejects is counted and the restore goes on. A service that is
                    // failing (5xx after the client's retries) stops it.
                    catch (RequestFailedException ex) when (ex.Status is >= 400 and < 500)
                    {
                        errors++;
                    }
                }
            }

            result.Tables[tableName] = new RestoreTableResult { Restored = restored, Errors = errors, SkippedOtherEnv = skipped };
        }
        else if (emptied.Contains(tableName, StringComparer.OrdinalIgnoreCase))
        {
            if (!options.DryRun)
            {
                try
                {
                    await CleanTableAsync(tableClient, options.CleanEnvPrefix, ct);
                }
                catch (RequestFailedException ex) when (ex.Status == 404) { } // no such table: nothing to empty
            }

            result.CleanedTables.Add(tableName);
        }

        // F24b: honor the backup's deletes. Restoring full + incrementals without applying tombstones
        // resurrects every row deleted in the window (incl. GDPR erasures) — the tombstone file is as
        // much a part of an incremental's state as its data files. Applied AFTER the table's rows, less the
        // keys those recreated; across backups the operator applies them oldest-first, so a later
        // incremental's recreate lands after the earlier delete.
        if (tableTombstones is null) return;

        foreach (var (pk, rk) in tableTombstones.Keys)
        {
            if (!options.DryRun)
            {
                try
                {
                    await tableClient.DeleteEntityAsync(pk, rk, ETag.All, ct);
                }
                catch (RequestFailedException ex) when (ex.Status == 404) { }
            }

            result.TombstonesApplied++;
        }
    }

    /// <summary>
    /// The in-scope tables <paramref name="manifest"/> records as empty and that have no data file: the ones a
    /// Clean restore has to empty without applying anything. Scoped as the data files are. Throws for one it
    /// records with rows.
    /// </summary>
    private List<string> TablesWithoutDataFiles(BackupManifest manifest, IReadOnlyList<string> files, bool cleaning)
    {
        var withFile = new HashSet<string>(
            files.Where(f => !f.StartsWith('_')).Select(ExtractTableName).OfType<string>(),
            StringComparer.OrdinalIgnoreCase);
        var tables = new List<string>();

        foreach (var (tableName, info) in manifest.Tables)
        {
            if (withFile.Contains(tableName)) continue;
            if (options.Tables is not null && !options.Tables.Contains(tableName, StringComparer.OrdinalIgnoreCase))
                continue;

            // The archive does not get to choose which tables are wiped, any more than which are written.
            if (!KnownTables.Contains(tableName, StringComparer.OrdinalIgnoreCase))
            {
                if (cleaning)
                    TombstoneRules.WriteWarning(options.OnWarning,
                        $"The manifest lists table '{tableName}', which is not part of this restore's table set. "
                        + "It is not cleaned.");
                continue;
            }

            if (tableName.Equals("SigningKeys", StringComparison.OrdinalIgnoreCase) && !options.IncludeSigningKeys)
                continue;

            if (info.EntityCount > 0)
                throw new InvalidOperationException(
                    $"Refusing the restore before anything was changed: the manifest records {info.EntityCount} "
                    + $"row(s) for '{tableName}' and the backup holds no data file for it. To restore the other "
                    + "tables, name them with --tables (RestoreOptions.Tables).");

            tables.Add(tableName);
        }

        return tables;
    }

    /// <summary>
    /// Fills <paramref name="tombstones"/> with the deletes this restore is in scope for, by table, and
    /// returns how many belong to another env. Holds only the keys the tombstone file names.
    /// </summary>
    private async Task<long> LoadTombstonesAsync(
        string backupId, IReadOnlyList<string> files, BackupManifest? manifest, bool canVerify, byte[]? contentKey,
        Dictionary<string, Dictionary<(string PK, string RK), DateTimeOffset?>> tombstones, CancellationToken ct)
    {
        var fileName = files.FirstOrDefault(f => f == "_tombstones.jsonl.gz")
            ?? files.FirstOrDefault(f => f == "_tombstones.jsonl");
        if (fileName is null) return 0; // full backups (and empty incrementals) carry no tombstone file

        try
        {
            return await ReadTombstonesAsync(
                backupId, fileName, manifest, canVerify, contentKey, tombstones, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Refused(fileName, ex);
        }
    }

    private async Task<long> ReadTombstonesAsync(
        string backupId, string fileName, BackupManifest? manifest, bool canVerify, byte[]? contentKey,
        Dictionary<string, Dictionary<(string PK, string RK), DateTimeOffset?>> tombstones, CancellationToken ct)
    {
        // A tampered tombstone file deletes attacker-chosen rows (e.g. a revocation record), so verify
        // it like a data file when a hash is recorded.
        string? expectedHash = null;
        if (canVerify && !manifest!.FileHashes.TryGetValue(fileName, out expectedHash))
        {
            // Fatal, matching the data-file rule. A tombstone file absent from the manifest is
            // exactly as much evidence of tampering as an unlisted data file — and it is the more
            // dangerous of the two, because its content is a list of rows to DELETE. Warning and
            // proceeding meant an attacker who could write to the backup target could have a
            // restore remove records of their choosing.
            throw new InvalidOperationException(
                $"Backup integrity check failed: '{fileName}' has no hash recorded in the manifest. " +
                "Set RestoreOptions.VerifyIntegrity to false (the restore tool has no option for it) to restore "
                + "anyway, accepting unverified deletes.");
        }

        var staged = await VerifiedRead.StageAsync(source, backupId, fileName, expectedHash, ct);
        var (stream, actualHash) = staged
            ?? throw new InvalidOperationException("The backup no longer holds the file.");

        long skippedOtherEnv = 0;
        await using (stream)
        {
            // Decided by the header, and only for a file that matches its recorded hash, including when
            // VerifyIntegrity is off. Any other plaintext file falls through to Decrypt, which refuses it.
            // Without an authenticated manifest the hash says nothing about who wrote the file, since both
            // can be rewritten together, so it takes AllowUnencrypted as well.
            var encrypted = contentKey is not null;
            if (encrypted && manifest!.FileHashes.TryGetValue(fileName, out var recorded)
                && string.Equals(recorded, actualHash, StringComparison.OrdinalIgnoreCase)
                && !BackupEncryption.HasHeader(stream))
            {
                // RunAsync has already refused a manifest that does not verify under a supplied key.
                var authenticated = options.ManifestKey is { Length: > 0 };
                if (!authenticated && !options.AllowUnencrypted)
                    throw new InvalidOperationException(
                        "It is not encrypted in an encrypted backup, and the manifest is not authenticated, so "
                        + "nothing shows that the backup wrote it: whoever can write to the backup target could "
                        + "have added its deletes. Supply the ManifestKey (--manifest-key) the backup was signed "
                        + "with. If the backup predates tombstone encryption and cannot be authenticated, set "
                        + "AllowUnencrypted (--allow-unencrypted) to apply the file anyway.");

                encrypted = false;
                TombstoneRules.WriteWarning(options.OnWarning, TombstoneRules.PlaintextWarning(
                    backupId, fileName, authenticated));
            }

            await foreach (var (number, line) in ReadLinesAsync(stream, fileName, encrypted ? contentKey : null, ct))
            {
                var (tableName, pk, rk, deletedAt) = OnLine(number, () => ParseTombstone(line));

                // Same allowlist as the data path. A tombstone line names its own table, so without this the
                // delete half chose its destination from the archive exactly as the write half did.
                if (!KnownTables.Contains(tableName, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"Backup integrity check failed: a tombstone names table '{tableName}', which is not "
                        + "part of the backup set.");

                if (tableName.Equals("SigningKeys", StringComparison.OrdinalIgnoreCase) && !options.IncludeSigningKeys)
                    continue;

                if (options.Tables is not null && !options.Tables.Contains(tableName, StringComparer.OrdinalIgnoreCase))
                    continue;

                // Scope the DELETES, exactly as the data path scopes the writes. This is the same finding as
                // the one recorded at the data-apply guard above, on the more destructive half: the wipe was
                // scoped, the apply was scoped, and the tombstone pass was not.
                //
                // BackupTombstonesAsync filters the change log on Timestamp alone — BackupOptions has no env
                // filter — so on a shared sandbox table set the file holds every env's deletes, with the
                // `{env}|` prefix intact in the authoritative OrigPK column it writes as PartitionKey. An
                // operator restoring sandbox-1 therefore executed sandbox-2..N's deletes against live tables
                // that were never in scope, and the recreate guard sees only rows in the backup, so rows a
                // sibling env created AFTER the backup was taken went too. Deleting
                // a revocation record also resurrects a revoked token. None of it is recoverable from the
                // archive being restored, because those rows are not in it.
                if (options.CleanEnvPrefix is not null
                    && !pk.StartsWith(options.CleanEnvPrefix, StringComparison.Ordinal))
                {
                    skippedOtherEnv++;
                    continue;
                }

                if (!tombstones.TryGetValue(tableName, out var set))
                    tombstones[tableName] = set = new Dictionary<(string PK, string RK), DateTimeOffset?>();
                TombstoneRules.Add(set, (pk, rk), deletedAt);
            }
        }

        return skippedOtherEnv;
    }

    /// <summary>
    /// Deletes existing rows ahead of a Clean restore. When <paramref name="envPrefix"/> is supplied the
    /// wipe is confined to that env's PartitionKey range, so restoring one sandbox env does not destroy
    /// its siblings sharing the same physical table. Callers must not invoke this on a dry run.
    /// </summary>
    private static async Task CleanTableAsync(TableClient tableClient, string? envPrefix, CancellationToken ct)
    {
        // Range filter rather than startswith: Table Storage has no prefix operator, and a PK range is a
        // partition-ordered scan. The upper bound appends char.MaxValue so keys containing non-ASCII
        // characters are still inside the range (a '~' bound would silently skip them, leaving rows behind
        // that the restore then collides with).
        string? filter = null;
        if (!string.IsNullOrEmpty(envPrefix))
        {
            var lo = envPrefix;
            var hi = envPrefix + char.MaxValue;
            filter = $"PartitionKey ge '{Escape(lo)}' and PartitionKey lt '{Escape(hi)}'";
        }

        var query = tableClient.QueryAsync<TableEntity>(
            filter: filter,
            select: new[] { "PartitionKey", "RowKey" },
            cancellationToken: ct);

        await foreach (var entity in query)
        {
            try
            {
                await tableClient.DeleteEntityAsync(entity.PartitionKey, entity.RowKey, ETag.All, ct);
            }
            catch (RequestFailedException ex) when (ex.Status == 404) { }
        }
    }

    /// <summary>Escapes a single quote for an OData string literal (doubled, per OData).</summary>
    private static string Escape(string value) => value.Replace("'", "''");

    internal static TableEntity? DeserializeEntity(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("PartitionKey", out var pkProp) ||
            !root.TryGetProperty("RowKey", out var rkProp))
            return null;

        var entity = new TableEntity(pkProp.GetString(), rkProp.GetString());

        // Rows written with the "@v" format marker carry an explicit "{col}@odata.type" annotation for
        // every JSON-ambiguous column, so types restore EXACTLY: an unannotated string IS a string.
        // Legacy rows (no marker) fall back to shape-based inference — which is why the marker exists:
        // inference re-typed GUID/date-SHAPED string columns (the index tables' string UserId) as
        // Edm.Guid/Edm.DateTime, and the typed read after a restore then failed to bind (F24a).
        var typed = root.TryGetProperty("@v", out _);

        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is "PartitionKey" or "RowKey" or "Timestamp" or "ETag" or "odata.etag" or "@v")
                continue;
            if (prop.Name.EndsWith("@odata.type", StringComparison.Ordinal))
                continue;

            if (typed)
            {
                entity[prop.Name] = root.TryGetProperty($"{prop.Name}@odata.type", out var edm)
                    ? ConvertAnnotatedValue(prop.Value, edm.GetString())
                    : ConvertPlainValue(prop.Value);
            }
            else
            {
                entity[prop.Name] = ConvertJsonValue(prop.Value);
            }
        }

        return entity;
    }

    // Typed-format value with an explicit EDM annotation.
    private static object? ConvertAnnotatedValue(JsonElement element, string? edmType)
    {
        if (element.ValueKind is JsonValueKind.Null) return null;
        return edmType switch
        {
            "Edm.Guid" => Guid.Parse(element.GetString()!),
            "Edm.DateTime" => element.GetDateTimeOffset(),
            "Edm.Binary" => element.GetBytesFromBase64(),
            "Edm.Int64" => element.GetInt64(),
            "Edm.Double" => element.GetDouble(),
            _ => ConvertPlainValue(element),
        };
    }

    // Typed-format value WITHOUT an annotation: the JSON kind is authoritative (strings stay strings).
    private static object? ConvertPlainValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => NumberValue(element),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element.GetRawText(),
    };

    // Legacy (pre-"@v") rows: infer types from value shape — imperfect by construction, kept only so
    // old backup files remain restorable.
    internal static object? ConvertJsonValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => TryParseTypedString(element.GetString()!),
        JsonValueKind.Number => NumberValue(element),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element.GetRawText(),
    };

    /// <summary>Narrowest CLR type that holds the JSON number: Int32, then Int64, then Double.</summary>
    /// <remarks>
    /// Statements, deliberately, and not the conditional chain this replaced:
    /// <code>element.TryGetInt32(out var i32) ? i32 : element.TryGetInt64(out var i64) ? i64 : element.GetDouble()</code>
    /// A conditional expression takes the best common type of its branches, and the best common type of
    /// <c>int</c>, <c>long</c> and <c>double</c> is <c>double</c> — so the Int32 branch was widened before
    /// it was ever boxed, and EVERY integer column in EVERY restored row came back as <c>Edm.Double</c>.
    /// It compiled, it read correctly, and the restore reported zero errors; the damage only appeared the
    /// next time something read the row into a typed model, as an <c>InvalidCastException</c> from the
    /// Tables binder ("Unable to cast object of type 'System.Double' to type 'System.Int32'"). On Users
    /// that is <c>AccessFailedCount</c>, which means a restored user could not be loaded at all — so the
    /// restore looked like it had worked and had in fact locked every account it touched.
    ///
    /// Each <c>return</c> converts to <c>object</c> on its own, so no unification can happen here again.
    /// </remarks>
    private static object NumberValue(JsonElement element)
    {
        if (element.TryGetInt32(out var i32)) return i32;
        if (element.TryGetInt64(out var i64)) return i64;
        return element.GetDouble();
    }

    private static object TryParseTypedString(string value)
    {
        // Try DateTimeOffset for ISO 8601 strings (19-35 chars, starts with digit)
        if (value.Length is >= 19 and <= 35 && char.IsDigit(value[0]) &&
            DateTimeOffset.TryParse(value, out var dto))
            return dto;

        // Try Guid (36 chars with dashes)
        if (value.Length == 36 && Guid.TryParse(value, out var guid))
            return guid;

        return value;
    }

    internal static string? ExtractTableName(string fileName)
    {
        // "Users.jsonl" → "Users", "Users.jsonl.gz" → "Users"
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (name.EndsWith(".jsonl")) name = name[..^6];
        return string.IsNullOrEmpty(name) ? null : name;
    }
}

public sealed class RestoreResult
{
    public Dictionary<string, RestoreTableResult> Tables { get; set; } = new();
    public long TotalRestored => Tables.Values.Sum(t => t.Restored);
    public long TotalErrors => Tables.Values.Sum(t => t.Errors);
    /// <summary>
    /// The tables a Clean restore emptied (within <c>CleanEnvPrefix</c> when set), or on a dry run would have.
    /// Empty in the other modes.
    /// </summary>
    public List<string> CleanedTables { get; } = [];

    /// <summary>Deletes applied from the backup's <c>_tombstones</c> file (0 for full backups).</summary>
    public long TombstonesApplied { get; set; }

    /// <summary>
    /// True when the archive carried a <c>SigningKeys</c> file that was NOT applied, because
    /// <see cref="RestoreOptions.IncludeSigningKeys"/> was off.
    /// </summary>
    /// <remarks>
    /// Reported rather than silent: an operator restoring an archive that contains signing keys needs to know
    /// the keys were left out, since the alternative reading — "the restore was complete" — is wrong in a way
    /// that only shows up when tokens minted under the old key fail to validate.
    /// </remarks>
    public bool SkippedSigningKeys { get; set; }

    /// <summary>
    /// Deletes in the backup's <c>_tombstones</c> file that belong to another env and were NOT applied.
    /// </summary>
    /// <remarks>
    /// The counterpart of <see cref="RestoreTableResult.SkippedOtherEnv"/> for the delete pass. Non-zero is
    /// normal when restoring one env out of a shared table set — the tombstone file is not env-scoped, because
    /// the change-log scan that produces it filters on Timestamp alone — and reporting it is what tells an
    /// operator that siblings' deletes were declined rather than silently executed.
    /// </remarks>
    public long TombstonesSkippedOtherEnv { get; set; }
}

public sealed class RestoreTableResult
{
    public long Restored { get; set; }
    public long Errors { get; set; }

    /// <summary>
    /// Rows in the backup that belong to another env and were not applied, because
    /// <c>RestoreOptions.CleanEnvPrefix</c> scopes the restore as well as the wipe. Non-zero is normal
    /// when restoring one env out of a shared table set; it is the count that says so out loud.
    /// </summary>
    public long SkippedOtherEnv { get; set; }
}
