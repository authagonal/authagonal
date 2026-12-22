using Authagonal.AzureProvider.Stores;
using Authagonal.Backup;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The owed-compensation store follows the change-log contract the backup's restore relies on: the orchestrator
/// clears a (user, app) debt before every confirm, and a debt recorded just after that clear must survive a
/// restore of the incremental that holds both. Azurite.
/// </summary>
[Collection("Azurite")]
public class OwedCompensationBackupRestoreTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient Table(string prefix, string name)
    {
        var c = _svc.GetTableClient($"{prefix}{name}");
        c.CreateIfNotExists();
        return c;
    }

    private static OwedCompensation Debt() => new()
    {
        UserId = "user-1",
        AppId = "app-1",
        TransactionId = "txn-1",
        OwedSince = DateTimeOffset.UtcNow,
        NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(1),
        LastError = "HTTP 503",
    };

    [Fact]
    public async Task ClearingAKeyThatHoldsNoDebt_WritesNoTombstone()
    {
        var prefix = $"ow{Guid.NewGuid():N}"[..20];
        var log = Table(prefix, "Tombstones");
        var store = new TableOwedCompensationStore(Table(prefix, "OwedCompensations"), EnvPartitioner.Live, new TableChangeWriter(log));

        await store.RemoveAsync("user-1", "app-1");
        var rows = new List<TableEntity>();
        await foreach (var e in log.QueryAsync<TableEntity>()) rows.Add(e);
        Assert.Empty(rows);

        await store.RecordAsync(Debt());
        await store.RemoveAsync("user-1", "app-1");
        Assert.Contains(await Rows(log), e => e.GetString("Op") == "D");
    }

    private static async Task<List<TableEntity>> Rows(TableClient t)
    {
        var rows = new List<TableEntity>();
        await foreach (var e in t.QueryAsync<TableEntity>()) rows.Add(e);
        return rows;
    }

    [Fact]
    public async Task ADebtRecordedAfterAClearOfTheSameKey_IsFoundAfterRestoringTheIncremental()
    {
        var prefix = $"ow{Guid.NewGuid():N}"[..20];
        var restored = $"rs{Guid.NewGuid():N}"[..20];
        var store = new TableOwedCompensationStore(
            Table(prefix, "OwedCompensations"), EnvPartitioner.Live, new TableChangeWriter(Table(prefix, "Tombstones")));

        var dir = Path.Combine(Path.GetTempPath(), $"ow{Guid.NewGuid():N}");
        try
        {
            var target = new FileSystemBackupTarget(dir);
            var full = await new BackupService(_svc, target,
                new BackupOptions { TablePrefix = prefix, Gzip = false }).RunAsync();

            // The orchestrator's clear before the confirm, then the confirm fails, both compensating DELETEs
            // fail and the debt is recorded seconds later.
            await store.RemoveAsync("user-1", "app-1");
            await store.RecordAsync(Debt());

            var incr = await new BackupService(_svc, target, new BackupOptions
            {
                TablePrefix = prefix,
                Gzip = false,
                Incremental = true,
                WatermarkOverride = DateTimeOffset.UtcNow.AddMinutes(-5),
                ChangeLoggedTables = BackupDefaults.ChangeLoggedTables,
            }).RunAsync();

            await new RestoreService(_svc, new FileSystemBackupSource(dir), new RestoreOptions
            {
                AllowUnauthenticatedManifest = true,
                TablePrefix = restored,
                Mode = RestoreMode.Merge,
                ApplyTombstones = true,
            }).RunAsync(incr.BackupId);

            var owed = await new TableOwedCompensationStore(Table(restored, "OwedCompensations"), EnvPartitioner.Live).ListAsync();
            var kept = Assert.Single(owed);
            Assert.Equal("user-1", kept.UserId);
            Assert.Equal("app-1", kept.AppId);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
