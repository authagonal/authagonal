using System.Data.Common;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The <see cref="IOrganizationEventStore"/> contract, run against Azure Table (Azurite), DynamoDB
/// (DynamoDB Local), SQLite and PostgreSQL. Every test instance gets its own storage, so store-wide lists
/// (undelivered, purge) see only that test's events.
/// </summary>
public abstract class OrganizationEventStoreContractTests : IAsyncLifetime
{
    /// <summary>A new store instance over this test's storage: a second process, or a restart.</summary>
    protected abstract IOrganizationEventStore NewStore();

    protected abstract Task<bool> TableExistsAsync();

    public virtual Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    private static string Id(string tag = "e") => $"{tag}-{Guid.NewGuid():N}";

    protected static OrganizationEvent Evt(string orgId, string? id = null, string type = OrganizationEventTypes.Updated,
        long version = 1, DateTimeOffset? at = null) => new()
    {
        Id = id ?? Id(),
        Type = type,
        OrganizationId = orgId,
        Version = version,
        OccurredAt = at ?? DateTimeOffset.UtcNow,
    };

    private static void AssertStrictlyIncreasing(IEnumerable<long> sequences)
    {
        long? prev = null;
        foreach (var s in sequences)
        {
            if (prev is not null) Assert.True(s > prev, $"sequence {s} not greater than {prev}");
            prev = s;
        }
    }

    // 1
    [Fact]
    public async Task Table_is_absent_until_first_use()
    {
        var store = NewStore();
        Assert.False(await TableExistsAsync(), "table exists straight after construction");

        await store.ListUndeliveredAsync(1);

        Assert.True(await TableExistsAsync(), "table does not exist after the first call");
    }

    // 2
    [Fact]
    public async Task Commit_is_idempotent_by_id()
    {
        var store = NewStore();
        var org = Id("org");
        var id = Id();

        Assert.True(await store.CommitAsync(Evt(org, id, OrganizationEventTypes.Created, version: 1)));
        Assert.False(await store.CommitAsync(Evt(org, id, OrganizationEventTypes.Deleted, version: 9)));

        var undelivered = await store.ListUndeliveredAsync(10);
        var only = Assert.Single(undelivered);
        Assert.Equal(id, only.Event.Id);
        Assert.Equal(OrganizationEventTypes.Created, only.Event.Type);
        Assert.Equal(1, only.Event.Version);

        var page = await store.ListByOrganizationAsync(org, null, 10);
        var item = Assert.Single(page.Items);
        Assert.Equal(OrganizationEventTypes.Created, item.Type);
        Assert.Equal(1, item.Version);
    }

    // 3
    [Fact]
    public async Task Concurrent_commits_of_one_id_from_two_instances_add_exactly_one()
    {
        var a = NewStore();
        var b = NewStore();
        var org = Id("org");
        var id = Id();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => (i % 2 == 0 ? a : b).CommitAsync(Evt(org, id, version: i)))));

        Assert.Equal(1, results.Count(r => r));
        Assert.Single(await a.ListUndeliveredAsync(100));
        Assert.Single(await b.ListUndeliveredAsync(100));
    }

    // 4
    [Fact]
    public async Task Sequence_follows_commit_order_and_concurrent_commits_all_appear()
    {
        var a = NewStore();
        var b = NewStore();
        var org = Id("org");

        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var id = Id();
            ids.Add(id);
            Assert.True(await a.CommitAsync(Evt(org, id, version: i + 1)));
        }

        var listed = await a.ListUndeliveredAsync(100);
        Assert.Equal(ids, listed.Select(c => c.Event.Id).ToList());
        AssertStrictlyIncreasing(listed.Select(c => c.Sequence));

        var concurrent = Enumerable.Range(0, 20).Select(_ => Id()).ToList();
        var commits = await Task.WhenAll(concurrent.Select((id, i) =>
            Task.Run(() => (i % 2 == 0 ? a : b).CommitAsync(Evt(org, id)))));
        Assert.All(commits, Assert.True);

        var all = await b.ListUndeliveredAsync(1000);
        Assert.Equal(25, all.Count);
        Assert.Equal(25, all.Select(c => c.Sequence).Distinct().Count());
        AssertStrictlyIncreasing(all.Select(c => c.Sequence));
        Assert.Equal(ids.Concat(concurrent).Order(StringComparer.Ordinal), all.Select(c => c.Event.Id).Order(StringComparer.Ordinal));
        Assert.Equal(ids, all.Take(5).Select(c => c.Event.Id).ToList());

        Assert.Equal(3, (await a.ListUndeliveredAsync(3)).Count);
        Assert.Equal(all.Take(3).Select(c => c.Event.Id), (await a.ListUndeliveredAsync(3)).Select(c => c.Event.Id));
    }

    // 5
    [Fact]
    public async Task Pending_entries_list_oldest_first_before_cutoff_and_can_be_overwritten_and_removed()
    {
        var store = NewStore();
        var org = Id("org");
        var t0 = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var late = new PendingOrganizationEvent { Id = Id("p"), OrganizationId = org, RecordedAt = t0.AddSeconds(2) };
        var first = new PendingOrganizationEvent { Id = Id("p"), OrganizationId = org, RecordedAt = t0 };
        var middle = new PendingOrganizationEvent { Id = Id("p"), OrganizationId = org, RecordedAt = t0.AddSeconds(1) };

        await store.RecordPendingAsync(late);
        await store.RecordPendingAsync(first);
        await store.RecordPendingAsync(middle);

        var listed = await store.ListPendingAsync(t0.AddSeconds(2), 10);
        Assert.Equal([first.Id, middle.Id], listed.Select(p => p.Id).ToList());

        var limited = await store.ListPendingAsync(t0.AddSeconds(2), 1);
        Assert.Equal([first.Id], limited.Select(p => p.Id).ToList());

        var everything = await store.ListPendingAsync(t0.AddSeconds(3), 10);
        Assert.Equal([first.Id, middle.Id, late.Id], everything.Select(p => p.Id).ToList());

        var userId = Id("user");
        await store.RecordPendingAsync(new PendingOrganizationEvent
        {
            Id = first.Id,
            OrganizationId = org,
            UserId = userId,
            RecordedAt = t0,
            MembershipBefore = new OrganizationMembership
            {
                OrganizationId = org,
                UserId = userId,
                Status = MembershipStatus.Suspended,
                Roles = ["admin"],
            },
        });
        var again = (await store.ListPendingAsync(t0.AddSeconds(3), 10)).Single(p => p.Id == first.Id);
        Assert.Equal(userId, again.UserId);
        Assert.NotNull(again.MembershipBefore);
        Assert.Equal(MembershipStatus.Suspended, again.MembershipBefore!.Status);
        Assert.Equal(["admin"], again.MembershipBefore.Roles);
        Assert.Equal(3, (await store.ListPendingAsync(t0.AddSeconds(3), 10)).Count);

        await store.RemovePendingAsync(middle.Id);
        Assert.DoesNotContain(await store.ListPendingAsync(t0.AddSeconds(3), 10), p => p.Id == middle.Id);

        await store.RemovePendingAsync(Id("absent"));
        await store.RemovePendingAsync(middle.Id);
    }

    // 6
    [Fact]
    public async Task Versions_increment_independently_per_subject_and_reserve_ranges()
    {
        var store = NewStore();
        var org = Id("org");
        var u1 = Id("u");
        var u2 = Id("u");

        Assert.Equal(0, await store.GetVersionAsync(org, u1));
        Assert.Equal(1, await store.IncrementVersionAsync(org, u1));
        Assert.Equal(1, await store.GetVersionAsync(org, u1));
        Assert.Equal(0, await store.GetVersionAsync(org, null));
        Assert.Equal(1, await store.IncrementVersionAsync(org, null));
        Assert.Equal(1, await store.IncrementVersionAsync(org, u2));
        Assert.Equal(2, await store.IncrementVersionAsync(org, u1));
        Assert.Equal(2, await store.IncrementVersionAsync(org, null));
        Assert.Equal(2, await store.IncrementVersionAsync(org, u2));

        Assert.Equal(5, await store.IncrementVersionAsync(org, u1, 3));
        Assert.Equal(6, await store.IncrementVersionAsync(org, u1));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.IncrementVersionAsync(org, u1, 0));
    }

    [Fact]
    public async Task Concurrent_increments_from_three_instances_return_each_version_once()
    {
        var stores = new[] { NewStore(), NewStore(), NewStore() };
        var org = Id("org");
        var user = Id("u");

        var results = await Task.WhenAll(stores.SelectMany(s =>
            Enumerable.Range(0, 20).Select(_ => Task.Run(() => s.IncrementVersionAsync(org, user)))));

        Assert.Equal(Enumerable.Range(1, 60).Select(i => (long)i), results.Order());
    }

    // 7
    [Fact]
    public async Task MarkDelivered_removes_from_undelivered_only()
    {
        var store = NewStore();
        var org = Id("org");
        for (var i = 0; i < 3; i++) Assert.True(await store.CommitAsync(Evt(org, version: i + 1)));

        var undelivered = await store.ListUndeliveredAsync(10);
        Assert.Equal(3, undelivered.Count);
        var middle = undelivered[1];

        await store.MarkDeliveredAsync(middle, DateTimeOffset.UtcNow);

        var remaining = await store.ListUndeliveredAsync(10);
        Assert.Equal([undelivered[0].Event.Id, undelivered[2].Event.Id], remaining.Select(c => c.Event.Id).ToList());

        await store.MarkDeliveredAsync(middle, DateTimeOffset.UtcNow);

        Assert.Equal(3, (await store.ListByOrganizationAsync(org, null, 10)).Items.Count);
    }

    // 8
    [Fact]
    public async Task Organization_listing_pages_newest_first_by_commit_sequence()
    {
        var store = NewStore();
        var a = Id("orgA");
        var b = Id("orgB");
        var t = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var versions = new long[] { 40, 7, 99, 3, 55 };

        var aIds = new List<string>();
        var bIds = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var id = Id("a");
            aIds.Add(id);
            // OccurredAt decreases with commit order and Version is scrambled: only the sequence orders.
            Assert.True(await store.CommitAsync(Evt(a, id, version: versions[i], at: t.AddHours(-i))));
            if (i is 1 or 3)
            {
                var bid = Id("b");
                bIds.Add(bid);
                Assert.True(await store.CommitAsync(Evt(b, bid, version: i, at: t.AddDays(i))));
            }
        }

        var newestFirst = Enumerable.Reverse(aIds).ToList();

        var page1 = await store.ListByOrganizationAsync(a, null, 2);
        Assert.Equal(newestFirst.Take(2), page1.Items.Select(e => e.Id));
        Assert.NotNull(page1.NextCursor);

        var page2 = await store.ListByOrganizationAsync(a, page1.NextCursor, 2);
        Assert.Equal(newestFirst.Skip(2).Take(2), page2.Items.Select(e => e.Id));
        Assert.NotNull(page2.NextCursor);

        var page3 = await store.ListByOrganizationAsync(a, page2.NextCursor, 2);
        Assert.Equal(newestFirst.Skip(4), page3.Items.Select(e => e.Id));
        Assert.Null(page3.NextCursor);

        Assert.DoesNotContain(page1.Items.Concat(page2.Items).Concat(page3.Items), e => bIds.Contains(e.Id));
        Assert.All(page1.Items.Concat(page2.Items).Concat(page3.Items), e => Assert.Equal(a, e.OrganizationId));

        var bPage = await store.ListByOrganizationAsync(b, null, 10);
        Assert.Equal(Enumerable.Reverse(bIds), bPage.Items.Select(e => e.Id));

        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.ListByOrganizationAsync(a, "not-a-cursor", 2));

        var none = await store.ListByOrganizationAsync(Id("unknown"), null, 10);
        Assert.Empty(none.Items);
        Assert.Null(none.NextCursor);
    }

    // 9
    [Fact]
    public async Task Purge_deletes_only_delivered_events_older_than_the_cutoff()
    {
        var store = NewStore();
        var org = Id("org");
        var now = DateTimeOffset.UtcNow;
        var x = Evt(org, Id("x"), at: now.AddDays(-3));
        var y = Evt(org, Id("y"), at: now.AddDays(-3));
        var z = Evt(org, Id("z"), at: now.AddHours(-1));
        Assert.True(await store.CommitAsync(x));
        Assert.True(await store.CommitAsync(y));
        Assert.True(await store.CommitAsync(z));

        var undelivered = await store.ListUndeliveredAsync(10);
        await store.MarkDeliveredAsync(undelivered.Single(c => c.Event.Id == x.Id), now);
        await store.MarkDeliveredAsync(undelivered.Single(c => c.Event.Id == z.Id), now);

        Assert.Equal(1, await store.PurgeDeliveredAsync(now.AddDays(-1)));

        var listed = (await store.ListByOrganizationAsync(org, null, 10)).Items.Select(e => e.Id).ToList();
        Assert.DoesNotContain(x.Id, listed);
        Assert.Contains(y.Id, listed);
        Assert.Contains(z.Id, listed);
        Assert.Equal([y.Id], (await store.ListUndeliveredAsync(10)).Select(c => c.Event.Id).ToList());

        Assert.Equal(0, await store.PurgeDeliveredAsync(now.AddDays(-1)));
    }

    // 10
    [Fact]
    public async Task State_survives_a_restart()
    {
        var a = NewStore();
        var org = Id("org");
        var user = Id("u");
        var t0 = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var pending = new PendingOrganizationEvent { Id = Id("p"), OrganizationId = org, UserId = user, RecordedAt = t0 };
        var evt = Evt(org, Id());

        await a.RecordPendingAsync(pending);
        Assert.True(await a.CommitAsync(evt));
        var last = await a.IncrementVersionAsync(org, user, 4);

        var b = NewStore();
        var seenPending = await b.ListPendingAsync(t0.AddSeconds(1), 10);
        Assert.Equal(pending.Id, Assert.Single(seenPending).Id);
        Assert.Equal(evt.Id, Assert.Single(await b.ListUndeliveredAsync(10)).Event.Id);
        Assert.Equal(evt.Id, Assert.Single((await b.ListByOrganizationAsync(org, null, 10)).Items).Id);
        Assert.Equal(last + 1, await b.IncrementVersionAsync(org, user));
    }

    // 11
    [Fact]
    public async Task Returned_events_are_copies()
    {
        var store = NewStore();
        var org = Id("org");
        var t = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        var original = Evt(org, Id(), OrganizationEventTypes.Updated, version: 7, at: t);
        original.Organization = new Organization { Id = org, Slug = "acme", DisplayName = "Acme" };
        Assert.True(await store.CommitAsync(original));

        // The store must not keep the object it was handed either.
        original.Type = "mutated";
        original.Organization.DisplayName = "mutated";

        var first = (await store.ListUndeliveredAsync(10)).Single();
        Assert.Equal(OrganizationEventTypes.Updated, first.Event.Type);
        Assert.Equal("Acme", first.Event.Organization!.DisplayName);
        first.Event.Type = "scribble";
        first.Event.Version = 12345;
        first.Event.OccurredAt = t.AddYears(5);
        first.Event.Organization!.DisplayName = "scribble";

        var again = (await store.ListUndeliveredAsync(10)).Single();
        Assert.Equal(OrganizationEventTypes.Updated, again.Event.Type);
        Assert.Equal(7, again.Event.Version);
        Assert.Equal(t, again.Event.OccurredAt);
        Assert.Equal("Acme", again.Event.Organization!.DisplayName);

        var byOrg = (await store.ListByOrganizationAsync(org, null, 10)).Items.Single();
        Assert.Equal(OrganizationEventTypes.Updated, byOrg.Type);
        Assert.Equal(7, byOrg.Version);
        byOrg.Version = 999;
        Assert.Equal(7, (await store.ListByOrganizationAsync(org, null, 10)).Items.Single().Version);
    }
}

[Collection("Azurite")]
public sealed class TableOrganizationEventStoreContractTests(AzuriteFixture azurite) : OrganizationEventStoreContractTests
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);
    private readonly string _name = $"OrgEvents{Guid.NewGuid():N}"[..30];

    protected override IOrganizationEventStore NewStore() =>
        new TableOrganizationEventStore(_svc.GetTableClient(_name), EnvPartitioner.Live);

    protected override Task<bool> TableExistsAsync() =>
        Task.FromResult(_svc.Query(t => t.Name == _name).Any());

    public override async Task DisposeAsync() => await _svc.DeleteTableAsync(_name);

    /// <summary>
    /// A restore that upserts an older sequence row leaves the later event rows in place. A commit must
    /// move past them, not offer their sequences until it gives up.
    /// </summary>
    [Theory]
    [InlineData("org-a")]
    [InlineData("org-b")]
    public async Task A_sequence_row_behind_the_log_does_not_stop_commits(string organizationId)
    {
        var store = NewStore();
        for (var i = 0; i < 3; i++)
            Assert.True(await store.CommitAsync(Evt("org-a")));

        var table = _svc.GetTableClient(_name);
        var pk = EnvPartitioner.Live.PK("log");
        var counter = (await table.GetEntityAsync<TableEntity>(pk, "seq")).Value;
        counter["Value"] = 1L;
        await table.UpdateEntityAsync(counter, counter.ETag, TableUpdateMode.Replace);

        Assert.True(await store.CommitAsync(Evt(organizationId)));

        var sequences = (await store.ListUndeliveredAsync(10)).Select(e => e.Sequence).ToList();
        Assert.Equal([1L, 2L, 3L, 4L], sequences);
    }

    /// <summary>A batch applied and then answered with a transient error is this call's own commit, once.</summary>
    [Fact]
    public async Task A_commit_applied_but_answered_503_reports_added_once()
    {
        var store = new TableOrganizationEventStore(
            new LostReplyTableClient(azurite.ConnectionString, _name), EnvPartitioner.Live);
        var evt = Evt("org-a");

        Assert.True(await store.CommitAsync(evt));

        Assert.Single(await store.ListUndeliveredAsync(10));
        Assert.False(await store.CommitAsync(evt)); // a later call is not the one that added it
    }

    private sealed class LostReplyTableClient(string connectionString, string name) : TableClient(connectionString, name)
    {
        private bool _lost;

        public override async Task<Response<IReadOnlyList<Response>>> SubmitTransactionAsync(
            IEnumerable<TableTransactionAction> transactionActions, CancellationToken cancellationToken = default)
        {
            var response = await base.SubmitTransactionAsync(transactionActions, cancellationToken);
            if (_lost) return response;
            _lost = true;
            throw new RequestFailedException(503, "The reply was lost.");
        }
    }
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationEventStoreContractTests(DynamoFixture dynamo) : OrganizationEventStoreContractTests
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _name = $"OrgEvents{Guid.NewGuid():N}"[..30];

    protected override IOrganizationEventStore NewStore() =>
        new DynamoOrganizationEventStore(new DynamoTable(_db, _name), EnvPartitioner.Live);

    protected override async Task<bool> TableExistsAsync() =>
        (await _db.ListTablesAsync()).TableNames.Contains(_name);

    public override async Task DisposeAsync()
    {
        if (await TableExistsAsync()) await _db.DeleteTableAsync(_name);
        _db.Dispose();
    }
}

public abstract class SqlOrganizationEventStoreContractTestsBase : OrganizationEventStoreContractTests
{
    private const string TableName = "OrganizationEvents";
    private readonly List<SqlDataSource> _sources = [];

    /// <summary>A new data source at this test's one location (a "process" of its own).</summary>
    protected abstract SqlDataSource CreateSourceAtSameLocation();

    private SqlDataSource Source()
    {
        var s = CreateSourceAtSameLocation();
        _sources.Add(s);
        return s;
    }

    protected override IOrganizationEventStore NewStore() =>
        new SqlOrganizationEventStore(Source(), TableName, EnvPartitioner.Live);

    protected override Task<bool> TableExistsAsync() => SqlTableProbe.ExistsAsync(Source(), TableName);

    public override async Task DisposeAsync()
    {
        foreach (var s in _sources) await s.DisposeAsync();
    }
}

internal static class SqlTableProbe
{
    public static async Task<bool> ExistsAsync(SqlDataSource source, string table)
    {
        await using var connection = await source.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {source.Dialect.TableRef(table)} LIMIT 1";
        try
        {
            await cmd.ExecuteScalarAsync();
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }
}

public sealed class SqliteOrganizationEventStoreContractTests : SqlOrganizationEventStoreContractTestsBase
{
    private readonly string _connectionString =
        $"Data Source=authagonal-test-orgevents-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    protected override SqlDataSource CreateSourceAtSameLocation() => new(new SqliteDialect(_connectionString));
}

[Collection("Postgres")]
public sealed class PostgresOrganizationEventStoreContractTests(PostgresFixture postgres) : SqlOrganizationEventStoreContractTestsBase
{
    private readonly string _schema = $"orgevents_{Guid.NewGuid():N}";

    protected override SqlDataSource CreateSourceAtSameLocation() => SqlTestSource.Postgres(postgres.ConnectionString, _schema);
}
