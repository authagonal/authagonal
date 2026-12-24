using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.AzureProvider.Stores;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The callback form of the merge reads its sources under the same content-key and hash checks as the form that
/// writes a backup.
/// </summary>
[Collection("Azurite")]
public class MergeSourceChecksTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private sealed record Source(string Dir, string FullId) : IDisposable
    {
        public string UsersPath => Path.Combine(Dir, FullId, "Users.jsonl");

        public void Dispose()
        {
            if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
        }
    }

    private async Task<Source> BackUpOneUserAsync(byte[]? kek = null, byte[]? manifestKey = null)
    {
        var prefix = $"ms{Guid.NewGuid():N}";
        var users = _svc.GetTableClient($"{prefix}Users");
        await users.CreateIfNotExistsAsync();
        await users.AddEntityAsync(new TableEntity("u1", "profile") { ["Email"] = "a@x.test" });

        var dir = Path.Combine(Path.GetTempPath(), $"ms{Guid.NewGuid():N}");
        var full = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
        {
            TablePrefix = prefix, Gzip = false, Tables = ["Users"], EncryptionKey = kek, ManifestKey = manifestKey,
        }).RunAsync();
        return new Source(dir, full.BackupId);
    }

    private static async Task DrainAsync(Stream stream, List<string> lines)
    {
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync() is { } line) lines.Add(line);
    }

    [Fact]
    public async Task Callback_merge_of_encrypted_sources_without_a_key_says_so()
    {
        using var source = await BackUpOneUserAsync(kek: RandomNumberGenerator.GetBytes(32));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new MergeService(new FileSystemBackupSource(source.Dir)).MergeToCallbackAsync(
                source.FullId, [], (_, stream) => DrainAsync(stream, [])));

        Assert.Contains("encryptionKey", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Callback_merge_refuses_a_source_file_that_does_not_match_its_hash()
    {
        using var source = await BackUpOneUserAsync();
        var content = await File.ReadAllTextAsync(source.UsersPath);
        await File.WriteAllTextAsync(source.UsersPath, content.Replace("a@x.test", "evil@x.test"));
        var seen = new List<string>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new MergeService(new FileSystemBackupSource(source.Dir)).MergeToCallbackAsync(
                source.FullId, [], (_, stream) => DrainAsync(stream, seen)));

        Assert.Contains("hash does not match", ex.Message, StringComparison.Ordinal);
        Assert.Empty(seen);
    }

    private async Task<(string Dir, string FullId, string IncrId)> BackUpChainAsync(byte[]? kek, byte[]? manifestKey)
    {
        var prefix = $"ms{Guid.NewGuid():N}";
        var users = _svc.GetTableClient($"{prefix}Users");
        await users.CreateIfNotExistsAsync();
        var log = _svc.GetTableClient($"{prefix}Tombstones");
        await log.CreateIfNotExistsAsync();
        await users.AddEntityAsync(new TableEntity("u1", "profile"));
        await users.AddEntityAsync(new TableEntity("u2", "profile"));

        var dir = Path.Combine(Path.GetTempPath(), $"ms{Guid.NewGuid():N}");
        var target = new FileSystemBackupTarget(dir);
        BackupOptions Options(bool incremental) => new()
        {
            TablePrefix = prefix, Tables = ["Users"], Gzip = true, EncryptionKey = kek, ManifestKey = manifestKey,
            Incremental = incremental, WatermarkSkewMargin = TimeSpan.Zero,
        };
        var full = await new BackupService(_svc, target, Options(false)).RunAsync();

        await users.DeleteEntityAsync("u2", "profile");
        await new TableChangeWriter(log).WriteAsync("Users", "u2", "profile");
        await users.AddEntityAsync(new TableEntity("u3", "profile"));
        var incr = await new BackupService(_svc, target, Options(true)).RunAsync();
        return (dir, full.BackupId, incr.BackupId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Callback_merge_reads_a_chain_and_applies_its_tombstones(bool keys)
    {
        var kek = keys ? RandomNumberGenerator.GetBytes(32) : null;
        var manifestKey = keys ? RandomNumberGenerator.GetBytes(32) : null;
        var (dir, fullId, incrId) = await BackUpChainAsync(kek, manifestKey);
        var warnings = new List<string>();
        var seen = new List<string>();
        var merge = new MergeService(new FileSystemBackupSource(dir)) { OnWarning = warnings.Add };
        try
        {
            if (keys)
                await merge.MergeToCallbackAsync(
                    fullId, [incrId], (_, stream) => DrainAsync(stream, seen), kek, manifestKey);
            else
                await merge.MergeToCallbackAsync(fullId, [incrId], (_, stream) => DrainAsync(stream, seen));

            Assert.Equal(
                ["u1", "u3"],
                seen.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("PartitionKey").GetString()!).Order());
            Assert.Empty(warnings);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Callback_merge_refuses_a_manifest_that_does_not_verify_under_the_key()
    {
        var manifestKey = RandomNumberGenerator.GetBytes(32);
        using var source = await BackUpOneUserAsync(manifestKey: manifestKey);
        var seen = new List<string>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new MergeService(new FileSystemBackupSource(source.Dir)).MergeToCallbackAsync(
                source.FullId, [], (_, stream) => DrainAsync(stream, seen),
                encryptionKey: null, manifestKey: RandomNumberGenerator.GetBytes(32)));

        Assert.Contains("failed authentication", ex.Message, StringComparison.Ordinal);
        Assert.Empty(seen);
    }

    private static async Task RewriteManifestAsync(
        string dir, string backupId, byte[]? manifestKey, Action<BackupManifest> change)
    {
        var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(backupId))!;
        change(manifest);
        if (manifestKey is not null) ManifestAuthentication.Sign(manifest, manifestKey);
        await new FileSystemBackupTarget(dir).WriteManifestAsync(backupId, manifest);
    }

    /// <summary>Rolls up into a directory of its own and asserts that the refusal left nothing in it.</summary>
    private static async Task<InvalidOperationException> AssertRollupRefusesAsync(
        string dir, string fullId, string[] incrementalIds, byte[]? kek = null, byte[]? manifestKey = null)
    {
        var output = Path.Combine(Path.GetTempPath(), $"ms{Guid.NewGuid():N}");
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(output))
                    .RollupAsync(fullId, incrementalIds, gzip: false, newBackupId: "rolled",
                        encryptionKey: kek, manifestKey: manifestKey));
            Assert.False(Directory.Exists(output));
            return ex;
        }
        finally { if (Directory.Exists(output)) Directory.Delete(output, true); }
    }

    private static async Task<List<string>> RollUpUserKeysAsync(
        string dir, string fullId, string incrementalId, byte[]? kek = null)
    {
        var seen = new List<string>();
        await new MergeService(new FileSystemBackupSource(dir)).MergeToCallbackAsync(
            fullId, [incrementalId], (_, stream) => DrainAsync(stream, seen), kek, manifestKey: null);
        return seen.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("PartitionKey").GetString()!)
            .Order().ToList();
    }

    private const string Row = "{\"@v\":2,\"PartitionKey\":\"extra\",\"RowKey\":\"profile\"}\n";

    [Theory]
    [InlineData("Users.jsonl.gz", false)]
    [InlineData("Users.jsonl.gz", true)]
    [InlineData("Clients.jsonl.gz", false)]
    [InlineData("Clients.jsonl.gz", true)]
    [InlineData("Roles.jsonl", true)]
    [InlineData("README.md", false)]
    [InlineData("README.md", true)]
    [InlineData("Users.jsonl.bak", false)]
    [InlineData("Users.jsonl.bak", true)]
    public async Task A_rollup_refuses_a_data_file_its_manifest_does_not_list(string fileName, bool signed)
    {
        var manifestKey = signed ? RandomNumberGenerator.GetBytes(32) : null;
        var prefix = $"ms{Guid.NewGuid():N}";
        foreach (var table in new[] { "Users", "Clients" })
        {
            var client = _svc.GetTableClient($"{prefix}{table}");
            await client.CreateIfNotExistsAsync();
            await client.AddEntityAsync(new TableEntity("k1", "profile"));
        }
        var dir = Path.Combine(Path.GetTempPath(), $"ms{Guid.NewGuid():N}");
        try
        {
            var full = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Users", "Clients"], ManifestKey = manifestKey,
            }).RunAsync();
            await using (var file = File.Create(Path.Combine(dir, full.BackupId, fileName)))
            {
                if (fileName.EndsWith(".gz", StringComparison.Ordinal))
                {
                    await using var gzip = new GZipStream(file, CompressionLevel.Fastest);
                    await gzip.WriteAsync(Encoding.UTF8.GetBytes(Row));
                }
                else await file.WriteAsync(Encoding.UTF8.GetBytes(Row));
            }

            var ex = await AssertRollupRefusesAsync(dir, full.BackupId, [], manifestKey: manifestKey);

            Assert.Contains($"'{fileName}'", ex.Message, StringComparison.Ordinal);
            Assert.Contains("does not list it", ex.Message, StringComparison.Ordinal);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_rollup_refuses_a_data_file_in_an_incremental_that_captured_nothing()
    {
        using var source = await BackUpOneUserAsync();
        await Task.Delay(250);
        var prefix = $"ms{Guid.NewGuid():N}";
        await _svc.GetTableClient($"{prefix}Users").CreateIfNotExistsAsync();
        var incr = await new BackupService(_svc, new FileSystemBackupTarget(source.Dir), new BackupOptions
        {
            TablePrefix = prefix, Gzip = false, Tables = ["Users"], Incremental = true,
        }).RunAsync();
        Assert.Empty(incr.FileHashes);
        await File.WriteAllTextAsync(Path.Combine(source.Dir, incr.BackupId, "Users.jsonl"), Row);

        var ex = await AssertRollupRefusesAsync(source.Dir, source.FullId, [incr.BackupId]);

        Assert.Contains("does not list it", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rollup_still_reads_a_backup_whose_manifest_records_no_hashes()
    {
        var (dir, fullId, incrId) = await BackUpChainAsync(null, null);
        try
        {
            await RewriteManifestAsync(dir, fullId, null, m => m.FileHashes.Clear());

            Assert.Equal(["u1", "u3"], await RollUpUserKeysAsync(dir, fullId, incrId));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("Notes.jsonl")]
    public async Task With_no_hashes_a_rollup_refuses_a_file_that_names_no_table_as_restore_does(string fileName)
    {
        using var source = await BackUpOneUserAsync();
        await RewriteManifestAsync(source.Dir, source.FullId, null, m => m.FileHashes.Clear());
        await File.WriteAllTextAsync(Path.Combine(source.Dir, source.FullId, fileName), Row);

        var ex = await AssertRollupRefusesAsync(source.Dir, source.FullId, []);

        Assert.Contains($"'{fileName}'", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Restore applies this file's rows as Users rows, and the merge never reads it.</summary>
    [Fact]
    public async Task With_no_hashes_a_rollup_refuses_a_misnamed_data_file_beside_the_real_one()
    {
        using var source = await BackUpOneUserAsync();
        await RewriteManifestAsync(source.Dir, source.FullId, null, m => m.FileHashes.Clear());
        await File.WriteAllTextAsync(Path.Combine(source.Dir, source.FullId, "Users.jsonl.bak"), Row);

        var ex = await AssertRollupRefusesAsync(source.Dir, source.FullId, []);

        Assert.Contains("'Users.jsonl.bak'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("does not list it", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>A file with no name before its extension names no table, so restore skips it.</summary>
    [Fact]
    public async Task A_rollup_ignores_a_hidden_file_as_restore_does()
    {
        using var source = await BackUpOneUserAsync();
        await File.WriteAllTextAsync(Path.Combine(source.Dir, source.FullId, ".DS_Store"), "x");

        var rolled = await new RollupService(
                new FileSystemBackupSource(source.Dir), new FileSystemBackupTarget(source.Dir))
            .RollupAsync(source.FullId, [], gzip: false, newBackupId: "rolled");

        Assert.Equal(1, rolled.Tables["Users"].EntityCount);
    }

    [Fact]
    public async Task Under_a_manifest_key_a_rollup_refuses_an_unlisted_tombstone_file()
    {
        var manifestKey = RandomNumberGenerator.GetBytes(32);
        var (dir, fullId, incrId) = await BackUpChainAsync(null, manifestKey);
        try
        {
            await RewriteManifestAsync(dir, incrId, manifestKey,
                m => Assert.True(m.FileHashes.Remove("_tombstones.jsonl.gz")));

            var ex = await AssertRollupRefusesAsync(dir, fullId, [incrId], manifestKey: manifestKey);

            Assert.Contains("does not list it", ex.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The shape of an incremental from before tombstone files were hashed.</summary>
    [Fact]
    public async Task Without_a_manifest_key_a_rollup_applies_an_unlisted_tombstone_file()
    {
        var (dir, fullId, incrId) = await BackUpChainAsync(null, null);
        try
        {
            await RewriteManifestAsync(dir, incrId, null,
                m => Assert.True(m.FileHashes.Remove("_tombstones.jsonl.gz")));

            Assert.Equal(["u1", "u3"], await RollUpUserKeysAsync(dir, fullId, incrId));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("ciphertext")]
    [InlineData("altered ciphertext")]
    [InlineData("plaintext")]
    public async Task An_unlisted_tombstone_file_in_an_encrypted_backup_must_still_decrypt(string content)
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var (dir, fullId, incrId) = await BackUpChainAsync(kek, null);
        try
        {
            await RewriteManifestAsync(dir, incrId, null,
                m => Assert.True(m.FileHashes.Remove("_tombstones.jsonl.gz")));
            var path = Path.Combine(dir, incrId, "_tombstones.jsonl.gz");
            if (content == "altered ciphertext")
            {
                var bytes = await File.ReadAllBytesAsync(path);
                bytes[^30] ^= 1;
                await File.WriteAllBytesAsync(path, bytes);
            }
            if (content == "plaintext")
            {
                await using var file = File.Create(path);
                await using var gzip = new GZipStream(file, CompressionLevel.Fastest);
                await gzip.WriteAsync(Encoding.UTF8.GetBytes(
                    "{\"Table\":\"Users\",\"PartitionKey\":\"u1\",\"RowKey\":\"profile\"}\n"));
            }

            if (content == "ciphertext")
                Assert.Equal(["u1", "u3"], await RollUpUserKeysAsync(dir, fullId, incrId, kek));
            else
                await AssertRollupRefusesAsync(dir, fullId, [incrId], kek: kek);
        }
        finally { Directory.Delete(dir, true); }
    }

    private const string MissingId = "20200101-000000";

    private static void AssertNotFound(InvalidOperationException ex)
        => Assert.Contains($"Backup '{MissingId}' was not found", ex.Message, StringComparison.Ordinal);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_merge_given_a_backup_that_does_not_exist_is_refused_before_writing(bool missingFull, bool signed)
    {
        var manifestKey = signed ? RandomNumberGenerator.GetBytes(32) : null;
        var (dir, fullId, incrId) = await BackUpChainAsync(null, manifestKey);
        var output = Path.Combine(Path.GetTempPath(), $"ms{Guid.NewGuid():N}");
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new MergeService(new FileSystemBackupSource(dir)).MergeToTargetAsync(
                    missingFull ? MissingId : fullId, [missingFull ? incrId : MissingId],
                    new FileSystemBackupTarget(output), manifestKey: manifestKey));

            AssertNotFound(ex);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            Directory.Delete(dir, true);
            if (Directory.Exists(output)) Directory.Delete(output, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_callback_merge_given_a_backup_that_does_not_exist_is_refused(bool missingFull)
    {
        var (dir, fullId, incrId) = await BackUpChainAsync(null, null);
        var seen = new List<string>();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new MergeService(new FileSystemBackupSource(dir)).MergeToCallbackAsync(
                    missingFull ? MissingId : fullId, [missingFull ? incrId : MissingId],
                    (_, stream) => DrainAsync(stream, seen)));

            AssertNotFound(ex);
            Assert.Empty(seen);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rollup_and_clean_given_a_backup_that_does_not_exist_deletes_nothing(bool missingFull)
    {
        var (dir, fullId, incrId) = await BackUpChainAsync(null, null);
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir))
                    .RollupAndCleanAsync(
                        missingFull ? MissingId : fullId, [incrId, MissingId], newBackupId: "rolled"));

            AssertNotFound(ex);
            Assert.False(Directory.Exists(Path.Combine(dir, "rolled")));
            Assert.True(Directory.Exists(Path.Combine(dir, fullId)));
            Assert.True(Directory.Exists(Path.Combine(dir, incrId)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task An_incremental_with_files_and_no_manifest_is_refused()
    {
        var (dir, fullId, incrId) = await BackUpChainAsync(null, null);
        try
        {
            File.Delete(Path.Combine(dir, incrId, "_manifest.json"));

            // The manifest is written last, so this is a backup that did not finish, and its place in the
            // chain cannot be checked.
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => RollUpUserKeysAsync(dir, fullId, incrId));

            Assert.Contains($"'{incrId}' has no manifest", ex.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, true); }
    }
}
