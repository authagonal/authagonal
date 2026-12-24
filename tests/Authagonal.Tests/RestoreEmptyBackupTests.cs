using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A backup that captured nothing writes no data file, so its manifest records no hash. There is nothing to
/// verify in it, and it restores like any other.
/// </summary>
[Collection("Azurite")]
public class RestoreEmptyBackupTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient Table(string name)
    {
        var c = _svc.GetTableClient(name);
        c.CreateIfNotExists();
        return c;
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"reb{Guid.NewGuid():N}");

    private RestoreService Restore(string dir, string prefix, byte[] manifestKey)
        => new(_svc, new FileSystemBackupSource(dir),
            new RestoreOptions { TablePrefix = prefix, ManifestKey = manifestKey });

    [Fact]
    public async Task A_chain_with_an_incremental_that_saw_no_change_restores()
    {
        var key = new byte[32];
        key[0] = 1;
        var prefix = $"rebq{Guid.NewGuid():N}";
        await Table($"{prefix}Clients").AddEntityAsync(new TableEntity("app1", "config"));
        var dir = NewDir();
        try
        {
            var target = new FileSystemBackupTarget(dir);
            var full = await new BackupService(_svc, target,
                new BackupOptions { TablePrefix = prefix, ManifestKey = key }).RunAsync();
            await Task.Delay(250);
            var incr = await new BackupService(_svc, target, new BackupOptions
            {
                TablePrefix = prefix, ManifestKey = key, Incremental = true, WatermarkSkewMargin = TimeSpan.Zero,
            }).RunAsync();
            Assert.Empty(incr.FileHashes);

            var restorePrefix = $"rebqr{Guid.NewGuid():N}";
            await Restore(dir, restorePrefix, key).RunAsync(full.BackupId);
            var result = await Restore(dir, restorePrefix, key).RunAsync(incr.BackupId);

            Assert.Empty(result.Tables);
            Assert.True((await Table($"{restorePrefix}Clients")
                .GetEntityIfExistsAsync<TableEntity>("app1", "config")).HasValue);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_data_file_added_to_an_empty_backup_is_refused()
    {
        var key = new byte[32];
        key[0] = 1;
        var prefix = $"rebp{Guid.NewGuid():N}";
        var dir = NewDir();
        try
        {
            var full = await new BackupService(_svc, new FileSystemBackupTarget(dir),
                new BackupOptions { TablePrefix = prefix, ManifestKey = key }).RunAsync();
            Assert.Empty(full.FileHashes);
            await File.WriteAllTextAsync(Path.Combine(dir, full.BackupId, "Clients.jsonl"),
                "{\"PartitionKey\":\"planted\",\"RowKey\":\"config\"}\n");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Restore(dir, $"rebpr{Guid.NewGuid():N}", key).RunAsync(full.BackupId));

            Assert.Contains("not listed in the manifest", ex.Message, StringComparison.Ordinal);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static RestoreOptions EveryAllowance(string prefix, RestoreMode mode) => new()
    {
        TablePrefix = prefix, Mode = mode, AllowUnverified = true, AllowUnauthenticatedManifest = true,
        AllowUnencrypted = true, AllowCleanAllEnvs = true, AllowCleanFromIncremental = true,
    };

    private async Task AssertNotFoundAsync(string dir, string backupId, RestoreOptions restoreOptions)
    {
        var target = Table($"{restoreOptions.TablePrefix}Clients");
        await target.UpsertEntityAsync(new TableEntity("app1", "config"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new RestoreService(_svc, new FileSystemBackupSource(dir), restoreOptions).RunAsync(backupId));

        Assert.Contains($"Backup '{backupId}' was not found", ex.Message, StringComparison.Ordinal);
        Assert.True((await target.GetEntityIfExistsAsync<TableEntity>("app1", "config")).HasValue);
    }

    [Theory]
    [InlineData(RestoreMode.Upsert)]
    [InlineData(RestoreMode.Clean)]
    public async Task A_backup_that_does_not_exist_is_refused_whatever_is_allowed(RestoreMode mode)
    {
        var dir = NewDir();
        await AssertNotFoundAsync(dir, "20260101-000000", EveryAllowance($"rebn{Guid.NewGuid():N}", mode));
    }

    [Fact]
    public async Task An_empty_backup_directory_is_not_found()
    {
        var dir = NewDir();
        Directory.CreateDirectory(Path.Combine(dir, "20260101-000000"));
        try
        {
            await AssertNotFoundAsync(
                dir, "20260101-000000", EveryAllowance($"rebe{Guid.NewGuid():N}", RestoreMode.Clean));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_backup_that_does_not_exist_is_not_found_with_keys_supplied(bool encrypted)
    {
        var key = new byte[32];
        key[0] = 1;
        await AssertNotFoundAsync(NewDir(), "20260101-000000", new RestoreOptions
        {
            TablePrefix = $"rebk{Guid.NewGuid():N}", ManifestKey = key, EncryptionKey = encrypted ? key : null,
        });
    }

    [Fact]
    public async Task A_backup_with_files_and_no_manifest_still_restores_when_allowed()
    {
        var dir = NewDir();
        var prefix = $"rebm{Guid.NewGuid():N}";
        Directory.CreateDirectory(Path.Combine(dir, "20260101-000000"));
        await File.WriteAllTextAsync(Path.Combine(dir, "20260101-000000", "Clients.jsonl"),
            "{\"PartitionKey\":\"app2\",\"RowKey\":\"config\"}\n");
        try
        {
            var result = await new RestoreService(_svc, new FileSystemBackupSource(dir),
                EveryAllowance(prefix, RestoreMode.Upsert)).RunAsync("20260101-000000");

            Assert.Equal(1, result.TotalRestored);
        }
        finally { Directory.Delete(dir, true); }
    }
}
