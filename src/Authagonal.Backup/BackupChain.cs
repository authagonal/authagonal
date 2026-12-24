using System.Security.Cryptography;
using System.Text;

namespace Authagonal.Backup;

/// <summary>
/// Checks that the inputs of a merge are a full backup followed by its incrementals, oldest first and with
/// nothing missing between them, going by their manifests.
/// </summary>
/// <remarks>
/// <c>ParentBackupId</c> is not compared: a rollup does not move the chain root, so the incrementals taken
/// after one go on naming the full it folded in, and an incremental started while a full is running names the
/// one before. Inputs that record different table prefixes are of different chains; where some record none,
/// differing chain roots are only warned about. Inputs that record different <c>Source</c>s were read from
/// different places. The times are what tie a chain together. An incremental records in <c>Watermark</c> how
/// far back its changes reach, which is the <c>BackupTimestamp</c> of the run before it, or earlier for a
/// backstop. A missing LAST incremental leaves nothing behind to detect. A full holds only the tables it was
/// asked to read (<c>RequestedTables</c>), so an incremental asked for another does not follow it. Nor does one
/// asked for fewer: it can stand where a missing incremental of the full's would. Its watermark need not be its
/// own, so leaving it out of the list can lose changes.
/// </remarks>
internal static class BackupChain
{
    // For an incremental with fewer tables than the backups before it. Whether another chain holds its changes is
    // not in the manifests.
    private const string Fewer =
        "Take a new full backup. Leave it out of the list only if it belongs to a chain with a full backup of its "
        + "own: otherwise the changes it holds would be lost.";

    /// <summary>
    /// The time the data of a full backup runs to. A full that was taken holds what was there at its
    /// <c>BackupTimestamp</c>. A merged or rolled-up one was written later than its data, and records in
    /// <c>Watermark</c> where the data ends.
    /// </summary>
    public static DateTimeOffset DataTime(BackupManifest full) => full.Watermark ?? full.BackupTimestamp;

    /// <summary>The <see cref="BackupManifest.Source"/> of data read under a prefix through an endpoint.</summary>
    /// <remarks>
    /// The scheme, a default port, letter case, a trailing slash and the query (where a SAS token travels) make
    /// no difference. Table names are case-insensitive, so the prefix is too.
    /// </remarks>
    public static string SourceOf(Uri endpoint, string tablePrefix)
    {
        var port = endpoint.IsDefaultPort ? "" : $":{endpoint.Port}";
        var account = $"{endpoint.Host}{port}{endpoint.AbsolutePath.TrimEnd('/')}";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{account}\0{tablePrefix}".ToLowerInvariant()));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <param name="inputs">The full backup first, then the incrementals, each with the id it was read under.</param>
    /// <param name="checkOrder">False skips every check but the ones on the ids.</param>
    public static void Validate(IReadOnlyList<(string Id, BackupManifest Manifest)> inputs, bool checkOrder)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, manifest) in inputs)
        {
            if (!string.Equals(manifest.BackupId, id, StringComparison.Ordinal))
                throw Refused(id, $"its manifest names backup '{manifest.BackupId}', so it is a copy or a renamed archive.");

            if (!seen.Add(id))
                throw Refused(id, "it is listed more than once.");
        }

        if (!checkOrder) return;

        var (fullId, full) = inputs[0];
        if (!HasMode(full, "full"))
            throw Unordered(fullId, $"it is listed first and is not a full backup (mode '{full.Mode}').");

        // Before the times, so that a backup of other tables is refused as that.
        var recorded = inputs.Where(i => i.Manifest.TablePrefix is not null).ToList();
        foreach (var (id, manifest) in recorded.Skip(1))
        {
            var (firstId, first) = recorded[0];
            // Ignoring case, as Azure table names do.
            if (string.Equals(manifest.TablePrefix, first.TablePrefix, StringComparison.OrdinalIgnoreCase)) continue;

            var differ = $"it was taken from the tables with prefix '{manifest.TablePrefix}', and '{firstId}' from "
                + $"those with prefix '{first.TablePrefix}'";
            if (full.TablePrefix is not null)
                throw Refused(id, $"{differ}, so it belongs to another chain. Leave it out of the list.");
            throw Refused(id,
                $"{differ}, so they belong to different chains. Full backup '{fullId}' does not record its own, so "
                + "leave out the one that was not taken from the same tables as the full backup.");
        }

        // After the prefixes, so that a backup of other tables is refused as that. One written before the source
        // was recorded is not compared.
        var sourced = inputs.Where(i => i.Manifest.Source is not null).ToList();
        foreach (var (id, manifest) in sourced.Skip(1))
        {
            var (firstId, first) = sourced[0];
            if (string.Equals(manifest.Source, first.Source, StringComparison.Ordinal)) continue;

            var differ = $"it and '{firstId}' were read from different storage accounts or addresses";
            const string moved =
                "If this deployment has moved, or is now reached by another address, take a new full backup.";
            if (full.Source is not null)
                throw Unordered(id, $"{differ}. If it belongs to another deployment, leave it out of the list. {moved}");
            throw Unordered(id,
                $"{differ}. Full backup '{fullId}' does not record its own, so leave out the one that was not read "
                + $"from the same place as the full backup. {moved}");
        }

        // A merge groups rows and deletes by the exact table name, so one table spelled two ways comes out as two.
        // Every earlier spelling of a name, since one input can list two.
        var spelled = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, manifest) in inputs)
        {
            var tables = manifest.Tables.Keys.Order(StringComparer.Ordinal).ToList();
            foreach (var table in tables)
            {
                if (!spelled.TryGetValue(table, out var earlier)) continue;

                var other = earlier.Keys.FirstOrDefault(k => !string.Equals(k, table, StringComparison.Ordinal));
                if (other is not null)
                    throw Refused(id,
                        $"it lists table '{table}', which '{earlier[other]}' before it in the list has as "
                        + $"'{other}'. A merge would treat them as two tables, so a delete recorded under one "
                        + "spelling may not reach rows held under the other. Take a new full backup, and keep the "
                        + "spelling in --tables the same on every run.");
            }

            // After the input's own are compared, so that only an earlier input is.
            foreach (var table in tables)
            {
                if (!spelled.TryGetValue(table, out var spellings))
                    spelled[table] = spellings = new(StringComparer.Ordinal);
                spellings.TryAdd(table, id);
            }
        }

        var read = new HashSet<string>(full.Tables.Keys, StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < inputs.Count; i++)
        {
            var (id, manifest) = inputs[i];
            if (!HasMode(manifest, "incremental"))
                throw Unordered(id, $"it follows the full backup and is not an incremental (mode '{manifest.Mode}').");

            // How far back its changes reach is what shows that nothing is missing before it.
            if (manifest.Watermark is null)
                throw Unordered(id,
                    "it records no Watermark, so how far back its changes reach is not known, and whether an "
                    + "incremental is missing before it cannot be checked.");

            // One that reads fewer tables is later than the watermark of the next wider one, which would hide a
            // wider one missing between them.
            var missing = read.Where(t => !manifest.Tables.Keys.Contains(t, StringComparer.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .ToList();
            if (missing.Count > 0)
                throw Refused(id,
                    $"it does not include {string.Join(", ", missing)}, which the backups before it in the chain "
                    + $"read. {WhyMissing(manifest, missing)}");
            // A change-log run lists a table that does not exist, at zero rows, and a scan leaves it out.
            read.UnionWith(manifest.Tables.Where(t => t.Value.EntityCount > 0).Select(t => t.Key));

            var (previousId, previous) = inputs[i - 1];
            var covered = i == 1 ? DataTime(previous) : previous.BackupTimestamp;

            if (i == 1 && manifest.BackupTimestamp < covered)
            {
                var early = $"it was taken at {manifest.BackupTimestamp:O}, before the data full backup '{fullId}' "
                    + $"holds ({covered:O}).";

                // A full that was taken records its prefix and no Watermark, a rollup a Watermark.
                if (full.Watermark is null && full.TablePrefix is not null)
                    throw Refused(id,
                        $"{early} That full backup and the incrementals after it hold everything this one does, so "
                        + "leave it out of the list.");

                // A rollup's Watermark can run past data it never read, when it or a rollup before it was unchecked
                // or made by an earlier version, so nothing is said about leaving this one out.
                if (full.Watermark is not null) throw Unordered(id, early);

                // It may be an earlier rollup, and leaving the incremental out would then drop its changes.
                throw Refused(id,
                    $"{early} If '{fullId}' is a backup that was taken, it and the incrementals after it hold "
                    + "everything this one does: leave this one out of the list. If it is a rollup made by an earlier "
                    + "version, that did not record how far its data runs and is taken to run to the time of the "
                    + "rollup, so this one may hold changes the rollup does not: check by hand and set "
                    + "AllowUncheckedChain.");
            }

            if (i > 1 && manifest.BackupTimestamp <= covered)
                throw Unordered(id,
                    $"it was taken at {manifest.BackupTimestamp:O}, not after '{previousId}' ({covered:O}) which is "
                    + "listed before it. Incrementals are listed oldest first.");

            // A full backup taken in between moves the watermark too, and merging from it loses nothing.
            if (manifest.Watermark > covered)
                throw Refused(id,
                    $"it holds changes since {manifest.Watermark:O} only, and '{previousId}' before it runs to "
                    + $"{covered:O}. Either an incremental between them is missing from the list, or a full backup "
                    + "was taken in between. Add the missing incremental; or, if a full backup was taken at "
                    + $"{manifest.Watermark:O}, merge from it: give it as the full backup, followed by this "
                    + "incremental and the later ones. If what is missing is gone, take a new full backup. "
                    + "AllowUncheckedChain merges the list as it is, without the changes made in between.");

            // Last, so that an input that does not belong in the list at all is refused as that. An incremental
            // that does not record what it was asked for was at least asked for what it lists.
            if (full.RequestedTables is { } asked
                && NotAskedFor(asked, manifest.RequestedTables ?? (IEnumerable<string>)manifest.Tables.Keys)
                    is { Count: > 0 } more)
                throw Refused(id,
                    $"it was asked to read {string.Join(", ", more)}, which full backup '{fullId}' was not, so rows "
                    + "of those tables that were there before this incremental's changes begin would be left out. "
                    + "Take a new full backup.");

            // The other way round too: the run of a narrower set reads from its own watermark, so it can hide a
            // missing incremental where the full found nothing of a table. Only where both record the list, since
            // the tables an incremental lists leave out any that did not exist.
            if (full.RequestedTables is { } wanted && manifest.RequestedTables is { } given
                && NotAskedFor(given, wanted) is { Count: > 0 } less)
                throw Refused(id,
                    $"it was not asked to read {string.Join(", ", less)}, which full backup '{fullId}' was, so it can "
                    + $"hide an incremental missing from this chain. {Fewer}");
        }
    }

    /// <summary>The tables of <paramref name="now"/> that are not among <paramref name="asked"/>.</summary>
    public static List<string> NotAskedFor(IEnumerable<string> asked, IEnumerable<string> now)
        => now.Except(asked, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();

    private static string WhyMissing(BackupManifest incremental, List<string> missing)
    {
        const string deleted = "A run leaves out a table that does not exist, so take a new full backup.";

        if (incremental.RequestedTables is not { } asked)
            return "Either it was taken with a narrower set of tables, or a table has been deleted from storage "
                + $"since, as a run leaves out a table that does not exist. {Fewer}";

        var notAsked = NotAskedFor(asked, missing);
        if (notAsked.Count == missing.Count) return $"It was taken with a narrower set of tables. {Fewer}";
        if (notAsked.Count == 0)
            return $"It was asked to read them and found no such table, so they have been deleted from storage "
                + $"since. {deleted}";
        return $"It was not asked to read {string.Join(", ", notAsked)}, and found no table for the others it was "
            + "asked for, which have been deleted from storage since. Take a new full backup.";
    }

    /// <summary>
    /// The warning for a chain whose inputs do not all record what they were asked to read; null when there is
    /// nothing to say.
    /// </summary>
    public static string? UncheckedTablesWarning(IReadOnlyList<(string Id, BackupManifest Manifest)> inputs)
    {
        if (inputs.Count < 2) return null;

        var without = inputs.Where(i => i.Manifest.RequestedTables is null).Select(i => $"'{i.Id}'").ToList();
        if (without.Count == 0) return null;

        var warning = $"These backups do not all record which tables they were asked to read ({string.Join(", ", without)}; "
            + "an earlier version did not record it), so whether an incremental read a table that the full backup "
            + "was not asked for cannot be fully checked. Rows of such a table that no incremental holds would be "
            + "left out.";

        var (fullId, full) = inputs[0];
        if (full.RequestedTables is not null) return warning;

        var unlisted = NotAskedFor(full.Tables.Keys,
            inputs.Skip(1).SelectMany(i => i.Manifest.RequestedTables ?? (IEnumerable<string>)i.Manifest.Tables.Keys));
        if (unlisted.Count == 0) return warning;

        return $"{warning} Full backup '{fullId}' does not list {string.Join(", ", unlisted)}, which a later backup "
            + "was asked for: whether those tables were created after it or it was not asked to read them cannot "
            + "be told. If it was not asked, take a new full backup.";
    }

    /// <summary>
    /// The warning for inputs that name more than one chain root and do not all record their table prefix, so
    /// that nothing settles whether they are one chain; null when there is nothing to say.
    /// </summary>
    public static string? UncheckedOriginWarning(IReadOnlyList<(string Id, BackupManifest Manifest)> inputs)
    {
        if (inputs.All(i => i.Manifest.TablePrefix is not null)) return null;

        var (fullId, full) = inputs[0];
        var roots = inputs.Skip(1)
            .Select(i => i.Manifest.ParentBackupId)
            // A full that was taken is the root of its own chain. A rollup records a Watermark, though one made
            // by an earlier version does not.
            .Prepend(full.Watermark is null ? fullId : null)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (roots.Count < 2) return null;

        return "These backups do not share one chain root "
            + $"({string.Join(", ", roots.Select(r => $"'{r}'"))}), and they do not all record which tables they "
            + "came from, so whether they are one chain cannot be checked. This is expected when the full backup "
            + "is a rollup made by an earlier version, or an incremental was started while a full was running.";
    }

    private static bool HasMode(BackupManifest manifest, string mode)
        => string.Equals(manifest.Mode, mode, StringComparison.OrdinalIgnoreCase);

    private static InvalidOperationException Refused(string id, string reason)
        => new($"Refusing to merge backup '{id}': {reason} Nothing was written.");

    private static InvalidOperationException Unordered(string id, string reason)
        => Refused(id, $"{reason} To merge a chain you have checked by hand, set AllowUncheckedChain.");
}
