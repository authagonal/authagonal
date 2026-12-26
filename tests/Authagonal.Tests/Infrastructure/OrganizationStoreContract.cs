using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests.Infrastructure;

/// <summary>A write somebody else lands between the read and the write of a
/// <see cref="IOrganizationStore.TryUpdateAsync"/>.</summary>
public enum CompetingWrite
{
    Disable,
    RemoveDomain,
    Delete,
}

/// <summary>Change-log writer that records the upsert rows a store writes.</summary>
public sealed class RecordingUpsertWriter : IChangeWriter
{
    public List<(string TableName, string RowKey)> Upserts { get; } = [];

    public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
    {
        Upserts.Add((tableName, rowKey));
        return Task.CompletedTask;
    }

    public Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
    {
        foreach (var (_, rowKey) in keys) Upserts.Add((tableName, rowKey));
        return Task.CompletedTask;
    }

    public Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default) =>
        Task.CompletedTask;
}

/// <summary>Logger that keeps the errors a store logs.</summary>
public sealed class RecordingErrorLogger<T> : ILogger<T>
{
    public List<(string Message, Exception? Exception)> Errors { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= LogLevel.Error) Errors.Add((formatter(state, exception), exception));
    }
}

/// <summary>What <see cref="IOrganizationStore.TryUpdateAsync"/> and the listing of a row that cannot be read
/// promise, run against each backend. The store is passed as the interface so a provider without its own
/// override is held to the same checks.</summary>
public static class OrganizationStoreContract
{
    private const string Id = "o-try";
    private const string Slug = "try";

    public static async Task TryUpdateWritesAndLogs(IOrganizationStore store, RecordingUpsertWriter? changes)
    {
        await SeedAsync(store, changes);

        Assert.True(await store.TryUpdateAsync(Id, o =>
        {
            o.DisplayName = "Renamed";
            return true;
        }));

        var read = (await store.GetAsync(Id))!;
        Assert.Equal("Renamed", read.DisplayName);
        Assert.Equal("acme.com", Assert.Single(read.Domains).Domain);
        if (changes is not null) Assert.Equal([("Organizations", Id)], changes.Upserts);
    }

    public static async Task TryUpdateWritesNothingWhenDeclined(IOrganizationStore store, RecordingUpsertWriter? changes)
    {
        await SeedAsync(store, changes);

        Assert.False(await store.TryUpdateAsync(Id, o =>
        {
            o.DisplayName = "Renamed";
            return false;
        }));

        Assert.Equal("Acme", (await store.GetAsync(Id))!.DisplayName);
        if (changes is not null) Assert.Empty(changes.Upserts);
    }

    public static async Task TryUpdateOfAnUnknownIdIsFalse(IOrganizationStore store, RecordingUpsertWriter? changes)
    {
        var calls = 0;

        Assert.False(await store.TryUpdateAsync("o-nobody", _ =>
        {
            calls++;
            return true;
        }));

        Assert.Equal(0, calls);
        Assert.Null(await store.GetAsync("o-nobody"));
        if (changes is not null) Assert.Empty(changes.Upserts);
    }

    public static async Task TryUpdateRefusesAChangedSlugOrId(IOrganizationStore store, RecordingUpsertWriter? changes)
    {
        await SeedAsync(store, changes);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryUpdateAsync(Id, o =>
        {
            o.Slug = "renamed";
            return true;
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryUpdateAsync(Id, o =>
        {
            o.Id = "o-renamed";
            return true;
        }));

        Assert.Equal(Slug, (await store.GetAsync(Id))!.Slug);
        Assert.Null(await store.GetAsync("o-renamed"));
        if (changes is not null) Assert.Empty(changes.Upserts);
    }

    public static async Task TryUpdateLosesTo(
        CompetingWrite competing, IOrganizationStore store, RecordingUpsertWriter? changes)
    {
        await SeedAsync(store, changes);
        var calls = 0;

        var written = await store.TryUpdateAsync(Id, o =>
        {
            calls++;
            Now(() => CompeteAsync(store, competing));
            o.DisplayName = "Stale";
            return true;
        });

        Assert.False(written);
        Assert.Equal(1, calls);
        var read = await store.GetAsync(Id);
        if (competing == CompetingWrite.Delete)
        {
            Assert.Null(read);
            Assert.Null(await store.GetBySlugAsync(Slug));
            if (changes is not null) Assert.Empty(changes.Upserts);
            return;
        }

        Assert.NotNull(read);
        Assert.Equal("Acme", read.DisplayName);
        if (competing == CompetingWrite.Disable) Assert.False(read.Enabled);
        else Assert.Empty(read.Domains);
        // The competing upsert's row only.
        if (changes is not null) Assert.Equal([("Organizations", Id)], changes.Upserts);
    }

    /// <summary>The conditional update claims and releases no external tenant, so it refuses a change to which
    /// tenants an organisation names. Another change to an organisation holding one leaves its claim.</summary>
    public static async Task TryUpdateRefusesChangedExternalTenants(IOrganizationStore store)
    {
        await store.UpsertAsync(ScimStoreScenarios.Org("a", ("entra", "Tenant-1")));
        await store.UpsertAsync(ScimStoreScenarios.Org("b"));

        Func<Organization, bool>[] changes =
        [
            Tenants("Tenant-2"),
            Tenants("Tenant-1", "Tenant-2"),
            Tenants(),
            o => { o.Scim!.ExternalTenants![0].TenantId = "Tenant-2"; return true; },
            o => { o.Scim = null; return true; },
        ];
        foreach (var change in changes)
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryUpdateAsync("a", change));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryUpdateAsync("b", Tenants("tenant-1")));

        Assert.True(await store.TryUpdateAsync("a", o =>
        {
            o.DisplayName = "Renamed";
            o.Scim!.DefaultRole = "Viewer";
            return true;
        }));

        Assert.Equal("Tenant-1", Assert.Single((await store.GetAsync("a"))!.Scim!.ExternalTenants!).TenantId);
        Assert.Null((await store.GetAsync("b"))!.Scim);
        Assert.Equal("a", (await store.FindByScimTenantAsync("entra", "Tenant-1"))?.Id);
        await store.UpsertAsync(ScimStoreScenarios.Org("c", ("entra", "Tenant-2")));
        Assert.Equal("c", (await store.FindByScimTenantAsync("entra", "Tenant-2"))?.Id);
    }

    private static Func<Organization, bool> Tenants(params string[] tenantIds) => o =>
    {
        o.Scim = new() { ExternalTenants = [.. tenantIds.Select(t => new ScimExternalTenant { Issuer = "entra", TenantId = t })] };
        return true;
    };

    /// <summary>Five organisations, one of them made unreadable, walked two at a time.</summary>
    public static async Task ListPageLeavesOutAnUnreadableRow<T>(
        IOrganizationStore store, RecordingErrorLogger<T> log, int position, Func<string, Task> corrupt)
    {
        var ids = await SeedFiveAsync(store);
        await corrupt(ids[position]);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await store.ListPageAsync(cursor, 2);
            seen.AddRange(page.Items.Select(o => o.Id));
            cursor = page.NextCursor;
            Assert.True(++pages <= ids.Length, "the listing did not end");
        }
        while (cursor is not null);

        Assert.Equal(ids.Where(id => id != ids[position]), seen);
        var (message, exception) = Assert.Single(log.Errors);
        Assert.Contains(ids[position], message, StringComparison.Ordinal);
        Assert.NotNull(exception);
    }

    public static async Task ListPageOfOnlyUnreadableRowsHasANextPage(IOrganizationStore store, Func<string, Task> corrupt)
    {
        var ids = await SeedFiveAsync(store);
        await corrupt(ids[0]);
        await corrupt(ids[1]);

        var first = await store.ListPageAsync(null, 2);
        Assert.Empty(first.Items);
        Assert.NotNull(first.NextCursor);

        var second = await store.ListPageAsync(first.NextCursor, 2);
        Assert.Equal([ids[2], ids[3]], second.Items.Select(o => o.Id));
    }

    /// <summary>Stores <paramref name="ids"/>, given in ordinal order, and walks them one at a time on the
    /// listing's own cursors.</summary>
    public static async Task ListPageFollowsItsOwnCursor(IOrganizationStore store, params string[] ids)
    {
        for (var i = 0; i < ids.Length; i++)
            await store.UpsertAsync(new Organization { Id = ids[i], Slug = $"walk-{i}", DisplayName = "Acme" });

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await store.ListPageAsync(cursor, 1);
            seen.AddRange(page.Items.Select(o => o.Id));
            cursor = page.NextCursor;
            Assert.True(++pages <= ids.Length, "the listing did not end");
        }
        while (cursor is not null);

        Assert.Equal(ids, seen);
    }

    /// <summary>A cursor naming a key the store cannot hold is an <see cref="ArgumentException"/> from the store
    /// and <c>invalid_cursor</c> from the operation.</summary>
    public static async Task ListPageRefusesACursorKey(IOrganizationStore store, string key)
    {
        var cursor = KeysetCursor.Encode(key);
        await Assert.ThrowsAsync<ArgumentException>(() => store.ListPageAsync(cursor, 2));

        var operations = new OrganizationOperations(
            store, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), new RecordingAuditLogger(),
            new FakeTxtResolver(), NullLogger<OrganizationOperations>.Instance);
        var result = await operations.ListPageAsync(cursor, 2, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(OperationOutcome.Invalid, result.Outcome);
        Assert.Equal("invalid_cursor", result.Error);
    }

    private static async Task<string[]> SeedFiveAsync(IOrganizationStore store)
    {
        var ids = Enumerable.Range(0, 5).Select(i => $"o-row-{i}").ToArray();
        for (var i = 0; i < ids.Length; i++)
            await store.UpsertAsync(new Organization { Id = ids[i], Slug = $"row-{i}", DisplayName = "Acme" });
        return ids;
    }

    private static async Task CompeteAsync(IOrganizationStore store, CompetingWrite competing)
    {
        if (competing == CompetingWrite.Delete)
        {
            await store.DeleteAsync(Id);
            return;
        }

        var admin = (await store.GetAsync(Id))!;
        if (competing == CompetingWrite.Disable) admin.Enabled = false;
        else admin.Domains = [];
        await store.UpsertAsync(admin);
    }

    private static async Task SeedAsync(IOrganizationStore store, RecordingUpsertWriter? changes)
    {
        var at = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        await store.UpsertAsync(new Organization
        {
            Id = Id,
            Slug = Slug,
            DisplayName = "Acme",
            CreatedAt = at,
            Domains = [new OrganizationDomain { Domain = "acme.com", VerificationToken = "tok", CreatedAt = at, VerifiedAt = at }],
        });
        changes?.Upserts.Clear();
    }

    // The change callback is synchronous, so the competing write has to be waited for inside it.
    private static void Now(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();
}

/// <summary>The writable test double holds the same contract.</summary>
public sealed class WritableOrganizationStoreTryUpdateTests
{
    [Fact]
    public Task Writes() => OrganizationStoreContract.TryUpdateWritesAndLogs(new WritableOrganizationStore(), null);

    [Fact]
    public Task Declined() => OrganizationStoreContract.TryUpdateWritesNothingWhenDeclined(new WritableOrganizationStore(), null);

    [Fact]
    public Task Unknown() => OrganizationStoreContract.TryUpdateOfAnUnknownIdIsFalse(new WritableOrganizationStore(), null);

    [Fact]
    public Task SlugOrId() => OrganizationStoreContract.TryUpdateRefusesAChangedSlugOrId(new WritableOrganizationStore(), null);

    [Theory]
    [InlineData(CompetingWrite.Disable)]
    [InlineData(CompetingWrite.RemoveDomain)]
    [InlineData(CompetingWrite.Delete)]
    public Task LosesToACompetingWrite(CompetingWrite competing) =>
        OrganizationStoreContract.TryUpdateLosesTo(competing, new WritableOrganizationStore(), null);
}
