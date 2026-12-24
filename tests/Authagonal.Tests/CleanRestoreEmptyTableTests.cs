using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A clean restore empties every table the backup captured, including one that was empty at backup time and
/// so has no data file.
/// </summary>
[Collection("Azurite")]
public class CleanRestoreEmptyTableTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient Table(string name)
    {
        var c = _svc.GetTableClient(name);
        c.CreateIfNotExists();
        return c;
    }

    private static async Task<int> CountAsync(TableClient t)
    {
        var n = 0;
        await foreach (var _ in t.QueryAsync<TableEntity>(select: new[] { "RowKey" })) n++;
        return n;
    }

    private async Task<bool> ExistsAsync(string table)
    {
        await foreach (var _ in _svc.QueryAsync(t => t.Name == table)) return true;
        return false;
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"cre{Guid.NewGuid():N}");

    private static void DeleteDir(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private Task<BackupManifest> BackupAsync(string dir, string prefix, params string[] tables)
        => new BackupService(_svc, new FileSystemBackupTarget(dir),
            new BackupOptions { TablePrefix = prefix, Gzip = false, Tables = tables.Length > 0 ? tables : null })
            .RunAsync();

    private Task<RestoreResult> CleanRestoreAsync(
        string dir, string prefix, string backupId, Action<RestoreOptions>? configure = null)
    {
        var options = new RestoreOptions
        {
            AllowUnauthenticatedManifest = true,
            TablePrefix = prefix,
            Mode = RestoreMode.Clean,
            AllowCleanAllEnvs = true,
        };
        configure?.Invoke(options);
        return new RestoreService(_svc, new FileSystemBackupSource(dir), options).RunAsync(backupId);
    }

    /// <summary>One user at backup time, Clients empty; both gain a row afterwards.</summary>
    private async Task<(string Dir, string Prefix, BackupManifest Full, TableClient Users, TableClient Clients)>
        BackedUpWithEmptyClientsAsync(params string[] tables)
    {
        var prefix = $"g16{Guid.NewGuid():N}";
        var clients = Table($"{prefix}Clients");
        var users = Table($"{prefix}Users");
        await users.AddEntityAsync(new TableEntity("u1", "profile") { ["Email"] = "a@example.com" });

        var dir = NewDir();
        var full = await BackupAsync(dir, prefix, tables);

        await clients.AddEntityAsync(new TableEntity("app-new", "config") { ["ClientName"] = "added later" });
        await users.AddEntityAsync(new TableEntity("u2", "profile") { ["Email"] = "late@example.com" });
        return (dir, prefix, full, users, clients);
    }

    [Fact]
    public async Task Clean_restore_empties_a_table_that_was_empty_at_backup_time()
    {
        var (dir, prefix, full, users, clients) = await BackedUpWithEmptyClientsAsync();
        try
        {
            var result = await CleanRestoreAsync(dir, prefix, full.BackupId);

            Assert.Equal(1, await CountAsync(users));   // populated table WAS cleaned (control within the test)
            Assert.Equal(0, await CountAsync(clients)); // safe behaviour: post-backup row removed
            Assert.Contains("Clients", result.CleanedTables);
            Assert.Contains("Users", result.CleanedTables);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Clean_restore_of_a_backup_whose_tables_were_all_empty_empties_them()
    {
        var prefix = $"cra{Guid.NewGuid():N}";
        var clients = Table($"{prefix}Clients");
        var dir = NewDir();
        try
        {
            var full = await BackupAsync(dir, prefix, "Clients");
            await clients.AddEntityAsync(new TableEntity("app-new", "config"));

            await CleanRestoreAsync(dir, prefix, full.BackupId);

            Assert.Equal(0, await CountAsync(clients));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_table_filter_limits_which_empty_tables_are_cleaned()
    {
        var (dir, prefix, full, users, clients) = await BackedUpWithEmptyClientsAsync();
        try
        {
            var result = await CleanRestoreAsync(dir, prefix, full.BackupId, o => o.Tables = ["Users"]);

            Assert.Equal(1, await CountAsync(users));
            Assert.Equal(1, await CountAsync(clients));
            Assert.Equal(["Users"], result.CleanedTables);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_table_the_manifest_does_not_list_is_left_alone()
    {
        var (dir, prefix, full, users, clients) = await BackedUpWithEmptyClientsAsync("Users");
        try
        {
            await CleanRestoreAsync(dir, prefix, full.BackupId);

            Assert.Equal(1, await CountAsync(users));
            Assert.Equal(1, await CountAsync(clients));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_listed_table_outside_the_restores_table_set_is_left_alone_with_a_warning()
    {
        var (dir, prefix, full, _, clients) = await BackedUpWithEmptyClientsAsync();
        try
        {
            var warnings = new List<string>();
            var result = await CleanRestoreAsync(dir, prefix, full.BackupId, o =>
            {
                o.KnownTables = ["Users", "UserEmails"];
                o.Tables = null;
                o.OnWarning = warnings.Add;
            });

            Assert.Equal(1, await CountAsync(clients));
            Assert.DoesNotContain("Clients", result.CleanedTables);
            Assert.Contains(warnings, w => w.Contains("'Clients'", StringComparison.Ordinal));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Clean_env_scope_applies_to_an_empty_table()
    {
        var prefix = $"crs{Guid.NewGuid():N}";
        var clients = Table($"{prefix}Clients");
        var dir = NewDir();
        try
        {
            var full = await BackupAsync(dir, prefix, "Clients");
            await clients.AddEntityAsync(new TableEntity("one|app", "config"));
            await clients.AddEntityAsync(new TableEntity("two|app", "config"));

            await CleanRestoreAsync(dir, prefix, full.BackupId, o => o.CleanEnvPrefix = "one|");

            Assert.False((await clients.GetEntityIfExistsAsync<TableEntity>("one|app", "config")).HasValue);
            Assert.True((await clients.GetEntityIfExistsAsync<TableEntity>("two|app", "config")).HasValue);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_dry_run_reports_what_it_would_clean_and_changes_nothing()
    {
        var (dir, prefix, full, users, clients) = await BackedUpWithEmptyClientsAsync();
        try
        {
            var result = await CleanRestoreAsync(dir, prefix, full.BackupId, o => o.DryRun = true);

            Assert.Contains("Clients", result.CleanedTables);
            Assert.Contains("Users", result.CleanedTables);
            Assert.Equal(2, await CountAsync(users));
            Assert.Equal(1, await CountAsync(clients));

            // Into a prefix with no tables, a dry run creates none either.
            var elsewhere = $"crd{Guid.NewGuid():N}";
            await CleanRestoreAsync(dir, elsewhere, full.BackupId, o => o.DryRun = true);
            Assert.False(await ExistsAsync($"{elsewhere}Users"));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task With_AllowUnencrypted_a_dry_run_names_the_tables_the_real_run_then_cleans()
    {
        var (dir, prefix, full, _, clients) = await BackedUpWithEmptyClientsAsync("Users", "Clients");
        try
        {
            void Configure(RestoreOptions o, bool dryRun)
            {
                o.DryRun = dryRun;
                o.EncryptionKey = new byte[32];
                o.AllowUnencrypted = true;
            }

            var planned = await CleanRestoreAsync(dir, prefix, full.BackupId, o => Configure(o, dryRun: true));
            Assert.Equal(1, await CountAsync(clients));
            var done = await CleanRestoreAsync(dir, prefix, full.BackupId, o => Configure(o, dryRun: false));

            Assert.Equal(["Users", "Clients"], planned.CleanedTables);
            Assert.Equal(planned.CleanedTables, done.CleanedTables);
            Assert.Equal(0, await CountAsync(clients));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task An_empty_table_absent_from_the_target_is_not_an_error()
    {
        var (dir, _, full, _, _) = await BackedUpWithEmptyClientsAsync();
        try
        {
            var elsewhere = $"crn{Guid.NewGuid():N}";

            await CleanRestoreAsync(dir, elsewhere, full.BackupId);

            Assert.False(await ExistsAsync($"{elsewhere}Clients"));
            Assert.Equal(1, await CountAsync(Table($"{elsewhere}Users")));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Clean_from_an_incremental_does_not_empty_the_tables_it_saw_no_change_in()
    {
        var prefix = $"cri{Guid.NewGuid():N}";
        var clients = Table($"{prefix}Clients");
        var users = Table($"{prefix}Users");
        await clients.AddEntityAsync(new TableEntity("app1", "config"));
        var dir = NewDir();
        try
        {
            await BackupAsync(dir, prefix, "Users", "Clients");
            await Task.Delay(250);
            await users.AddEntityAsync(new TableEntity("u1", "profile"));
            var incr = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
            {
                TablePrefix = prefix, Gzip = false, Tables = ["Users", "Clients"], Incremental = true,
                WatermarkSkewMargin = TimeSpan.Zero,
            }).RunAsync();
            Assert.Equal(0, incr.Tables["Clients"].EntityCount);

            var result = await CleanRestoreAsync(dir, prefix, incr.BackupId, o => o.AllowCleanFromIncremental = true);

            Assert.Equal(1, await CountAsync(clients));
            Assert.Equal(["Users"], result.CleanedTables);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Clean_restore_of_a_rolled_up_backup_empties_a_table_the_chain_left_empty()
    {
        var (dir, prefix, full, _, clients) = await BackedUpWithEmptyClientsAsync();
        try
        {
            var rolled = await new RollupService(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir))
                .RollupAsync(full.BackupId, [], gzip: false, newBackupId: "rolled");
            Assert.Equal(0, rolled.Tables["Clients"].EntityCount);

            await CleanRestoreAsync(dir, prefix, rolled.BackupId);

            Assert.Equal(0, await CountAsync(clients));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task A_table_recorded_with_rows_but_holding_no_data_file_refuses_the_clean_restore()
    {
        var (dir, prefix, full, users, clients) = await BackedUpWithEmptyClientsAsync();
        try
        {
            var target = new FileSystemBackupTarget(dir);
            var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(full.BackupId))!;
            manifest.Tables["Clients"].EntityCount = 3;
            await target.WriteManifestAsync(full.BackupId, manifest);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => CleanRestoreAsync(dir, prefix, full.BackupId));

            Assert.Contains("'Clients'", ex.Message, StringComparison.Ordinal);
            Assert.Equal(2, await CountAsync(users));
            Assert.Equal(1, await CountAsync(clients));
        }
        finally { DeleteDir(dir); }
    }
}
