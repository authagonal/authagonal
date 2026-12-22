using Authagonal.AzureProvider.Stores;
using Authagonal.Backup;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The <c>OrganizationEvents</c> table in backup and restore (Azurite). It is in
/// <see cref="BackupDefaults.Tables"/> because it holds the events not yet delivered and the version
/// counters; the table is created lazily; and the store deletes rows, so an incremental restore must not
/// bring a deleted row back.
/// </summary>
[Collection("Azurite")]
public class OrganizationEventBackupTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private static readonly string[] EventTables = ["OrganizationEvents"];

    private TableClient Table(string name)
    {
        var c = _svc.GetTableClient(name);
        c.CreateIfNotExists();
        return c;
    }

    private TableOrganizationEventStore Store(string prefix) =>
        new(_svc.GetTableClient($"{prefix}OrganizationEvents"), EnvPartitioner.Live,
            new TableChangeWriter(Table($"{prefix}Tombstones")));

    private static OrganizationEvent Evt(string org, DateTimeOffset? at = null) => new()
    {
        Id = $"e-{Guid.NewGuid():N}",
        Type = OrganizationEventTypes.Updated,
        OrganizationId = org,
        Version = 1,
        OccurredAt = at ?? DateTimeOffset.UtcNow,
    };

    private static BackupOptions Full(string prefix) =>
        new() { TablePrefix = prefix, Gzip = false, Tables = EventTables };

    private static BackupOptions Incremental(string prefix) =>
        new() { TablePrefix = prefix, Gzip = false, Tables = EventTables, Incremental = true, WatermarkSkewMargin = TimeSpan.Zero };

    /// <summary>Full backup, <paramref name="mutate"/>, incremental backup, then both restored oldest-first into a fresh prefix.</summary>
    private async Task<TableOrganizationEventStore> RestoredAfterAsync(
        string prefix, Func<Task> mutate, Action<BackupManifest>? inspectIncremental = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"oe{Guid.NewGuid():N}");
        try
        {
            var target = new FileSystemBackupTarget(dir);
            var full = await new BackupService(_svc, target, Full(prefix)).RunAsync();

            await mutate();

            var incr = await new BackupService(_svc, target, Incremental(prefix)).RunAsync();
            inspectIncremental?.Invoke(incr);

            var restorePrefix = $"oer{Guid.NewGuid():N}";
            var restore = new RestoreService(_svc, new FileSystemBackupSource(dir),
                new RestoreOptions { TablePrefix = restorePrefix, AllowUnauthenticatedManifest = true });
            await restore.RunAsync(full.BackupId);
            await restore.RunAsync(incr.BackupId);

            return new TableOrganizationEventStore(
                _svc.GetTableClient($"{restorePrefix}OrganizationEvents"), EnvPartitioner.Live);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void The_event_table_is_in_the_backup_set()
    {
        Assert.Contains("OrganizationEvents", BackupDefaults.Tables);
    }

    /// <summary>
    /// The table exists only once events are used. A backup of a deployment without it must skip it, and a
    /// restore of that archive must run: the restore writes only the tables the archive holds, and the
    /// tombstone pass tolerates a table that is not there.
    /// </summary>
    [Fact]
    public async Task An_absent_event_table_is_skipped_by_backup_and_restore()
    {
        var prefix = $"oa{Guid.NewGuid():N}";
        await Table($"{prefix}Users").AddEntityAsync(new TableEntity("u1", "profile") { ["Email"] = "a@x.test" });
        var log = Table($"{prefix}Tombstones");

        var dir = Path.Combine(Path.GetTempPath(), $"oa{Guid.NewGuid():N}");
        try
        {
            var target = new FileSystemBackupTarget(dir);
            var options = new BackupOptions { TablePrefix = prefix, Gzip = false, Tables = ["Users", "OrganizationEvents"] };
            var full = await new BackupService(_svc, target, options).RunAsync();

            Assert.True(full.Tables.ContainsKey("Users"));
            Assert.False(full.Tables.ContainsKey("OrganizationEvents"));
            Assert.DoesNotContain(full.FileHashes.Keys, f => f.StartsWith("OrganizationEvents"));

            // A delete recorded against the absent table after the full backup: the incremental carries it
            // and the restore applies it as a no-op.
            await new TableChangeWriter(log).WriteAsync("OrganizationEvents", "log", "u|0000000000000000001");

            options.Incremental = true;
            options.WatermarkSkewMargin = TimeSpan.Zero;
            var incr = await new BackupService(_svc, target, options).RunAsync();
            Assert.Equal(1, incr.TombstoneCount);

            var restorePrefix = $"oar{Guid.NewGuid():N}";
            var restore = new RestoreService(_svc, new FileSystemBackupSource(dir),
                new RestoreOptions { TablePrefix = restorePrefix, AllowUnauthenticatedManifest = true });
            await restore.RunAsync(full.BackupId);
            var result = await restore.RunAsync(incr.BackupId);

            Assert.Equal(1, result.TombstonesApplied); // a delete for a table that is not there is a no-op
            Assert.False(_svc.Query(t => t.Name == $"{restorePrefix}OrganizationEvents").Any());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task An_undelivered_event_survives_a_restore_with_its_sequence_and_versions()
    {
        var prefix = $"ou{Guid.NewGuid():N}";
        var store = Store(prefix);
        var org = $"org-{Guid.NewGuid():N}";
        var evt = Evt(org);
        Assert.True(await store.CommitAsync(evt));
        Assert.Equal(1, await store.IncrementVersionAsync(org, null));
        Assert.Equal(1, await store.IncrementVersionAsync(org, "u1"));

        // The organisation's counter moves on after the full backup, so the incremental carries it.
        var restored = await RestoredAfterAsync(prefix, async () => Assert.Equal(2, await store.IncrementVersionAsync(org, null)));

        var undelivered = Assert.Single(await restored.ListUndeliveredAsync(10));
        Assert.Equal(evt.Id, undelivered.Event.Id);
        Assert.Equal(3, await restored.IncrementVersionAsync(org, null));
        Assert.Equal(2, await restored.IncrementVersionAsync(org, "u1"));
        Assert.False(await restored.CommitAsync(evt)); // the id row came back too
    }

    [Fact]
    public async Task An_event_delivered_after_the_full_backup_is_not_undelivered_again_after_restore()
    {
        var prefix = $"od{Guid.NewGuid():N}";
        var store = Store(prefix);
        var org = $"org-{Guid.NewGuid():N}";
        var evt = Evt(org);
        await store.CommitAsync(evt);
        var committed = Assert.Single(await store.ListUndeliveredAsync(10));

        var restored = await RestoredAfterAsync(
            prefix,
            () => store.MarkDeliveredAsync(committed, DateTimeOffset.UtcNow),
            incr => Assert.True(incr.TombstoneCount > 0));

        // The full backup holds the undelivered row; only the recorded delete removes it again. Without
        // it the dispatcher would deliver the event a second time.
        Assert.Empty(await restored.ListUndeliveredAsync(10));
        var listed = Assert.Single((await restored.ListByOrganizationAsync(org, null, 10)).Items);
        Assert.Equal(evt.Id, listed.Id);
    }

    [Fact]
    public async Task A_pending_entry_resolved_after_the_full_backup_is_not_pending_again_after_restore()
    {
        var prefix = $"op{Guid.NewGuid():N}";
        var store = Store(prefix);
        var entry = new PendingOrganizationEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            OrganizationId = $"org-{Guid.NewGuid():N}",
            RecordedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        await store.RecordPendingAsync(entry);

        var restored = await RestoredAfterAsync(prefix, () => store.RemovePendingAsync(entry.Id));

        Assert.Empty(await restored.ListPendingAsync(DateTimeOffset.UtcNow.AddMinutes(1), 10));
    }

    [Fact]
    public async Task A_purged_event_stays_purged_after_restore()
    {
        var prefix = $"ox{Guid.NewGuid():N}";
        var store = Store(prefix);
        var org = $"org-{Guid.NewGuid():N}";
        var old = Evt(org, DateTimeOffset.UtcNow.AddDays(-30));
        await store.CommitAsync(old);
        await store.MarkDeliveredAsync(Assert.Single(await store.ListUndeliveredAsync(10)), DateTimeOffset.UtcNow.AddDays(-30));
        var kept = Evt(org);
        await store.CommitAsync(kept);

        var restored = await RestoredAfterAsync(
            prefix,
            async () => Assert.Equal(1, await store.PurgeDeliveredAsync(DateTimeOffset.UtcNow.AddDays(-1))),
            incr => Assert.True(incr.TombstoneCount >= 3));

        var remaining = Assert.Single((await restored.ListByOrganizationAsync(org, null, 10)).Items);
        Assert.Equal(kept.Id, remaining.Id);
        Assert.True(await restored.CommitAsync(old)); // its id row is gone too, so the id is free
    }

    [Fact]
    public async Task Deleting_a_pending_entry_that_is_not_there_records_no_tombstone()
    {
        var prefix = $"on{Guid.NewGuid():N}";
        var log = Table($"{prefix}Tombstones");

        await Store(prefix).RemovePendingAsync("never-recorded");

        var rows = new List<TableEntity>();
        await foreach (var e in log.QueryAsync<TableEntity>(e => e.PartitionKey == "OrganizationEvents")) rows.Add(e);
        Assert.Empty(rows);
    }
}
