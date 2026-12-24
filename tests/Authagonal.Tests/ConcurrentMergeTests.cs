using System.Security.Cryptography;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>Two merges running on one <see cref="MergeService"/> do not share what they read from their inputs.</summary>
[Collection("Azurite")]
public class ConcurrentMergeTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    /// <summary>Runs <paramref name="beforeFirstWrite"/> once, when the merge first opens an output file.</summary>
    private sealed class InterleavingTarget(IBackupTarget inner, Func<Task> beforeFirstWrite) : IBackupTarget
    {
        private bool _ran;

        public async Task<Stream> OpenWriteAsync(string backupId, string fileName, CancellationToken ct = default)
        {
            if (!_ran)
            {
                _ran = true;
                await beforeFirstWrite();
            }
            return await inner.OpenWriteAsync(backupId, fileName, ct);
        }

        public Task WriteManifestAsync(string backupId, BackupManifest manifest, CancellationToken ct = default)
            => inner.WriteManifestAsync(backupId, manifest, ct);

        public Task<DateTimeOffset?> GetLastWatermarkAsync(CancellationToken ct = default, string? scope = null)
            => inner.GetLastWatermarkAsync(ct, scope);

        public Task SetLastWatermarkAsync(
            DateTimeOffset watermark, CancellationToken ct = default, string? scope = null)
            => inner.SetLastWatermarkAsync(watermark, ct, scope);

        public Task<string?> GetLastFullBackupIdAsync(CancellationToken ct = default, string? scope = null)
            => inner.GetLastFullBackupIdAsync(ct, scope);

        public Task SetLastFullBackupIdAsync(string backupId, CancellationToken ct = default, string? scope = null)
            => inner.SetLastFullBackupIdAsync(backupId, ct, scope);
    }

    [Fact]
    public async Task A_callback_merge_in_the_middle_of_a_target_merge_leaves_its_checks_in_place()
    {
        var prefix = $"cm{Guid.NewGuid():N}";
        foreach (var table in new[] { "Users", "Clients" })
        {
            var client = _svc.GetTableClient($"{prefix}{table}");
            await client.CreateIfNotExistsAsync();
            await client.AddEntityAsync(new TableEntity("k1", "profile") { ["Name"] = "BACKUP" });
        }
        var key = RandomNumberGenerator.GetBytes(32);
        var dir = Path.Combine(Path.GetTempPath(), $"cm{Guid.NewGuid():N}");
        var output = Path.Combine(Path.GetTempPath(), $"cm{Guid.NewGuid():N}");
        try
        {
            var target = new FileSystemBackupTarget(dir);
            var signed = await new BackupService(_svc, target, new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Users", "Clients"], ManifestKey = key,
            }).RunAsync();
            await Task.Delay(1100);
            var unsigned = await new BackupService(_svc, target, new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Users"],
            }).RunAsync();
            Assert.NotEqual(signed.BackupId, unsigned.BackupId);
            var clients = Path.Combine(dir, signed.BackupId, "Clients.jsonl");
            await File.WriteAllTextAsync(clients, (await File.ReadAllTextAsync(clients)).Replace("BACKUP", "EDITED"));

            var merge = new MergeService(new FileSystemBackupSource(dir));
            var inner = new List<string>();
            var interleaved = new InterleavingTarget(new FileSystemBackupTarget(output),
                () => merge.MergeToCallbackAsync(unsigned.BackupId, [], async (table, stream) =>
                {
                    inner.Add(table);
                    await stream.CopyToAsync(Stream.Null);
                }));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => merge.MergeToTargetAsync(signed.BackupId, [], interleaved, gzip: false, manifestKey: key));

            Assert.Contains("hash does not match", ex.Message, StringComparison.Ordinal);
            Assert.Equal(["Users"], inner);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            if (Directory.Exists(output)) Directory.Delete(output, true);
        }
    }
}
