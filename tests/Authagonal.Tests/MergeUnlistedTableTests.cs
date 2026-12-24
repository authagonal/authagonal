using System.Text.Json;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A data file whose table the manifest's table list does not name keeps its rows through a merge. A backup
/// leaves one when a table disappears after some of its rows were written.
/// </summary>
[Collection("Azurite")]
public class MergeUnlistedTableTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rollup_carries_the_rows_of_a_table_the_manifest_does_not_name(bool hashed)
    {
        var prefix = $"mut{Guid.NewGuid():N}";
        foreach (var table in new[] { "Users", "Clients" })
        {
            var client = _svc.GetTableClient($"{prefix}{table}");
            await client.CreateIfNotExistsAsync();
            await client.AddEntityAsync(new TableEntity("k1", "r1"));
        }
        var dir = Path.Combine(Path.GetTempPath(), $"mut{Guid.NewGuid():N}");
        try
        {
            var target = new FileSystemBackupTarget(dir);
            var source = new FileSystemBackupSource(dir);
            var full = await new BackupService(_svc, target, new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Users", "Clients"],
            }).RunAsync();
            var manifest = (await source.ReadManifestAsync(full.BackupId))!;
            Assert.True(manifest.Tables.Remove("Users"));
            if (!hashed) manifest.FileHashes.Clear();
            await target.WriteManifestAsync(full.BackupId, manifest);

            var rolled = await new RollupService(source, target)
                .RollupAsync(full.BackupId, [], gzip: false, newBackupId: "rolled");

            Assert.Equal(1, rolled.Tables["Users"].EntityCount);
            Assert.Single(await File.ReadAllLinesAsync(Path.Combine(dir, "rolled", "Users.jsonl")));

            var handed = new List<string>();
            await new MergeService(source).MergeToCallbackAsync(full.BackupId, [], async (table, stream) =>
            {
                handed.Add(table);
                await stream.CopyToAsync(Stream.Null);
            });
            Assert.Equal(["Clients", "Users"], handed.Order());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
