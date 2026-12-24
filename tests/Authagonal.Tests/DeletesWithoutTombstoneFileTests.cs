using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A backup whose manifest records deletes and holds no tombstone file is refused by the merge and by every mode
/// of restore before anything changes.
/// </summary>
[Collection("Azurite")]
public class DeletesWithoutTombstoneFileTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient Table(string name)
    {
        var c = _svc.GetTableClient(name);
        c.CreateIfNotExists();
        return c;
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"dwt{Guid.NewGuid():N}");

    private static void DeleteDir(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private sealed record Chain(string Dir, string Prefix, string FullId, string IncrId, TableClient Users);

    /// <summary>
    /// A full holding two users, and an incremental that captured a delete of the second, and optionally a change
    /// to the first, then lost its tombstone file.
    /// </summary>
    private async Task<Chain> ChainWithLostTombstoneFileAsync(bool changeFirst = true, bool hashed = false)
    {
        var prefix = $"dwt{Guid.NewGuid():N}";
        var users = Table($"{prefix}Users");
        await users.AddEntityAsync(new TableEntity("u1", "profile") { ["Name"] = "FULL" });
        await users.AddEntityAsync(new TableEntity("u2", "profile"));
        var log = Table($"{prefix}Tombstones");

        var dir = NewDir();
        var target = new FileSystemBackupTarget(dir);
        BackupOptions Options(bool incremental) => new()
        {
            TablePrefix = prefix, Gzip = false, Tables = ["Users"], Incremental = incremental,
            WatermarkSkewMargin = TimeSpan.Zero,
        };
        var full = await new BackupService(_svc, target, Options(false)).RunAsync();
        await Task.Delay(250);
        if (changeFirst)
            await users.UpsertEntityAsync(new TableEntity("u1", "profile") { ["Name"] = "BACKUP" });
        await users.DeleteEntityAsync("u2", "profile");
        await log.AddEntityAsync(new TableEntity("Users", "u2|profile")
        {
            ["Op"] = "D", ["OrigPK"] = "u2", ["OrigRK"] = "profile", ["DeletedAt"] = DateTimeOffset.UtcNow,
        });
        var incr = await new BackupService(_svc, target, Options(true)).RunAsync();
        Assert.Equal(1, incr.TombstoneCount);

        File.Delete(Path.Combine(dir, incr.BackupId, "_tombstones.jsonl"));
        if (!hashed)
        {
            var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(incr.BackupId))!;
            manifest.FileHashes.Clear();
            await target.WriteManifestAsync(incr.BackupId, manifest);
        }

        // The target as the full left it, then changed.
        await users.UpsertEntityAsync(new TableEntity("u1", "profile") { ["Name"] = "LIVE" });
        await users.UpsertEntityAsync(new TableEntity("u2", "profile"));
        return new Chain(dir, prefix, full.BackupId, incr.BackupId, users);
    }

    private static void AssertDeletesMissing(Exception ex, string backupId)
    {
        Assert.Contains("deletes are missing", ex.Message, StringComparison.Ordinal);
        Assert.Contains(backupId, ex.Message, StringComparison.Ordinal);
    }

    private static async Task AssertUnchangedAsync(TableClient users)
    {
        Assert.Equal("LIVE", (await users.GetEntityAsync<TableEntity>("u1", "profile")).Value.GetString("Name"));
        Assert.True((await users.GetEntityIfExistsAsync<TableEntity>("u2", "profile")).HasValue);
    }

    private RestoreService Restore(Chain chain, RestoreMode mode, Action<RestoreOptions>? configure = null)
    {
        var options = new RestoreOptions
        {
            TablePrefix = chain.Prefix, Mode = mode, AllowCleanAllEnvs = true, AllowCleanFromIncremental = true,
            AllowUnverified = true, AllowUnauthenticatedManifest = true,
        };
        configure?.Invoke(options);
        return new RestoreService(_svc, new FileSystemBackupSource(chain.Dir), options);
    }

    [Theory]
    [InlineData(RestoreMode.Upsert, false)]
    [InlineData(RestoreMode.Merge, false)]
    [InlineData(RestoreMode.Clean, false)]
    [InlineData(RestoreMode.Upsert, true)]
    public async Task A_restore_in_any_mode_is_refused_before_anything_changes(RestoreMode mode, bool dryRun)
    {
        var chain = await ChainWithLostTombstoneFileAsync();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Restore(chain, mode, o => o.DryRun = dryRun).RunAsync(chain.IncrId));

            Assert.Contains("deletes are missing", ex.Message, StringComparison.Ordinal);
            await AssertUnchangedAsync(chain.Users);
        }
        finally { DeleteDir(chain.Dir); }
    }

    [Fact]
    public async Task A_restore_of_an_incremental_holding_only_deletes_is_refused()
    {
        var chain = await ChainWithLostTombstoneFileAsync(changeFirst: false);
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Restore(chain, RestoreMode.Upsert).RunAsync(chain.IncrId));

            Assert.Contains("deletes are missing", ex.Message, StringComparison.Ordinal);
        }
        finally { DeleteDir(chain.Dir); }
    }

    [Fact]
    public async Task A_restore_with_verification_off_is_refused_even_when_hashes_are_recorded()
    {
        var chain = await ChainWithLostTombstoneFileAsync(hashed: true);
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Restore(chain, RestoreMode.Upsert, o => o.VerifyIntegrity = false).RunAsync(chain.IncrId));

            Assert.Contains("deletes are missing", ex.Message, StringComparison.Ordinal);
            await AssertUnchangedAsync(chain.Users);
        }
        finally { DeleteDir(chain.Dir); }
    }

    [Fact]
    public async Task The_rows_can_still_be_restored_with_deletes_turned_off()
    {
        var chain = await ChainWithLostTombstoneFileAsync();
        try
        {
            var result = await Restore(chain, RestoreMode.Upsert, o => o.ApplyTombstones = false)
                .RunAsync(chain.IncrId);

            Assert.Equal(1, result.TotalRestored);
        }
        finally { DeleteDir(chain.Dir); }
    }

    [Fact]
    public async Task A_rollup_is_refused_before_it_writes_anything()
    {
        var chain = await ChainWithLostTombstoneFileAsync();
        var output = NewDir();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(chain.Dir), new FileSystemBackupTarget(output))
                    .RollupAsync(chain.FullId, [chain.IncrId], gzip: false, newBackupId: "rolled"));

            AssertDeletesMissing(ex, chain.IncrId);
            Assert.False(Directory.Exists(output));
        }
        finally { DeleteDir(chain.Dir); DeleteDir(output); }
    }

    [Fact]
    public async Task A_rollup_and_clean_is_refused_and_keeps_its_inputs()
    {
        var chain = await ChainWithLostTombstoneFileAsync();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(chain.Dir), new FileSystemBackupTarget(chain.Dir))
                    .RollupAndCleanAsync(chain.FullId, [chain.IncrId], gzip: false, newBackupId: "rolled"));

            AssertDeletesMissing(ex, chain.IncrId);
            Assert.True(Directory.Exists(Path.Combine(chain.Dir, chain.FullId)));
            Assert.True(Directory.Exists(Path.Combine(chain.Dir, chain.IncrId)));
            Assert.False(Directory.Exists(Path.Combine(chain.Dir, "rolled")));
        }
        finally { DeleteDir(chain.Dir); }
    }

    [Fact]
    public async Task A_callback_merge_is_refused_before_any_table_is_handed_over()
    {
        var chain = await ChainWithLostTombstoneFileAsync();
        try
        {
            var handed = new List<string>();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new MergeService(new FileSystemBackupSource(chain.Dir)).MergeToCallbackAsync(
                    chain.FullId, [chain.IncrId],
                    (table, _) => { handed.Add(table); return Task.CompletedTask; }));

            AssertDeletesMissing(ex, chain.IncrId);
            Assert.Empty(handed);
        }
        finally { DeleteDir(chain.Dir); }
    }
}
