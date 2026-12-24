using System.Text.Json.Nodes;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>What the merge accepts as the full backup of a chain.</summary>
[Collection("Azurite")]
public class MergeFullInputTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private async Task<(string Dir, string FullId, string IncrId)> ChainAsync()
    {
        var prefix = $"mfi{Guid.NewGuid():N}";
        var users = _svc.GetTableClient($"{prefix}Users");
        await users.CreateIfNotExistsAsync();
        await users.AddEntityAsync(new TableEntity("u1", "profile"));
        var dir = Path.Combine(Path.GetTempPath(), $"mfi{Guid.NewGuid():N}");
        var target = new FileSystemBackupTarget(dir);
        BackupOptions Options(bool incremental) => new()
        {
            TablePrefix = prefix, Gzip = false, Tables = ["Users"], Incremental = incremental,
            WatermarkSkewMargin = TimeSpan.Zero,
        };
        var full = await new BackupService(_svc, target, Options(false)).RunAsync();
        await Task.Delay(250);
        await users.AddEntityAsync(new TableEntity("u2", "profile"));
        var incr = await new BackupService(_svc, target, Options(true)).RunAsync();
        return (dir, full.BackupId, incr.BackupId);
    }

    [Fact]
    public async Task An_incremental_given_as_the_full_is_refused_before_writing()
    {
        var (dir, _, incrId) = await ChainAsync();
        var output = Path.Combine(Path.GetTempPath(), $"mfi{Guid.NewGuid():N}");
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(output))
                    .RollupAsync(incrId, [], gzip: false, newBackupId: "rolled"));

            Assert.Contains("is an incremental", ex.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            Directory.Delete(dir, true);
            if (Directory.Exists(output)) Directory.Delete(output, true);
        }
    }

    [Fact]
    public async Task A_full_whose_manifest_has_no_mode_field_is_accepted()
    {
        var (dir, fullId, _) = await ChainAsync();
        try
        {
            var path = Path.Combine(dir, fullId, "_manifest.json");
            var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            Assert.True(json.Remove("Mode"));
            await File.WriteAllTextAsync(path, json.ToJsonString());

            var rolled = await new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir))
                .RollupAsync(fullId, [], gzip: false, newBackupId: "rolled");

            Assert.Equal(1, rolled.Tables["Users"].EntityCount);
        }
        finally { Directory.Delete(dir, true); }
    }
}
