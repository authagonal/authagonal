using System.Text;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Authagonal.Tests;

/// <summary>
/// A re-check that finds every record writes the organization once and nothing to its claims, so healthy runs take
/// no room from the organization's domains.
/// </summary>
public sealed class OrganizationDomainRecheckRowTests
{
    [Fact]
    public async Task AHealthyRun_WritesTheOrganizationOnce_AndNothingToItsClaims()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(10));
        var store = new CountingStore(inner);
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(store, HealthyMonth.Published(10), clock);

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(10, result.Lookups);
        Assert.Equal(1, store.Writes);
        var stored = (await inner.GetAsync(HealthyMonth.Id))!;
        Assert.All(stored.Domains, claim => Assert.Null(claim.LastConfirmedAt));
        Assert.Equal(HealthyMonth.Start, stored.UpdatedAt);
        var shown = (await operations.GetAsync(HealthyMonth.Id, default)).Value!;
        Assert.All(shown.Domains, claim => Assert.Equal(HealthyMonth.Start, claim.LastConfirmedAt));
    }

    [Fact]
    public async Task EveryHealthyDomainIsLookedUpWhenOneIsDue()
    {
        var store = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(2);
        seed.Domains[1].VerifiedAt = HealthyMonth.Start.AddHours(-1);
        await store.UpsertAsync(seed);
        var operations = HealthyMonth.Operations(store, HealthyMonth.Published(2), new FakeTimeProvider(HealthyMonth.Start));

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(2, result.Lookups);
        Assert.Equal(HealthyMonth.Start, (await store.GetAsync(HealthyMonth.Id))!.DomainsCheckedAt);
    }

    [Fact]
    public async Task ACheckThatDidNotComplete_DoesNotHoldTheStampBack_AndIsTriedAgainByItself()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(3));
        var store = new CountingStore(inner);
        var dns = HealthyMonth.Published(3);
        // Neither this name nor the control name is answered, so the failure says nothing about the domain.
        dns.Fail(OrganizationDomainRecord.Name(HealthyMonth.Name(1)), new TimeoutException());
        dns.Fail(new OrganizationDomainRecheckOptions().ControlName, new TimeoutException());
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(store, dns, clock);
        Task<DomainRecheckResult> RunAsync() =>
            operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);
        async Task<Organization> StoredAsync() => (await inner.GetAsync(HealthyMonth.Id))!;
        var verified = HealthyMonth.Start.AddDays(-400);

        var first = await RunAsync();

        Assert.Equal((3, 1), (first.Lookups, first.Failed));
        Assert.Equal(HealthyMonth.Start, (await StoredAsync()).DomainsCheckedAt);
        Assert.Equal([null, verified, null], (await StoredAsync()).Domains.Select(d => d.LastConfirmedAt));
        var shown = (await operations.GetAsync(HealthyMonth.Id, default)).Value!;
        Assert.Equal(
            [HealthyMonth.Start, verified, HealthyMonth.Start], shown.Domains.Select(d => d.LastConfirmedAt!.Value));

        clock.Advance(TimeSpan.FromHours(1));
        var second = await RunAsync();

        Assert.Equal((1, 1), (second.Lookups, second.Failed));
        Assert.Equal(1, store.Writes);
        Assert.Equal(HealthyMonth.Start, (await StoredAsync()).DomainsCheckedAt);

        // Found by itself, it is dated on its claim: the stamp speaks of lookups it was not among.
        dns.Publish(
            OrganizationDomainRecord.Name(HealthyMonth.Name(1)),
            OrganizationDomainRecord.Value(HealthyMonth.Seed(3).Domains[1].VerificationToken));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, (await RunAsync()).Lookups);
        Assert.Equal(HealthyMonth.Start, (await StoredAsync()).DomainsCheckedAt);
        Assert.Equal(clock.GetUtcNow(), (await StoredAsync()).Domains[1].LastConfirmedAt);
        Assert.Equal(0, (await RunAsync()).Lookups);

        // The next stamp whose run finds it clears its date.
        clock.Advance(TimeSpan.FromHours(27));
        Assert.Equal(3, (await RunAsync()).Lookups);
        Assert.Equal(clock.GetUtcNow(), (await StoredAsync()).DomainsCheckedAt);
        Assert.All((await StoredAsync()).Domains, claim => Assert.Null(claim.LastConfirmedAt));
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task MoreThanTenChecksThatDidNotComplete_WriteNoStamp(int incomplete, bool stamped)
    {
        var store = new WritableOrganizationStore();
        await store.UpsertAsync(HealthyMonth.Seed(12));
        var dns = HealthyMonth.Published(12);
        for (var i = 0; i < incomplete; i++)
            dns.Fail(OrganizationDomainRecord.Name(HealthyMonth.Name(i)), new TimeoutException());
        dns.Fail(new OrganizationDomainRecheckOptions().ControlName, new TimeoutException());
        var operations = HealthyMonth.Operations(store, dns, new FakeTimeProvider(HealthyMonth.Start));

        await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        var stored = (await store.GetAsync(HealthyMonth.Id))!;
        Assert.Equal(stamped ? HealthyMonth.Start : null, stored.DomainsCheckedAt);
        Assert.Equal(stamped ? incomplete : 0, stored.Domains.Count(d => d.LastConfirmedAt is not null));
    }

    [Fact]
    public async Task ADateOfItsOwn_SpeaksForTheClaim_OverALaterStamp()
    {
        var store = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(2);
        var stamp = HealthyMonth.Start.AddHours(-1);
        var own = HealthyMonth.Start.AddHours(-30);
        seed.DomainsCheckedAt = stamp;
        seed.Domains[0].LastConfirmedAt = own;
        await store.UpsertAsync(seed);
        var operations = HealthyMonth.Operations(store, HealthyMonth.Published(2), new FakeTimeProvider(HealthyMonth.Start));
        async Task<IEnumerable<DateTimeOffset?>> ShownAsync() =>
            (await operations.GetAsync(HealthyMonth.Id, default)).Value!.Domains.Select(d => d.LastConfirmedAt);

        Assert.Equal([own, stamp], await ShownAsync());

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(1, result.Lookups);
        Assert.Equal([HealthyMonth.Start, stamp], await ShownAsync());
        Assert.Equal(stamp, (await store.GetAsync(HealthyMonth.Id))!.DomainsCheckedAt);
    }

    [Fact]
    public async Task WhereNoRecordWasFound_NothingIsStampedOrWritten()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(1));
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(new NoRoomForAMiss(inner), HealthyMonth.Published(0), clock);
        Task<DomainRecheckResult> RunAsync() =>
            operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(1, (await RunAsync()).Lookups);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, (await RunAsync()).Lookups);
        Assert.Null((await inner.GetAsync(HealthyMonth.Id))!.DomainsCheckedAt);
    }

    [Fact]
    public async Task AMissTheRowHasNoRoomFor_LeavesTheClaimTheDateItHas()
    {
        var inner = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(3);
        var confirmed = HealthyMonth.Start.AddHours(-30);
        foreach (var claim in seed.Domains) claim.LastConfirmedAt = confirmed;
        await inner.UpsertAsync(seed);
        var dns = HealthyMonth.Published(3);
        dns.Publish(OrganizationDomainRecord.Name(HealthyMonth.Name(0)));
        var operations = HealthyMonth.Operations(new NoRoomForAMiss(inner), dns, new FakeTimeProvider(HealthyMonth.Start));

        await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        var stored = (await inner.GetAsync(HealthyMonth.Id))!;
        Assert.Equal(HealthyMonth.Start, stored.DomainsCheckedAt);
        Assert.Equal([confirmed, null, null], stored.Domains.Select(d => d.LastConfirmedAt));
        var shown = (await operations.GetAsync(HealthyMonth.Id, default)).Value!;
        Assert.Equal(confirmed, shown.Domains[0].LastConfirmedAt);
    }

    [Fact]
    public async Task AMissTheRowHasNoRoomFor_DoesNotHoldTheStampBack()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(3));
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(new NoRoomForAMiss(inner), HealthyMonth.Published(2), clock);
        Task<DomainRecheckResult> RunAsync() =>
            operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        var first = await RunAsync();

        Assert.Equal((3, 1), (first.Lookups, first.Failed));
        Assert.Equal(HealthyMonth.Start, (await inner.GetAsync(HealthyMonth.Id))!.DomainsCheckedAt);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, (await RunAsync()).Lookups);
    }

    [Fact]
    public async Task TheFirstMiss_KeepsWhenTheDomainWasLastCheckedHealthy_AndARecoveryDatesTheClaim()
    {
        var store = new WritableOrganizationStore();
        await store.UpsertAsync(HealthyMonth.Seed(2));
        var dns = HealthyMonth.Published(2);
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(store, dns, clock);
        async Task<OrganizationDomain> RunAsync()
        {
            await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);
            return (await store.GetAsync(HealthyMonth.Id))!.Domains[0];
        }

        await RunAsync();
        dns.Publish(OrganizationDomainRecord.Name(HealthyMonth.Name(0)));
        clock.Advance(TimeSpan.FromHours(27));
        var missed = await RunAsync();

        Assert.Equal(clock.GetUtcNow(), missed.FirstMissedAt);
        Assert.Equal(HealthyMonth.Start, missed.LastConfirmedAt);
        var shown = (await operations.GetAsync(HealthyMonth.Id, default)).Value!;
        Assert.Equal(HealthyMonth.Start, shown.Domains[0].LastConfirmedAt);
        Assert.Equal(clock.GetUtcNow(), shown.Domains[1].LastConfirmedAt);
        Assert.Equal(clock.GetUtcNow(), shown.DomainsCheckedAt);

        dns.Publish(
            OrganizationDomainRecord.Name(HealthyMonth.Name(0)),
            OrganizationDomainRecord.Value(missed.VerificationToken));
        clock.Advance(TimeSpan.FromHours(27));
        var found = await RunAsync();

        Assert.Null(found.FirstMissedAt);
        Assert.Equal(clock.GetUtcNow(), found.LastConfirmedAt);

        clock.Advance(TimeSpan.FromHours(27));
        Assert.Null((await RunAsync()).LastConfirmedAt);
    }

    [Fact]
    public async Task ADateOnEveryHealthyClaim_AsWrittenBeforeTheStamp_IsReadUntilTheRowIsStamped()
    {
        var store = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(2);
        var confirmed = HealthyMonth.Start.AddHours(-2);
        foreach (var claim in seed.Domains) claim.LastConfirmedAt = confirmed;
        await store.UpsertAsync(seed);
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(store, HealthyMonth.Published(2), clock);
        Task<DomainRecheckResult> RunAsync() =>
            operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(0, (await RunAsync()).Lookups);
        var shown = (await operations.GetAsync(HealthyMonth.Id, default)).Value!;
        Assert.All(shown.Domains, claim => Assert.Equal(confirmed, claim.LastConfirmedAt));

        clock.Advance(TimeSpan.FromHours(27));
        Assert.Equal(2, (await RunAsync()).Lookups);

        var stored = (await store.GetAsync(HealthyMonth.Id))!;
        Assert.Equal(clock.GetUtcNow(), stored.DomainsCheckedAt);
        Assert.All(stored.Domains, claim => Assert.Null(claim.LastConfirmedAt));
    }

    [Fact]
    public async Task AHostStoppingMidway_LeavesTheStampUnset_AndKeepsTheMissesAlreadyRecorded()
    {
        var store = new WritableOrganizationStore();
        await store.UpsertAsync(HealthyMonth.Seed(3));
        using var stopping = new CancellationTokenSource();
        var lookups = 0;
        var operations = new OrganizationOperations(
            store, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), new RecordingAuditLogger(),
            new Resolver(() =>
            {
                if (++lookups < 2) return [];
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            }),
            NullLogger<OrganizationOperations>.Instance, timeProvider: new FakeTimeProvider(HealthyMonth.Start));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, stopping.Token));

        var stored = (await store.GetAsync(HealthyMonth.Id))!;
        Assert.Null(stored.DomainsCheckedAt);
        Assert.Equal(HealthyMonth.Start, stored.Domains[0].FirstMissedAt);
    }

    private sealed class Resolver(Func<IReadOnlyList<string>> answer) : ITxtResolver
    {
        public Task<IReadOnlyList<string>> ResolveTxtAsync(string name, CancellationToken ct = default) =>
            Task.FromResult(answer());
    }

    // Refuses any write that leaves a miss on a claim, as a row with no room left does.
    private sealed class NoRoomForAMiss(WritableOrganizationStore inner) : IOrganizationStore
    {
        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            inner.UpsertAsync(organization, ct);

        public Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default) =>
            inner.TryUpdateAsync(organizationId, organization =>
            {
                var changed = change(organization);
                if (changed && organization.Domains.Any(d => d.FirstMissedAt is not null))
                    throw new StoreItemTooLargeException("no room");
                return changed;
            }, ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }

    private sealed class CountingStore(IOrganizationStore inner) : IOrganizationStore
    {
        public int Writes { get; private set; }

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default)
        {
            Writes++;
            return inner.UpsertAsync(organization, ct);
        }

        public async Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
        {
            var written = await inner.TryUpdateAsync(organizationId, change, ct);
            if (written) Writes++;
            return written;
        }

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }
}

/// <summary>
/// An organization with many domains of 14 characters each, over a month of hourly re-checks that find every record.
/// </summary>
internal static class HealthyMonth
{
    public const string Id = "org-month";
    public static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1234567);

    public static string Name(int index) => $"dom{index:D4}.a.test";

    private static string Token(int index) => $"{index:D4}".PadRight(43, 't');

    public static Organization Seed(int domains) => new()
    {
        Id = Id,
        Slug = "month",
        DisplayName = "Acme",
        CreatedAt = Start,
        UpdatedAt = Start,
        Domains = [.. Enumerable.Range(0, domains).Select(i => new OrganizationDomain
        {
            Domain = Name(i),
            VerificationToken = Token(i),
            CreatedAt = Start.AddDays(-400),
            VerifiedAt = Start.AddDays(-400),
        })],
    };

    public static FakeTxtResolver Published(int domains)
    {
        var dns = new FakeTxtResolver();
        for (var i = 0; i < domains; i++)
            dns.Publish(OrganizationDomainRecord.Name(Name(i)), OrganizationDomainRecord.Value(Token(i)));
        return dns;
    }

    public static OrganizationOperations Operations(IOrganizationStore store, FakeTxtResolver dns, TimeProvider clock) => new(
        store, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), new RecordingAuditLogger(),
        dns, NullLogger<OrganizationOperations>.Instance, timeProvider: clock);

    /// <summary>How many more domains the organization takes before the store refuses one.</summary>
    private static async Task<int> RoomAsync(IOrganizationStore store)
    {
        var operations = Operations(store, new FakeTxtResolver(), new FakeTimeProvider(Start));
        for (var added = 0; ; added++)
        {
            var result = await operations.AddDomainAsync(Id, $"new{added:D4}.a.test", "admin", default);
            if (result.Succeeded) continue;
            Assert.Equal("organization_too_large", result.Error);
            return added;
        }
    }

    /// <param name="untouched">Holds the organization as seeded, never checked.</param>
    /// <param name="copy">An empty store, given the organization as the month left it.</param>
    /// <param name="size">The size of what the store limits.</param>
    /// <param name="stamp">How much of it a run that found every record may take, once for the organization.</param>
    public static async Task ExerciseAsync(
        IOrganizationStore store, IOrganizationStore untouched, IOrganizationStore copy, int domains,
        Func<Task<int>> size, int stamp)
    {
        await store.UpsertAsync(Seed(domains));
        await untouched.UpsertAsync(Seed(domains));
        var seeded = await size();
        var clock = new FakeTimeProvider(Start);
        var dns = Published(domains);
        var operations = Operations(store, dns, clock);
        var options = new OrganizationDomainRecheckOptions();

        async Task HourlyForADayAsync()
        {
            for (var hour = 0; hour < 24; hour++)
            {
                await operations.RevalidateDomainsAsync(options, null, default);
                clock.Advance(TimeSpan.FromHours(1));
            }
        }

        for (var day = 1; day <= 30; day++)
        {
            await HourlyForADayAsync();
            var now = await size();
            Assert.True(now <= seeded + stamp, $"after day {day} of healthy checks: {seeded} -> {now}");
        }

        await copy.UpsertAsync((await store.GetAsync(Id))!);
        Assert.Equal(await RoomAsync(untouched), await RoomAsync(copy));

        dns.Publish(OrganizationDomainRecord.Name(Name(0)));
        dns.Publish(OrganizationDomainRecord.Name(Name(domains - 1)));
        for (var day = 0; day < 10; day++) await HourlyForADayAsync();

        var organization = (await store.GetAsync(Id))!;
        Assert.Equal(
            [Name(0), Name(domains - 1)],
            organization.Domains.Where(d => d.LapsedAt is not null).Select(d => d.Domain));
    }
}

[Collection("Azurite")]
public sealed class AzureHealthyMonthTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task AMonthOfHealthyChecks_TakesNoRoomFromTheDomains_AndTwoDeletedRecordsStillLapse()
    {
        var prefix = $"hm{Guid.NewGuid():N}"[..16];
        (TableOrganizationStore Store, Azure.Data.Tables.TableClient Table) Stores(string name)
        {
            var table = AzureStores.Table(azurite.ConnectionString, prefix + name + "Orgs");
            return (new TableOrganizationStore(
                table, AzureStores.Table(azurite.ConnectionString, prefix + name + "Slugs"), EnvPartitioner.Live), table);
        }

        var (store, orgs) = Stores("a");
        async Task<int> Size() => (await orgs.GetEntityAsync<OrganizationEntity>(
            EnvPartitioner.Live.PK(OrganizationEntity.OrganizationsPartition), HealthyMonth.Id)).Value.DomainsJson!.Length;

        await HealthyMonth.ExerciseAsync(store, Stores("b").Store, Stores("c").Store, 140, Size, stamp: 0);
    }
}

[Collection("Dynamo")]
public sealed class DynamoHealthyMonthTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task AMonthOfHealthyChecks_TakesNoRoomFromTheDomains_AndTwoDeletedRecordsStillLapse()
    {
        IAmazonDynamoDB db = dynamo.CreateClient();
        var prefix = $"hm{Guid.NewGuid():N}"[..16];
        async Task<(DynamoOrganizationStore Store, DynamoTable Table)> Stores(string name)
        {
            async Task<DynamoTable> T(string table)
            {
                await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name + table);
                return new DynamoTable(db, prefix + name + table);
            }

            var orgs = await T("Orgs");
            return (new DynamoOrganizationStore(orgs, await T("Slugs"), EnvPartitioner.Live), orgs);
        }

        var (store, table) = await Stores("a");
        async Task<int> Size() => Encoding.UTF8.GetByteCount(
            (await table.GetAsync(EnvPartitioner.Live.PK("org"), HealthyMonth.Id))!["data"].S);

        // The time of the last check is in the same item as the domains, about 55 bytes once.
        await HealthyMonth.ExerciseAsync(
            store, (await Stores("b")).Store, (await Stores("c")).Store, 1_670, Size, stamp: 100);
    }
}
