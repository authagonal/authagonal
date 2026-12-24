using System.Text.Json;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A row whose Timestamp is a string JSON cannot transcode (a lone surrogate) is treated as having none, so it
/// cannot stop a restore or a merge after they have started changing things.
/// </summary>
[Collection("Azurite")]
public class UnreadableRowTimestampTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    /// <summary>One row with an unreadable Timestamp, and a delete of it in the same backup.</summary>
    private static async Task<string> WriteBackupAsync(string dir)
    {
        const string id = "20260101-000000";
        Directory.CreateDirectory(Path.Combine(dir, id));
        await File.WriteAllTextAsync(Path.Combine(dir, id, "Users.jsonl"),
            "{\"@v\":2,\"PartitionKey\":\"u1\",\"RowKey\":\"profile\",\"Timestamp\":\"\\ud800\"}\n");
        await File.WriteAllTextAsync(Path.Combine(dir, id, "_tombstones.jsonl"),
            "{\"Table\":\"Users\",\"PartitionKey\":\"u1\",\"RowKey\":\"profile\","
            + "\"DeletedAt\":\"2026-01-01T00:00:00+00:00\"}\n");
        var manifest = JsonSerializer.Deserialize<BackupManifest>(
            "{\"BackupId\":\"20260101-000000\",\"TombstoneCount\":1,\"Tables\":{\"Users\":{\"EntityCount\":1}}}")!;
        await new FileSystemBackupTarget(dir).WriteManifestAsync(id, manifest);
        return id;
    }

    /// <summary>An incremental holding the same delete: a merge applies the ones its incrementals record.</summary>
    private static async Task<string> WriteDeleteAsync(string dir)
    {
        const string id = "20260101-010000-incr";
        Directory.CreateDirectory(Path.Combine(dir, id));
        File.Copy(
            Path.Combine(dir, "20260101-000000", "_tombstones.jsonl"), Path.Combine(dir, id, "_tombstones.jsonl"));
        var manifest = JsonSerializer.Deserialize<BackupManifest>(
            "{\"BackupId\":\"20260101-010000-incr\",\"Mode\":\"incremental\",\"TombstoneCount\":1,"
            + "\"Watermark\":\"0001-01-01T00:00:00+00:00\","
            + "\"Tables\":{\"Users\":{\"EntityCount\":0}}}")!;
        await new FileSystemBackupTarget(dir).WriteManifestAsync(id, manifest);
        return id;
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"urt{Guid.NewGuid():N}");

    [Fact]
    public async Task A_restore_applies_the_row_and_then_its_delete()
    {
        var dir = NewDir();
        var prefix = $"urt{Guid.NewGuid():N}";
        try
        {
            var id = await WriteBackupAsync(dir);

            var result = await new RestoreService(_svc, new FileSystemBackupSource(dir), new RestoreOptions
            {
                TablePrefix = prefix, AllowUnverified = true, AllowUnauthenticatedManifest = true,
            }).RunAsync(id);

            Assert.Equal(1, result.TotalRestored);
            var users = _svc.GetTableClient($"{prefix}Users");
            Assert.False((await users.GetEntityIfExistsAsync<TableEntity>("u1", "profile")).HasValue);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_merge_applies_the_delete()
    {
        var dir = NewDir();
        try
        {
            var id = await WriteBackupAsync(dir);
            var deletes = await WriteDeleteAsync(dir);
            var handed = new List<string>();

            await new MergeService(new FileSystemBackupSource(dir)).MergeToCallbackAsync(
                id, [deletes], (table, _) => { handed.Add(table); return Task.CompletedTask; });

            Assert.Empty(handed);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
