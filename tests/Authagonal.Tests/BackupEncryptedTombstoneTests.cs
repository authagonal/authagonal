using System.Security.Cryptography;
using System.Text;
using Authagonal.Backup;
using Authagonal.Core.Services;
using Authagonal.AzureProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The <c>_tombstones</c> file of an encrypted incremental is encrypted like its data files. A plaintext one,
/// from a backup written before that, still restores and rolls up under an authenticated manifest.
/// </summary>
[Collection("Azurite")]
public class BackupEncryptedTombstoneTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    /// <summary>The user the chain deletes. Long enough that encrypted bytes do not spell it by chance.</summary>
    private const string DeletedUserId = "deleted-user-9c41f7d2a6b84e0f";

    private TableClient Table(string name)
    {
        var c = _svc.GetTableClient(name);
        c.CreateIfNotExists();
        return c;
    }

    private sealed record Chain(string Dir, string Prefix, string FullId, string IncrId, byte[] Kek, byte[] ManifestKey)
        : IDisposable
    {
        public string TombstonePath
            => Directory.GetFiles(Path.Combine(Dir, IncrId), "_tombstones.jsonl*").Single();

        public void Dispose()
        {
            if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
        }
    }

    private async Task<Chain> BuildChainAsync(bool gzip = false, bool userAddedAfterDelete = false)
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var manifestKey = RandomNumberGenerator.GetBytes(32);
        var prefix = $"et{Guid.NewGuid():N}";
        var log = Table($"{prefix}Tombstones");
        var store = new TableUserStore(
            Table($"{prefix}Users"), Table($"{prefix}UserEmails"), Table($"{prefix}UserLogins"),
            Table($"{prefix}UserExternalIds"), Table($"{prefix}UserFirstNames"), Table($"{prefix}UserLastNames"),
            EnvPartitioner.Live, tombstoneWriter: new TableChangeWriter(log));

        await store.CreateAsync(new Core.Models.AuthUser { Id = "u1", Email = "a@x.test", NormalizedEmail = "A@X.TEST" });
        await store.CreateAsync(new Core.Models.AuthUser { Id = DeletedUserId, Email = "b@x.test", NormalizedEmail = "B@X.TEST" });

        var dir = Path.Combine(Path.GetTempPath(), $"et{Guid.NewGuid():N}");
        var target = new FileSystemBackupTarget(dir);
        var full = await new BackupService(_svc, target,
            new BackupOptions { TablePrefix = prefix, Gzip = gzip, EncryptionKey = kek, ManifestKey = manifestKey })
            .RunAsync();

        await store.DeleteAsync(DeletedUserId);
        if (userAddedAfterDelete)
            await store.CreateAsync(new Core.Models.AuthUser { Id = "u3", Email = "c@x.test", NormalizedEmail = "C@X.TEST" });
        var incr = await new BackupService(_svc, target,
            new BackupOptions { TablePrefix = prefix, Incremental = true, Gzip = gzip, EncryptionKey = kek,
                ManifestKey = manifestKey, WatermarkSkewMargin = TimeSpan.Zero }).RunAsync();
        return new Chain(dir, prefix, full.BackupId, incr.BackupId, kek, manifestKey);
    }

    /// <summary>
    /// Rewrites the incremental as it was written before tombstone files were encrypted: the same bytes
    /// without the encryption layer, with the manifest hashing and signing what is on disk.
    /// </summary>
    private static async Task MakeTombstoneFilePlaintextAsync(Chain chain, bool recordHash = true)
    {
        var manifest = (await new FileSystemBackupSource(chain.Dir).ReadManifestAsync(chain.IncrId))!;
        var path = chain.TombstonePath;
        var name = Path.GetFileName(path);

        var contentKey = BackupEncryption.UnwrapKey(manifest.WrappedContentKey!, chain.Kek);
        var plain = new MemoryStream();
        using (var decrypting = BackupEncryption.Decrypt(
                   new MemoryStream(await File.ReadAllBytesAsync(path)), contentKey, name))
            decrypting.CopyTo(plain);
        await File.WriteAllBytesAsync(path, plain.ToArray());

        if (recordHash) manifest.FileHashes[name] = Convert.ToHexStringLower(SHA256.HashData(plain.ToArray()));
        else manifest.FileHashes.Remove(name);
        ManifestAuthentication.Sign(manifest, chain.ManifestKey);
        await new FileSystemBackupTarget(chain.Dir).WriteManifestAsync(chain.IncrId, manifest);
    }

    private RestoreService Restore(Chain chain, string restorePrefix, List<string>? warnings = null,
        bool verifyIntegrity = true, bool manifestKey = true, bool allowUnencrypted = false)
        => new(_svc, new FileSystemBackupSource(chain.Dir), new RestoreOptions
        {
            TablePrefix = restorePrefix,
            EncryptionKey = chain.Kek,
            ManifestKey = manifestKey ? chain.ManifestKey : null,
            AllowUnauthenticatedManifest = !manifestKey,
            AllowUnencrypted = allowUnencrypted,
            VerifyIntegrity = verifyIntegrity,
            OnWarning = warnings is null ? null : warnings.Add,
        });

    private async Task AssertOnlyU1Async(string restorePrefix)
    {
        var users = Table($"{restorePrefix}Users");
        Assert.NotNull((await users.GetEntityIfExistsAsync<TableEntity>("u1", "profile")).Value);
        Assert.False((await users.GetEntityIfExistsAsync<TableEntity>(DeletedUserId, "profile")).HasValue);
    }

    private static string NewRestorePrefix() => $"etr{Guid.NewGuid():N}";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tombstone_file_is_encrypted_like_the_data_files(bool gzip)
    {
        using var chain = await BuildChainAsync(gzip);

        var bytes = await File.ReadAllBytesAsync(chain.TombstonePath);

        Assert.Equal("AGBK1", Encoding.ASCII.GetString(bytes, 0, 5));
        Assert.DoesNotContain(DeletedUserId, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypted_chain_with_a_delete_restores_and_applies_the_tombstone(bool gzip)
    {
        using var chain = await BuildChainAsync(gzip);
        var restorePrefix = NewRestorePrefix();
        var warnings = new List<string>();
        var restore = Restore(chain, restorePrefix, warnings);

        await restore.RunAsync(chain.FullId);
        var incrResult = await restore.RunAsync(chain.IncrId);

        Assert.True(incrResult.TombstonesApplied > 0);
        await AssertOnlyU1Async(restorePrefix);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypted_chain_with_a_delete_rolls_up(bool gzip)
    {
        using var chain = await BuildChainAsync(gzip);

        var merged = await new MergeService(new FileSystemBackupSource(chain.Dir)).MergeToTargetAsync(
            chain.FullId, [chain.IncrId], new FileSystemBackupTarget(chain.Dir), gzip: gzip,
            newBackupId: "rolled", encryptionKey: chain.Kek, manifestKey: chain.ManifestKey);

        var restorePrefix = NewRestorePrefix();
        await Restore(chain, restorePrefix).RunAsync(merged.BackupId);
        await AssertOnlyU1Async(restorePrefix);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plaintext_tombstone_file_from_an_older_backup_restores_and_rolls_up_with_a_warning(bool gzip)
    {
        using var chain = await BuildChainAsync(gzip);
        await MakeTombstoneFilePlaintextAsync(chain);

        var restorePrefix = NewRestorePrefix();
        var restoreWarnings = new List<string>();
        var restore = Restore(chain, restorePrefix, restoreWarnings);
        await restore.RunAsync(chain.FullId);
        await restore.RunAsync(chain.IncrId);

        await AssertOnlyU1Async(restorePrefix);
        var warning = Assert.Single(restoreWarnings);
        Assert.Contains("is not encrypted", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("not authenticated", warning, StringComparison.Ordinal);

        var rollupWarnings = new List<string>();
        var merged = await new RollupService(
                new FileSystemBackupSource(chain.Dir), new FileSystemBackupTarget(chain.Dir))
            { OnWarning = rollupWarnings.Add }
            .RollupAsync(chain.FullId, [chain.IncrId], gzip, newBackupId: "rolled",
                encryptionKey: chain.Kek, manifestKey: chain.ManifestKey);

        Assert.Contains("is not encrypted", Assert.Single(rollupWarnings), StringComparison.Ordinal);
        var rolledPrefix = NewRestorePrefix();
        await Restore(chain, rolledPrefix).RunAsync(merged.BackupId);
        await AssertOnlyU1Async(rolledPrefix);
    }

    [Fact]
    public async Task Plaintext_tombstone_file_that_does_not_match_its_hash_is_refused()
    {
        using var chain = await BuildChainAsync();
        await MakeTombstoneFilePlaintextAsync(chain);
        await File.AppendAllTextAsync(chain.TombstonePath,
            "{\"Table\":\"Users\",\"PartitionKey\":\"u1\",\"RowKey\":\"profile\"}\n");

        var restore = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Restore(chain, NewRestorePrefix()).RunAsync(chain.IncrId));
        Assert.Contains("hash does not match", restore.Message, StringComparison.Ordinal);

        var rollup = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new MergeService(new FileSystemBackupSource(chain.Dir)).MergeToTargetAsync(
                chain.FullId, [chain.IncrId], new FileSystemBackupTarget(chain.Dir), gzip: false,
                newBackupId: "rolled", encryptionKey: chain.Kek, manifestKey: chain.ManifestKey));
        Assert.Contains("hash does not match", rollup.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plaintext_tombstone_file_with_no_recorded_hash_is_refused(bool verifyIntegrity)
    {
        using var chain = await BuildChainAsync();
        await MakeTombstoneFilePlaintextAsync(chain, recordHash: false);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Restore(chain, NewRestorePrefix(), verifyIntegrity: verifyIntegrity).RunAsync(chain.IncrId));
    }

    [Fact]
    public async Task Plaintext_data_file_in_an_encrypted_backup_is_refused()
    {
        using var chain = await BuildChainAsync();
        var manifest = (await new FileSystemBackupSource(chain.Dir).ReadManifestAsync(chain.FullId))!;
        var plain = Encoding.UTF8.GetBytes(
            "{\"@v\":2,\"PartitionKey\":\"planted\",\"RowKey\":\"profile\",\"Email\":\"x@x.test\"}\n");
        await File.WriteAllBytesAsync(Path.Combine(chain.Dir, chain.FullId, "Users.jsonl"), plain);
        manifest.FileHashes["Users.jsonl"] = Convert.ToHexStringLower(SHA256.HashData(plain));
        ManifestAuthentication.Sign(manifest, chain.ManifestKey);
        await new FileSystemBackupTarget(chain.Dir).WriteManifestAsync(chain.FullId, manifest);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Restore(chain, NewRestorePrefix()).RunAsync(chain.FullId));

        Assert.Contains("not in the expected encrypted format", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_manifest_key_a_plaintext_tombstone_file_is_refused_before_anything_changes(
        bool verifyIntegrity)
    {
        using var chain = await BuildChainAsync();
        await MakeTombstoneFilePlaintextAsync(chain);
        var restorePrefix = NewRestorePrefix();
        await Restore(chain, restorePrefix).RunAsync(chain.FullId);
        var users = Table($"{restorePrefix}Users");
        await users.UpsertEntityAsync(new TableEntity("u1", "profile") { ["Email"] = "since@x.test" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Restore(chain, restorePrefix, verifyIntegrity: verifyIntegrity, manifestKey: false)
                .RunAsync(chain.IncrId));

        Assert.StartsWith("Restore refused before anything was changed: '_tombstones.jsonl'", ex.Message);
        Assert.Contains("not authenticated", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ManifestKey (--manifest-key)", ex.Message, StringComparison.Ordinal);
        Assert.Contains("AllowUnencrypted (--allow-unencrypted)", ex.Message, StringComparison.Ordinal);
        Assert.Equal("since@x.test",
            (await users.GetEntityAsync<TableEntity>("u1", "profile")).Value.GetString("Email"));
        Assert.True((await users.GetEntityIfExistsAsync<TableEntity>(DeletedUserId, "profile")).HasValue);
    }

    [Fact]
    public async Task The_refusal_of_an_unhashed_tombstone_file_names_the_option_that_accepts_it()
    {
        // The new user gives the incremental a data file, so its manifest still records a hash.
        using var chain = await BuildChainAsync(userAddedAfterDelete: true);
        var source = new FileSystemBackupSource(chain.Dir);
        var manifest = (await source.ReadManifestAsync(chain.IncrId))!;
        Assert.True(manifest.FileHashes.Remove(Path.GetFileName(chain.TombstonePath)));
        ManifestAuthentication.Sign(manifest, chain.ManifestKey);
        await new FileSystemBackupTarget(chain.Dir).WriteManifestAsync(chain.IncrId, manifest);
        var restorePrefix = NewRestorePrefix();
        await Restore(chain, restorePrefix).RunAsync(chain.FullId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Restore(chain, restorePrefix).RunAsync(chain.IncrId));

        Assert.Contains("RestoreOptions.VerifyIntegrity", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SkipIntegrityCheck", ex.Message, StringComparison.Ordinal);
        await Restore(chain, restorePrefix, verifyIntegrity: false).RunAsync(chain.IncrId);
        await AssertOnlyU1Async(restorePrefix);
    }

    [Fact]
    public async Task Without_a_manifest_key_AllowUnencrypted_applies_a_plaintext_tombstone_file_with_a_warning()
    {
        using var chain = await BuildChainAsync();
        await MakeTombstoneFilePlaintextAsync(chain);
        var restorePrefix = NewRestorePrefix();
        var warnings = new List<string>();
        var restore = Restore(chain, restorePrefix, warnings, manifestKey: false, allowUnencrypted: true);

        await restore.RunAsync(chain.FullId);
        await restore.RunAsync(chain.IncrId);

        await AssertOnlyU1Async(restorePrefix);
        var warning = Assert.Single(warnings);
        Assert.Contains("AllowUnencrypted", warning, StringComparison.Ordinal);
        Assert.Contains("not authenticated", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_manifest_key_an_encrypted_tombstone_file_needs_no_allowance()
    {
        using var chain = await BuildChainAsync();
        var restorePrefix = NewRestorePrefix();
        var warnings = new List<string>();
        var restore = Restore(chain, restorePrefix, warnings, manifestKey: false);

        await restore.RunAsync(chain.FullId);
        await restore.RunAsync(chain.IncrId);

        await AssertOnlyU1Async(restorePrefix);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AllowUnencrypted_does_not_accept_a_plaintext_data_file_in_an_encrypted_backup(bool manifestKey)
    {
        using var chain = await BuildChainAsync();
        var manifest = (await new FileSystemBackupSource(chain.Dir).ReadManifestAsync(chain.FullId))!;
        var plain = Encoding.UTF8.GetBytes(
            "{\"@v\":2,\"PartitionKey\":\"planted\",\"RowKey\":\"profile\",\"Email\":\"x@x.test\"}\n");
        await File.WriteAllBytesAsync(Path.Combine(chain.Dir, chain.FullId, "Users.jsonl"), plain);
        manifest.FileHashes["Users.jsonl"] = Convert.ToHexStringLower(SHA256.HashData(plain));
        ManifestAuthentication.Sign(manifest, chain.ManifestKey);
        await new FileSystemBackupTarget(chain.Dir).WriteManifestAsync(chain.FullId, manifest);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Restore(chain, NewRestorePrefix(), manifestKey: manifestKey, allowUnencrypted: true)
                .RunAsync(chain.FullId));

        Assert.Contains("not in the expected encrypted format", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AllowUnencrypted_still_requires_the_tombstone_file_to_match_a_recorded_hash(bool recordHash)
    {
        using var chain = await BuildChainAsync();
        await MakeTombstoneFilePlaintextAsync(chain, recordHash);
        if (recordHash)
        {
            await File.AppendAllTextAsync(chain.TombstonePath,
                "{\"Table\":\"Users\",\"PartitionKey\":\"u1\",\"RowKey\":\"profile\"}\n");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Restore(chain, NewRestorePrefix(), manifestKey: false, allowUnencrypted: true)
                .RunAsync(chain.IncrId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_manifest_key_a_rollup_refuses_a_plaintext_tombstone_file(bool andClean)
    {
        using var chain = await BuildChainAsync();
        await MakeTombstoneFilePlaintextAsync(chain);
        var rollup = new RollupService(new FileSystemBackupSource(chain.Dir), new FileSystemBackupTarget(chain.Dir));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => andClean
            ? rollup.RollupAndCleanAsync(chain.FullId, [chain.IncrId], gzip: false, newBackupId: "rolled",
                encryptionKey: chain.Kek)
            : rollup.RollupAsync(chain.FullId, [chain.IncrId], gzip: false, newBackupId: "rolled",
                encryptionKey: chain.Kek));

        Assert.Contains("manifestKey", ex.Message, StringComparison.Ordinal);
        Assert.Contains("new full backup", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(chain.Dir, "rolled")));
        Assert.True(Directory.Exists(Path.Combine(chain.Dir, chain.IncrId)));
    }
}
