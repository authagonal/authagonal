using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The whole archive is verified before the target is touched, so a failure in any file of it leaves every
/// table as it was.
/// </summary>
[Collection("Azurite")]
public class RestoreVerifiesBeforeWritingTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient Table(string prefix, string name)
    {
        var c = _svc.GetTableClient($"{prefix}{name}");
        c.CreateIfNotExists();
        return c;
    }

    private static async Task<List<(string Pk, string Rk, string? Name)>> Rows(TableClient t)
    {
        var rows = new List<(string, string, string?)>();
        await foreach (var e in t.QueryAsync<TableEntity>())
            rows.Add((e.PartitionKey, e.RowKey, e.GetString("Name")));
        return rows;
    }

    private static string Dump(List<(string Pk, string Rk, string? Name)> rows)
        => "[" + string.Join("; ", rows.Select(r => $"{r.Pk}/{r.Rk}={r.Name}")) + "]";

    [Theory]
    [InlineData(RestoreMode.Clean, false)]
    [InlineData(RestoreMode.Upsert, false)]
    [InlineData(RestoreMode.Clean, true)]
    public async Task A_hash_failure_on_a_later_file_leaves_the_target_untouched(RestoreMode mode, bool encrypted)
    {
        var prefix = $"at{Guid.NewGuid():N}";
        var kek = encrypted ? RandomNumberGenerator.GetBytes(32) : null;
        var clients = Table(prefix, "Clients");
        var users = Table(prefix, "Users");
        await clients.AddEntityAsync(new TableEntity("b1", "profile") { ["Name"] = "BACKUP" });
        await users.AddEntityAsync(new TableEntity("b1", "profile") { ["Name"] = "BACKUP" });

        var dir = Path.Combine(Path.GetTempPath(), $"at{Guid.NewGuid():N}");
        try
        {
            var manifest = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Clients", "Users"], EncryptionKey = kek,
            }).RunAsync();

            // Which of the two data files does restore reach first? Ask the same source restore asks.
            var source = new FileSystemBackupSource(dir);
            var order = (await source.ListFilesAsync(manifest.BackupId))
                .Where(f => f.StartsWith("Clients.") || f.StartsWith("Users.")).ToList();
            Assert.Equal(2, order.Count);
            var earlierTable = order[0].Split('.')[0];
            var laterFile = order[1];

            // One flipped byte in the LATER file; the manifest is left alone, so its hash no longer matches.
            var path = Path.Combine(dir, manifest.BackupId, laterFile);
            var bytes = await File.ReadAllBytesAsync(path);
            bytes[bytes.Length / 2] ^= 0x01;
            await File.WriteAllBytesAsync(path, bytes);

            // Target state at restore time: the backed-up row has since changed, and a sentinel exists
            // that is not in the backup, in BOTH tables (so the earlier one is covered whichever it is).
            foreach (var t in new[] { clients, users })
            {
                await t.UpsertEntityAsync(new TableEntity("b1", "profile") { ["Name"] = "LIVE" }, TableUpdateMode.Replace);
                await t.AddEntityAsync(new TableEntity("sentinel", "row") { ["Name"] = "SENTINEL" });
            }
            var earlier = earlierTable == "Clients" ? clients : users;
            var before = await Rows(earlier);

            var restore = new RestoreService(_svc, source, new RestoreOptions
            {
                TablePrefix = prefix,
                Mode = mode,
                AllowCleanAllEnvs = true,
                AllowUnauthenticatedManifest = true,
                EncryptionKey = kek,
            });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => restore.RunAsync(manifest.BackupId));
            Assert.Contains("hash does not match", ex.Message);

            var after = await Rows(earlier);
            var diag = $"order={string.Join(",", order)} earlier={earlierTable} mode={mode} encrypted={encrypted}"
                       + $"\n  earlier table before restore: {Dump(before)}"
                       + $"\n  earlier table after  restore: {Dump(after)}";
            Assert.True(
                Dump(before.OrderBy(r => r.Pk).ToList()) == Dump(after.OrderBy(r => r.Pk).ToList()),
                "a refused restore changed the target. " + diag);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    /// <summary>
    /// The hash is valid (manifest re-hashed, as an unauthenticated-manifest tamperer or a buggy writer
    /// would), but a line in the file is not JSON.
    /// </summary>
    [Fact]
    public async Task A_malformed_line_mid_file_does_not_leave_a_wiped_table()
    {
        var prefix = $"am{Guid.NewGuid():N}";
        var clients = Table(prefix, "Clients");
        await clients.AddEntityAsync(new TableEntity("b1", "profile") { ["Name"] = "BACKUP" });

        var dir = Path.Combine(Path.GetTempPath(), $"am{Guid.NewGuid():N}");
        try
        {
            var manifest = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Clients"],
            }).RunAsync();

            var file = Path.Combine(dir, manifest.BackupId, "Clients.jsonl");
            var good = (await File.ReadAllLinesAsync(file)).First(l => l.Length > 0);
            var content = good + "\n{not json\n";
            await File.WriteAllTextAsync(file, content);

            var mpath = Path.Combine(dir, manifest.BackupId, "_manifest.json");
            var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(mpath))!;
            var hashes = node["FileHashes"] ?? node["fileHashes"];
            Assert.NotNull(hashes);
            hashes!["Clients.jsonl"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
            await File.WriteAllTextAsync(mpath, node.ToJsonString());

            await clients.UpsertEntityAsync(new TableEntity("b1", "profile") { ["Name"] = "LIVE" }, TableUpdateMode.Replace);
            await clients.AddEntityAsync(new TableEntity("sentinel", "row") { ["Name"] = "SENTINEL" });
            var before = Dump((await Rows(clients)).OrderBy(r => r.Pk).ToList());

            var restore = new RestoreService(_svc, new FileSystemBackupSource(dir), new RestoreOptions
            {
                TablePrefix = prefix, Mode = RestoreMode.Clean, AllowCleanAllEnvs = true,
                AllowUnauthenticatedManifest = true,
            });

            await Assert.ThrowsAnyAsync<JsonException>(() => restore.RunAsync(manifest.BackupId));

            var after = Dump((await Rows(clients)).OrderBy(r => r.Pk).ToList());
            Assert.True(before == after, $"a failed restore changed the target.\n  before: {before}\n  after:  {after}");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"rv{Guid.NewGuid():N}");

    private static void DeleteDir(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static RestoreOptions Upsert(string prefix) => new()
    {
        TablePrefix = prefix, Mode = RestoreMode.Upsert, AllowUnauthenticatedManifest = true,
    };

    /// <summary>One row each in Users, Clients and Grants, backed up.</summary>
    private async Task<(string Dir, string Prefix, string BackupId)> ThreeTablesAsync()
    {
        var prefix = $"rv{Guid.NewGuid():N}";
        foreach (var name in new[] { "Users", "Clients", "Grants" })
            await Table(prefix, name).AddEntityAsync(new TableEntity("b1", "profile") { ["Name"] = "BACKUP" });

        var dir = NewDir();
        var manifest = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
        {
            TablePrefix = prefix, Gzip = false, Tables = ["Users", "Clients", "Grants"],
        }).RunAsync();
        return (dir, prefix, manifest.BackupId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refusal_names_the_file_and_says_nothing_was_changed(bool dryRun)
    {
        var (dir, prefix, backupId) = await ThreeTablesAsync();
        try
        {
            await File.AppendAllTextAsync(Path.Combine(dir, backupId, "Grants.jsonl"), "{}\n");
            var options = Upsert(prefix);
            options.DryRun = dryRun;

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RestoreService(_svc, new FileSystemBackupSource(dir), options).RunAsync(backupId));

            Assert.StartsWith("Restore refused before anything was changed: 'Grants.jsonl'", ex.Message);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_line_that_is_not_a_row_is_refused_with_its_line_number()
    {
        var (dir, prefix, backupId) = await ThreeTablesAsync();
        try
        {
            await File.AppendAllTextAsync(Path.Combine(dir, backupId, "Grants.jsonl"), "{\"Name\":\"no keys\"}\n");
            var options = Upsert(prefix);
            options.VerifyIntegrity = false;

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RestoreService(_svc, new FileSystemBackupSource(dir), options).RunAsync(backupId));

            Assert.Contains("'Grants.jsonl' failed verification. Line 2:", ex.Message);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task An_unreadable_manifest_is_refused_by_name()
    {
        var (dir, prefix, backupId) = await ThreeTablesAsync();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, backupId, "_manifest.json"), "{not json");

            var ex = await Assert.ThrowsAnyAsync<JsonException>(
                () => new RestoreService(_svc, new FileSystemBackupSource(dir), Upsert(prefix)).RunAsync(backupId));

            Assert.StartsWith("Restore refused before anything was changed: '_manifest.json'", ex.Message);
        }
        finally { DeleteDir(dir); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bad_tombstone_file_is_refused_before_any_row_is_written(bool hashRecorded)
    {
        var prefix = $"rt{Guid.NewGuid():N}";
        var clients = Table(prefix, "Clients");
        await clients.AddEntityAsync(new TableEntity("b1", "profile") { ["Name"] = "BACKUP" });

        var dir = NewDir();
        try
        {
            var manifest = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Clients"],
            }).RunAsync();

            var content = "{\"Table\":\"Clients\"}\n";
            await File.WriteAllTextAsync(Path.Combine(dir, manifest.BackupId, "_tombstones.jsonl"), content);
            if (hashRecorded)
            {
                var target = new FileSystemBackupTarget(dir);
                manifest.FileHashes["_tombstones.jsonl"] =
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
                manifest.TombstoneCount = 1;
                await target.WriteManifestAsync(manifest.BackupId, manifest);
            }

            await clients.UpsertEntityAsync(new TableEntity("b1", "profile") { ["Name"] = "LIVE" }, TableUpdateMode.Replace);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RestoreService(_svc, new FileSystemBackupSource(dir), Upsert(prefix)).RunAsync(manifest.BackupId));

            Assert.StartsWith("Restore refused before anything was changed: '_tombstones.jsonl'", ex.Message);
            Assert.Equal("LIVE", (await Rows(clients)).Single().Name);
        }
        finally { DeleteDir(dir); }
    }

    [Theory]
    [InlineData("Users.jsonl.gz")]
    [InlineData("_tombstones.jsonl")]
    public async Task A_file_the_source_lists_and_cannot_open_is_refused(string fileName)
    {
        var (dir, prefix, backupId) = await ThreeTablesAsync();
        try
        {
            var source = new ObservedSource(new FileSystemBackupSource(dir)) { AlsoListed = fileName };
            var options = Upsert(prefix);
            options.VerifyIntegrity = false;

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RestoreService(_svc, source, options).RunAsync(backupId));

            Assert.StartsWith($"Restore refused before anything was changed: '{fileName}'", ex.Message);
        }
        finally { DeleteDir(dir); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wrong_key_for_the_manifest_or_its_content_is_refused_by_name(bool wrongManifestKey)
    {
        var prefix = $"rk{Guid.NewGuid():N}";
        await Table(prefix, "Clients").AddEntityAsync(new TableEntity("b1", "profile"));
        var dir = NewDir();
        try
        {
            var manifest = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
            {
                TablePrefix = prefix, Tables = ["Clients"],
                EncryptionKey = RandomNumberGenerator.GetBytes(32), ManifestKey = RandomNumberGenerator.GetBytes(32),
            }).RunAsync();
            var options = Upsert(prefix);
            options.EncryptionKey = RandomNumberGenerator.GetBytes(32);
            if (wrongManifestKey) options.ManifestKey = RandomNumberGenerator.GetBytes(32);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RestoreService(_svc, new FileSystemBackupSource(dir), options).RunAsync(manifest.BackupId));

            Assert.StartsWith("Restore refused before anything was changed: '_manifest.json'", ex.Message);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Each_file_is_read_from_the_source_once()
    {
        var (dir, prefix, backupId) = await ThreeTablesAsync();
        try
        {
            var source = new ObservedSource(new FileSystemBackupSource(dir));

            await new RestoreService(_svc, source, Upsert(prefix)).RunAsync(backupId);

            Assert.Equal(["Clients.jsonl", "Grants.jsonl", "Users.jsonl"], source.Opened.Order(StringComparer.Ordinal));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Tables_are_applied_in_the_order_of_the_table_set_however_the_source_lists_them()
    {
        var (dir, prefix, backupId) = await ThreeTablesAsync();
        try
        {
            var written = new List<string>();
            var service = Intercepted(prefix, table => written.Add(table));
            var source = new ObservedSource(new FileSystemBackupSource(dir));

            await new RestoreService(service, source, Upsert(prefix)).RunAsync(backupId);

            Assert.Equal(["Users", "Clients", "Grants"], written);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_storage_failure_part_way_names_the_tables_done_in_progress_and_not_started()
    {
        var (dir, prefix, backupId) = await ThreeTablesAsync();
        try
        {
            var service = Intercepted(prefix, table =>
            {
                if (table == "Clients") throw new RequestFailedException(503, "the service is down");
            });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RestoreService(service, new FileSystemBackupSource(dir), Upsert(prefix)).RunAsync(backupId));

            Assert.StartsWith(
                "Restore failed part way through. Completed: Users. In progress (may be partly applied): Clients. "
                + "Not started: Grants.", ex.Message);
            Assert.Contains("the service is down", ex.Message);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_row_the_service_rejects_is_counted_and_the_restore_goes_on()
    {
        var (dir, prefix, backupId) = await ThreeTablesAsync();
        try
        {
            var service = Intercepted(prefix, table =>
            {
                if (table == "Clients") throw new RequestFailedException(400, "bad row");
            });

            var result = await new RestoreService(service, new FileSystemBackupSource(dir), Upsert(prefix))
                .RunAsync(backupId);

            Assert.Equal(1, result.Tables["Clients"].Errors);
            Assert.Equal(1, result.Tables["Grants"].Restored);
        }
        finally { DeleteDir(dir); }
    }

    /// <summary>A client that calls <paramref name="onRowWrite"/> with the table before each row write.</summary>
    private TableServiceClient Intercepted(string prefix, Action<string> onRowWrite)
    {
        var options = new TableClientOptions();
        options.AddPolicy(new RowWritePolicy(prefix, onRowWrite), HttpPipelinePosition.PerCall);
        return new TableServiceClient(azurite.ConnectionString, options);
    }

    private sealed class RowWritePolicy(string prefix, Action<string> onRowWrite) : HttpPipelineSynchronousPolicy
    {
        public override void OnSendingRequest(HttpMessage message)
        {
            var path = message.Request.Uri.Path;
            var start = path.IndexOf(prefix, StringComparison.Ordinal);
            var end = path.IndexOf('(');
            if (start >= 0 && end > start) onRowWrite(path[(start + prefix.Length)..end]);
        }
    }

    /// <summary>Lists files in reverse name order and records which were opened.</summary>
    private sealed class ObservedSource(IBackupSource inner) : IBackupSource
    {
        public List<string> Opened { get; } = [];
        public string? AlsoListed { get; init; }

        public async Task<IReadOnlyList<string>> ListFilesAsync(string backupId, CancellationToken ct = default)
            => [.. (await inner.ListFilesAsync(backupId, ct))
                .Concat(AlsoListed is null ? [] : [AlsoListed])
                .OrderDescending(StringComparer.Ordinal)];

        public Task<Stream?> OpenReadAsync(string backupId, string fileName, CancellationToken ct = default)
        {
            Opened.Add(fileName);
            return inner.OpenReadAsync(backupId, fileName, ct);
        }

        public Task<BackupManifest?> ReadManifestAsync(string backupId, CancellationToken ct = default)
            => inner.ReadManifestAsync(backupId, ct);

        public Task<IReadOnlyList<string>> ListBackupIdsAsync(CancellationToken ct = default)
            => inner.ListBackupIdsAsync(ct);

        public Task DeleteBackupAsync(string backupId, CancellationToken ct = default)
            => inner.DeleteBackupAsync(backupId, ct);
    }
}
