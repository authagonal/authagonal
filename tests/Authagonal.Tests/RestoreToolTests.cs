using System.Diagnostics;
using System.Security.Cryptography;
using Authagonal.AzureProvider.Stores;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary><c>tools/Authagonal.Restore</c> run as a process.</summary>
[Collection("Azurite")]
public class RestoreToolTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private async Task<TableClient> TableAsync(string name)
    {
        var c = _svc.GetTableClient(name);
        await c.CreateIfNotExistsAsync();
        return c;
    }

    private static async Task<List<string>> KeysAsync(TableClient table)
    {
        var keys = new List<string>();
        await foreach (var row in table.QueryAsync<TableEntity>()) keys.Add(row.PartitionKey);
        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    private async Task<(int Exit, string Output, string Error)> RunRestoreAsync(
        string dir, string backupId, string prefix, params string[] args)
    {
        // bin/<configuration>/<framework> of this project, the same two folders the tool was built into.
        var framework = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var root = framework;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Authagonal.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        var dll = Path.Combine(root.FullName, "tools", "Authagonal.Restore", "bin",
            framework.Parent!.Name, framework.Name, "authagonal-restore.dll");
        Assert.True(File.Exists(dll), $"{dll} was not built.");

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        string[] common =
            [dll, "--connection-string", azurite.ConnectionString, "--input", Path.Combine(dir, backupId), "--prefix", prefix];
        foreach (var arg in common.Concat(args)) start.ArgumentList.Add(arg);
        // The tool reads these when the matching option is absent.
        start.Environment.Remove("STORAGE_CONNECTION_STRING");
        start.Environment.Remove("BACKUP_ENCRYPTION_KEY");
        start.Environment.Remove("BACKUP_MANIFEST_KEY");

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }

        return (process.ExitCode, await output, await error);
    }

    [Fact]
    public async Task A_clean_restore_prints_what_it_would_clean_and_then_what_it_cleaned()
    {
        var prefix = $"rt{Guid.NewGuid():N}";
        var users = await TableAsync($"{prefix}Users");
        var clients = await TableAsync($"{prefix}Clients");
        await users.AddEntityAsync(new TableEntity("u1", "profile"));
        var dir = Path.Combine(Path.GetTempPath(), $"rt{Guid.NewGuid():N}");
        try
        {
            var full = await new BackupService(_svc, new FileSystemBackupTarget(dir),
                new BackupOptions { TablePrefix = prefix, Gzip = false, Tables = ["Users", "Clients"] }).RunAsync();
            await users.AddEntityAsync(new TableEntity("u2", "profile"));
            await clients.AddEntityAsync(new TableEntity("app-new", "config"));
            string[] clean = ["--mode", "clean", "--allow-clean-all-envs", "--allow-unauthenticated-manifest"];

            var planned = await RunRestoreAsync(dir, full.BackupId, prefix, [.. clean, "--dry-run"]);

            Assert.True(planned.Exit == 0, planned.Error);
            Assert.Contains("Would clean: Users, Clients", planned.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("Cleaned:", planned.Output, StringComparison.Ordinal);
            Assert.Equal(["u1", "u2"], await KeysAsync(users));
            Assert.Equal(["app-new"], await KeysAsync(clients));

            var done = await RunRestoreAsync(dir, full.BackupId, prefix, clean);

            Assert.True(done.Exit == 0, done.Error);
            Assert.Contains("Cleaned: Users, Clients", done.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("Would clean", done.Output, StringComparison.Ordinal);
            Assert.Equal(["u1"], await KeysAsync(users));
            Assert.Empty(await KeysAsync(clients));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_dry_run_refuses_a_clean_restore_the_real_run_refuses()
    {
        var prefix = $"rt{Guid.NewGuid():N}";
        var users = await TableAsync($"{prefix}Users");
        await users.AddEntityAsync(new TableEntity("u1", "profile"));
        var dir = Path.Combine(Path.GetTempPath(), $"rt{Guid.NewGuid():N}");
        try
        {
            var full = await new BackupService(_svc, new FileSystemBackupTarget(dir),
                new BackupOptions { TablePrefix = prefix, Gzip = false, Tables = ["Users"] }).RunAsync();
            string[] clean = ["--mode", "clean", "--allow-unauthenticated-manifest"];

            var real = await RunRestoreAsync(dir, full.BackupId, prefix, clean);
            var planned = await RunRestoreAsync(dir, full.BackupId, prefix, [.. clean, "--dry-run"]);

            Assert.True(real.Exit == 1, real.Output + real.Error);
            Assert.True(planned.Exit == 1, planned.Output + planned.Error);
            Assert.Contains("Refusing a Clean restore with no CleanEnvPrefix", planned.Error, StringComparison.Ordinal);
            Assert.Equal(real.Error, planned.Error);
            Assert.Equal(["u1"], await KeysAsync(users));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_plaintext_tombstone_file_in_an_encrypted_backup_needs_allow_unencrypted()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var prefix = $"rt{Guid.NewGuid():N}";
        var users = await TableAsync($"{prefix}Users");
        var log = await TableAsync($"{prefix}Tombstones");
        await users.AddEntityAsync(new TableEntity("u1", "profile"));
        await users.AddEntityAsync(new TableEntity("u2", "profile"));
        var dir = Path.Combine(Path.GetTempPath(), $"rt{Guid.NewGuid():N}");
        try
        {
            var target = new FileSystemBackupTarget(dir);
            BackupOptions Options(bool incremental) => new()
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Users"], EncryptionKey = kek,
                Incremental = incremental, WatermarkSkewMargin = TimeSpan.Zero,
            };
            var full = await new BackupService(_svc, target, Options(false)).RunAsync();
            await users.DeleteEntityAsync("u2", "profile");
            await new TableChangeWriter(log).WriteAsync("Users", "u2", "profile");
            var incr = await new BackupService(_svc, target, Options(true)).RunAsync();
            await MakeTombstoneFilePlaintextAsync(dir, incr.BackupId, kek);

            var restorePrefix = $"rtr{Guid.NewGuid():N}";
            string[] keys = ["--encryption-key", Convert.ToBase64String(kek), "--allow-unauthenticated-manifest"];
            var first = await RunRestoreAsync(dir, full.BackupId, restorePrefix, keys);
            Assert.True(first.Exit == 0, first.Error);
            var restored = await TableAsync($"{restorePrefix}Users");

            var refused = await RunRestoreAsync(dir, incr.BackupId, restorePrefix, keys);

            Assert.NotEqual(0, refused.Exit);
            Assert.Contains("'_tombstones.jsonl'", refused.Error, StringComparison.Ordinal);
            Assert.Contains("--allow-unencrypted", refused.Error, StringComparison.Ordinal);
            Assert.Equal(["u1", "u2"], await KeysAsync(restored));

            var allowed = await RunRestoreAsync(dir, incr.BackupId, restorePrefix, [.. keys, "--allow-unencrypted"]);

            Assert.True(allowed.Exit == 0, allowed.Error);
            Assert.Equal(["u1"], await KeysAsync(restored));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    /// <summary>The tombstone file as it was written before it was encrypted, with its hash in the manifest.</summary>
    private static async Task MakeTombstoneFilePlaintextAsync(string dir, string backupId, byte[] kek)
    {
        const string name = "_tombstones.jsonl";
        var path = Path.Combine(dir, backupId, name);
        var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(backupId))!;

        var contentKey = BackupEncryption.UnwrapKey(manifest.WrappedContentKey!, kek);
        var plain = new MemoryStream();
        await using (var decrypting = BackupEncryption.Decrypt(
                         new MemoryStream(await File.ReadAllBytesAsync(path)), contentKey, name))
            await decrypting.CopyToAsync(plain);
        await File.WriteAllBytesAsync(path, plain.ToArray());

        manifest.FileHashes[name] = Convert.ToHexStringLower(SHA256.HashData(plain.ToArray()));
        await new FileSystemBackupTarget(dir).WriteManifestAsync(backupId, manifest);
    }
}
