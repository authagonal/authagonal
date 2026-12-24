using System.Security.Cryptography;
using System.Text;
using Authagonal.AzureProvider.Stores;
using Authagonal.Backup;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A key deleted and then recreated between two backups. The stores that record deletes only leave the
/// tombstone beside the recreated row in the same incremental, and restoring it must keep the row, as
/// rolling the chain up does.
/// </summary>
[Collection("Azurite")]
public class RestoreRecreatedRowTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient Table(string name)
    {
        var c = _svc.GetTableClient(name);
        c.CreateIfNotExists();
        return c;
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"rr{Guid.NewGuid():N}");

    private static void DeleteDir(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private RestoreService Restore(string dir, string prefix, RestoreMode mode = RestoreMode.Upsert, bool dryRun = false)
        => new(_svc, new FileSystemBackupSource(dir), new RestoreOptions
        {
            TablePrefix = prefix,
            AllowUnauthenticatedManifest = true,
            Mode = mode,
            DryRun = dryRun,
        });

    private Task<BackupManifest> BackupAsync(string dir, string prefix, bool incremental = false)
        => new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
        {
            TablePrefix = prefix,
            Gzip = false,
            Incremental = incremental,
            WatermarkSkewMargin = TimeSpan.Zero,
        }).RunAsync();

    [Fact]
    public async Task Client_deleted_then_recreated_survives_full_then_incremental_restore()
    {
        var prefix = $"g15c{Guid.NewGuid():N}";
        var log = Table($"{prefix}Tombstones");
        var store = new TableClientStore(Table($"{prefix}Clients"), EnvPartitioner.Live, new TableChangeWriter(log));

        await store.UpsertAsync(new OAuthClient { ClientId = "app1", ClientName = "v1" });

        var dir = NewDir();
        try
        {
            var full = await BackupAsync(dir, prefix);

            await store.DeleteAsync("app1");
            await Task.Delay(250);
            await store.UpsertAsync(new OAuthClient { ClientId = "app1", ClientName = "v2" });
            Assert.NotNull(await store.GetAsync("app1")); // live at backup time

            var incr = await BackupAsync(dir, prefix, incremental: true);

            var restorePrefix = $"g15cr{Guid.NewGuid():N}";
            var restore = Restore(dir, restorePrefix);
            await restore.RunAsync(full.BackupId);
            // Sanity: the full restore alone carries app1 (so a later absence is the incremental's doing).
            Assert.True((await Table($"{restorePrefix}Clients").GetEntityIfExistsAsync<TableEntity>("app1", "config")).HasValue);
            await restore.RunAsync(incr.BackupId);

            var restored = await Table($"{restorePrefix}Clients").GetEntityIfExistsAsync<TableEntity>("app1", "config");
            Assert.True(restored.HasValue, "app1 existed (recreated) at incremental backup time but is gone after full+incremental restore");
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task User_deleted_then_recreated_survives_full_then_incremental_restore()
    {
        var prefix = $"g15u{Guid.NewGuid():N}";
        var log = Table($"{prefix}Tombstones");
        var store = new TableUserStore(
            Table($"{prefix}Users"), Table($"{prefix}UserEmails"), Table($"{prefix}UserLogins"),
            Table($"{prefix}UserExternalIds"), Table($"{prefix}UserFirstNames"), Table($"{prefix}UserLastNames"),
            EnvPartitioner.Live, tombstoneWriter: new TableChangeWriter(log));

        await store.CreateAsync(new AuthUser { Id = "u1", Email = "a@x.test", NormalizedEmail = "A@X.TEST" });

        var dir = NewDir();
        try
        {
            var full = await BackupAsync(dir, prefix);

            await store.DeleteAsync("u1");
            await Task.Delay(250);
            await store.CreateAsync(new AuthUser { Id = "u1", Email = "a@x.test", NormalizedEmail = "A@X.TEST" });

            var incr = await BackupAsync(dir, prefix, incremental: true);

            var restorePrefix = $"g15ur{Guid.NewGuid():N}";
            var restore = Restore(dir, restorePrefix);
            await restore.RunAsync(full.BackupId);
            await restore.RunAsync(incr.BackupId);

            Assert.True((await Table($"{restorePrefix}Users").GetEntityIfExistsAsync<TableEntity>("u1", "profile")).HasValue);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Rollup_and_chain_restore_agree_on_a_recreated_client()
    {
        var prefix = $"g15m{Guid.NewGuid():N}";
        var store = new TableClientStore(Table($"{prefix}Clients"), EnvPartitioner.Live, new TableChangeWriter(Table($"{prefix}Tombstones")));
        await store.UpsertAsync(new OAuthClient { ClientId = "app1", ClientName = "v1" });

        var dir = NewDir();
        try
        {
            var full = await BackupAsync(dir, prefix);
            await store.DeleteAsync("app1");
            await Task.Delay(250);
            await store.UpsertAsync(new OAuthClient { ClientId = "app1", ClientName = "v2" });
            var incr = await BackupAsync(dir, prefix, incremental: true);

            var source = new FileSystemBackupSource(dir);
            var rolled = await new RollupService(source, new FileSystemBackupTarget(dir))
                .RollupAsync(full.BackupId, [incr.BackupId], gzip: false, newBackupId: "rolled");

            var rollPrefix = $"g15mr{Guid.NewGuid():N}";
            await Restore(dir, rollPrefix).RunAsync(rolled.BackupId);
            var chainPrefix = $"g15mc{Guid.NewGuid():N}";
            var chain = Restore(dir, chainPrefix);
            await chain.RunAsync(full.BackupId);
            await chain.RunAsync(incr.BackupId);

            var inRollup = (await Table($"{rollPrefix}Clients").GetEntityIfExistsAsync<TableEntity>("app1", "config")).HasValue;
            var inChain = (await Table($"{chainPrefix}Clients").GetEntityIfExistsAsync<TableEntity>("app1", "config")).HasValue;
            Assert.Equal(inRollup, inChain);
            Assert.True(inRollup);
        }
        finally { DeleteDir(dir); }
    }

    // -----------------------------------------------------------------------
    // Every store that records a delete and no upsert
    // -----------------------------------------------------------------------

    /// <summary>One key in one store: write it with a marker value, delete it, read the marker back.</summary>
    private sealed record StoreCase(
        string TableName, Func<string, Task> Create, Func<Task> Delete, Func<Task<string?>> Read);

    private StoreCase Case(string tableName, string prefix)
    {
        var table = Table(prefix + tableName);
        var log = new TableChangeWriter(Table($"{prefix}Tombstones"));
        var env = EnvPartitioner.Live;

        switch (tableName)
        {
            case "Clients":
            {
                var store = new TableClientStore(table, env, log);
                return new(tableName,
                    v => store.UpsertAsync(new OAuthClient { ClientId = "app1", ClientName = v }),
                    () => store.DeleteAsync("app1"),
                    async () => (await store.GetAsync("app1"))?.ClientName);
            }
            case "Roles":
            {
                var store = new TableRoleStore(table, env, log);
                return new(tableName,
                    v => store.CreateAsync(new Role { Id = "r1", Name = v }),
                    () => store.DeleteAsync("r1"),
                    async () => (await store.GetAsync("r1"))?.Name);
            }
            case "Scopes":
            {
                var store = new TableScopeStore(table, env, log);
                return new(tableName,
                    v => store.CreateAsync(new Scope { Name = "api", DisplayName = v }),
                    () => store.DeleteAsync("api"),
                    async () => (await store.GetAsync("api"))?.DisplayName);
            }
            case "SsoDomains":
            {
                var store = new TableSsoDomainStore(table, env, log);
                return new(tableName,
                    v => store.UpsertAsync(new SsoDomain
                    {
                        Domain = "x.test", ProviderType = "Saml", ConnectionId = v, Scheme = "saml",
                    }),
                    () => store.DeleteAsync("x.test"),
                    async () => (await store.GetAsync("x.test"))?.ConnectionId);
            }
            case "SamlProviders":
            {
                var store = new TableSamlProviderStore(table, env, log);
                return new(tableName,
                    v => store.UpsertAsync(new SamlProviderConfig { ConnectionId = "c1", ConnectionName = v }),
                    () => store.DeleteAsync("c1"),
                    async () => (await store.GetAsync("c1"))?.ConnectionName);
            }
            case "OidcProviders":
            {
                var store = new TableOidcProviderStore(table, env, log);
                return new(tableName,
                    v => store.UpsertAsync(new OidcProviderConfig { ConnectionId = "c1", ConnectionName = v }),
                    () => store.DeleteAsync("c1"),
                    async () => (await store.GetAsync("c1"))?.ConnectionName);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(tableName), tableName, null);
        }
    }

    [Theory]
    [InlineData("Clients", false)]
    [InlineData("Clients", true)]
    [InlineData("Roles", false)]
    [InlineData("Roles", true)]
    [InlineData("Scopes", false)]
    [InlineData("Scopes", true)]
    [InlineData("SsoDomains", false)]
    [InlineData("SsoDomains", true)]
    [InlineData("SamlProviders", false)]
    [InlineData("SamlProviders", true)]
    [InlineData("OidcProviders", false)]
    [InlineData("OidcProviders", true)]
    public async Task Chain_restore_and_rollup_end_in_the_state_at_backup_time(string tableName, bool deletedAgain)
    {
        var prefix = $"rrs{Guid.NewGuid():N}";
        var source = Case(tableName, prefix);
        await source.Create("v1");

        var dir = NewDir();
        try
        {
            var full = await BackupAsync(dir, prefix);

            await source.Delete();
            await Task.Delay(250);
            await source.Create("v2");
            if (deletedAgain)
            {
                await Task.Delay(250);
                await source.Delete();
            }

            var incr = await BackupAsync(dir, prefix, incremental: true);
            var expected = deletedAgain ? null : "v2";

            var chainPrefix = $"rrc{Guid.NewGuid():N}";
            var chained = Case(tableName, chainPrefix);
            var restore = Restore(dir, chainPrefix);
            await restore.RunAsync(full.BackupId);
            Assert.Equal("v1", await chained.Read());
            var incrResult = await restore.RunAsync(incr.BackupId);
            Assert.Equal(expected, await chained.Read());
            Assert.Equal(deletedAgain ? 1 : 0, incrResult.TombstonesApplied);

            var rolled = await new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir))
                .RollupAsync(full.BackupId, [incr.BackupId], gzip: false, newBackupId: "rolled");
            var rollPrefix = $"rrr{Guid.NewGuid():N}";
            var rolledCase = Case(tableName, rollPrefix);
            await Restore(dir, rollPrefix).RunAsync(rolled.BackupId);
            Assert.Equal(expected, await rolledCase.Read());
        }
        finally { DeleteDir(dir); }
    }

    // -----------------------------------------------------------------------
    // The rule itself, on a hand-written archive so the timestamps are exact
    // -----------------------------------------------------------------------

    private static readonly DateTimeOffset RowTime = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static async Task WriteBackupAsync(string dir, string backupId, string mode, params (string File, string[] Lines)[] files)
    {
        var target = new FileSystemBackupTarget(dir);
        var manifest = new BackupManifest
        {
            BackupId = backupId,
            BackupTimestamp = RowTime,
            Mode = mode,
            Watermark = mode == "incremental" ? RowTime : null,
        };
        foreach (var (file, lines) in files)
        {
            var bytes = Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")));
            await using (var stream = await target.OpenWriteAsync(backupId, file))
                await stream.WriteAsync(bytes);
            manifest.FileHashes[file] = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!file.StartsWith('_'))
                manifest.Tables[Path.GetFileNameWithoutExtension(file)] = new TableBackupInfo { EntityCount = lines.Length };
        }

        await target.WriteManifestAsync(backupId, manifest);
    }

    private static string Row(string pk, string name, DateTimeOffset timestamp)
        => $$"""{"@v":2,"PartitionKey":"{{pk}}","RowKey":"config","Timestamp":"{{timestamp:O}}","ClientName":"{{name}}"}""";

    private static string Delete(string pk, DateTimeOffset at)
        => $$"""{"Table":"Clients","PartitionKey":"{{pk}}","RowKey":"config","DeletedAt":"{{at:O}}"}""";

    [Fact]
    public async Task Only_a_row_written_after_its_delete_is_kept_and_equal_times_delete()
    {
        var dir = NewDir();
        try
        {
            await WriteBackupAsync(dir, "full", "full", ("Clients.jsonl", []));
            await WriteBackupAsync(dir, "incr", "incremental",
                ("Clients.jsonl",
                [
                    Row("later", "kept", RowTime),
                    Row("same", "gone", RowTime),
                    Row("earlier", "gone", RowTime),
                ]),
                ("_tombstones.jsonl",
                [
                    Delete("later", RowTime.AddTicks(-1)),
                    Delete("same", RowTime),
                    Delete("earlier", RowTime.AddTicks(1)),
                ]));

            var chainPrefix = $"rre{Guid.NewGuid():N}";
            var result = await Restore(dir, chainPrefix).RunAsync("incr");

            Assert.Equal(2, result.TombstonesApplied);
            Assert.Equal(["later"], await KeysAsync(chainPrefix));

            await new MergeService(new FileSystemBackupSource(dir)).MergeToTargetAsync(
                "full", ["incr"], new FileSystemBackupTarget(dir), gzip: false, newBackupId: "rolled");
            var rollPrefix = $"rrf{Guid.NewGuid():N}";
            await Restore(dir, rollPrefix).RunAsync("rolled");

            Assert.Equal(["later"], await KeysAsync(rollPrefix));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Merge_mode_does_not_carry_columns_of_the_deleted_row_into_the_recreated_one()
    {
        var dir = NewDir();
        try
        {
            await WriteBackupAsync(dir, "incr", "incremental",
                ("Clients.jsonl", [Row("recreated", "v2", RowTime), Row("changed", "v2", RowTime)]),
                ("_tombstones.jsonl", [Delete("recreated", RowTime.AddMinutes(-1))]));

            var prefix = $"rrg{Guid.NewGuid():N}";
            var clients = Table($"{prefix}Clients");
            await clients.AddEntityAsync(new TableEntity("recreated", "config") { ["ClientUri"] = "old" });
            await clients.AddEntityAsync(new TableEntity("changed", "config") { ["ClientUri"] = "old" });

            await Restore(dir, prefix, RestoreMode.Merge).RunAsync("incr");

            var recreated = (await clients.GetEntityAsync<TableEntity>("recreated", "config")).Value;
            Assert.False(recreated.ContainsKey("ClientUri"));
            var changed = (await clients.GetEntityAsync<TableEntity>("changed", "config")).Value;
            Assert.Equal("old", changed.GetString("ClientUri"));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Dry_run_counts_only_the_deletes_a_restore_would_make()
    {
        var dir = NewDir();
        try
        {
            await WriteBackupAsync(dir, "incr", "incremental",
                ("Clients.jsonl", [Row("recreated", "v2", RowTime)]),
                ("_tombstones.jsonl",
                    [Delete("recreated", RowTime.AddMinutes(-1)), Delete("gone", RowTime)]));

            var result = await Restore(dir, $"rrh{Guid.NewGuid():N}", dryRun: true).RunAsync("incr");

            Assert.Equal(1, result.TombstonesApplied);
        }
        finally { DeleteDir(dir); }
    }

    private async Task<string[]> KeysAsync(string prefix)
    {
        var keys = new List<string>();
        await foreach (var row in Table($"{prefix}Clients").QueryAsync<TableEntity>()) keys.Add(row.PartitionKey);
        return [.. keys.Order(StringComparer.Ordinal)];
    }
}
