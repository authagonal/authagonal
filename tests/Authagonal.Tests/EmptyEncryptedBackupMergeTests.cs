using System.Security.Cryptography;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>An encrypted backup with no file has nothing to decrypt, so reading it takes no key.</summary>
[Collection("Azurite")]
public class EmptyEncryptedBackupMergeTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private async Task<BackupManifest> BackUpNoDataAsync(string dir)
    {
        var prefix = $"eeb{Guid.NewGuid():N}";
        await _svc.GetTableClient($"{prefix}Users").CreateIfNotExistsAsync();
        var full = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
        {
            TablePrefix = prefix, Tables = ["Users"], EncryptionKey = RandomNumberGenerator.GetBytes(32),
        }).RunAsync();
        Assert.NotNull(full.WrappedContentKey);
        return full;
    }

    [Fact]
    public async Task The_callback_merge_without_a_key_accepts_an_encrypted_backup_with_no_data()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eeb{Guid.NewGuid():N}");
        try
        {
            var full = await BackUpNoDataAsync(dir);
            var handed = new List<string>();

            await new MergeService(new FileSystemBackupSource(dir)).MergeToCallbackAsync(
                full.BackupId, [], (table, _) => { handed.Add(table); return Task.CompletedTask; });

            Assert.Empty(handed);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    /// <summary>Accepting it would write a plaintext snapshot of an encrypted backup.</summary>
    [Fact]
    public async Task The_merge_that_writes_a_backup_without_a_key_refuses_an_encrypted_backup_with_no_data()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eeb{Guid.NewGuid():N}");
        try
        {
            var full = await BackUpNoDataAsync(dir);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new MergeService(new FileSystemBackupSource(dir)).MergeToTargetAsync(
                    full.BackupId, [], new FileSystemBackupTarget(dir), newBackupId: "rolled"));

            Assert.Contains("encryptionKey", ex.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(dir, "rolled")));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
