using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A run records the tables it was asked to read, and a chain where an incremental was asked for one its full
/// was not is refused. Also the other checks on what a chain lists and how far back it reaches.
/// </summary>
[Collection("Azurite")]
public sealed class BackupChainRequestedTablesTests(AzuriteFixture azurite) : IDisposable
{
    private static readonly string[] Wide = ["Users", "Roles"];
    private static readonly string[] Narrow = ["Users"];

    private readonly TableServiceClient _svc = new(azurite.ConnectionString);
    private readonly byte[] _key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private readonly string _prefix = $"rq{Guid.NewGuid():N}"[..12];
    private readonly List<string> _dirs = [];

    [Fact]
    public async Task A_run_records_the_tables_it_was_asked_to_read_whether_or_not_they_exist()
    {
        await Put("Users", "u1");
        var dir = NewDir();

        var full = await BackUpAsync(dir, incremental: false, ["Users", "Roles"]);
        var incremental = await BackUpAsync(dir, incremental: true, ["Users", "Roles"]);

        Assert.Equal(["Users"], full.Tables.Keys.ToArray());
        Assert.Equal(Wide, Requested(dir, full.BackupId));
        Assert.Equal(Wide, Requested(dir, incremental.BackupId));

        var without = Requested(dir, (await BackUpAsync(dir, incremental: false, tables: null)).BackupId)!;
        var keyed = Requested(dir, (await BackUpAsync(dir, incremental: false, tables: null, signingKeys: true)).BackupId)!;
        Assert.DoesNotContain("SigningKeys", without);
        Assert.Equal(BackupDefaults.Tables, keyed);
    }

    [Fact]
    public async Task An_incremental_that_read_more_tables_than_the_full_was_asked_for_is_refused()
    {
        await Put("Users", "u1");
        await Put("Roles", "r-keep");
        var dir = NewDir();
        await BackUpAsync(dir, incremental: false, Wide);
        var narrowFull = await BackUpAsync(dir, incremental: false, Narrow);
        await Put("Roles", "r-new");
        var w1 = await BackUpAsync(dir, incremental: true, Wide);
        await Put("Users", "u2");
        var w2 = await BackUpAsync(dir, incremental: true, Wide);

        await AssertRefusedEverywhereAsync(dir, narrowFull.BackupId, [w1.BackupId, w2.BackupId], "Roles");
    }

    [Fact]
    public async Task An_incremental_with_signing_keys_is_refused_on_a_full_taken_without_them()
    {
        await Put("Users", "u1");
        await Put("SigningKeys", "k-old");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, tables: null);
        await Put("SigningKeys", "k-new");
        var incremental = await BackUpAsync(dir, incremental: true, tables: null, signingKeys: true);

        await AssertRefusedEverywhereAsync(dir, full.BackupId, [incremental.BackupId], "SigningKeys");
    }

    [Fact]
    public async Task A_rollup_keeps_what_its_full_was_asked_for()
    {
        await Put("Users", "u1");
        await Put("Roles", "r-keep");
        var dir = NewDir();
        await BackUpAsync(dir, incremental: false, Wide);
        var narrowFull = await BackUpAsync(dir, incremental: false, Narrow);
        var n1 = await BackUpAsync(dir, incremental: true, Narrow);
        await Rollup(dir).RollupAsync(
            narrowFull.BackupId, [n1.BackupId], gzip: false, newBackupId: "rolled", manifestKey: _key);
        await Put("Roles", "r-new");
        var w1 = await BackUpAsync(dir, incremental: true, Wide);

        Assert.Equal(Narrow, Requested(dir, "rolled"));
        await AssertRefusedEverywhereAsync(dir, "rolled", [w1.BackupId], "Roles");
    }

    [Fact]
    public async Task A_table_asked_for_and_created_later_is_merged()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Wide);
        await Rollup(dir).RollupAsync(full.BackupId, [], gzip: false, newBackupId: "rolled", manifestKey: _key);
        await Put("Roles", "r-new");
        var incremental = await BackUpAsync(dir, incremental: true, Wide);
        var warnings = new List<string>();
        var merge = Merge(dir);
        merge.OnWarning = warnings.Add;

        var merged = await merge.MergeToTargetAsync("rolled", [incremental.BackupId],
            new FileSystemBackupTarget(NewDir()), gzip: false, newBackupId: "merged", manifestKey: _key);

        Assert.Equal(1, merged.Tables["Roles"].EntityCount);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task A_chain_that_does_not_record_what_was_asked_for_is_merged_with_a_warning()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Narrow);
        var incremental = await BackUpAsync(dir, incremental: true, Narrow);
        await AsAnEarlierVersionAsync(dir, full.BackupId);
        await AsAnEarlierVersionAsync(dir, incremental.BackupId);

        var (merged, warnings) = await MergeAsync(dir, full.BackupId, incremental.BackupId);

        Assert.Contains("which tables they were asked to read", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Null(Requested(merged, "merged"));
    }

    [Fact]
    public async Task A_full_that_does_not_record_what_was_asked_for_is_not_guessed_about()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Wide);
        await AsAnEarlierVersionAsync(dir, full.BackupId);
        await Put("Roles", "r-new");
        var incremental = await BackUpAsync(dir, incremental: true, Wide);

        var (_, warnings) = await MergeAsync(dir, full.BackupId, incremental.BackupId);

        var warning = Assert.Single(warnings);
        Assert.Contains("which tables they were asked to read", warning, StringComparison.Ordinal);
        Assert.Contains("Roles", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_earlier_incremental_that_lists_a_table_its_full_was_not_asked_for_is_refused()
    {
        await Put("Users", "u1");
        await Put("Roles", "r-keep");
        var dir = NewDir();
        await BackUpAsync(dir, incremental: false, Wide);
        var narrowFull = await BackUpAsync(dir, incremental: false, Narrow);
        await Put("Roles", "r-new");
        var w1 = await BackUpAsync(dir, incremental: true, Wide);
        await AsAnEarlierVersionAsync(dir, w1.BackupId);

        await AssertRefusedEverywhereAsync(dir, narrowFull.BackupId, [w1.BackupId], "Roles");
    }

    [Fact]
    public async Task An_incremental_that_records_no_watermark_is_refused()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Narrow);
        var incremental = await BackUpAsync(dir, incremental: true, Narrow);
        await RewriteAsync(dir, incremental.BackupId, m => m.Watermark = null);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MergeAsync(dir, full.BackupId, incremental.BackupId));

        Assert.Contains("Watermark", refused.Message, StringComparison.Ordinal);
        Assert.Contains("AllowUncheckedChain", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_refusal_of_a_table_deleted_from_storage_says_that_may_be_why()
    {
        await Put("Users", "u1");
        await Put("Roles", "r1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Wide);
        await _svc.DeleteTableAsync(_prefix + "Roles");
        var incremental = await BackUpAsync(dir, incremental: true, Wide);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MergeAsync(dir, full.BackupId, incremental.BackupId));

        Assert.Contains("does not include Roles", refused.Message, StringComparison.Ordinal);
        Assert.Contains("deleted from storage", refused.Message, StringComparison.Ordinal);
        Assert.Contains("new full backup", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_spelling_an_earlier_input_has_is_compared()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Narrow);
        var incremental = await BackUpAsync(dir, incremental: true, Narrow);
        await RewriteAsync(dir, full.BackupId, m => m.Tables["users"] = new TableBackupInfo());

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MergeAsync(dir, full.BackupId, incremental.BackupId));

        Assert.Contains("has as 'users'", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_incremental_warns_that_the_full_it_follows_was_not_asked_for_a_table()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, tables: null);
        var warnings = new List<string>();

        await BackUpAsync(dir, incremental: true, tables: null, warnings: warnings);
        Assert.Empty(warnings);

        await BackUpAsync(dir, incremental: true, tables: null, signingKeys: true, warnings: warnings);
        var warning = Assert.Single(warnings);
        Assert.Contains($"'{full.BackupId}' was not asked to read SigningKeys", warning, StringComparison.Ordinal);
        Assert.Contains("new full backup", warning, StringComparison.Ordinal);

        // A rollup that has deleted the full stands for it.
        await Rollup(dir).RollupAndCleanAsync(
            full.BackupId, [], gzip: false, newBackupId: "rolled", manifestKey: _key);
        warnings.Clear();
        await BackUpAsync(dir, incremental: true, tables: null, signingKeys: true, warnings: warnings);
        Assert.Contains("'rolled' was not asked to read SigningKeys", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prefixes_that_differ_in_letter_case_only_are_one_chain()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Narrow);
        var incremental = await BackUpAsync(dir, incremental: true, Narrow);
        await RewriteAsync(dir, incremental.BackupId, m => m.TablePrefix = _prefix.ToUpperInvariant());

        var (_, warnings) = await MergeAsync(dir, full.BackupId, incremental.BackupId);

        Assert.Empty(warnings);
    }

    [Fact]
    public async Task Differing_chain_roots_are_not_warned_about_where_every_input_records_its_prefix()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Narrow);
        var incremental = await BackUpAsync(dir, incremental: true, Narrow);
        await RewriteAsync(dir, incremental.BackupId, m => m.ParentBackupId = "another-full");

        var (_, warnings) = await MergeAsync(dir, full.BackupId, incremental.BackupId);

        Assert.Empty(warnings);
    }

    [Fact]
    public async Task A_rollup_followed_by_the_incrementals_of_its_full_has_one_chain_root()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Narrow);
        // Without a prefix on the full, and so on the rollup, the roots are compared.
        await RewriteAsync(dir, full.BackupId, m => m.TablePrefix = null);
        await Rollup(dir).RollupAsync(full.BackupId, [], gzip: false, newBackupId: "rolled", manifestKey: _key);
        var incremental = await BackUpAsync(dir, incremental: true, Narrow);
        Assert.Equal(full.BackupId, incremental.ParentBackupId);

        var (_, warnings) = await MergeAsync(dir, "rolled", incremental.BackupId);

        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_narrower_incremental_does_not_stand_in_for_a_missing_one(int rollups)
    {
        await Put("Users", "u1");
        var dir = NewDir();
        // Before the wide full, so that the narrow set's next incremental reaches back past every wide one.
        var narrowFull = await BackUpAsync(dir, incremental: false, Narrow);
        // Roles does not exist yet, so the full lists only Users.
        var full = (await BackUpAsync(dir, incremental: false, Wide)).BackupId;
        for (var i = 1; i <= rollups; i++)
        {
            await Put("Users", $"u-before-{i}");
            var before = await BackUpAsync(dir, incremental: true, Wide);
            await Rollup(dir).RollupAsync(
                full, [before.BackupId], gzip: false, newBackupId: $"rolled{i}", manifestKey: _key);
            full = $"rolled{i}";
        }
        await Put("Roles", "r-old");
        var w1 = await BackUpAsync(dir, incremental: true, Wide);
        await Put("Users", "u2");
        var n2 = await BackUpAsync(dir, incremental: true, Narrow);
        await Put("Roles", "r-new");
        var w3 = await BackUpAsync(dir, incremental: true, Wide);

        await AssertRefusedEverywhereForAsync(
            dir, full, [n2.BackupId, w3.BackupId], "it was not asked to read Roles");

        // The wide chain without the narrow incremental, and the narrow chain, are taken as before.
        var (merged, warnings) = await MergeAsync(dir, full, w1.BackupId, w3.BackupId);
        Assert.Empty(warnings);
        var manifest = (await new FileSystemBackupSource(merged).ReadManifestAsync("merged"))!;
        Assert.Equal(2, manifest.Tables["Roles"].EntityCount);
        Assert.Empty((await MergeAsync(dir, narrowFull.BackupId, n2.BackupId)).Warnings);
    }

    [Fact]
    public async Task Tables_asked_for_in_another_letter_case_are_the_same_tables()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Wide);
        var incremental = await BackUpAsync(dir, incremental: true, Wide);
        await RewriteAsync(dir, incremental.BackupId, m => m.RequestedTables = ["users", "roles"]);

        var (_, warnings) = await MergeAsync(dir, full.BackupId, incremental.BackupId);

        Assert.Empty(warnings);
    }

    [Fact]
    public async Task An_incremental_does_not_warn_where_a_full_was_asked_for_all_it_reads()
    {
        await Put("Users", "u1");
        await Put("Roles", "r1");
        var dir = NewDir();
        var wideFull = await BackUpAsync(dir, incremental: false, Wide);
        var w0 = await BackUpAsync(dir, incremental: true, Wide);
        // Another chain in the same directory, whose full is now the latest one.
        await BackUpAsync(dir, incremental: false, Narrow);
        await Rollup(dir).RollupAndCleanAsync(
            wideFull.BackupId, [w0.BackupId], gzip: false, newBackupId: "rolled", manifestKey: _key);
        var warnings = new List<string>();

        var w1 = await BackUpAsync(dir, incremental: true, Wide, warnings: warnings);

        Assert.Empty(warnings);
        Assert.Empty((await MergeAsync(dir, "rolled", w1.BackupId)).Warnings);
    }

    /// <summary>
    /// A rollup made by an earlier version records no list. Holding rows of the table the latest full was not
    /// asked for, it may be the full of the chain.
    /// </summary>
    [Fact]
    public async Task An_incremental_does_not_warn_where_a_full_with_no_list_holds_the_other_tables()
    {
        await Put("Users", "u1");
        await Put("Roles", "r1");
        var dir = NewDir();
        var wideFull = await BackUpAsync(dir, incremental: false, Wide);
        await BackUpAsync(dir, incremental: false, Narrow);
        await Rollup(dir).RollupAndCleanAsync(
            wideFull.BackupId, [], gzip: false, newBackupId: "rolled", manifestKey: _key);
        await AsAnEarlierVersionAsync(dir, "rolled");
        var warnings = new List<string>();

        await BackUpAsync(dir, incremental: true, Wide, warnings: warnings);

        Assert.Empty(warnings);
    }

    [Fact]
    public async Task An_incremental_still_warns_where_a_full_with_no_list_does_not_hold_them()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var earlier = await BackUpAsync(dir, incremental: false, Narrow);
        await AsAnEarlierVersionAsync(dir, earlier.BackupId);
        var wideFull = await BackUpAsync(dir, incremental: false, Wide);
        var narrowFull = await BackUpAsync(dir, incremental: false, Narrow);
        Directory.Delete(Path.Combine(dir, wideFull.BackupId), recursive: true);
        await Put("Roles", "r1");
        var warnings = new List<string>();

        await BackUpAsync(dir, incremental: true, Wide, warnings: warnings);

        var warning = Assert.Single(warnings);
        Assert.Contains($"'{narrowFull.BackupId}' was not asked to read Roles", warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// The run says at backup time what a merge of the incremental and the full it follows would refuse for their
    /// table lists, and nothing where the merge takes them.
    /// </summary>
    [Theory]
    [InlineData("the ordinary chain", null)]
    [InlineData("a table added", "Roles")]
    [InlineData("a table added, then a new full", null)]
    [InlineData("a table removed", "Roles")]
    [InlineData("a table removed, then a new full", null)]
    [InlineData("signing keys turned off", "SigningKeys")]
    [InlineData("signing keys turned off, then a new full", null)]
    [InlineData("signing keys turned off after a rollup", "SigningKeys")]
    [InlineData("a directory shared by a wide and a narrow chain", null)]
    [InlineData("a shared directory after each chain is rolled up", null)]
    [InlineData("a table removed, the full of an earlier version", "Roles")]
    [InlineData("a table added, the full of an earlier version", null)]
    [InlineData("signing keys turned off after a rollup of an earlier version", "SigningKeys")]
    [InlineData("a narrow chain of an earlier version beside a wide one", null)]
    [InlineData("signing keys turned off, an earlier full rolled up since", "SigningKeys")]
    [InlineData("signing keys turned on, a full of an earlier version left behind", "SigningKeys")]
    [InlineData("a wide chain of an earlier version, rolled up, beside a narrow one", null)]
    [InlineData("an earlier rollup without a table created since, beside a narrow chain", null)]
    [InlineData("another prefix's full beside a rolled-up chain", "SigningKeys")]
    public async Task The_backup_warns_of_the_tables_exactly_when_a_merge_refuses_for_them(string chain, string? table)
    {
        await Put("Users", "u1");
        await Put("Roles", "r1");
        await Put("SigningKeys", "k1");
        var dir = NewDir();

        foreach (var (full, incremental, warnings) in await ChainAsync(chain, dir))
        {
            string? refused = null;
            try
            {
                await MergeAsync(dir, full, incremental);
            }
            catch (InvalidOperationException ex)
            {
                refused = ex.Message;
            }

            Assert.Equal(table is not null, refused is not null);
            if (table is null)
            {
                Assert.Empty(warnings);
                continue;
            }

            Assert.True(refused!.Contains("asked to read", StringComparison.Ordinal)
                || refused.Contains("does not include", StringComparison.Ordinal), refused);
            var warning = Assert.Single(warnings);
            Assert.Contains(table, warning, StringComparison.Ordinal);
            Assert.Contains("Take a new full backup.", warning, StringComparison.Ordinal);
            // A full of an earlier version records no table prefix and no storage account, so it may be another's.
            if ((await new FileSystemBackupSource(dir).ReadManifestAsync(full))!.TablePrefix is null)
            {
                Assert.DoesNotContain($"'{full}'", warning, StringComparison.Ordinal);
                Assert.Contains("so it is not named", warning, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains($"'{full}'", warning, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// The warning names no full of another table prefix or storage account as the one an incremental would be merged
    /// onto, whether the run records it as the one it follows or the warning has to look for one.
    /// </summary>
    [Theory]
    [InlineData("an earlier host's wider full beside this run's rolled-up one", true)]
    [InlineData("another account's wider full beside this run's rolled-up one", true)]
    [InlineData("another account's full that fits, beside this run's rolled-up one", true)]
    [InlineData("another prefix's full that fits and records no storage account, beside this run's rolled-up one", true)]
    [InlineData("the run falls back to another prefix's full", false)]
    [InlineData("the run falls back to another account's full", false)]
    [InlineData("the run falls back to an earlier host's full", false)]
    public async Task The_warning_names_no_full_of_another_table_prefix_or_storage_account(string how, bool namesItsOwn)
    {
        await Put("Users", "u1");
        await Put("Roles", "r1");
        await Put("SigningKeys", "k1");
        var dir = NewDir();
        var otherPrefix = $"ot{_prefix[2..]}";
        await Put("Users", "u1", otherPrefix);
        var warnings = new List<string>();
        string? own = null;
        string other;

        async Task RolledUpOwnAsync()
        {
            var full = await BackUpAsync(dir, incremental: false, tables: null, signingKeys: true);
            await Rollup(dir).RollupAndCleanAsync(
                full.BackupId, [], gzip: false, newBackupId: "rolled", manifestKey: _key);
            own = "rolled";
        }
        // The digest a manifest records of the account and prefix it was taken from.
        Task FromAnotherAccountAsync(string id) => RewriteAsync(dir, id, m => m.Source = new string('0', 64));
        // Its table prefix is then all that tells it from this run's.
        Task WithNoStorageAccountAsync(string id) => RewriteAsync(dir, id, m => m.Source = null);
        // What a run with neither a table prefix nor a list leaves, for a run with no watermark of its own to read.
        async Task AsTheUnscopedRunsLastFullAsync(BackupManifest full)
        {
            var target = new FileSystemBackupTarget(dir);
            await target.SetLastWatermarkAsync(full.BackupTimestamp);
            await target.SetLastFullBackupIdAsync(full.BackupId);
        }

        switch (how)
        {
            case "an earlier host's wider full beside this run's rolled-up one":
                await RolledUpOwnAsync();
                var elsewhere = NewDir();
                other = (await BackUpAsync(elsewhere, incremental: false, tables: null, signingKeys: true)).BackupId;
                Directory.Move(Path.Combine(elsewhere, other), Path.Combine(dir, other));
                await AsAnEarlierVersionAsync(dir, other);
                break;
            case "another account's wider full beside this run's rolled-up one":
            case "another account's full that fits, beside this run's rolled-up one":
                await RolledUpOwnAsync();
                var elsewhereToo = NewDir();
                other = (await BackUpAsync(elsewhereToo, incremental: false, tables: null,
                    signingKeys: how.Contains("wider", StringComparison.Ordinal))).BackupId;
                Directory.Move(Path.Combine(elsewhereToo, other), Path.Combine(dir, other));
                await FromAnotherAccountAsync(other);
                break;
            case "another prefix's full that fits and records no storage account, beside this run's rolled-up one":
                await RolledUpOwnAsync();
                var elsewhereAgain = NewDir();
                other = (await BackUpAsync(elsewhereAgain, incremental: false, tables: null, prefix: otherPrefix))
                    .BackupId;
                Directory.Move(Path.Combine(elsewhereAgain, other), Path.Combine(dir, other));
                await WithNoStorageAccountAsync(other);
                break;
            default:
                var theirs = await BackUpAsync(dir, incremental: false, tables: null, signingKeys: true,
                    prefix: how.Contains("another prefix", StringComparison.Ordinal) ? otherPrefix : null);
                other = theirs.BackupId;
                // The list this run is scoped by has no watermark here, so it takes theirs.
                File.Delete(Assert.Single(Directory.GetFiles(dir, ".lastfull-*")));
                File.Delete(Assert.Single(Directory.GetFiles(dir, ".lastbackup-*")));
                await AsTheUnscopedRunsLastFullAsync(theirs);
                if (how.Contains("another account", StringComparison.Ordinal)) await FromAnotherAccountAsync(other);
                if (how.Contains("earlier host", StringComparison.Ordinal)) await AsAnEarlierVersionAsync(dir, other);
                break;
        }

        var incremental = await BackUpAsync(dir, incremental: true, tables: null, warnings: warnings);

        Assert.Equal("incremental", incremental.Mode);
        var warning = Assert.Single(warnings);
        Assert.DoesNotContain($"'{other}'", warning, StringComparison.Ordinal);
        Assert.Contains("Take a new full backup.", warning, StringComparison.Ordinal);
        if (namesItsOwn) Assert.Contains($"'{own}' was asked to read SigningKeys", warning, StringComparison.Ordinal);
        else Assert.DoesNotContain("Full backup '", warning, StringComparison.Ordinal);
    }

    /// <summary>The incrementals to look at, each with the full to merge it onto and what its run warned of.</summary>
    private async Task<List<(string Full, string Incremental, List<string> Warnings)>> ChainAsync(string chain, string dir)
    {
        List<(string, string, List<string>)> made = [];
        async Task<string> Full(string[]? tables, bool keys = false)
            => (await BackUpAsync(dir, incremental: false, tables, signingKeys: keys)).BackupId;

        // A change of the list moves the run to another watermark, so where one has to follow a full of another
        // list it is given where to start from.
        async Task Incremental(string full, string[]? tables, bool keys = false, bool from = false)
        {
            var warnings = new List<string>();
            DateTimeOffset? start = from
                ? (await new FileSystemBackupSource(dir).ReadManifestAsync(full))!.BackupTimestamp
                : null;
            var incremental = await BackUpAsync(
                dir, incremental: true, tables, signingKeys: keys, warnings: warnings, from: start);
            Assert.Equal("incremental", incremental.Mode);
            made.Add((full, incremental.BackupId, warnings));
        }

        async Task<string> RolledUp(string full, string id)
        {
            await Rollup(dir).RollupAndCleanAsync(full, [], gzip: false, newBackupId: id, manifestKey: _key);
            return id;
        }

        switch (chain)
        {
            case "the ordinary chain":
                await Incremental(await Full(Wide), Wide);
                break;
            case "a table added":
                await Incremental(await Full(Narrow), Wide, from: true);
                break;
            case "a table added, then a new full":
                await Full(Narrow);
                await Incremental(await Full(Wide), Wide);
                break;
            case "a table removed":
                await Incremental(await Full(Wide), Narrow, from: true);
                break;
            case "a table removed, then a new full":
                await Full(Wide);
                await Incremental(await Full(Narrow), Narrow);
                break;
            case "signing keys turned off":
                await Incremental(await Full(tables: null, keys: true), tables: null);
                break;
            case "signing keys turned off, then a new full":
                await Full(tables: null, keys: true);
                await Incremental(await Full(tables: null), tables: null);
                break;
            case "signing keys turned off after a rollup":
                await Incremental(await RolledUp(await Full(tables: null, keys: true), "rolled"), tables: null);
                break;
            case "a directory shared by a wide and a narrow chain":
                var wide = await Full(Wide);
                var narrow = await Full(Narrow);
                await Incremental(wide, Wide);
                await Incremental(narrow, Narrow);
                break;
            case "a shared directory after each chain is rolled up":
                var rolledWide = await RolledUp(await Full(Wide), "rolled-wide");
                var rolledNarrow = await RolledUp(await Full(Narrow), "rolled-narrow");
                await Incremental(rolledNarrow, Narrow);
                await Incremental(rolledWide, Wide);
                break;
            case "a table removed, the full of an earlier version":
                var earlierWide = await Full(Wide);
                await AsAnEarlierVersionAsync(dir, earlierWide);
                await Incremental(earlierWide, Narrow, from: true);
                break;
            case "a table added, the full of an earlier version":
                var earlierNarrow = await Full(Narrow);
                await AsAnEarlierVersionAsync(dir, earlierNarrow);
                await Incremental(earlierNarrow, Wide, from: true);
                break;
            case "signing keys turned off after a rollup of an earlier version":
                var withKeys = await RolledUp(await Full(tables: null, keys: true), "rolled");
                await AsAnEarlierVersionAsync(dir, withKeys);
                await Incremental(withKeys, tables: null);
                break;
            case "a narrow chain of an earlier version beside a wide one":
                var old = await RolledUp(await Full(Narrow), "rolled");
                await AsAnEarlierVersionAsync(dir, old);
                await Full(Wide);
                await Incremental(old, Narrow);
                break;
            case "signing keys turned off, an earlier full rolled up since":
                var before = await Full(tables: null, keys: true);
                await AsAnEarlierVersionAsync(dir, before);
                await Incremental(await RolledUp(before, "rolled"), tables: null);
                break;
            case "signing keys turned on, a full of an earlier version left behind":
                await AsAnEarlierVersionAsync(dir, await Full(tables: null));
                await Incremental(await RolledUp(await Full(tables: null), "rolled"), tables: null, keys: true);
                break;
            case "a wide chain of an earlier version, rolled up, beside a narrow one":
                var earlier = await RolledUp(await Full(Wide), "rolled");
                await AsAnEarlierVersionAsync(dir, earlier);
                await Full(Narrow);
                await Incremental(earlier, Wide);
                break;
            case "an earlier rollup without a table created since, beside a narrow chain":
                string[] withScopes = ["Users", "Scopes"];
                var without = await RolledUp(await Full(withScopes), "rolled");
                await AsAnEarlierVersionAsync(dir, without);
                await Full(Narrow);
                await Put("Scopes", "s1");
                await Incremental(without, withScopes);
                break;
            case "another prefix's full beside a rolled-up chain":
                var mine = await RolledUp(await Full(tables: null, keys: true), "rolled");
                var other = $"ot{_prefix[2..]}";
                await Put("Users", "u1", other);
                await BackUpAsync(dir, incremental: false, tables: null, prefix: other);
                await Incremental(mine, tables: null);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(chain));
        }

        return made;
    }

    [Fact]
    public async Task A_timeout_reading_the_full_does_not_fail_the_backup()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        await BackUpAsync(dir, incremental: false, Narrow);
        var warnings = new List<string>();
        // As HttpClient reports its own timeout: cancelled, though nobody cancelled.
        var slow = new FailingSource(() => throw new TaskCanceledException("The request timed out."));

        var incremental = await BackUpAsync(dir, incremental: true, Narrow, warnings: warnings, chain: slow);

        Assert.NotNull(await new FileSystemBackupSource(dir).ReadManifestAsync(incremental.BackupId));
        Assert.Contains("The request timed out.", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_backup_cancelled_while_the_full_is_read_is_cancelled()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        await BackUpAsync(dir, incremental: false, Narrow);
        var before = Snapshot(dir);
        using var cancel = new CancellationTokenSource();
        var cancelling = new FailingSource(() =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BackUpAsync(
            dir, incremental: true, Narrow, chain: cancelling, ct: cancel.Token));

        Assert.Equal(before, Snapshot(dir));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_manifest_that_cannot_be_read_is_named_in_the_warning(bool itIsTheParent)
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, tables: null);
        var broken = full.BackupId;
        if (!itIsTheParent)
        {
            // The parent is rolled up, so every manifest of the directory is read.
            await Rollup(dir).RollupAndCleanAsync(
                full.BackupId, [], gzip: false, newBackupId: "rolled", manifestKey: _key);
            broken = "99990101-000000";
            Directory.CreateDirectory(Path.Combine(dir, broken));
        }
        await File.WriteAllTextAsync(Path.Combine(dir, broken, "_manifest.json"), "{");
        var warnings = new List<string>();

        // Asked for more than any full, so it cannot be told whether the unread one covers it.
        await BackUpAsync(dir, incremental: true, tables: null, signingKeys: true, warnings: warnings);

        var warning = Assert.Single(warnings);
        Assert.Contains($"manifest of backup '{broken}' could not be read", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("will refuse", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_manifest_that_cannot_be_read_elsewhere_does_not_matter_where_a_full_covers_the_incremental()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Narrow);
        await Rollup(dir).RollupAndCleanAsync(
            full.BackupId, [], gzip: false, newBackupId: "rolled", manifestKey: _key);
        // Read before "rolled", as ids are listed by name.
        Directory.CreateDirectory(Path.Combine(dir, "00000000-000000"));
        await File.WriteAllTextAsync(Path.Combine(dir, "00000000-000000", "_manifest.json"), "{");
        var warnings = new List<string>();

        await BackUpAsync(dir, incremental: true, Narrow, warnings: warnings);

        Assert.Empty(warnings);
    }

    /// <summary>
    /// A run leaves out a table that does not exist, but an incremental that reads it through the change-log
    /// lists it all the same, with no rows.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_table_is_left_out_unless_it_is_read_through_the_change_log(bool changeLogged)
    {
        await Put("Users", "u1");
        await Put("Roles", "r1");
        await _svc.GetTableClient(_prefix + "Tombstones").CreateIfNotExistsAsync();
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Wide);
        await _svc.DeleteTableAsync(_prefix + "Roles");

        var incremental = await BackUpAsync(
            dir, incremental: true, Wide, changeLogged: changeLogged ? "Roles" : null);

        Assert.Equal(changeLogged, incremental.Tables.ContainsKey("Roles"));
        if (changeLogged)
            await MergeAsync(dir, full.BackupId, incremental.BackupId);
        else
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(
                () => MergeAsync(dir, full.BackupId, incremental.BackupId));
            Assert.Contains("does not include Roles", refused.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_refusal_of_a_gap_left_by_a_later_full_says_to_merge_from_that_full()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Narrow);
        var i1 = await BackUpAsync(dir, incremental: true, Narrow);
        await Put("Users", "u2");
        var later = await BackUpAsync(dir, incremental: false, Narrow);
        await Put("Users", "u3");
        var i2 = await BackUpAsync(dir, incremental: true, Narrow);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MergeAsync(dir, full.BackupId, i1.BackupId, i2.BackupId));

        Assert.Contains("a full backup was taken in between", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"taken at {i2.Watermark:O}", refused.Message, StringComparison.Ordinal);
        Assert.Contains("merge from it", refused.Message, StringComparison.Ordinal);
        Assert.Contains("without the changes made in between", refused.Message, StringComparison.Ordinal);
        Assert.Equal(later.BackupTimestamp, i2.Watermark);
        Assert.Empty((await MergeAsync(dir, later.BackupId, i2.BackupId)).Warnings);
    }

    [Theory]
    [InlineData("a table it was not asked to read")]
    [InlineData("a table it does not list")]
    [InlineData("a table it does not list, by an earlier version")]
    public async Task The_refusal_of_an_incremental_with_fewer_tables_does_not_advise_dropping_its_changes(string how)
    {
        await Put("Users", "u1");
        if (how != "a table it was not asked to read")
            await Put("Roles", "r1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Wide);
        var fewer = await BackUpAsync(dir, incremental: true, Narrow, from: full.BackupTimestamp);
        if (how.EndsWith("by an earlier version", StringComparison.Ordinal))
            await AsAnEarlierVersionAsync(dir, fewer.BackupId);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MergeAsync(dir, full.BackupId, fewer.BackupId));

        Assert.Contains(
            "Take a new full backup. Leave it out of the list only if it belongs to a chain with a full backup of its own",
            refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("is a chain of its own", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("is of a chain with fewer tables", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Switching <c>IncludeSigningKeys</c> does not start a watermark, so an incremental taken after it is switched
    /// off holds changes that no other does. A merge without it shows that only where a later one follows.
    /// </summary>
    [Fact]
    public async Task An_incremental_taken_with_signing_keys_turned_off_is_of_the_same_chain()
    {
        await Put("Users", "u1");
        await Put("SigningKeys", "k1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, tables: null, signingKeys: true);
        var first = await BackUpAsync(dir, incremental: true, tables: null, signingKeys: true);
        await Put("Users", "u2");
        var without = await BackUpAsync(dir, incremental: true, tables: null);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MergeAsync(dir, full.BackupId, first.BackupId, without.BackupId));
        Assert.Contains("only if it belongs to a chain with a full backup of its own", refused.Message, StringComparison.Ordinal);

        var (merged, warnings) = await MergeAsync(dir, full.BackupId, first.BackupId);
        Assert.Empty(warnings);
        Assert.Equal(1, (await new FileSystemBackupSource(merged).ReadManifestAsync("merged"))!.Tables["Users"].EntityCount);

        var later = await BackUpAsync(dir, incremental: true, tables: null, signingKeys: true);
        var gap = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MergeAsync(dir, full.BackupId, first.BackupId, later.BackupId));
        Assert.Contains($"it holds changes since {without.BackupTimestamp:O} only", gap.Message, StringComparison.Ordinal);
    }

    /// <summary>The tables an earlier version's incremental lists leave out any that did not exist.</summary>
    [Fact]
    public async Task An_earlier_incremental_is_not_refused_for_a_table_it_does_not_list_and_no_backup_held()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, Wide);
        var incremental = await BackUpAsync(dir, incremental: true, Wide);
        await AsAnEarlierVersionAsync(dir, incremental.BackupId);

        var (_, warnings) = await MergeAsync(dir, full.BackupId, incremental.BackupId);

        Assert.Contains("which tables they were asked to read", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_target_that_is_also_a_source_is_where_the_full_is_read()
    {
        await Put("Users", "u1");
        var dir = NewDir();
        var full = await BackUpAsync(dir, incremental: false, tables: null);
        var warnings = new List<string>();

        await new BackupService(_svc, new ReadableTarget(dir), new BackupOptions
        {
            TablePrefix = _prefix,
            IncludeSigningKeys = true,
            Incremental = true,
            Gzip = false,
            ManifestKey = _key,
        })
        { OnWarning = warnings.Add }.RunAsync();

        Assert.Contains($"'{full.BackupId}' was not asked to read SigningKeys", Assert.Single(warnings), StringComparison.Ordinal);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private Task AssertRefusedEverywhereAsync(string dir, string full, string[] incrementals, string table)
        => AssertRefusedEverywhereForAsync(dir, full, incrementals, $"was asked to read {table}");

    private async Task AssertRefusedEverywhereForAsync(string dir, string full, string[] incrementals, string reason)
    {
        var before = Snapshot(dir);
        var output = NewDir();

        var toTarget = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToTargetAsync(
            full, incrementals, new FileSystemBackupTarget(output), gzip: false, newBackupId: "merged",
            manifestKey: _key));
        var toCallback = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToCallbackAsync(
            full, incrementals, (_, _) => throw new InvalidDataException("A row was handed out."),
            encryptionKey: null, _key));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(dir).RollupAsync(
            full, incrementals, gzip: false, newBackupId: "again", manifestKey: _key));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(dir).RollupAndCleanAsync(
            full, incrementals, gzip: false, newBackupId: "again", manifestKey: _key));

        Assert.Contains(reason, toTarget.Message, StringComparison.Ordinal);
        Assert.Contains("new full backup", toTarget.Message, StringComparison.Ordinal);
        Assert.Equal(toTarget.Message, toCallback.Message);
        Assert.False(Directory.Exists(output));
        Assert.Equal(before, Snapshot(dir));
    }

    private async Task<(string Dir, List<string> Warnings)> MergeAsync(
        string dir, string full, params string[] incrementals)
    {
        var output = NewDir();
        var warnings = new List<string>();
        var merge = Merge(dir);
        merge.OnWarning = warnings.Add;
        await merge.MergeToTargetAsync(full, incrementals, new FileSystemBackupTarget(output), gzip: false,
            newBackupId: "merged", manifestKey: _key);
        return (output, warnings);
    }

    private async Task Put(string table, string key, string? prefix = null)
    {
        var client = _svc.GetTableClient((prefix ?? _prefix) + table);
        await client.CreateIfNotExistsAsync();
        await client.UpsertEntityAsync(new TableEntity(key, "profile"));
    }

    private async Task<BackupManifest> BackUpAsync(
        string dir, bool incremental, string[]? tables, bool signingKeys = false, List<string>? warnings = null,
        IBackupSource? chain = null, CancellationToken ct = default, string? changeLogged = null,
        DateTimeOffset? from = null, string? prefix = null)
    {
        await Task.Delay(1050); // backup ids have one-second resolution
        var manifest = await new BackupService(_svc, new FileSystemBackupTarget(dir), new BackupOptions
        {
            TablePrefix = prefix ?? _prefix,
            Tables = tables,
            IncludeSigningKeys = signingKeys,
            Incremental = incremental,
            WatermarkOverride = from,
            Gzip = false,
            ManifestKey = _key,
            WatermarkSkewMargin = TimeSpan.Zero,
            ChangeLoggedTables = changeLogged is null ? null : new HashSet<string> { changeLogged },
        })
        {
            OnWarning = warnings is null ? null : warnings.Add,
            ChainSource = chain ?? new FileSystemBackupSource(dir),
        }.RunAsync(ct);
        await Task.Delay(100); // later writes must postdate this backup's watermark
        return manifest;
    }

    private static string[]? Requested(string dir, string id)
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, id, "_manifest.json")))!.AsObject();
        var property = json.FirstOrDefault(p => p.Key.Equals("RequestedTables", StringComparison.OrdinalIgnoreCase));
        return property.Value?.AsArray().Select(t => t!.GetValue<string>()).ToArray();
    }

    /// <summary>
    /// The manifest as v0.32.0 wrote it: without <c>TablePrefix</c>, <c>Source</c> or <c>RequestedTables</c>, and,
    /// for a full backup, which may be a rollup, without a <c>Watermark</c>.
    /// </summary>
    private Task AsAnEarlierVersionAsync(string dir, string id) => RewriteAsync(dir, id, m =>
    {
        // All three are left out of the JSON when null.
        m.TablePrefix = null;
        m.Source = null;
        m.RequestedTables = null;
        if (m.Mode == "full") m.Watermark = null;
    });

    private async Task RewriteAsync(string dir, string id, Action<BackupManifest> change)
    {
        var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(id))!;
        change(manifest);
        ManifestAuthentication.Sign(manifest, _key);
        await new FileSystemBackupTarget(dir).WriteManifestAsync(id, manifest);
    }

    private static MergeService Merge(string dir) => new(new FileSystemBackupSource(dir));

    private static RollupService Rollup(string dir)
        => new(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir));

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"requested-{Guid.NewGuid():N}");
        _dirs.Add(dir);
        return dir;
    }

    private static string[] Snapshot(string dir) =>
    [
        .. Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(f => $"{Path.GetRelativePath(dir, f)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))}"),
    ];

    private sealed class ReadableTarget(string dir) : IBackupTarget, IBackupSource
    {
        private readonly FileSystemBackupTarget _target = new(dir);
        private readonly FileSystemBackupSource _source = new(dir);

        public Task<Stream> OpenWriteAsync(string backupId, string fileName, CancellationToken ct = default)
            => _target.OpenWriteAsync(backupId, fileName, ct);

        public Task WriteManifestAsync(string backupId, BackupManifest manifest, CancellationToken ct = default)
            => _target.WriteManifestAsync(backupId, manifest, ct);

        public Task<DateTimeOffset?> GetLastWatermarkAsync(CancellationToken ct = default, string? scope = null)
            => _target.GetLastWatermarkAsync(ct, scope);

        public Task SetLastWatermarkAsync(DateTimeOffset watermark, CancellationToken ct = default, string? scope = null)
            => _target.SetLastWatermarkAsync(watermark, ct, scope);

        public Task<string?> GetLastFullBackupIdAsync(CancellationToken ct = default, string? scope = null)
            => _target.GetLastFullBackupIdAsync(ct, scope);

        public Task SetLastFullBackupIdAsync(string backupId, CancellationToken ct = default, string? scope = null)
            => _target.SetLastFullBackupIdAsync(backupId, ct, scope);

        public Task<IReadOnlyList<string>> ListBackupIdsAsync(CancellationToken ct = default)
            => _source.ListBackupIdsAsync(ct);

        public Task<BackupManifest?> ReadManifestAsync(string backupId, CancellationToken ct = default)
            => _source.ReadManifestAsync(backupId, ct);

        public Task<Stream?> OpenReadAsync(string backupId, string fileName, CancellationToken ct = default)
            => _source.OpenReadAsync(backupId, fileName, ct);

        public Task<IReadOnlyList<string>> ListFilesAsync(string backupId, CancellationToken ct = default)
            => _source.ListFilesAsync(backupId, ct);

        public Task DeleteBackupAsync(string backupId, CancellationToken ct = default)
            => _source.DeleteBackupAsync(backupId, ct);
    }

    /// <summary>A source whose list of ids fails as <paramref name="fail"/> says.</summary>
    private sealed class FailingSource(Action fail) : IBackupSource
    {
        public Task<IReadOnlyList<string>> ListBackupIdsAsync(CancellationToken ct = default)
        {
            fail();
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<BackupManifest?> ReadManifestAsync(string backupId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<Stream?> OpenReadAsync(string backupId, string fileName, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListFilesAsync(string backupId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task DeleteBackupAsync(string backupId, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    public void Dispose()
    {
        foreach (var dir in _dirs.Where(Directory.Exists))
            Directory.Delete(dir, recursive: true);
    }
}
