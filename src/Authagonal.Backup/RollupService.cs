using System.Text.Json;

namespace Authagonal.Backup;

/// <summary>
/// Rolls up a full backup + incrementals into a new full backup, then cleans up the old ones.
/// </summary>
public sealed class RollupService(IBackupSource source, IBackupTarget target)
{
    /// <inheritdoc cref="MergeService.OnWarning"/>
    public Action<string>? OnWarning { get; set; }

    /// <inheritdoc cref="MergeService.AllowUncheckedChain"/>
    public bool AllowUncheckedChain { get; set; }

    /// <inheritdoc cref="MergeService.AllowUnencrypted"/>
    public bool AllowUnencrypted { get; set; }

    /// <summary>
    /// Where <see cref="RollupAndCleanAsync"/> reads the new backup back before it deletes anything; the
    /// source when null. Set it when the target is a different store from the source.
    /// </summary>
    public IBackupSource? VerifySource { get; set; }

    /// <summary>
    /// Merges the full backup and all incrementals into a new full backup.
    /// Returns the new manifest. Caller is responsible for cleanup of old backups.
    /// <paramref name="newBackupId"/> names the result (null = timestamp id); see
    /// <see cref="MergeService.MergeToTargetAsync"/> for why retained snapshots must set it.
    /// </summary>
    /// <param name="encryptionKey">
    /// The key-encryption key the inputs were written with; the rollup is written with it too.
    /// Required when any input is encrypted — a retention job that quietly produced a plaintext
    /// snapshot from encrypted inputs would be performing the downgrade itself, on the copy that
    /// outlives everything it was rolled up from.
    /// </param>
    /// <param name="manifestKey">
    /// The manifest HMAC key. Supplying it authenticates every input before it is read and signs the merged
    /// manifest — required for a snapshot that is meant to stay restorable, because the rollup output was
    /// previously the one copy carrying no MAC while <see cref="RollupAndCleanAsync"/> deleted the signed
    /// originals. See <see cref="MergeService.MergeToTargetAsync"/>.
    /// </param>
    public async Task<BackupManifest> RollupAsync(
        string fullBackupId,
        IReadOnlyList<string> incrementalBackupIds,
        bool gzip = true,
        CancellationToken ct = default,
        string? newBackupId = null,
        byte[]? encryptionKey = null,
        byte[]? manifestKey = null)
    {
        // The derived id is the time to the second, which a backup just taken may already have. The merge
        // refuses an input's id, so wait for the next one.
        if (newBackupId is null)
        {
            var inputs = incrementalBackupIds.Prepend(fullBackupId).ToList();
            while (inputs.Contains(DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss"), StringComparer.OrdinalIgnoreCase))
                await Task.Delay(100, ct);
        }

        var mergeService = new MergeService(source)
        {
            OnWarning = OnWarning,
            AllowUncheckedChain = AllowUncheckedChain,
            AllowUnencrypted = AllowUnencrypted,
        };
        return await mergeService.MergeToTargetAsync(
            fullBackupId, incrementalBackupIds, target, gzip, ct, newBackupId, encryptionKey, manifestKey);
    }

    /// <summary>
    /// Performs rollup and then deletes the old full + incremental backups.
    /// </summary>
    /// <remarks>
    /// Nothing is deleted until the new backup has been read back and matched against its manifest, through
    /// <see cref="VerifySource"/> when set.
    /// <para>
    /// This deletes the signed originals, so it is the call that makes <paramref name="manifestKey"/> matter
    /// most: without one, the surviving copy is unauthenticated and the only route back to it is
    /// <c>AllowUnauthenticatedManifest</c>.
    /// </para>
    /// </remarks>
    public async Task<BackupManifest> RollupAndCleanAsync(
        string fullBackupId,
        IReadOnlyList<string> incrementalBackupIds,
        bool gzip = true,
        CancellationToken ct = default,
        string? newBackupId = null,
        byte[]? encryptionKey = null,
        byte[]? manifestKey = null)
    {
        var newManifest = await RollupAsync(
            fullBackupId, incrementalBackupIds, gzip, ct, newBackupId, encryptionKey, manifestKey);

        await VerifyWrittenAsync(newManifest, manifestKey, ct);

        // Clean up old backups
        await source.DeleteBackupAsync(fullBackupId, ct);
        foreach (var incrId in incrementalBackupIds)
        {
            await source.DeleteBackupAsync(incrId, ct);
        }

        return newManifest;
    }

    /// <summary>Reads a backup just written and checks it is all there, as written.</summary>
    private async Task VerifyWrittenAsync(BackupManifest written, byte[]? manifestKey, CancellationToken ct)
    {
        var stored = VerifySource ?? source;
        var backupId = written.BackupId;
        InvalidOperationException Failed(string reason) => new(
            $"Backup '{backupId}' was written but failed verification: {reason} "
            + "The backups it was made from have not been deleted.");

        var manifest = await stored.ReadManifestAsync(backupId, ct)
            ?? throw Failed("its manifest cannot be read back. If the target is another store, set VerifySource.");
        if (manifestKey is { Length: > 0 } && !ManifestAuthentication.Verify(manifest, manifestKey))
            throw Failed("its manifest does not authenticate.");
        if (Serialize(manifest) != Serialize(written))
            throw Failed("the manifest read back is not the one written.");

        // A restore refuses a data or tombstone file the manifest does not list.
        var unlisted = (await stored.ListFilesAsync(backupId, ct)).FirstOrDefault(f =>
            (!f.StartsWith('_') || f.StartsWith("_tombstones", StringComparison.Ordinal))
            && !manifest.FileHashes.ContainsKey(f));
        if (unlisted is not null)
            throw Failed($"it holds '{unlisted}', which its manifest does not list.");

        foreach (var (fileName, hash) in manifest.FileHashes)
        {
            try
            {
                await using var content = await VerifiedRead.OpenAsync(stored, backupId, fileName, hash, ct)
                    ?? throw new InvalidOperationException($"'{fileName}' is missing.");
            }
            catch (InvalidOperationException ex)
            {
                throw Failed(ex.Message);
            }
        }

        static string Serialize(BackupManifest m)
            => JsonSerializer.Serialize(m, BackupJsonContext.Default.BackupManifest);
    }
}
