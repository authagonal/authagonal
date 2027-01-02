using System.IO.Compression;
using Authagonal.AzureProvider.Stores;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A backup whose manifest records rows for a table and holds no data file for it is refused by the merge and by
/// every mode of restore before anything changes. The merge also refuses a data file that holds more or fewer rows
/// than its manifest records.
/// </summary>
[Collection("Azurite")]
public class RowsWithoutDataFileTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient Table(string name)
    {
        var c = _svc.GetTableClient(name);
        c.CreateIfNotExists();
        return c;
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"rwf{Guid.NewGuid():N}");

    private static void DeleteDir(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    /// <summary>One user and one client, backed up, then the users' data file removed.</summary>
    private async Task<(string Dir, string Prefix, string FullId)> BackUpAndLoseUsersAsync(bool hashed)
    {
        var prefix = $"rwf{Guid.NewGuid():N}";
        await Table($"{prefix}Users").AddEntityAsync(new TableEntity("u1", "profile"));
        await Table($"{prefix}Clients").AddEntityAsync(new TableEntity("app1", "config") { ["Name"] = "BACKUP" });

        var dir = NewDir();
        var full = await new BackupService(_svc, new FileSystemBackupTarget(dir),
            new BackupOptions { TablePrefix = prefix, Gzip = false, Tables = ["Users", "Clients"] }).RunAsync();
        File.Delete(Path.Combine(dir, full.BackupId, "Users.jsonl"));
        if (!hashed) await ForgetHashesAsync(dir, full.BackupId);
        return (dir, prefix, full.BackupId);
    }

    private static async Task ForgetHashesAsync(string dir, string backupId)
    {
        var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(backupId))!;
        manifest.FileHashes.Clear();
        await new FileSystemBackupTarget(dir).WriteManifestAsync(backupId, manifest);
    }

    private static void AssertNamesUsers(Exception ex)
        => Assert.Contains("'Users'", ex.Message, StringComparison.Ordinal);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rollup_is_refused_before_it_writes_anything(bool hashed)
    {
        var (dir, _, fullId) = await BackUpAndLoseUsersAsync(hashed);
        var output = NewDir();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(output))
                    .RollupAsync(fullId, [], gzip: false, newBackupId: "rolled"));

            AssertNamesUsers(ex);
            Assert.False(Directory.Exists(output));
        }
        finally { DeleteDir(dir); DeleteDir(output); }
    }

    [Fact]
    public async Task A_rollup_and_clean_is_refused_and_keeps_its_input()
    {
        var (dir, _, fullId) = await BackUpAndLoseUsersAsync(hashed: false);
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir))
                    .RollupAndCleanAsync(fullId, [], gzip: false, newBackupId: "rolled"));

            AssertNamesUsers(ex);
            Assert.True(Directory.Exists(Path.Combine(dir, fullId)));
            Assert.False(Directory.Exists(Path.Combine(dir, "rolled")));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_callback_merge_is_refused_before_any_table_is_handed_over()
    {
        var (dir, _, fullId) = await BackUpAndLoseUsersAsync(hashed: false);
        try
        {
            var handed = new List<string>();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new MergeService(new FileSystemBackupSource(dir)).MergeToCallbackAsync(
                    fullId, [], (table, _) => { handed.Add(table); return Task.CompletedTask; }));

            AssertNamesUsers(ex);
            Assert.Empty(handed);
        }
        finally { DeleteDir(dir); }
    }

    [Theory]
    [InlineData(RestoreMode.Upsert, false)]
    [InlineData(RestoreMode.Merge, false)]
    [InlineData(RestoreMode.Clean, false)]
    [InlineData(RestoreMode.Upsert, true)]
    public async Task A_restore_in_any_mode_is_refused_before_anything_changes(RestoreMode mode, bool dryRun)
    {
        var (dir, prefix, fullId) = await BackUpAndLoseUsersAsync(hashed: false);
        try
        {
            var clients = Table($"{prefix}Clients");
            await clients.UpsertEntityAsync(new TableEntity("app1", "config") { ["Name"] = "LIVE" });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Restore(dir, prefix, mode, o => o.DryRun = dryRun).RunAsync(fullId));

            AssertNamesUsers(ex);
            Assert.Contains("--tables", ex.Message, StringComparison.Ordinal);
            Assert.Equal("LIVE",
                (await clients.GetEntityAsync<TableEntity>("app1", "config")).Value.GetString("Name"));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Restoring_the_other_tables_by_name_still_works()
    {
        var (dir, prefix, fullId) = await BackUpAndLoseUsersAsync(hashed: false);
        try
        {
            var result = await Restore(dir, prefix, RestoreMode.Upsert, o => o.Tables = ["Clients"]).RunAsync(fullId);

            Assert.Equal(1, result.TotalRestored);
        }
        finally { DeleteDir(dir); }
    }

    /// <summary>A full holding one user, and an incremental that captured a second and lost its file.</summary>
    private async Task<(string Dir, string Prefix, string FullId, string IncrId)> ChainWithLostIncrementalFileAsync()
    {
        var prefix = $"rwf{Guid.NewGuid():N}";
        var users = Table($"{prefix}Users");
        await users.AddEntityAsync(new TableEntity("u1", "profile"));
        var dir = NewDir();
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
        File.Delete(Path.Combine(dir, incr.BackupId, "Users.jsonl"));
        await ForgetHashesAsync(dir, incr.BackupId);
        return (dir, prefix, full.BackupId, incr.BackupId);
    }

    [Fact]
    public async Task A_rollup_is_refused_for_an_incremental_that_lost_its_file()
    {
        var (dir, _, fullId, incrId) = await ChainWithLostIncrementalFileAsync();
        var output = NewDir();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(output))
                    .RollupAsync(fullId, [incrId], gzip: false, newBackupId: "rolled"));

            AssertNamesUsers(ex);
            Assert.Contains(incrId, ex.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally { DeleteDir(dir); DeleteDir(output); }
    }

    [Fact]
    public async Task A_restore_of_an_incremental_that_lost_its_file_is_refused()
    {
        var (dir, prefix, _, incrId) = await ChainWithLostIncrementalFileAsync();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Restore(dir, prefix, RestoreMode.Upsert).RunAsync(incrId));

            AssertNamesUsers(ex);
        }
        finally { DeleteDir(dir); }
    }

    /// <summary>What <c>gzip</c> writes for no input.</summary>
    private static readonly byte[] EmptyGzip =
        [0x1f, 0x8b, 0x08, 0, 0, 0, 0, 0, 0, 0x03, 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>One user and one client, backed up without hashes, then the users' data file emptied.</summary>
    private async Task<(string Dir, string Prefix, string FullId)> BackUpAndEmptyUsersAsync(bool gzip = false)
    {
        var (dir, prefix, fullId) = await BackUpAndLoseUsersAsync(hashed: false);
        await File.WriteAllBytesAsync(
            Path.Combine(dir, fullId, gzip ? "Users.jsonl.gz" : "Users.jsonl"), gzip ? EmptyGzip : []);
        return (dir, prefix, fullId);
    }

    private static void AssertNamesTheEmptyFile(Exception ex, string backupId, string fileName)
    {
        AssertNamesUsers(ex);
        Assert.Contains($"Backup '{backupId}' manifest records 1 row(s)", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"'{fileName}'", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "Users.jsonl")]
    [InlineData(true, "Users.jsonl.gz")]
    public async Task A_rollup_is_refused_for_a_data_file_that_holds_none_of_its_rows(bool gzip, string fileName)
    {
        var (dir, _, fullId) = await BackUpAndEmptyUsersAsync(gzip);
        var output = NewDir();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(output))
                    .RollupAsync(fullId, [], gzip: false, newBackupId: "rolled"));

            AssertNamesTheEmptyFile(ex, fullId, fileName);
            Assert.False(File.Exists(Path.Combine(output, "rolled", "_manifest.json")));
        }
        finally { DeleteDir(dir); DeleteDir(output); }
    }

    [Fact]
    public async Task A_rollup_is_refused_for_an_incremental_whose_file_is_empty()
    {
        var (dir, _, fullId, incrId) = await ChainWithLostIncrementalFileAsync();
        var output = NewDir();
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(dir, incrId, "Users.jsonl"), []);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(output))
                    .RollupAsync(fullId, [incrId], gzip: false, newBackupId: "rolled"));

            AssertNamesTheEmptyFile(ex, incrId, "Users.jsonl");
            Assert.False(File.Exists(Path.Combine(output, "rolled", "_manifest.json")));
        }
        finally { DeleteDir(dir); DeleteDir(output); }
    }

    [Fact]
    public async Task A_rollup_and_clean_is_refused_for_an_empty_data_file_and_keeps_its_input()
    {
        var (dir, _, fullId) = await BackUpAndEmptyUsersAsync();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir))
                    .RollupAndCleanAsync(fullId, [], gzip: false, newBackupId: "rolled"));

            AssertNamesTheEmptyFile(ex, fullId, "Users.jsonl");
            foreach (var file in new[] { "_manifest.json", "Users.jsonl", "Clients.jsonl" })
                Assert.True(File.Exists(Path.Combine(dir, fullId, file)), file);
            Assert.False(File.Exists(Path.Combine(dir, "rolled", "_manifest.json")));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_callback_merge_is_refused_for_an_empty_data_file()
    {
        var (dir, _, fullId) = await BackUpAndEmptyUsersAsync();
        try
        {
            var handed = new List<string>();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new MergeService(new FileSystemBackupSource(dir)).MergeToCallbackAsync(
                    fullId, [], (table, _) => { handed.Add(table); return Task.CompletedTask; }));

            AssertNamesTheEmptyFile(ex, fullId, "Users.jsonl");
            Assert.DoesNotContain("Users", handed);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task An_empty_data_file_of_a_table_recorded_with_no_rows_still_merges()
    {
        var (dir, _, fullId) = await BackUpAndEmptyUsersAsync();
        try
        {
            var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(fullId))!;
            manifest.Tables["Users"].EntityCount = 0;
            await new FileSystemBackupTarget(dir).WriteManifestAsync(fullId, manifest);

            var rolled = await new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir))
                .RollupAsync(fullId, [], gzip: false, newBackupId: "rolled");

            Assert.Equal(0, rolled.Tables["Users"].EntityCount);
            Assert.Equal(1, rolled.Tables["Clients"].EntityCount);
        }
        finally { DeleteDir(dir); }
    }

    /// <summary>Keeps the first <paramref name="keep"/> lines of a data file, ending at a line end.</summary>
    private static async Task CutToAsync(string path, int keep)
    {
        var gzip = path.EndsWith(".gz", StringComparison.Ordinal);
        var lines = new List<string>();
        await using (var file = File.OpenRead(path))
        {
            using var reader = new StreamReader(gzip ? new GZipStream(file, CompressionMode.Decompress) : file);
            while (await reader.ReadLineAsync() is { } line) lines.Add(line);
        }
        Assert.True(lines.Count > keep);

        await using var output = File.Create(path);
        await using var writer = new StreamWriter(gzip ? new GZipStream(output, CompressionMode.Compress) : output);
        foreach (var line in lines.Take(keep)) await writer.WriteAsync(line + "\n");
    }

    [Theory]
    [InlineData(false, "Users.jsonl")]
    [InlineData(true, "Users.jsonl.gz")]
    public async Task A_rollup_is_refused_for_a_data_file_cut_short_at_a_line_end(bool gzip, string fileName)
    {
        var prefix = $"rwf{Guid.NewGuid():N}";
        var users = Table($"{prefix}Users");
        for (var i = 1; i <= 5; i++) await users.AddEntityAsync(new TableEntity($"u{i}", "profile"));
        var dir = NewDir();
        var output = NewDir();
        try
        {
            var full = await new BackupService(_svc, new FileSystemBackupTarget(dir),
                new BackupOptions { TablePrefix = prefix, Gzip = gzip, Tables = ["Users"] }).RunAsync();
            await CutToAsync(Path.Combine(dir, full.BackupId, fileName), keep: 3);
            await ForgetHashesAsync(dir, full.BackupId);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(output))
                    .RollupAsync(full.BackupId, [], gzip: false, newBackupId: "rolled"));

            Assert.Contains(
                $"Backup '{full.BackupId}' manifest records 5 row(s) for 'Users' and '{fileName}' holds 3.",
                ex.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(output, "rolled", "_manifest.json")));
        }
        finally { DeleteDir(dir); DeleteDir(output); }
    }

    /// <summary>A full holding three users and two incrementals after it, all backed up without hashes.</summary>
    private async Task<(string Dir, string FullId, string FirstId, string SecondId)> ChainOfThreeAsync()
    {
        var prefix = $"rwf{Guid.NewGuid():N}";
        var users = Table($"{prefix}Users");
        for (var i = 1; i <= 3; i++) await users.AddEntityAsync(new TableEntity($"u{i}", "profile"));
        var dir = NewDir();
        var target = new FileSystemBackupTarget(dir);
        async Task<string> BackUpAsync(bool incremental)
        {
            var manifest = await new BackupService(_svc, target, new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Users"], Incremental = incremental,
                WatermarkSkewMargin = TimeSpan.Zero,
            }).RunAsync();
            await ForgetHashesAsync(dir, manifest.BackupId);
            return manifest.BackupId;
        }

        var full = await BackUpAsync(incremental: false);
        await Task.Delay(1100);
        await users.UpsertEntityAsync(new TableEntity("u1", "profile") { ["Name"] = "changed" });
        await users.AddEntityAsync(new TableEntity("u4", "profile"));
        var first = await BackUpAsync(incremental: true);
        await Task.Delay(1100);
        await users.AddEntityAsync(new TableEntity("u5", "profile"));
        await users.AddEntityAsync(new TableEntity("u6", "profile"));
        var second = await BackUpAsync(incremental: true);
        return (dir, full, first, second);
    }

    [Fact]
    public async Task A_rollup_is_refused_for_an_incremental_cut_short_at_a_line_end()
    {
        var (dir, fullId, firstId, secondId) = await ChainOfThreeAsync();
        var output = NewDir();
        try
        {
            await CutToAsync(Path.Combine(dir, secondId, "Users.jsonl"), keep: 1);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(output))
                    .RollupAsync(fullId, [firstId, secondId], gzip: false, newBackupId: "rolled"));

            Assert.Contains(
                $"Backup '{secondId}' manifest records 2 row(s) for 'Users' and 'Users.jsonl' holds 1.",
                ex.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(output, "rolled", "_manifest.json")));
        }
        finally { DeleteDir(dir); DeleteDir(output); }
    }

    [Fact]
    public async Task A_chain_and_a_rollup_of_it_still_merge()
    {
        var (dir, fullId, firstId, secondId) = await ChainOfThreeAsync();
        try
        {
            var rollups = new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir));

            var rolled = await rollups.RollupAsync(fullId, [firstId], gzip: true, newBackupId: "rolled");
            var again = await rollups.RollupAsync("rolled", [secondId], gzip: false, newBackupId: "rolled-again");

            Assert.Equal(4, rolled.Tables["Users"].EntityCount);
            Assert.Equal(6, again.Tables["Users"].EntityCount);
        }
        finally { DeleteDir(dir); }
    }

    private RestoreService Restore(string dir, string prefix, RestoreMode mode, Action<RestoreOptions>? configure = null)
    {
        var options = new RestoreOptions
        {
            TablePrefix = prefix, Mode = mode, AllowCleanAllEnvs = true,
            AllowUnverified = true, AllowUnauthenticatedManifest = true,
        };
        configure?.Invoke(options);
        return new RestoreService(_svc, new FileSystemBackupSource(dir), options);
    }
}
