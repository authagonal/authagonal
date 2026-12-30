using System.Globalization;
using System.Text;
using System.Text.Json;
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
using Microsoft.Extensions.Logging;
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
    public async Task WhereNoRecordWasFoundAndACheckDidNotComplete_NothingIsStampedOrWritten()
    {
        var store = new WritableOrganizationStore();
        await store.UpsertAsync(HealthyMonth.Seed(1));
        var dns = HealthyMonth.Published(1);
        dns.Fail(OrganizationDomainRecord.Name(HealthyMonth.Name(0)), new TimeoutException());
        dns.Fail(new OrganizationDomainRecheckOptions().ControlName, new TimeoutException());
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(store, dns, clock);
        Task<DomainRecheckResult> RunAsync() =>
            operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(1, (await RunAsync()).Lookups);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, (await RunAsync()).Lookups);
        var stored = (await store.GetAsync(HealthyMonth.Id))!;
        Assert.Null(stored.DomainsCheckedAt);
        Assert.Null(stored.Domains[0].LastConfirmedAt);
    }

    [Fact]
    public async Task WhereEveryMissWasRefused_TheTimeIsStamped_SoTheyWaitForTheirInterval()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(1));
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(new NoRoomForAMiss(inner), HealthyMonth.Published(0), clock);
        Task<DomainRecheckResult> RunAsync() =>
            operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(1, (await RunAsync()).Lookups);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, (await RunAsync()).Lookups);
        Assert.Equal(HealthyMonth.Start, (await inner.GetAsync(HealthyMonth.Id))!.DomainsCheckedAt);
    }

    [Fact]
    public async Task WhereAMissWasRefusedButACheckDidNotComplete_NothingIsStamped()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(2));
        var dns = HealthyMonth.Published(2);
        dns.Publish(OrganizationDomainRecord.Name(HealthyMonth.Name(0)));
        dns.Fail(OrganizationDomainRecord.Name(HealthyMonth.Name(1)), new TimeoutException());
        dns.Fail(new OrganizationDomainRecheckOptions().ControlName, new TimeoutException());
        var operations = HealthyMonth.Operations(new NoRoomForAMiss(inner), dns, new FakeTimeProvider(HealthyMonth.Start));

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal((2, 2), (result.Lookups, result.Failed));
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
    public async Task AMissThatFitsOnlyWithoutTheDate_IsRecordedWithoutIt()
    {
        var inner = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(2);
        seed.DomainsCheckedAt = HealthyMonth.Start.AddHours(-30);
        var smallest = HealthyMonth.Seed(2);
        smallest.DomainsCheckedAt = seed.DomainsCheckedAt;
        (smallest.Domains[0].FirstMissedAt, smallest.Domains[0].LastMissedAt, smallest.Domains[0].MissedChecks) =
            (HealthyMonth.Start, HealthyMonth.Start, 1);
        await inner.UpsertAsync(seed);
        var dns = HealthyMonth.Published(2);
        dns.Publish(OrganizationDomainRecord.Name(HealthyMonth.Name(0)));
        var operations = HealthyMonth.Operations(
            new SizeLimited(inner) { Limit = SizeLimited.Size(smallest) }, dns, new FakeTimeProvider(HealthyMonth.Start));

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal((1, 0), (result.Missed, result.Failed));
        var claim = (await inner.GetAsync(HealthyMonth.Id))!.Domains[0];
        Assert.Equal((HealthyMonth.Start, HealthyMonth.Start, 1), (claim.FirstMissedAt, claim.LastMissedAt, claim.MissedChecks));
        Assert.Null(claim.LastConfirmedAt);
    }

    [Fact]
    public async Task ALapseFitsWhereTheMissDid()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(2));
        var store = new SizeLimited(inner);
        var dns = HealthyMonth.Published(2);
        dns.Publish(OrganizationDomainRecord.Name(HealthyMonth.Name(0)));
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var audit = new RecordingAuditLogger();
        var log = new List<(LogLevel Level, string Message)>();
        var operations = new OrganizationOperations(
            store, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), audit,
            dns, new ListLogger<OrganizationOperations>(log), timeProvider: clock);
        async Task<OrganizationDomain> RunAsync()
        {
            await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);
            return (await inner.GetAsync(HealthyMonth.Id))!.Domains[0];
        }
        int Audited(string action) => audit.Entries.Count(e => e.Action == action);

        await RunAsync();
        // Not a character to spare once the miss is recorded.
        store.Limit = SizeLimited.Size((await inner.GetAsync(HealthyMonth.Id))!);

        var claim = (await inner.GetAsync(HealthyMonth.Id))!.Domains[0];
        for (var run = 0; run < 10 && claim.LapsedAt is null; run++)
        {
            clock.Advance(TimeSpan.FromHours(27));
            claim = await RunAsync();
        }

        Assert.Equal((clock.GetUtcNow(), clock.GetUtcNow()), (claim.LapsedAt, claim.LastMissedAt));
        Assert.Equal((null, 0, null), (claim.FirstMissedAt, claim.MissedChecks, claim.LastConfirmedAt));
        var shown = (await operations.GetAsync(HealthyMonth.Id, default)).Value!.Domains[0];
        Assert.Equal((claim.LapsedAt, null, 0, null), (shown.LapsedAt, shown.FirstMissedAt, shown.MissedChecks, shown.LastConfirmedAt));
        Assert.Contains(
            HealthyMonth.Start.ToString(CultureInfo.InvariantCulture),
            Assert.Single(log, l => l.Message.Contains("has lapsed")).Message);

        // A later miss of a domain lapsed like this is not a first one.
        store.Limit = int.MaxValue;
        clock.Advance(TimeSpan.FromHours(27));
        var later = await RunAsync();

        Assert.Equal((claim.LapsedAt, clock.GetUtcNow()), (later.LapsedAt, later.LastMissedAt));
        Assert.Equal((null, 0), (later.FirstMissedAt, later.MissedChecks));
        Assert.Equal((1, 1), (Audited("organization.domain_missed"), Audited("organization.domain_lapsed")));

        dns.Publish(
            OrganizationDomainRecord.Name(HealthyMonth.Name(0)),
            OrganizationDomainRecord.Value(claim.VerificationToken));
        clock.Advance(TimeSpan.FromHours(27));
        var found = await RunAsync();

        Assert.Equal((null, null, clock.GetUtcNow()), (found.LapsedAt, found.LastMissedAt, found.LastConfirmedAt));
        Assert.Equal(1, Audited("organization.domain_recovered"));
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
            new Resolver(async _ =>
            {
                // The first finds its record, which alone would be stamped; the second misses.
                if (++lookups == 1)
                    return [OrganizationDomainRecord.Value(HealthyMonth.Seed(1).Domains[0].VerificationToken)];
                if (lookups == 2) return [];
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            }),
            NullLogger<OrganizationOperations>.Instance, timeProvider: new FakeTimeProvider(HealthyMonth.Start));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, stopping.Token));

        var stored = (await store.GetAsync(HealthyMonth.Id))!;
        Assert.Null(stored.DomainsCheckedAt);
        Assert.Equal(HealthyMonth.Start, stored.Domains[1].FirstMissedAt);
    }

    [Fact]
    public async Task TheStamp_IsWhenTheLookupsStarted_NotWhenTheyEnded()
    {
        var store = new WritableOrganizationStore();
        await store.UpsertAsync(HealthyMonth.Seed(1));
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = new OrganizationOperations(
            store, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), new RecordingAuditLogger(),
            new Resolver(async _ =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return [OrganizationDomainRecord.Value(HealthyMonth.Seed(1).Domains[0].VerificationToken)];
            }),
            NullLogger<OrganizationOperations>.Instance, timeProvider: clock);

        await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(HealthyMonth.Start, (await store.GetAsync(HealthyMonth.Id))!.DomainsCheckedAt);
    }

    [Fact]
    public async Task ANullInTheStoredList_IsNotShown()
    {
        var store = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(1);
        seed.Domains.Add(null!);
        await store.UpsertAsync(seed);
        var operations = HealthyMonth.Operations(store, HealthyMonth.Published(1), new FakeTimeProvider(HealthyMonth.Start));

        var shown = (await operations.GetAsync(HealthyMonth.Id, default)).Value!;

        Assert.Equal(HealthyMonth.Name(0), Assert.Single(shown.Domains).Domain);
    }

    private sealed class Resolver(Func<string, Task<IReadOnlyList<string>>> answer) : ITxtResolver
    {
        public Task<IReadOnlyList<string>> ResolveTxtAsync(string name, CancellationToken ct = default) => answer(name);
    }

    // The date a claim whose check did not complete is given takes room the row may not have.
    [Fact]
    public async Task AStampThatDoesNotFitWithTheDateOfAnIncompleteCheck_IsWrittenWithoutIt()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(3));
        var stamped = HealthyMonth.Seed(3);
        stamped.DomainsCheckedAt = HealthyMonth.Start;
        var dns = HealthyMonth.Published(3);
        dns.Fail(OrganizationDomainRecord.Name(HealthyMonth.Name(1)), new TimeoutException());
        dns.Fail(new OrganizationDomainRecheckOptions().ControlName, new TimeoutException());
        var operations = HealthyMonth.Operations(
            new SizeLimited(inner) { Limit = SizeLimited.Size(stamped) + 10 }, dns, new FakeTimeProvider(HealthyMonth.Start));

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        var stored = (await inner.GetAsync(HealthyMonth.Id))!;
        Assert.Equal(HealthyMonth.Start, stored.DomainsCheckedAt);
        Assert.All(stored.Domains, claim => Assert.Null(claim.LastConfirmedAt));
        Assert.Equal((3, 1), (result.Lookups, result.Failed));
    }

    // The stamp speaks for no claim with a date of its own, so where all have one a refused miss writes nothing.
    [Fact]
    public async Task WhereEveryClaimHasADateOfItsOwn_ARefusedMissStampsNothing()
    {
        var inner = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(2);
        foreach (var claim in seed.Domains) claim.LastConfirmedAt = HealthyMonth.Start.AddHours(-30);
        await inner.UpsertAsync(seed);
        var store = new CountingStore(new NoRoomForAMiss(inner));
        var operations = HealthyMonth.Operations(store, HealthyMonth.Published(0), new FakeTimeProvider(HealthyMonth.Start));

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal((2, 2), (result.Lookups, result.Failed));
        Assert.Equal(0, store.Writes);
    }

    [Theory]
    [InlineData(0.95, 1)]
    [InlineData(0.85, 0)]
    public async Task ADatedClaim_IsLookedUpFromNineTenthsOfTheInterval(double intervals, int lookups)
    {
        var store = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(1);
        var interval = TimeSpan.FromHours(new OrganizationDomainRecheckOptions().IntervalHours);
        seed.Domains[0].LastConfirmedAt = HealthyMonth.Start - interval * intervals;
        await store.UpsertAsync(seed);
        var operations = HealthyMonth.Operations(store, HealthyMonth.Published(1), new FakeTimeProvider(HealthyMonth.Start));

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(lookups, result.Lookups);
    }

    [Fact]
    public async Task ACheckThatDidNotComplete_LeavesADateTheClaimWasGivenMeanwhile()
    {
        var store = new WritableOrganizationStore();
        await store.UpsertAsync(HealthyMonth.Seed(2));
        var dns = HealthyMonth.Published(2);
        dns.Fail(OrganizationDomainRecord.Name(HealthyMonth.Name(1)), new TimeoutException());
        dns.Fail(new OrganizationDomainRecheckOptions().ControlName, new TimeoutException());
        var meanwhile = HealthyMonth.Start.AddHours(-1);
        var operations = WhileLookingUp(store, dns, 1, claim => claim.LastConfirmedAt = meanwhile);

        await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        var stored = (await store.GetAsync(HealthyMonth.Id))!;
        Assert.Equal(HealthyMonth.Start, stored.DomainsCheckedAt);
        Assert.Equal(meanwhile, stored.Domains[1].LastConfirmedAt);
    }

    [Fact]
    public async Task ARecordFound_LeavesADateLaterThanWhenItsLookupStarted()
    {
        var store = new WritableOrganizationStore();
        var seed = HealthyMonth.Seed(1);
        seed.Domains[0].LastConfirmedAt = HealthyMonth.Start.AddHours(-30);
        await store.UpsertAsync(seed);
        var later = HealthyMonth.Start.AddHours(1);
        var operations = WhileLookingUp(store, HealthyMonth.Published(1), 0, claim => claim.LastConfirmedAt = later);

        await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        var stored = (await store.GetAsync(HealthyMonth.Id))!;
        Assert.Equal(HealthyMonth.Start, stored.DomainsCheckedAt);
        Assert.Equal(later, stored.Domains[0].LastConfirmedAt);
    }

    // Operations over a resolver that changes the looked-up claim, as another writer might, before it answers.
    private static OrganizationOperations WhileLookingUp(
        WritableOrganizationStore store, FakeTxtResolver dns, int index, Action<OrganizationDomain> change) => new(
        store, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), new RecordingAuditLogger(),
        new Resolver(async name =>
        {
            if (name == OrganizationDomainRecord.Name(HealthyMonth.Name(index)))
                await store.TryUpdateAsync(HealthyMonth.Id, org =>
                {
                    change(org.Domains[index]);
                    return true;
                });
            return await dns.ResolveTxtAsync(name);
        }),
        NullLogger<OrganizationOperations>.Instance, timeProvider: new FakeTimeProvider(HealthyMonth.Start));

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

    // Refuses a write that leaves the organization longer than the limit, as the DynamoDB and Azure Table stores do.
    private sealed class SizeLimited(WritableOrganizationStore inner) : IOrganizationStore
    {
        public int Limit { get; set; } = int.MaxValue;

        public static int Size(Organization organization) => JsonSerializer.SerializeToUtf8Bytes(organization).Length;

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
                if (changed && Size(organization) > Limit) throw new StoreItemTooLargeException("no room");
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

    /// <summary>
    /// The record of one domain is deleted on an organization stored <paramref name="room"/> characters short of what
    /// the store takes, and <paramref name="remove"/> other domains are removed after the first run.
    /// </summary>
    public static async Task LapseOnAFullRowAsync(IOrganizationStore store, int domains, int room, int remove)
    {
        // The last domains' names are lengthened, the store saying how far.
        Organization Lengthened(int extra)
        {
            var organization = Seed(domains);
            for (var i = domains - 1; extra > 0; i--, extra -= 40)
                organization.Domains[i].Domain = $"dom{i:D4}{new string('x', Math.Min(extra, 40))}.a.test";
            return organization;
        }

        async Task<bool> TakesAsync(int extra)
        {
            try
            {
                await store.UpsertAsync(Lengthened(extra));
                return true;
            }
            catch (StoreItemTooLargeException)
            {
                return false;
            }
        }

        int low = 0, high = (domains - 10) * 40;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (await TakesAsync(middle)) low = middle;
            else high = middle - 1;
        }

        Assert.True(low >= room, $"{domains} domains do not fill the row");
        var seed = Lengthened(low - room);
        await store.UpsertAsync(seed);
        var dns = new FakeTxtResolver();
        foreach (var claim in seed.Domains.Skip(1))
            dns.Publish(OrganizationDomainRecord.Name(claim.Domain), OrganizationDomainRecord.Value(claim.VerificationToken));
        dns.Publish(OrganizationDomainRecord.Name(Name(0)));
        var clock = new FakeTimeProvider(Start);
        var operations = Operations(store, dns, clock);

        await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);
        for (var i = 1; i <= remove; i++)
            Assert.True((await operations.RemoveDomainAsync(Id, Name(i), "admin", default)).Succeeded);

        for (var hour = 0; hour < 12 * 24; hour++)
        {
            clock.Advance(TimeSpan.FromHours(1));
            await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);
        }

        var lapsed = (await store.GetAsync(Id))!.Domains.Single(d => d.Domain == Name(0));
        Assert.NotNull(lapsed.LapsedAt);
    }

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
        // One either way: an added domain's creation time is the real one, stored without its trailing zeros, so the
        // same domains do not always take the same number of bytes. A time kept per domain costs far more than one.
        var room = await RoomAsync(untouched);
        Assert.InRange(await RoomAsync(copy), room - 1, room + 1);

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

    [Theory]
    [InlineData(80, 1)]  // No room for the miss until a domain is removed.
    [InlineData(194, 0)] // Room for the miss and not for the lapse beside it.
    public async Task ADeletedRecordStillLapses_OnAFullRow(int room, int remove)
    {
        var prefix = $"fr{Guid.NewGuid():N}"[..16];
        var store = new TableOrganizationStore(
            AzureStores.Table(azurite.ConnectionString, prefix + "Orgs"),
            AzureStores.Table(azurite.ConnectionString, prefix + "Slugs"), EnvPartitioner.Live);

        await HealthyMonth.LapseOnAFullRowAsync(store, 160, room, remove);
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

    [Fact]
    public async Task ADeletedRecordStillLapses_OnAFullRow()
    {
        IAmazonDynamoDB db = dynamo.CreateClient();
        var prefix = $"fr{Guid.NewGuid():N}"[..16];
        await DynamoTableProvisioner.EnsureTableAsync(db, prefix + "Orgs");
        await DynamoTableProvisioner.EnsureTableAsync(db, prefix + "Slugs");
        var store = new DynamoOrganizationStore(
            new DynamoTable(db, prefix + "Orgs"), new DynamoTable(db, prefix + "Slugs"), EnvPartitioner.Live);

        await HealthyMonth.LapseOnAFullRowAsync(store, 2_100, room: 20, remove: 1);
    }
}
