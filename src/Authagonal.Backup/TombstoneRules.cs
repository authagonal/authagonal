using System.Text.Json;

namespace Authagonal.Backup;

/// <summary>Rules for <c>_tombstones</c> files that restore and rollup both follow.</summary>
internal static class TombstoneRules
{
    /// <summary>The <c>DeletedAt</c> of a tombstone line, or null for a legacy one without it.</summary>
    public static DateTimeOffset? ReadDeletedAt(JsonElement tombstone)
        => tombstone.TryGetProperty("DeletedAt", out var property)
            && property.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(property.GetString(), out var parsed)
                ? parsed
                : null;

    /// <summary>
    /// Records a delete, keeping the LATEST per key. A null <paramref name="deletedAt"/> (legacy
    /// tombstone) means "unconditionally remove", so it wins over any timestamped delete.
    /// </summary>
    public static void Add(
        Dictionary<(string PK, string RK), DateTimeOffset?> tombstones,
        (string PK, string RK) key, DateTimeOffset? deletedAt)
    {
        if (!tombstones.TryGetValue(key, out var existing) ||
            existing is not null && (deletedAt is null || deletedAt > existing))
        {
            tombstones[key] = deletedAt;
        }
    }

    /// <summary>Whether a tombstone removes the backed-up row <paramref name="line"/>.</summary>
    /// <remarks>
    /// A delete applies only when it does not predate the row. A key deleted and then recreated has both a
    /// tombstone and a live capture — from the stores that record deletes only, within one backup — and an
    /// unconditional remove would drop the recreated row. Equal timestamps remove (a row can't be deleted
    /// before it was written). A tombstone without DeletedAt (legacy) or a row without a parseable
    /// Timestamp falls back to removing. Both timestamps are set by the storage service, on rows of two tables, and
    /// are taken to be comparable; that is an assumption, not something the service documents. In backups taken
    /// before DeletedAt came from the change-log row's Timestamp, it is the writing host's clock instead.
    /// </remarks>
    public static bool IsDeleted(
        (string PK, string RK) key, string line,
        Dictionary<(string PK, string RK), DateTimeOffset?>? tombstones)
    {
        if (tombstones is null || !tombstones.TryGetValue(key, out var deletedAt))
            return false;
        if (deletedAt is null)
            return true;

        using var doc = JsonDocument.Parse(line);
        var recreatedAfterDelete = ReadRowTimestamp(doc.RootElement) > deletedAt.Value;

        return !recreatedAfterDelete;
    }

    /// <summary>The row's <c>Timestamp</c>, or null when it has none that can be read.</summary>
    private static DateTimeOffset? ReadRowTimestamp(JsonElement row)
    {
        if (!row.TryGetProperty("Timestamp", out var property) || property.ValueKind != JsonValueKind.String)
            return null;

        try
        {
            return DateTimeOffset.TryParse(property.GetString(), out var parsed) ? parsed : null;
        }
        // A lone surrogate, which GetString cannot transcode. This runs while a restore is writing, so it must not throw.
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The warning for a tombstone file that is not encrypted inside a backup that is: backups written
    /// before tombstone files were encrypted look like this. The caller must already have matched the file
    /// against the hash in its manifest, and either authenticated that manifest or been told to accept the
    /// file without. No data file gets this allowance.
    /// </summary>
    public static string PlaintextWarning(string backupId, string fileName, bool manifestAuthenticated)
        => $"'{fileName}' in encrypted backup '{backupId}' is not encrypted. "
           + (manifestAuthenticated
               ? "It matches the hash in the authenticated manifest and is being applied, as for a backup "
                 + "written before tombstone files were encrypted."
               : "It is being applied because AllowUnencrypted is set. The manifest is not authenticated, so "
                 + "the matching hash does not show that the backup wrote the file.");

    public static void WriteWarning(Action<string>? sink, string message)
    {
        if (sink is not null) sink(message);
        else Console.Error.WriteLine($"WARNING: {message}");
    }
}
