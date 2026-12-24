using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>A restore checks every table name it would write, prefix included, before it changes anything.</summary>
[Collection("Azurite")]
public class RestoreTableNameTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private async Task<bool> ExistsAsync(string table)
    {
        await foreach (var _ in _svc.QueryAsync(t => t.Name == table)) return true;
        return false;
    }

    private async Task<(string Dir, string BackupId)> BackUpAsync()
    {
        var prefix = $"rtn{Guid.NewGuid():N}";
        foreach (var table in new[] { "Users", "UserEmailLocalPrefixes" })
        {
            var client = _svc.GetTableClient($"{prefix}{table}");
            await client.CreateIfNotExistsAsync();
            await client.AddEntityAsync(new TableEntity("k1", "r1"));
        }
        var dir = Path.Combine(Path.GetTempPath(), $"rtn{Guid.NewGuid():N}");
        var manifest = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
        {
            TablePrefix = prefix, Gzip = false, Tables = ["Users", "UserEmailLocalPrefixes"],
        }).RunAsync();
        return (dir, manifest.BackupId);
    }

    [Theory]
    [InlineData(45, false)]
    [InlineData(45, true)]
    public async Task A_prefix_that_makes_a_later_table_name_too_long_changes_nothing(int length, bool dryRun)
    {
        var (dir, backupId) = await BackUpAsync();
        var prefix = "p" + Guid.NewGuid().ToString("N") + new string('x', length - 33);
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Restore(dir, prefix, dryRun).RunAsync(backupId));

            Assert.Contains($"'{prefix}UserEmailLocalPrefixes'", ex.Message, StringComparison.Ordinal);
            Assert.Contains("before anything was changed", ex.Message, StringComparison.Ordinal);
            Assert.False(await ExistsAsync($"{prefix}Users"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("1env")]
    [InlineData("my-env")]
    public async Task A_prefix_with_a_character_a_table_name_cannot_hold_is_refused_on_a_dry_run(string prefix)
    {
        var (dir, backupId) = await BackUpAsync();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Restore(dir, prefix, dryRun: true).RunAsync(backupId));

            Assert.Contains("not a valid Azure table name", ex.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, true); }
    }

    private RestoreService Restore(string dir, string prefix, bool dryRun)
        => new(_svc, new FileSystemBackupSource(dir), new RestoreOptions
        {
            TablePrefix = prefix, DryRun = dryRun, AllowUnauthenticatedManifest = true,
        });
}
