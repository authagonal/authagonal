using System.Security.Cryptography;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Azure.Data.Tables.Sas;

namespace Authagonal.Tests;

/// <summary>
/// What a merge or rollup asks of its inputs besides what ties them into a chain: that they were read from one
/// place, and that a key that is given means every input was encrypted.
/// </summary>
[Collection("Azurite")]
public sealed class BackupMergeInputTests(AzuriteFixture azurite) : IDisposable
{
    private static readonly string[] Both = ["Users", "Roles"];

    private readonly TableServiceClient _svc = new(azurite.ConnectionString);
    private readonly byte[] _key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private readonly byte[] _kek = RandomNumberGenerator.GetBytes(32);
    private readonly List<string> _dirs = [];

    // ── where the data was read from ─────────────────────────────────────────

    [Fact]
    public async Task A_backup_records_a_digest_of_where_it_was_read_from_and_a_merge_keeps_it()
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        await Put(prefix, "Users", "u1");
        var full = await BackUpAsync(dir, prefix, incremental: false);
        var incremental = await BackUpAsync(dir, prefix, incremental: true);

        var merged = await Merge(dir).MergeToTargetAsync(
            full.BackupId, [incremental.BackupId], new FileSystemBackupTarget(dir), gzip: false,
            newBackupId: "merged", manifestKey: _key);

        Assert.Matches("^[0-9a-f]{64}$", full.Source);
        Assert.Equal(full.Source, incremental.Source);
        Assert.Equal(full.Source, merged.Source);
        var written = await File.ReadAllTextAsync(Path.Combine(dir, full.BackupId, "_manifest.json"));
        Assert.DoesNotContain(_svc.Uri.Host, written, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_SAS_token_and_the_casing_of_the_prefix_do_not_change_the_source()
    {
        var prefix = await NewTablesAsync();
        await Put(prefix, "Users", "u1");
        var full = await BackUpAsync(NewDir(), prefix, incremental: false);
        var sas = _svc.GenerateSasUri(
            TableAccountSasPermissions.All, TableAccountSasResourceTypes.All, DateTimeOffset.UtcNow.AddHours(1));

        var bySas = await BackUpAsync(NewDir(), prefix, incremental: false, service: new TableServiceClient(sas));
        // The emulator, unlike the service, may not read a table named in another case; the source is the same
        // either way.
        var otherCase = await BackUpAsync(NewDir(), prefix.ToUpperInvariant(), incremental: false);

        Assert.Equal(1, bySas.Tables["Users"].EntityCount);
        Assert.NotNull(full.Source);
        Assert.Equal(full.Source, bySas.Source);
        Assert.Equal(full.Source, otherCase.Source);
    }

    /// <summary>The emulator answers to two names, which stand in for a move to another account.</summary>
    [Fact]
    public async Task An_account_at_another_address_is_refused_until_the_chain_is_declared_checked()
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        await Put(prefix, "Users", "u1");
        var full = await BackUpAsync(dir, prefix, incremental: false);
        await Put(prefix, "Users", "u2");
        var incremental = await BackUpAsync(dir, prefix, incremental: true, service: AtAnotherAddress());
        Task<BackupManifest> Run(MergeService merge) => merge.MergeToTargetAsync(
            full.BackupId, [incremental.BackupId], new FileSystemBackupTarget(dir), gzip: false,
            newBackupId: "merged", manifestKey: _key);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Merge(dir)));
        Assert.Contains("different storage accounts or addresses", refused.Message, StringComparison.Ordinal);
        Assert.NotEqual(full.Source, incremental.Source);

        var warnings = new List<string>();
        var unchecked_ = Merge(dir);
        unchecked_.AllowUncheckedChain = true;
        unchecked_.OnWarning = warnings.Add;
        Assert.Equal(full.Source, (await Run(unchecked_)).Source);
        Assert.Contains("where they were read from", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal("u1 u2", await RestoredUsersAsync(dir, "merged"));
    }

    [Fact]
    public async Task Incrementals_read_from_two_places_are_refused_on_a_full_that_records_no_source()
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        await Put(prefix, "Users", "u1");
        var full = await BackUpAsync(dir, prefix, incremental: false);
        var first = await BackUpAsync(dir, prefix, incremental: true);
        var second = await BackUpAsync(dir, prefix, incremental: true, service: AtAnotherAddress());
        // As a manifest written before the source was recorded.
        await RewriteAsync(dir, full.BackupId, m => m.Source = null);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToTargetAsync(
            full.BackupId, [first.BackupId, second.BackupId], new FileSystemBackupTarget(dir), gzip: false,
            newBackupId: "merged", manifestKey: _key));

        Assert.Contains(
            $"'{second.BackupId}': it and '{first.BackupId}' were read from different storage accounts or addresses",
            refused.Message, StringComparison.Ordinal);
        Assert.Contains($"'{full.BackupId}' does not record its own", refused.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(dir, "merged")));
    }

    [Theory]
    [InlineData("the full")]
    [InlineData("the incremental")]
    public async Task A_backup_that_records_no_source_is_not_compared(string without)
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        await Put(prefix, "Users", "u1");
        var full = await BackUpAsync(dir, prefix, incremental: false);
        await Put(prefix, "Users", "u2");
        var incremental = await BackUpAsync(dir, prefix, incremental: true);
        // As a manifest written before the source was recorded.
        var named = without == "the full" ? full.BackupId : incremental.BackupId;
        await RewriteAsync(dir, named, m => m.Source = null);

        var merged = await Merge(dir).MergeToTargetAsync(
            full.BackupId, [incremental.BackupId], new FileSystemBackupTarget(dir), gzip: false,
            newBackupId: "merged", manifestKey: _key);

        Assert.Equal(without == "the full" ? null : full.Source, merged.Source);
    }

    /// <summary>Which is also why a version that does not know the property cannot authenticate the manifest.</summary>
    [Fact]
    public async Task The_source_is_covered_by_the_manifest_MAC()
    {
        var prefix = await NewTablesAsync();
        var full = await BackUpAsync(NewDir(), prefix, incremental: false);
        Assert.True(ManifestAuthentication.Verify(full, _key));

        full.Source = null;

        Assert.False(ManifestAuthentication.Verify(full, _key));
    }

    [Fact]
    public async Task A_manifest_signed_before_the_source_was_recorded_still_authenticates()
    {
        var dir = await EarlierArchive.WriteAsync(NewDir());
        var source = new FileSystemBackupSource(dir);

        foreach (var id in await source.ListBackupIdsAsync())
        {
            var manifest = (await source.ReadManifestAsync(id))!;
            Assert.Null(manifest.Source);
            Assert.True(ManifestAuthentication.Verify(manifest, EarlierArchive.Key), id);

            // Nor does writing it again add the property.
            await new FileSystemBackupTarget(dir).WriteManifestAsync(id, manifest);
            Assert.DoesNotContain("\"Source\"", await File.ReadAllTextAsync(Path.Combine(dir, id, "_manifest.json")));
        }
    }

    // ── which tables ─────────────────────────────────────────────────────────

    [Fact]
    public async Task A_merge_refuses_an_incremental_that_lists_a_table_in_another_letter_case()
    {
        var (dir, full, incremental) = await BuildOtherCasingAsync();
        var before = Snapshot(dir);
        var output = NewDir();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToTargetAsync(
            full, [incremental], new FileSystemBackupTarget(output), gzip: false, newBackupId: "merged",
            manifestKey: _key));
        var toCallback = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToCallbackAsync(
            full, [incremental], (_, _) => throw new InvalidDataException("A row was handed out."),
            encryptionKey: null, _key));

        Assert.Contains($"'{incremental}': it lists table 'users'", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"'{full}' before it in the list has as 'Users'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("two tables", refused.Message, StringComparison.Ordinal);
        Assert.Contains("--tables", refused.Message, StringComparison.Ordinal);
        Assert.Equal(refused.Message, toCallback.Message);
        Assert.False(Directory.Exists(output));
        Assert.Equal(before, Snapshot(dir));
    }

    [Fact]
    public async Task A_rollup_refuses_an_incremental_that_lists_a_table_in_another_letter_case()
    {
        var (dir, full, incremental) = await BuildOtherCasingAsync();
        var before = Snapshot(dir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(dir).RollupAndCleanAsync(
            full, [incremental], gzip: false, newBackupId: "rolled", manifestKey: _key));

        Assert.Contains("it lists table 'users'", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(dir));
    }

    [Fact]
    public async Task A_chain_declared_checked_merges_a_table_in_two_letter_cases_as_two_tables()
    {
        var (dir, full, incremental) = await BuildOtherCasingAsync();
        var warnings = new List<string>();
        var merge = Merge(dir);
        merge.AllowUncheckedChain = true;
        merge.OnWarning = warnings.Add;

        var merged = await merge.MergeToTargetAsync(
            full, [incremental], new FileSystemBackupTarget(dir), gzip: false, newBackupId: "merged",
            manifestKey: _key);

        Assert.Contains("letter case", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal(1, merged.Tables["Users"].EntityCount);
        Assert.Equal(1, merged.Tables["users"].EntityCount);
    }

    // ── a key that is given ──────────────────────────────────────────────────

    [Theory]
    [InlineData("the full", true)]
    [InlineData("the full", false)]
    [InlineData("an incremental", true)]
    [InlineData("an incremental", false)]
    public async Task A_merge_given_a_key_refuses_an_input_that_is_not_encrypted(string plain, bool signed)
    {
        var (dir, full, incremental) = await BuildMixedAsync(plain, signed);
        var output = NewDir();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToTargetAsync(
            full, [incremental], new FileSystemBackupTarget(output), gzip: false, newBackupId: "merged",
            encryptionKey: _kek, manifestKey: signed ? _key : null));

        Assert.Contains("AllowUnencrypted", refused.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToCallbackAsync(
            full, [incremental], (_, _) => throw new InvalidDataException("A row was handed out."),
            _kek, signed ? _key : null));
    }

    [Theory]
    [InlineData("the full", true)]
    [InlineData("the full", false)]
    [InlineData("an incremental", true)]
    [InlineData("an incremental", false)]
    public async Task A_rollup_given_a_key_refuses_an_input_that_is_not_encrypted(string plain, bool signed)
    {
        var (dir, full, incremental) = await BuildMixedAsync(plain, signed);
        var before = Snapshot(dir);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(dir).RollupAndCleanAsync(
            full, [incremental], gzip: false, newBackupId: "rolled",
            encryptionKey: _kek, manifestKey: signed ? _key : null));

        Assert.Equal(before, Snapshot(dir));
    }

    [Theory]
    [InlineData("the full")]
    [InlineData("an incremental")]
    public async Task A_rollup_told_to_take_unencrypted_inputs_encrypts_what_it_writes(string plain)
    {
        var (dir, full, incremental) = await BuildMixedAsync(plain, signed: true);
        var warnings = new List<string>();
        var rollup = Rollup(dir);
        rollup.AllowUnencrypted = true;
        rollup.OnWarning = warnings.Add;

        var rolled = await rollup.RollupAndCleanAsync(
            full, [incremental], gzip: false, newBackupId: "rolled", encryptionKey: _kek, manifestKey: _key);

        Assert.Contains("AllowUnencrypted", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.NotNull(rolled.WrappedContentKey);
        Assert.Equal("u1 u2", await RestoredUsersAsync(dir, "rolled", _kek));
    }

    /// <summary>A backup with no data file asks for no key, but a key that is given still asks it to be encrypted.</summary>
    [Fact]
    public async Task A_callback_merge_given_a_key_refuses_an_unencrypted_backup_with_no_data()
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        var full = await BackUpAsync(dir, prefix, incremental: false);
        Task NoRows(string table, Stream rows) => throw new InvalidDataException($"A row of {table} was handed out.");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Merge(dir).MergeToCallbackAsync(full.BackupId, [], NoRows, _kek, _key));

        Assert.Contains("AllowUnencrypted", refused.Message, StringComparison.Ordinal);

        var merge = Merge(dir);
        merge.AllowUnencrypted = true;
        merge.OnWarning = _ => { };
        await merge.MergeToCallbackAsync(full.BackupId, [], NoRows, _kek, _key);
    }

    [Fact]
    public async Task A_merge_given_no_key_still_takes_unencrypted_inputs_without_a_warning()
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        await Put(prefix, "Users", "u1");
        var full = await BackUpAsync(dir, prefix, incremental: false);
        var warnings = new List<string>();
        var merge = Merge(dir);
        merge.OnWarning = warnings.Add;

        await merge.MergeToTargetAsync(
            full.BackupId, [], new FileSystemBackupTarget(dir), gzip: false, newBackupId: "merged",
            manifestKey: _key);

        Assert.Empty(warnings);
    }

    [Fact]
    public async Task A_chain_declared_checked_still_refuses_an_input_that_is_not_encrypted()
    {
        var (dir, full, incremental) = await BuildMixedAsync("an incremental", signed: true);
        var before = Snapshot(dir);
        var merge = Merge(dir);
        merge.AllowUncheckedChain = true;
        var rollup = Rollup(dir);
        rollup.AllowUncheckedChain = true;

        var toTarget = await Assert.ThrowsAsync<InvalidOperationException>(() => merge.MergeToTargetAsync(
            full, [incremental], new FileSystemBackupTarget(dir), gzip: false, newBackupId: "merged",
            encryptionKey: _kek, manifestKey: _key));
        var toCallback = await Assert.ThrowsAsync<InvalidOperationException>(() => merge.MergeToCallbackAsync(
            full, [incremental], (_, _) => throw new InvalidDataException("A row was handed out."), _kek, _key));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rollup.RollupAndCleanAsync(
            full, [incremental], gzip: false, newBackupId: "rolled", encryptionKey: _kek, manifestKey: _key));

        Assert.Contains("is not encrypted", toTarget.Message, StringComparison.Ordinal);
        Assert.Contains("is not encrypted", toCallback.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(dir));
    }

    /// <summary>The warning says an unencrypted input is refused only where one is.</summary>
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task The_warning_of_an_unchecked_chain_names_the_encryption_check_only_where_it_applies(
        bool key, bool allowUnencrypted, bool said)
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        var full = await BackUpAsync(dir, prefix, incremental: false, kek: key ? _kek : null);
        var warnings = new List<string>();
        var merge = Merge(dir);
        merge.AllowUncheckedChain = true;
        merge.AllowUnencrypted = allowUnencrypted;
        merge.OnWarning = warnings.Add;

        await merge.MergeToTargetAsync(
            full.BackupId, [], new FileSystemBackupTarget(NewDir()), gzip: false, newBackupId: "merged",
            encryptionKey: key ? _kek : null, manifestKey: _key);

        var warning = Assert.Single(warnings);
        Assert.Contains("AllowUncheckedChain", warning, StringComparison.Ordinal);
        Assert.Equal(said, warning.Contains("unencrypted input is still refused", StringComparison.Ordinal));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// A full holding u1 and u2 in Users, and an incremental that deletes u2, adds u3 and lists the table as
    /// users. The delete is recorded as Users, as the stores write it.
    /// </summary>
    private async Task<(string Dir, string Full, string Incremental)> BuildOtherCasingAsync()
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        await Put(prefix, "Users", "u1");
        await Put(prefix, "Users", "u2");
        var full = await BackUpAsync(dir, prefix, incremental: false);
        var log = _svc.GetTableClient(prefix + "Tombstones");
        await log.CreateIfNotExistsAsync();
        await _svc.GetTableClient(prefix + "Users").DeleteEntityAsync("u2", "profile");
        await log.UpsertEntityAsync(new TableEntity("Users", "u2|profile")
        {
            ["Op"] = "D", ["OrigPK"] = "u2", ["OrigRK"] = "profile",
        });
        await Put(prefix, "Users", "u3");
        var incremental = await BackUpAsync(dir, prefix, incremental: true);
        Assert.Equal(1, incremental.TombstoneCount);

        // As a run given the name in that case records it. The emulator may not read a table named so.
        var folder = Path.Combine(dir, incremental.BackupId);
        File.Move(Path.Combine(folder, "Users.jsonl"), Path.Combine(folder, "users.jsonl"));
        await RewriteAsync(dir, incremental.BackupId, m =>
        {
            Assert.True(m.Tables.Remove("Users", out var info));
            m.Tables["users"] = info;
            Assert.True(m.FileHashes.Remove("Users.jsonl", out var hash));
            m.FileHashes["users.jsonl"] = hash;
        });
        return (dir, full.BackupId, incremental.BackupId);
    }

    /// <summary>A full and one incremental, encrypted except the one named.</summary>
    private async Task<(string Dir, string Full, string Incremental)> BuildMixedAsync(string plain, bool signed)
    {
        var prefix = await NewTablesAsync();
        var dir = NewDir();
        await Put(prefix, "Users", "u1");
        var full = await BackUpAsync(
            dir, prefix, incremental: false, kek: plain == "the full" ? null : _kek, signed: signed);
        await Put(prefix, "Users", "u2");
        var incremental = await BackUpAsync(
            dir, prefix, incremental: true, kek: plain == "an incremental" ? null : _kek, signed: signed);
        return (dir, full.BackupId, incremental.BackupId);
    }

    private async Task<string> NewTablesAsync()
    {
        var prefix = $"tb{Guid.NewGuid():N}"[..12];
        foreach (var table in Both.Append("Tombstones"))
            await _svc.GetTableClient(prefix + table).CreateIfNotExistsAsync();
        return prefix;
    }

    private Task Put(string prefix, string table, string key)
        => _svc.GetTableClient(prefix + table).UpsertEntityAsync(new TableEntity(key, "profile"));

    private async Task<BackupManifest> BackUpAsync(
        string dir, string prefix, bool incremental, string[]? tables = null, byte[]? kek = null,
        bool signed = true, IBackupTarget? target = null, TableServiceClient? service = null,
        bool everyTable = false, IReadOnlySet<string>? changeLogged = null)
    {
        await Task.Delay(1050); // backup ids have one-second resolution
        var backup = new BackupService(service ?? _svc, target ?? new FileSystemBackupTarget(dir), new BackupOptions
        {
            TablePrefix = prefix,
            Tables = everyTable ? null : tables ?? Both,
            ChangeLoggedTables = changeLogged,
            Incremental = incremental,
            Gzip = false,
            EncryptionKey = kek,
            ManifestKey = signed ? _key : null,
            WatermarkSkewMargin = TimeSpan.Zero,
        });
        var manifest = await backup.RunAsync();
        await Task.Delay(100); // later writes must postdate this backup's watermark
        return manifest;
    }

    /// <summary>The emulator answers to two names, which stand in for another account.</summary>
    private TableServiceClient AtAnotherAddress() => new(azurite.ConnectionString.Contains("127.0.0.1", StringComparison.Ordinal)
        ? azurite.ConnectionString.Replace("127.0.0.1", "localhost")
        : azurite.ConnectionString.Replace("localhost", "127.0.0.1"));

    private async Task RewriteAsync(string dir, string id, Action<BackupManifest> change)
    {
        var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(id))!;
        change(manifest);
        ManifestAuthentication.Sign(manifest, _key);
        await new FileSystemBackupTarget(dir).WriteManifestAsync(id, manifest);
    }

    private async Task<string> RestoredUsersAsync(string dir, string id, byte[]? kek = null)
    {
        var into = $"tb{Guid.NewGuid():N}"[..12];
        await new RestoreService(_svc, new FileSystemBackupSource(dir),
            new RestoreOptions { TablePrefix = into, ManifestKey = _key, EncryptionKey = kek }).RunAsync(id);

        var rows = new SortedSet<string>(StringComparer.Ordinal);
        await foreach (var e in _svc.GetTableClient(into + "Users").QueryAsync<TableEntity>())
            rows.Add(e.PartitionKey);
        return string.Join(" ", rows);
    }

    private static MergeService Merge(string dir) => new(new FileSystemBackupSource(dir));

    private static RollupService Rollup(string dir)
        => new(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir));

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"merge-input-{Guid.NewGuid():N}");
        _dirs.Add(dir);
        return dir;
    }

    /// <summary>Every file under a directory with the hash of its bytes.</summary>
    private static string[] Snapshot(string dir) =>
    [
        .. Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(f => $"{Path.GetRelativePath(dir, f)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))}"),
    ];

    public void Dispose()
    {
        foreach (var dir in _dirs.Where(Directory.Exists))
            Directory.Delete(dir, recursive: true);
    }
}
