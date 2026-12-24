using System.Security.Cryptography;
using System.Text;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A merge or rollup takes a full backup and then every incremental after it, oldest first. The order, the
/// kind of each input and the absence of gaps are checked from the manifests before anything is written.
/// </summary>
[Collection("Azurite")]
public sealed class BackupChainOrderTests(AzuriteFixture azurite) : IDisposable
{
    private const string Expected = "u1=v3 u2=keep u5=from-i2 u6=from-i3";

    private readonly TableServiceClient _svc = new(azurite.ConnectionString);
    private readonly byte[] _key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private readonly string _prefix = NewPrefix();
    private readonly List<string> _dirs = [];

    // ── refused ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("reorder")]
    [InlineData("replay")]
    [InlineData("replayed copy")]
    [InlineData("gap")]
    [InlineData("later full")]
    [InlineData("incremental first")]
    [InlineData("second full")]
    public async Task A_merge_refuses_a_chain_that_is_not_in_order_and_writes_nothing(string shape)
    {
        var chain = await BuildChainAsync();
        var (full, incrementals) = Shape(chain, shape);
        var output = NewDir();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(chain.Dir).MergeToTargetAsync(
            full, incrementals, new FileSystemBackupTarget(output), gzip: false, newBackupId: "merged",
            manifestKey: _key));

        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("reorder")]
    [InlineData("replay")]
    [InlineData("replayed copy")]
    [InlineData("gap")]
    [InlineData("later full")]
    [InlineData("incremental first")]
    [InlineData("second full")]
    public async Task A_rollup_refuses_a_chain_that_is_not_in_order_and_touches_nothing(string shape)
    {
        var chain = await BuildChainAsync();
        var (full, incrementals) = Shape(chain, shape);
        var before = Snapshot(chain.Dir);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(chain.Dir).RollupAndCleanAsync(
            full, incrementals, gzip: false, newBackupId: "rolled", manifestKey: _key));

        Assert.Equal(before, Snapshot(chain.Dir));
    }

    [Theory]
    [InlineData("reorder")]
    [InlineData("gap")]
    public async Task A_merge_to_a_callback_refuses_a_chain_that_is_not_in_order(string shape)
    {
        var chain = await BuildChainAsync();
        var (full, incrementals) = Shape(chain, shape);
        var tables = new List<string>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(chain.Dir).MergeToCallbackAsync(
            full, incrementals, async (table, stream) =>
            {
                tables.Add(table);
                await stream.CopyToAsync(Stream.Null);
            }));

        Assert.Empty(tables);
    }

    /// <summary>With nothing after it, only what says an incremental is no full backup refuses it.</summary>
    [Fact]
    public async Task A_lone_incremental_is_not_written_out_as_a_full()
    {
        var chain = await BuildChainAsync();
        var output = NewDir();
        var before = Snapshot(chain.Dir);

        var merge = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(chain.Dir).MergeToTargetAsync(
            chain.I1, [], new FileSystemBackupTarget(output), gzip: false, newBackupId: "merged",
            manifestKey: _key));
        var rollup = await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(chain.Dir).RollupAndCleanAsync(
            chain.I1, [], gzip: false, newBackupId: "rolled", manifestKey: _key));

        const string reason = "was given as the full backup but its manifest says it is an incremental";
        Assert.Contains(reason, merge.Message, StringComparison.Ordinal);
        Assert.Contains(reason, rollup.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
        Assert.Equal(before, Snapshot(chain.Dir));
    }

    [Fact]
    public async Task A_first_input_of_neither_mode_is_refused()
    {
        var dir = NewDir();
        await new FileSystemBackupTarget(dir).WriteManifestAsync(
            "full", new BackupManifest { BackupId = "full", Mode = "differential" });
        var output = NewDir();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToTargetAsync(
            "full", [], new FileSystemBackupTarget(output), gzip: false, newBackupId: "merged"));

        Assert.Contains("is not a full backup (mode 'differential')", refused.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task Two_incrementals_taken_at_the_same_time_are_refused()
    {
        var chain = await BuildChainAsync();
        var copy = (await new FileSystemBackupSource(chain.Dir).ReadManifestAsync(CopyOfFirstIncremental))!;
        // A backup under its own id, alike the first incremental in all else.
        copy.BackupId = CopyOfFirstIncremental;
        ManifestAuthentication.Sign(copy, _key);
        await new FileSystemBackupTarget(chain.Dir).WriteManifestAsync(CopyOfFirstIncremental, copy);
        var before = Snapshot(chain.Dir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(chain.Dir).RollupAndCleanAsync(
            chain.Full, [chain.I1, CopyOfFirstIncremental], gzip: false, newBackupId: "rolled", manifestKey: _key));

        Assert.Contains($"not after '{chain.I1}'", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(chain.Dir));
    }

    [Theory]
    [InlineData("the full")]
    [InlineData("an incremental")]
    [InlineData("an incremental in other casing")]
    public async Task A_rollup_refuses_to_take_the_id_of_one_of_its_inputs(string taken)
    {
        var chain = await BuildChainAsync();
        var newId = taken switch
        {
            "the full" => chain.Full,
            "an incremental" => chain.I1,
            _ => chain.I1.ToUpperInvariant(),
        };
        var before = Snapshot(chain.Dir);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(chain.Dir).RollupAndCleanAsync(
            chain.Full, [chain.I1, chain.I2, chain.I3], gzip: false, newBackupId: newId, manifestKey: _key));

        Assert.Equal(before, Snapshot(chain.Dir));
    }

    [Theory]
    [InlineData("the full")]
    [InlineData("an incremental")]
    [InlineData("an incremental in other casing")]
    public async Task A_merge_refuses_to_take_the_id_of_one_of_its_inputs(string taken)
    {
        var chain = await BuildChainAsync();
        var newId = taken switch
        {
            "the full" => chain.Full,
            "an incremental" => chain.I1,
            _ => chain.I1.ToUpperInvariant(),
        };
        var before = Snapshot(chain.Dir);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(chain.Dir).MergeToTargetAsync(
            chain.Full, [chain.I1, chain.I2, chain.I3], new FileSystemBackupTarget(chain.Dir),
            gzip: false, newBackupId: newId, manifestKey: _key));

        Assert.Equal(before, Snapshot(chain.Dir));
    }

    [Fact]
    public async Task A_merge_with_no_id_given_is_refused_when_the_time_gives_an_input_id()
    {
        var dir = NewDir();
        var target = new FileSystemBackupTarget(dir);
        var now = DateTimeOffset.UtcNow;
        // A full and incrementals whose ids cover the next half minute, so the derived id is one of them.
        var ids = Enumerable.Range(0, 30).Select(s => now.AddSeconds(s).ToString("yyyyMMdd-HHmmss")).ToArray();
        for (var i = 0; i < ids.Length; i++)
        {
            await target.WriteManifestAsync(ids[i], new BackupManifest
            {
                BackupId = ids[i],
                BackupTimestamp = now.AddHours(-1).AddSeconds(i),
                Mode = i == 0 ? "full" : "incremental",
                Watermark = i == 0 ? null : now.AddHours(-1).AddSeconds(i - 1),
                Compressed = false,
            });
        }
        var before = Snapshot(dir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Merge(dir).MergeToTargetAsync(ids[0], ids[1..], target, gzip: false));

        Assert.Contains("is the id of one of the inputs", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(dir));
    }

    [Theory]
    [InlineData("the full", "did not finish: start from another full backup.")]
    [InlineData("an incremental",
        "did not finish: leave it out of the list. Its run did not move the watermark, so the next incremental "
        + "covers the same window.")]
    public async Task An_input_without_a_manifest_is_refused(string missing, string remedy)
    {
        var chain = await BuildChainAsync();
        var id = missing == "the full" ? chain.Full : chain.I2;
        File.Delete(Path.Combine(chain.Dir, id, "_manifest.json"));
        var before = Snapshot(chain.Dir);
        var rollup = Rollup(chain.Dir);
        rollup.AllowUncheckedChain = true;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => rollup.RollupAndCleanAsync(
            chain.Full, [chain.I1, chain.I2, chain.I3], gzip: false, newBackupId: "rolled"));

        Assert.Contains($"'{id}' has no manifest", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith($"The manifest is written last, so a backup without one {remedy}", refused.Message,
            StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(chain.Dir));
    }

    // ── another chain ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("among this chain's")]
    [InlineData("alone")]
    public async Task A_rollup_refuses_an_incremental_of_another_chain(string listed)
    {
        var c = await BuildTwoChainsAsync();
        string[] incrementals = listed == "alone" ? [c.OtherI1] : [c.I1, c.OtherI2, c.I2];
        var before = Snapshot(c.Dir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(c.Dir).RollupAndCleanAsync(
            c.Full, incrementals, gzip: false, newBackupId: "rolled", manifestKey: _key));

        Assert.Contains("belongs to another chain", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"'{c.Prefix}'", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"'{c.OtherPrefix}'", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowUncheckedChain", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(c.Dir));
    }

    [Fact]
    public async Task A_rollup_keeps_its_table_prefix_and_refuses_another_chain_onto_it()
    {
        var c = await BuildTwoChainsAsync();
        await Rollup(c.Dir).RollupAndCleanAsync(
            c.Full, [c.I1], gzip: false, newBackupId: "rolled", manifestKey: _key);
        var before = Snapshot(c.Dir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(c.Dir).RollupAndCleanAsync(
            "rolled", [c.OtherI2], gzip: false, newBackupId: "rolled-again", manifestKey: _key));

        Assert.Contains("belongs to another chain", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(c.Dir));

        var twice = await Rollup(c.Dir).RollupAndCleanAsync(
            "rolled", [c.I2], gzip: false, newBackupId: "rolled-again", manifestKey: _key);

        Assert.Equal(c.Prefix, twice.TablePrefix);
        refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(c.Dir).RollupAndCleanAsync(
            "rolled-again", [c.OtherI2], gzip: false, newBackupId: "rolled-thrice", manifestKey: _key));
        Assert.Contains("belongs to another chain", refused.Message, StringComparison.Ordinal);
    }

    // ── a narrower set of tables ─────────────────────────────────────────────

    /// <summary>
    /// Incrementals of Users and Roles, and of Users alone, taken in turn on one full of both. A narrow one is
    /// later than the watermark of the wide one after it, so by the times alone it stands in for the wide one
    /// before that.
    /// </summary>
    [Fact]
    public async Task A_rollup_refuses_a_narrower_incremental_and_takes_the_wide_chain_without_it()
    {
        var roles = _svc.GetTableClient(_prefix + "Roles");
        await roles.CreateIfNotExistsAsync();
        Task PutRole(string id, string value) => roles.UpsertEntityAsync(
            new TableEntity(id, "profile") { ["Value"] = value }, TableUpdateMode.Replace);
        var wide = await NewStoreAsync(tables: ["Users", "Roles"]);
        var narrow = await NewStoreAsync(dir: wide.Dir, tables: ["Users"]);
        await wide.Put("u1", "v1");
        await PutRole("r1", "v1");
        var full = await wide.BackupAsync(incremental: false);
        await wide.Put("u1", "v2");
        // The narrow set has no watermark of its own yet.
        var n1 = await narrow.BackupAsync(since: full.BackupTimestamp);
        await PutRole("r1", "from-w1");
        var w1 = await wide.BackupAsync();
        await wide.Put("u2", "from-n2");
        var n2 = await narrow.BackupAsync();
        await PutRole("r2", "from-w2");
        var w2 = await wide.BackupAsync();
        var before = Snapshot(wide.Dir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Rollup(wide.Dir).RollupAndCleanAsync(
            full.BackupId, [n1.BackupId, n2.BackupId, w2.BackupId], gzip: false, newBackupId: "rolled",
            manifestKey: _key));

        Assert.Contains($"'{n1.BackupId}': it does not include Roles", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowUncheckedChain", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(wide.Dir));

        await Rollup(wide.Dir).RollupAndCleanAsync(
            full.BackupId, [w1.BackupId, w2.BackupId], gzip: false, newBackupId: "rolled", manifestKey: _key);

        Assert.Equal("r1=from-w1 r2=from-w2", await RestoredTableAsync("Roles", wide.Dir, "rolled"));
        Assert.Equal("u1=v2 u2=from-n2", await RestoredAsync(wide.Dir, "rolled"));
    }

    /// <summary>A table an incremental adds to the chain is asked of the incrementals after it.</summary>
    [Fact]
    public async Task An_incremental_may_add_a_table_and_the_next_may_not_drop_it()
    {
        var dir = NewDir();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await WriteManifestAsync(dir, "full", start, null, 1, "Users");
        await WriteManifestAsync(dir, "i1", start.AddHours(1), start, 1, "Users", "Roles");
        await WriteManifestAsync(dir, "i2", start.AddHours(2), start.AddHours(1), 1, "Users");
        var target = new FileSystemBackupTarget(dir);

        await Merge(dir).MergeToTargetAsync("full", ["i1"], target, gzip: false, newBackupId: "added");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Merge(dir).MergeToTargetAsync("full", ["i1", "i2"], target, gzip: false, newBackupId: "merged"));

        Assert.Contains("'i2': it does not include Roles", refused.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(dir, "merged")));

        // A table the full lists is asked for even where the full found it empty.
        await WriteManifestAsync(dir, "empty", start, null, 0, "Users", "Roles");
        var narrow = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Merge(dir).MergeToTargetAsync("empty", ["i2"], target, gzip: false, newBackupId: "merged"));
        Assert.Contains("'i2': it does not include Roles", narrow.Message, StringComparison.Ordinal);
    }

    /// <summary>A change-log run lists a table that does not exist, at zero rows; a scan leaves it out.</summary>
    [Fact]
    public async Task A_scan_after_a_change_log_run_merges_though_a_table_of_the_set_does_not_exist()
    {
        string[] tables = ["Users", "UserLogins"];
        var scan = await NewStoreAsync(tables: tables);
        var changeLog = await NewStoreAsync(
            dir: scan.Dir, tables: tables, changeLogged: BackupDefaults.ChangeLoggedTables);
        await scan.Put("u1", "v1");
        var full = await scan.BackupAsync(incremental: false);
        await scan.Put("u1", "v2");
        var i1 = await changeLog.BackupAsync();
        await scan.Put("u2", "from-i2");
        var i2 = await scan.BackupAsync();
        Assert.Equal(0, i1.Tables["UserLogins"].EntityCount);
        Assert.DoesNotContain("UserLogins", i2.Tables.Keys);

        await Merge(scan.Dir).MergeToTargetAsync(
            full.BackupId, [i1.BackupId, i2.BackupId], new FileSystemBackupTarget(scan.Dir),
            gzip: false, newBackupId: "merged", manifestKey: _key);

        Assert.Equal("u1=v2 u2=from-i2", await RestoredAsync(scan.Dir, "merged"));
    }

    /// <summary>With no prefix on the full, nothing says which of two differing incrementals is the foreign one.</summary>
    [Fact]
    public async Task Incrementals_of_two_prefixes_on_a_full_that_records_none_are_both_named()
    {
        var dir = NewDir();
        var target = new FileSystemBackupTarget(dir);
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await WriteManifestAsync(dir, "full", start, null, 1, "Users");
        foreach (var (id, hour, prefix) in new[] { ("i1", 1, "other"), ("i2", 2, "mine") })
            await target.WriteManifestAsync(id, new BackupManifest
            {
                BackupId = id,
                BackupTimestamp = start.AddHours(hour),
                Mode = "incremental",
                TablePrefix = prefix,
            });

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Merge(dir).MergeToTargetAsync("full", ["i1", "i2"], target, gzip: false, newBackupId: "merged"));

        Assert.Equal(
            "Refusing to merge backup 'i2': it was taken from the tables with prefix 'mine', and 'i1' from those "
            + "with prefix 'other', so they belong to different chains. Full backup 'full' does not record its "
            + "own, so leave out the one that was not taken from the same tables as the full backup. Nothing was "
            + "written.",
            refused.Message);
        Assert.False(Directory.Exists(Path.Combine(dir, "merged")));
    }

    /// <summary>
    /// What an incremental records proves nothing about the full: its parent id is not unique across stores, and
    /// may be missing. Its own, another chain's under the same parent id, and another chain's with no parent.
    /// </summary>
    [Theory]
    [InlineData("mine", "full")]
    [InlineData("other", "full")]
    [InlineData("other", null)]
    public async Task A_full_with_no_prefix_gives_an_output_with_none(string prefix, string? parent)
    {
        var dir = NewDir();
        var target = new FileSystemBackupTarget(dir);
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await WriteManifestAsync(dir, "full", start, null, 1, "Users");
        await WriteIncrementalAsync(dir, "i1", start.AddHours(1), start, parent, prefix);
        await WriteIncrementalAsync(dir, "i2", start.AddHours(2), start.AddHours(1), parent, prefix);

        var merged = await Merge(dir).MergeToTargetAsync(
            "full", ["i1", "i2"], target, gzip: false, newBackupId: "merged");

        Assert.Null(merged.TablePrefix);
    }

    // ── an incremental older than the full ───────────────────────────────────

    /// <summary>
    /// An incremental started a few milliseconds before a full, in the same second: by id it sorts after the
    /// full. A full that was taken holds what the incremental does; a rollup may not.
    /// </summary>
    [Theory]
    [InlineData("its prefix")]
    [InlineData("where its data ends")]
    [InlineData("neither")]
    public async Task An_incremental_older_than_the_full_is_refused_saying_whether_to_leave_it_out(string records)
    {
        const string fullId = "20260101-000000", olderId = "20260101-000000-incr", nextId = "20260101-010000-incr";
        var dir = NewDir();
        var target = new FileSystemBackupTarget(dir);
        var taken = new DateTimeOffset(2026, 1, 1, 0, 0, 0, 500, TimeSpan.Zero);
        var older = taken.AddMilliseconds(-5);
        await target.WriteManifestAsync(fullId, new BackupManifest
        {
            BackupId = fullId,
            BackupTimestamp = taken,
            TablePrefix = records == "its prefix" ? "" : null,
            Watermark = records == "where its data ends" ? taken : null,
        });
        await WriteManifestAsync(dir, olderId, older, older.AddHours(-1), 1, "Users");
        await WriteManifestAsync(dir, nextId, taken.AddHours(1), older, 1, "Users");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(dir).MergeToTargetAsync(
            fullId, [olderId, nextId], target, gzip: false, newBackupId: "merged"));

        Assert.Contains($"'{olderId}'", refused.Message, StringComparison.Ordinal);
        var advice = records switch
        {
            "its prefix" => "That full backup and the incrementals after it hold everything this one does, so "
                + "leave it out of the list.",
            "where its data ends" => "To merge a chain you have checked by hand, set AllowUncheckedChain.",
            _ => $"If '{fullId}' is a backup that was taken, it and the incrementals after it hold everything this "
                + "one does: leave this one out of the list. If it is a rollup made by an earlier version, that did "
                + "not record how far its data runs and is taken to run to the time of the rollup, so this one may "
                + "hold changes the rollup does not: check by hand and set AllowUncheckedChain.",
        };
        Assert.EndsWith($"). {advice} Nothing was written.", refused.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(dir, "merged")));

        var merge = Merge(dir);
        merge.OnWarning = _ => { };
        await merge.MergeToTargetAsync(fullId, [nextId], target, gzip: false, newBackupId: "merged");
    }

    // ── the override ─────────────────────────────────────────────────────────

    [Fact]
    public async Task An_unchecked_chain_merges_as_listed_and_says_so()
    {
        var chain = await BuildChainAsync();
        var warnings = new List<string>();
        var merge = Merge(chain.Dir);
        merge.AllowUncheckedChain = true;
        merge.OnWarning = warnings.Add;

        await merge.MergeToTargetAsync(
            chain.Full, [chain.I1, chain.I3], new FileSystemBackupTarget(chain.Dir),
            gzip: false, newBackupId: "merged", manifestKey: _key);

        Assert.Contains("AllowUncheckedChain", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal("u1=v2 u2=keep u3=doomed u4=short-lived u6=from-i3", await RestoredAsync(chain.Dir, "merged"));

        warnings.Clear();
        var rollup = Rollup(chain.Dir);
        rollup.AllowUncheckedChain = true;
        rollup.OnWarning = warnings.Add;
        await rollup.RollupAndCleanAsync(
            chain.Full, [chain.I2, chain.I1, chain.I3], gzip: false, newBackupId: "rolled", manifestKey: _key);

        Assert.Single(warnings);
        Assert.Equal("u1=v2 u2=keep u5=from-i2 u6=from-i3", await RestoredAsync(chain.Dir, "rolled"));
    }

    [Theory]
    [InlineData("replay")]
    [InlineData("replayed copy")]
    public async Task An_unchecked_chain_still_takes_each_backup_once(string shape)
    {
        var chain = await BuildChainAsync();
        var (full, incrementals) = Shape(chain, shape);
        var merge = Merge(chain.Dir);
        merge.AllowUncheckedChain = true;
        var output = NewDir();

        await Assert.ThrowsAsync<InvalidOperationException>(() => merge.MergeToTargetAsync(
            full, incrementals, new FileSystemBackupTarget(output), gzip: false, newBackupId: "merged"));

        Assert.False(Directory.Exists(output));
    }

    // ── what a rollup deletes ────────────────────────────────────────────────

    [Fact]
    public async Task A_rollup_that_does_not_read_back_keeps_its_inputs()
    {
        var chain = await BuildChainAsync();
        var source = new FileSystemBackupSource(chain.Dir);
        var rollup = new RollupService(source, new LossyTarget(new FileSystemBackupTarget(chain.Dir)));
        var before = await source.ListBackupIdsAsync();

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => rollup.RollupAndCleanAsync(
            chain.Full, [chain.I1, chain.I2, chain.I3], gzip: false, newBackupId: "rolled", manifestKey: _key));

        Assert.Contains("have not been deleted", failed.Message, StringComparison.Ordinal);
        Assert.Equal(before.Append("rolled"), await source.ListBackupIdsAsync());
    }

    [Theory]
    [InlineData(true, "the manifest read back is not the one written.")]
    [InlineData(false, "it holds 'Extra.jsonl', which its manifest does not list.")]
    public async Task A_rollup_keeps_its_inputs_when_what_is_read_back_differs(bool changedManifest, string reason)
    {
        var chain = await BuildChainAsync();
        var source = new FileSystemBackupSource(chain.Dir);
        var rollup = Rollup(chain.Dir);
        rollup.VerifySource = new MisreadingSource(source, changedManifest);
        var before = await source.ListBackupIdsAsync();

        // Without the manifest key, whose MAC would refuse a changed manifest before the comparison does.
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => rollup.RollupAndCleanAsync(
            chain.Full, [chain.I1, chain.I2, chain.I3], gzip: false, newBackupId: "rolled"));

        Assert.Contains(reason, failed.Message, StringComparison.Ordinal);
        Assert.Equal(before.Append("rolled"), await source.ListBackupIdsAsync());
    }

    [Fact]
    public async Task A_rollup_into_another_store_is_read_back_from_that_store()
    {
        var chain = await BuildChainAsync();
        var source = new FileSystemBackupSource(chain.Dir);
        var other = NewDir();
        var rollup = new RollupService(source, new FileSystemBackupTarget(other));
        var before = Snapshot(chain.Dir);
        Task<BackupManifest> Run() => rollup.RollupAndCleanAsync(
            chain.Full, [chain.I1, chain.I2, chain.I3], gzip: false, newBackupId: "rolled", manifestKey: _key);

        await Assert.ThrowsAsync<InvalidOperationException>(Run);
        Assert.Equal(before, Snapshot(chain.Dir));

        rollup.VerifySource = new FileSystemBackupSource(other);
        await Run();

        Assert.Equal(new[] { chain.LaterFull, CopyOfFirstIncremental }, await source.ListBackupIdsAsync());
        Assert.Equal(Expected, await RestoredAsync(other, "rolled"));
    }

    [Fact]
    public async Task A_rollup_with_no_id_given_waits_for_an_id_none_of_its_inputs_has()
    {
        // Inputs under the ids of this second and the next few, so that the id a rollup would take is one of them
        // whenever in that time it asks.
        var dir = NewDir();
        var now = DateTimeOffset.UtcNow;
        var ids = Enumerable.Range(0, 4).Select(i => now.AddSeconds(i).ToString("yyyyMMdd-HHmmss")).ToList();
        foreach (var id in ids)
            await WriteManifestAsync(dir, id, now, watermark: null, rows: 1, "Users");
        var rollup = Rollup(dir);
        rollup.AllowUncheckedChain = true;
        rollup.OnWarning = _ => { };

        var rolled = await rollup.RollupAsync(ids[0], ids[1..], gzip: false);

        Assert.DoesNotContain(rolled.BackupId, ids);
    }

    /// <summary>A folder's name is often the id, so a link or a mount point gives a good backup another one.</summary>
    [Fact]
    public async Task A_restore_warns_of_a_backup_held_under_another_id_and_restores_it()
    {
        var chain = await BuildChainAsync();
        var warnings = new List<string>();

        var restored = await RestoredAsync(chain.Dir, CopyOfFirstIncremental, warnings);

        Assert.Equal(await RestoredAsync(chain.Dir, chain.I1), restored);
        var warning = Assert.Single(warnings);
        Assert.Contains($"'{CopyOfFirstIncremental}'", warning, StringComparison.Ordinal);
        Assert.Contains($"names '{chain.I1}'", warning, StringComparison.Ordinal);
        // Printed before the checks that can still refuse.
        Assert.EndsWith("That alone does not stop the restore.", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("restored", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restore_warns_of_a_backup_held_under_its_id_in_another_letter_case()
    {
        var chain = await BuildChainAsync();
        var otherCase = chain.I1.ToUpperInvariant();
        Assert.NotEqual(chain.I1, otherCase);
        CopyBackup(Path.Combine(chain.Dir, chain.I1), Path.Combine(chain.Dir, otherCase));
        var warnings = new List<string>();

        await RestoredAsync(chain.Dir, otherCase, warnings);

        Assert.Contains($"names '{chain.I1}'", Assert.Single(warnings), StringComparison.Ordinal);
    }

    // ── accepted ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_chain_in_order_merges()
    {
        var chain = await BuildChainAsync();
        var output = NewDir();

        var merged = await Merge(chain.Dir).MergeToTargetAsync(
            chain.Full, [chain.I1, chain.I2, chain.I3], new FileSystemBackupTarget(output),
            gzip: false, newBackupId: "merged", manifestKey: _key);

        Assert.True(ManifestAuthentication.Verify(merged, _key));
        Assert.Equal(Expected, await RestoredAsync(output, "merged"));
    }

    [Fact]
    public async Task A_rollup_of_a_chain_in_order_replaces_its_inputs()
    {
        var chain = await BuildChainAsync();

        await Rollup(chain.Dir).RollupAndCleanAsync(
            chain.Full, [chain.I1, chain.I2, chain.I3], gzip: false, newBackupId: "rolled", manifestKey: _key);

        // The full taken after the chain and the copy were not inputs.
        Assert.Equal(
            new[] { chain.LaterFull, CopyOfFirstIncremental, "rolled" },
            await new FileSystemBackupSource(chain.Dir).ListBackupIdsAsync());
        Assert.Equal(Expected, await RestoredAsync(chain.Dir, "rolled"));
    }

    /// <summary>
    /// A rollup does not move the chain root or the watermark: the incrementals after it go on naming the full
    /// it folded in, and one of them may have been taken before the rollup ran.
    /// </summary>
    [Fact]
    public async Task Incrementals_taken_around_a_rollup_merge_onto_it()
    {
        var store = await NewStoreAsync();
        await store.Put("u1", "v1");
        var full = await store.BackupAsync(incremental: false);
        await store.Put("u1", "v2");
        var i1 = await store.BackupAsync();
        await store.Put("u2", "from-i2");
        var i2 = await store.BackupAsync();
        await store.Put("u3", "from-i3");
        var i3 = await store.BackupAsync(); // before the rollup, and not part of it
        await NextIdAsync();
        await Rollup(store.Dir).RollupAndCleanAsync(
            full.BackupId, [i1.BackupId, i2.BackupId], gzip: false, newBackupId: "rolled", manifestKey: _key);
        await store.Put("u4", "from-i4");
        var i4 = await store.BackupAsync();
        Assert.Equal(full.BackupId, i4.ParentBackupId);

        await Merge(store.Dir).MergeToTargetAsync(
            "rolled", [i3.BackupId, i4.BackupId], new FileSystemBackupTarget(store.Dir),
            gzip: false, newBackupId: "merged", manifestKey: _key);
        Assert.Equal(
            "u1=v2 u2=from-i2 u3=from-i3 u4=from-i4", await RestoredAsync(store.Dir, "merged"));

        // And a rollup rolls up again.
        await Rollup(store.Dir).RollupAndCleanAsync(
            "rolled", [i3.BackupId], gzip: false, newBackupId: "rolled-again", manifestKey: _key);
        await Merge(store.Dir).MergeToTargetAsync(
            "rolled-again", [i4.BackupId], new FileSystemBackupTarget(store.Dir),
            gzip: false, newBackupId: "merged-again", manifestKey: _key);
        Assert.Equal(
            "u1=v2 u2=from-i2 u3=from-i3 u4=from-i4", await RestoredAsync(store.Dir, "merged-again"));
    }

    [Fact]
    public async Task A_rollup_records_how_far_its_data_runs_and_refuses_a_gap_after_it()
    {
        var chain = await BuildChainAsync();
        var source = new FileSystemBackupSource(chain.Dir);
        var i2 = (await source.ReadManifestAsync(chain.I2))!;

        var rolled = await Rollup(chain.Dir).RollupAsync(
            chain.Full, [chain.I1, chain.I2], gzip: false, newBackupId: "rolled", manifestKey: _key);
        var again = await Rollup(chain.Dir).RollupAsync(
            "rolled", [], gzip: false, newBackupId: "rolled-again", manifestKey: _key);

        Assert.Equal(i2.BackupTimestamp, rolled.Watermark);
        Assert.Equal(i2.BackupTimestamp, again.Watermark);

        // Onto the rollup of the full and the first incremental, the second is the one that must come next.
        await Rollup(chain.Dir).RollupAsync(
            chain.Full, [chain.I1], gzip: false, newBackupId: "shorter", manifestKey: _key);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Merge(chain.Dir).MergeToTargetAsync(
            "shorter", [chain.I3], new FileSystemBackupTarget(chain.Dir), gzip: false, newBackupId: "merged"));
    }

    [Fact]
    public async Task An_incremental_reaching_further_back_than_the_one_before_it_merges()
    {
        var store = await NewStoreAsync();
        await store.Put("u1", "v1");
        var full = await store.BackupAsync(incremental: false);
        await store.Put("u1", "v2");
        var i1 = await store.BackupAsync();
        await store.Put("u2", "from-i2");
        var backstop = await store.BackupAsync(since: full.BackupTimestamp);
        Assert.True(backstop.Watermark < i1.BackupTimestamp);

        await Merge(store.Dir).MergeToTargetAsync(
            full.BackupId, [i1.BackupId, backstop.BackupId], new FileSystemBackupTarget(store.Dir),
            gzip: false, newBackupId: "merged", manifestKey: _key);

        Assert.Equal("u1=v2 u2=from-i2", await RestoredAsync(store.Dir, "merged"));
    }

    // ── an archive written before these checks ───────────────────────────────

    [Fact]
    public async Task An_archive_written_by_an_earlier_version_still_merges_and_restores()
    {
        var dir = await EarlierArchive.WriteAsync(NewDir());
        const string state = "u1=v2 u2=keep u4=from-i2 u5=from-i3";

        Assert.Equal(state, await RestoredAsync(
            dir, EarlierArchive.Full, EarlierArchive.I1, EarlierArchive.I2, EarlierArchive.I3));

        var warnings = new List<string>();
        var merge = Merge(dir);
        merge.OnWarning = warnings.Add;
        await merge.MergeToTargetAsync(
            EarlierArchive.Full, [EarlierArchive.I1, EarlierArchive.I2, EarlierArchive.I3],
            new FileSystemBackupTarget(dir), gzip: false, newBackupId: "merged",
            manifestKey: EarlierArchive.Key);

        Assert.Contains("which tables they were asked to read", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal(state, await RestoredAsync(dir, "merged"));
    }

    /// <summary>
    /// The earlier archive records no table prefix, so incrementals naming different chain roots can only be
    /// warned about. Merged without the manifest key, as the edit breaks the MAC.
    /// </summary>
    [Fact]
    public async Task Without_a_recorded_prefix_a_merge_warns_when_the_chain_roots_differ()
    {
        const string otherRoot = "20200101-000000";
        var dir = await EarlierArchive.WriteAsync(NewDir());
        var manifest = (await new FileSystemBackupSource(dir).ReadManifestAsync(EarlierArchive.I2))!;
        manifest.ParentBackupId = otherRoot;
        await new FileSystemBackupTarget(dir).WriteManifestAsync(EarlierArchive.I2, manifest);
        var warnings = new List<string>();
        var merge = Merge(dir);
        merge.OnWarning = warnings.Add;
        Task<BackupManifest> Run(string newId) => merge.MergeToTargetAsync(
            EarlierArchive.Full, [EarlierArchive.I1, EarlierArchive.I2, EarlierArchive.I3],
            new FileSystemBackupTarget(dir), gzip: false, newBackupId: newId);

        await Run("merged");

        Assert.Equal(2, warnings.Count);
        var warning = Assert.Single(warnings, w => w.Contains("chain root", StringComparison.Ordinal));
        Assert.Contains($"'{EarlierArchive.Full}', '{otherRoot}'", warning, StringComparison.Ordinal);
        Assert.Contains("cannot be checked", warning, StringComparison.Ordinal);

        warnings.Clear();
        merge.AllowUncheckedChain = true;
        await Run("merged-unchecked");

        Assert.Contains("AllowUncheckedChain", Assert.Single(warnings), StringComparison.Ordinal);
    }

    /// <summary>
    /// The earlier rollup ran after the second incremental was taken and did not include it. All it recorded is
    /// when it ran, so that incremental is refused until the chain is declared checked.
    /// </summary>
    [Fact]
    public async Task A_rollup_made_by_an_earlier_version_takes_the_incrementals_after_it()
    {
        var dir = await EarlierArchive.WriteAsync(NewDir());
        Task<BackupManifest> Run(MergeService merge, string newId, params string[] incrementals)
            => merge.MergeToTargetAsync(
                EarlierArchive.Rollup, incrementals, new FileSystemBackupTarget(dir),
                gzip: false, newBackupId: newId, manifestKey: EarlierArchive.Key);

        await Run(Merge(dir), "after", EarlierArchive.I3);
        Assert.Equal("u1=v2 u2=keep u5=from-i3", await RestoredAsync(dir, "after"));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Run(Merge(dir), "merged", EarlierArchive.I2, EarlierArchive.I3));
        Assert.Contains("AllowUncheckedChain", refused.Message, StringComparison.Ordinal);

        var unchecked_ = Merge(dir);
        unchecked_.AllowUncheckedChain = true;
        unchecked_.OnWarning = _ => { };
        await Run(unchecked_, "merged", EarlierArchive.I2, EarlierArchive.I3);
        Assert.Equal("u1=v2 u2=keep u4=from-i2 u5=from-i3", await RestoredAsync(dir, "merged"));
    }

    /// <summary>
    /// Rolled up again, an earlier rollup has the time it ran recorded as where its data ends, though the second
    /// incremental, taken before that, is not in it.
    /// </summary>
    [Fact]
    public async Task A_rollup_of_an_earlier_rollup_does_not_advise_leaving_the_incremental_out()
    {
        var dir = await EarlierArchive.WriteAsync(NewDir());
        var target = new FileSystemBackupTarget(dir);
        await Merge(dir).MergeToTargetAsync(
            EarlierArchive.Rollup, [], target, gzip: false, newBackupId: "rerolled", manifestKey: EarlierArchive.Key);
        await Merge(dir).MergeToTargetAsync(
            "rerolled", [], target, gzip: false, newBackupId: "rerolled-again", manifestKey: EarlierArchive.Key);
        Task<BackupManifest> Run(MergeService merge, string full) => merge.MergeToTargetAsync(
            full, [EarlierArchive.I2, EarlierArchive.I3], target, gzip: false, newBackupId: "merged",
            manifestKey: EarlierArchive.Key);

        foreach (var full in new[] { "rerolled", "rerolled-again" })
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Merge(dir), full));

            Assert.Contains($"before the data full backup '{full}' holds", refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("leave", refused.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("AllowUncheckedChain", refused.Message, StringComparison.Ordinal);
        }

        var unchecked_ = Merge(dir);
        unchecked_.AllowUncheckedChain = true;
        unchecked_.OnWarning = _ => { };
        await Run(unchecked_, "rerolled");
        Assert.Equal("u1=v2 u2=keep u4=from-i2 u5=from-i3", await RestoredAsync(dir, "merged"));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>Stores every file it is given short of its last byte.</summary>
    private sealed class LossyTarget(IBackupTarget inner) : IBackupTarget
    {
        public async Task<Stream> OpenWriteAsync(string backupId, string fileName, CancellationToken ct = default)
            => new ShortStream(await inner.OpenWriteAsync(backupId, fileName, ct));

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

    /// <summary>Reads back a manifest other than the one stored, or else a data file it does not list.</summary>
    private sealed class MisreadingSource(IBackupSource inner, bool changedManifest) : IBackupSource
    {
        public async Task<BackupManifest?> ReadManifestAsync(string backupId, CancellationToken ct = default)
        {
            var manifest = await inner.ReadManifestAsync(backupId, ct);
            if (changedManifest && manifest is not null) manifest.TotalEntities++;
            return manifest;
        }

        public async Task<IReadOnlyList<string>> ListFilesAsync(string backupId, CancellationToken ct = default)
        {
            var files = await inner.ListFilesAsync(backupId, ct);
            return changedManifest ? files : [.. files, "Extra.jsonl"];
        }

        public Task<Stream?> OpenReadAsync(string backupId, string fileName, CancellationToken ct = default)
            => inner.OpenReadAsync(backupId, fileName, ct);

        public Task<IReadOnlyList<string>> ListBackupIdsAsync(CancellationToken ct = default)
            => inner.ListBackupIdsAsync(ct);

        public Task DeleteBackupAsync(string backupId, CancellationToken ct = default)
            => inner.DeleteBackupAsync(backupId, ct);
    }

    private sealed class ShortStream(Stream inner) : MemoryStream
    {
        public override async ValueTask DisposeAsync()
        {
            await using (inner)
                await inner.WriteAsync(ToArray().AsMemory(0, (int)Math.Max(0, Length - 1)));
            await base.DisposeAsync();
        }
    }

    private sealed record Chain(string Dir, string Full, string I1, string I2, string I3, string LaterFull);

    private static (string Full, string[] Incrementals) Shape(Chain c, string shape) => shape switch
    {
        "reorder" => (c.Full, [c.I2, c.I1, c.I3]),
        "replay" => (c.Full, [c.I1, c.I2, c.I3, c.I1]),
        "replayed copy" => (c.Full, [c.I1, c.I2, c.I3, CopyOfFirstIncremental]),
        "gap" => (c.Full, [c.I1, c.I3]),
        "later full" => (c.LaterFull, [c.I1]),
        "incremental first" => (c.I1, [c.I2, c.I3]),
        "second full" => (c.Full, [c.I1, c.I2, c.I3, c.LaterFull]),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    /// <summary>A byte-for-byte copy of the first incremental under a later id.</summary>
    private const string CopyOfFirstIncremental = "99990101-000000-incr";

    private async Task<Chain> BuildChainAsync()
    {
        var store = await NewStoreAsync();
        await store.Put("u1", "v1");
        await store.Put("u2", "keep");
        await store.Put("u3", "doomed");
        var full = await store.BackupAsync(incremental: false);
        await store.Put("u1", "v2");
        await store.Put("u4", "short-lived");
        var i1 = await store.BackupAsync();
        await store.Put("u1", "v3");
        await store.Delete("u3");
        await store.Delete("u4");
        await store.Put("u5", "from-i2");
        var i2 = await store.BackupAsync();
        await store.Put("u6", "from-i3");
        var i3 = await store.BackupAsync();
        var later = await store.BackupAsync(incremental: false);

        CopyBackup(Path.Combine(store.Dir, i1.BackupId), Path.Combine(store.Dir, CopyOfFirstIncremental));

        return new Chain(store.Dir, full.BackupId, i1.BackupId, i2.BackupId, i3.BackupId, later.BackupId);
    }

    private static void CopyBackup(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }

    private sealed record TwoChains(
        string Dir, string Prefix, string OtherPrefix, string Full, string I1, string I2, string OtherI1,
        string OtherI2);

    /// <summary>
    /// Two prefixes under one manifest key, each backed up into its own directory, taken in turn. The other
    /// chain's incrementals are then copied, unchanged, beside this chain.
    /// </summary>
    private async Task<TwoChains> BuildTwoChainsAsync()
    {
        var otherPrefix = NewPrefix();
        var other = await NewStoreAsync(otherPrefix);
        var store = await NewStoreAsync();
        await other.Put("a1", "from-other");
        await store.Put("u1", "v1");
        await other.BackupAsync(incremental: false);
        var full = await store.BackupAsync(incremental: false);
        var otherI1 = await other.BackupAsync();
        var i1 = await store.BackupAsync();
        var otherI2 = await other.BackupAsync();
        var i2 = await store.BackupAsync();

        foreach (var id in new[] { otherI1.BackupId, otherI2.BackupId })
            CopyBackup(Path.Combine(other.Dir, id), Path.Combine(store.Dir, id));

        return new TwoChains(
            store.Dir, _prefix, otherPrefix, full.BackupId, i1.BackupId, i2.BackupId, otherI1.BackupId,
            otherI2.BackupId);
    }

    private sealed record Store(
        string Dir,
        Func<string, string, Task> Put,
        Func<string, Task> Delete,
        Func<bool, DateTimeOffset?, Task<BackupManifest>> Run)
    {
        /// <summary>An incremental from the stored watermark, unless <paramref name="since"/> overrides it.</summary>
        public Task<BackupManifest> BackupAsync(bool incremental = true, DateTimeOffset? since = null)
            => Run(incremental, since);
    }

    private async Task<Store> NewStoreAsync(
        string? prefix = null, string? dir = null, string[]? tables = null, IReadOnlySet<string>? changeLogged = null)
    {
        prefix ??= _prefix;
        tables ??= ["Users"];
        var users = _svc.GetTableClient(prefix + "Users");
        var changes = _svc.GetTableClient(prefix + "Tombstones");
        await users.CreateIfNotExistsAsync();
        await changes.CreateIfNotExistsAsync();
        dir ??= NewDir();
        var target = new FileSystemBackupTarget(dir);

        return new Store(
            dir,
            (id, value) => users.UpsertEntityAsync(
                new TableEntity(id, "profile") { ["Value"] = value }, TableUpdateMode.Replace),
            async id =>
            {
                await users.DeleteEntityAsync(id, "profile");
                await changes.UpsertEntityAsync(new TableEntity("Users", $"{id}|profile")
                {
                    ["OrigPK"] = id,
                    ["OrigRK"] = "profile",
                    ["Op"] = "D",
                });
            },
            async (incremental, since) =>
            {
                await NextIdAsync();
                var manifest = await new BackupService(_svc, target, new BackupOptions
                {
                    TablePrefix = prefix,
                    Tables = tables,
                    ChangeLoggedTables = changeLogged,
                    Incremental = incremental,
                    Gzip = false,
                    ManifestKey = _key,
                    WatermarkOverride = since,
                    WatermarkSkewMargin = TimeSpan.Zero,
                }).RunAsync();
                await Task.Delay(100); // later writes must postdate this backup's watermark
                return manifest;
            });
    }

    /// <summary>Backup ids have one-second resolution.</summary>
    private static Task NextIdAsync() => Task.Delay(1050);

    private static MergeService Merge(string dir) => new(new FileSystemBackupSource(dir));

    private static RollupService Rollup(string dir)
        => new(new FileSystemBackupSource(dir), new FileSystemBackupTarget(dir));

    /// <summary>A manifest with no files that records <paramref name="rows"/> in each table it lists.</summary>
    private static async Task WriteManifestAsync(
        string dir, string id, DateTimeOffset taken, DateTimeOffset? watermark, int rows, params string[] tables)
    {
        await new FileSystemBackupTarget(dir).WriteManifestAsync(id, new BackupManifest
        {
            BackupId = id,
            BackupTimestamp = taken,
            Mode = watermark is null ? "full" : "incremental",
            Watermark = watermark,
            Tables = tables.ToDictionary(t => t, _ => new TableBackupInfo { EntityCount = rows }),
        });
        foreach (var table in tables) await WriteRowsAsync(dir, id, table, rows);
    }

    /// <summary>An incremental of one row of Users that records its prefix and chain root.</summary>
    private static async Task WriteIncrementalAsync(
        string dir, string id, DateTimeOffset taken, DateTimeOffset watermark, string? parent, string prefix)
    {
        await new FileSystemBackupTarget(dir).WriteManifestAsync(id, new BackupManifest
        {
            BackupId = id,
            BackupTimestamp = taken,
            Mode = "incremental",
            Watermark = watermark,
            ParentBackupId = parent,
            TablePrefix = prefix,
            Tables = new() { ["Users"] = new TableBackupInfo { EntityCount = 1 } },
        });
        await WriteRowsAsync(dir, id, "Users", 1);
    }

    /// <summary>The data file a merge requires of a table its manifest records rows for.</summary>
    private static async Task WriteRowsAsync(string dir, string id, string table, int rows)
    {
        if (rows == 0) return;
        await File.WriteAllLinesAsync(
            Path.Combine(dir, id, $"{table}.jsonl"),
            Enumerable.Range(1, rows).Select(i => $$"""{"@v":2,"PartitionKey":"u{{i}}","RowKey":"profile"}"""));
    }

    /// <summary>Restores the backups one after another into empty tables and returns what they hold.</summary>
    private Task<string> RestoredAsync(string dir, params string[] ids) => RestoredTableAsync("Users", dir, ids);

    /// <summary><see cref="RestoredAsync(string, string[])"/> of one backup, keeping the warnings.</summary>
    private async Task<string> RestoredAsync(string dir, string id, List<string> warnings)
    {
        var into = NewPrefix();
        await new RestoreService(_svc, new FileSystemBackupSource(dir),
            new RestoreOptions { TablePrefix = into, ManifestKey = _key, OnWarning = warnings.Add }).RunAsync(id);

        var rows = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        await foreach (var e in _svc.GetTableClient(into + "Users").QueryAsync<TableEntity>())
            rows[e.PartitionKey] = e.GetString("Value");
        return string.Join(" ", rows.Select(r => $"{r.Key}={r.Value}"));
    }

    private async Task<string> RestoredTableAsync(string table, string dir, params string[] ids)
    {
        var into = NewPrefix();
        var restore = new RestoreService(_svc, new FileSystemBackupSource(dir),
            new RestoreOptions { TablePrefix = into, ManifestKey = _key });
        foreach (var id in ids)
            await restore.RunAsync(id);

        var rows = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        await foreach (var e in _svc.GetTableClient(into + table).QueryAsync<TableEntity>())
            rows[e.PartitionKey] = e.GetString("Value");
        return string.Join(" ", rows.Select(r => $"{r.Key}={r.Value}"));
    }

    private static string NewPrefix() => $"tb{Guid.NewGuid():N}"[..12];

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"chain-{Guid.NewGuid():N}");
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
