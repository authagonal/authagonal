using System.Globalization;
using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using DnsClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Authagonal.Tests;

/// <summary>
/// The scheduled re-check of verified organisation domains:
/// <see cref="OrganizationOperations.RevalidateDomainsAsync"/> and the hosted service that runs it.
/// Time is a <see cref="FakeTimeProvider"/> and DNS a <see cref="FakeTxtResolver"/>.
/// </summary>
public sealed class OrganizationDomainRecheckTests
{
    private const string Domain = "acme.com";
    private const string RecordName = "_authagonal-org.acme.com";
    private const string RecordValue = "authagonal-org-verify=tok";
    private const string ControlName = "example.com";
    private const string CouldNotBeLookedUp = "could not be looked up although other names can";
    private const string CountedAsAMiss = "was counted as a miss";

    /// <summary>Longer than the daily interval with its jitter, so a claim looked up last time is due again.</summary>
    private static readonly TimeSpan OverADay = TimeSpan.FromHours(27);

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LongAgo = Start.AddDays(-400);

    private readonly WritableOrganizationStore _orgs = new();
    private readonly FakeTxtResolver _dns = new();
    private readonly RecordingAuditLogger _audit = new();
    private readonly RecordingLogger _log = new();
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly OrganizationDomainRecheckOptions _options = new();

    private OrganizationOperations Operations(
        ITxtResolver? dns = null, IAuditLogger? audit = null, IOrganizationStore? orgs = null) => new(
        orgs ?? _orgs, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), audit ?? _audit,
        dns ?? _dns, _log, timeProvider: _clock);

    /// <summary>A claim as an earlier version stored it: verified, with none of the re-check's fields.</summary>
    private static OrganizationDomain Claim(string domain = Domain, DateTimeOffset? verifiedAt = null, string token = "tok") => new()
    {
        Domain = domain,
        VerificationToken = token,
        CreatedAt = LongAgo,
        VerifiedAt = verifiedAt ?? LongAgo,
    };

    private async Task SeedAsync(string orgId = "org-a", params OrganizationDomain[] claims) =>
        await _orgs.UpsertAsync(new Organization
        {
            Id = orgId,
            Slug = orgId,
            DisplayName = orgId,
            AllowAutoMembership = true,
            Domains = claims.Length == 0 ? [Claim()] : [.. claims],
        });

    private async Task<OrganizationDomain> StoredAsync(string orgId = "org-a") =>
        (await _orgs.GetAsync(orgId))!.Domains.Single();

    private Task<DomainRecheckResult> CheckAsync(TimeSpan? after = null)
    {
        _clock.Advance(after ?? TimeSpan.Zero);
        return Operations().RevalidateDomainsAsync(_options, null, default);
    }

    private void Publish() => _dns.Publish(RecordName, RecordValue);

    private void Unpublish() => _dns.Publish(RecordName);

    // ---- found --------------------------------------------------------------------------------------

    [Fact]
    public async Task Found_RecordsTheConfirmation_AndSaysNothing()
    {
        await SeedAsync();
        Publish();

        var result = await CheckAsync();

        var claim = await StoredAsync();
        Assert.Null(claim.LastConfirmedAt);
        Assert.Equal(LongAgo, claim.VerifiedAt);
        Assert.Null(claim.FirstMissedAt);
        Assert.Null(claim.LapsedAt);
        Assert.Equal(Start, (await _orgs.GetAsync("org-a"))!.DomainsCheckedAt);
        Assert.Null((await _orgs.GetAsync("org-a"))!.UpdatedAt);
        Assert.Equal(1, result.Lookups);
        Assert.Empty(_audit.Entries);
        Assert.Equal([RecordName], _dns.Queried);
    }

    [Fact]
    public async Task Found_AClaimIsNotLookedUpAgainUntilAboutADayLater()
    {
        await SeedAsync();
        Publish();
        await CheckAsync();

        await CheckAsync(TimeSpan.FromHours(21));
        Assert.Single(_dns.Queried);

        await CheckAsync(TimeSpan.FromHours(6));
        Assert.Equal(2, _dns.Queried.Count);
    }

    [Fact]
    public async Task ANewlyVerifiedClaim_IsNotDueUntilAboutADayAfterItWasVerified()
    {
        await SeedAsync("org-a", Claim(verifiedAt: Start));
        Publish();

        await CheckAsync();
        Assert.Empty(_dns.Queried);

        await CheckAsync(OverADay);
        Assert.Single(_dns.Queried);
    }

    // ---- missed -------------------------------------------------------------------------------------

    [Fact]
    public async Task Missed_TheFirstMissIsRecorded_Audited_AndWarned_AndTheDomainStillAdmits()
    {
        await SeedAsync();

        var result = await CheckAsync();

        var claim = await StoredAsync();
        Assert.Equal(Start, claim.FirstMissedAt);
        Assert.Equal(Start, claim.LastMissedAt);
        Assert.Equal(1, claim.MissedChecks);
        Assert.Null(claim.LapsedAt);
        Assert.Equal(1, result.Missed);
        var row = Assert.Single(_audit.Entries);
        Assert.Equal(("system:domain-recheck", "organization.domain_missed", "organization", "org-a", "domain=acme.com"), row);
        Assert.Single(_log.Warnings, w => w.Contains(RecordName));
    }

    [Theory]
    [InlineData("authagonal-org-verify=another")]
    [InlineData("v=spf1 -all")]
    [InlineData("authagonal-org-verify=tokk")]
    public async Task Missed_ARecordWithoutTheClaimsTokenIsAMiss(string value)
    {
        await SeedAsync();
        _dns.Publish(RecordName, value);

        await CheckAsync();

        Assert.Equal(1, (await StoredAsync()).MissedChecks);
    }

    [Fact]
    public async Task Missed_TheDomainLapsesOnceTheRecordHasBeenMissingForTheWholeGracePeriod()
    {
        await SeedAsync();
        await CheckAsync();
        // Six more daily checks, under seven days in all.
        for (var i = 0; i < 6; i++) await CheckAsync(OverADay);

        var before = await StoredAsync();
        Assert.Equal(7, before.MissedChecks);
        Assert.Null(before.LapsedAt);

        var result = await CheckAsync(OverADay);

        var claim = await StoredAsync();
        Assert.Equal(_clock.GetUtcNow(), claim.LapsedAt);
        Assert.Equal(Start, claim.FirstMissedAt);
        Assert.Equal(LongAgo, claim.VerifiedAt);
        Assert.Equal(1, result.Lapsed);
        Assert.Equal(_clock.GetUtcNow(), (await _orgs.GetAsync("org-a"))!.UpdatedAt);
        Assert.Equal(
            ["organization.domain_missed", "organization.domain_lapsed"],
            _audit.Entries.Select(e => e.Action));
        Assert.Single(_log.Warnings, w => w.Contains("has lapsed"));
    }

    [Fact]
    public async Task Missed_TwoChecksNeverLapseADomain_EvenTheGracePeriodApart()
    {
        await SeedAsync();
        await CheckAsync();

        await CheckAsync(TimeSpan.FromDays(7));
        Assert.Null((await StoredAsync()).LapsedAt);

        await CheckAsync(OverADay);
        Assert.NotNull((await StoredAsync()).LapsedAt);
    }

    [Fact]
    public async Task Missed_ALapsedDomainIsAuditedOnce()
    {
        await SeedAsync();
        await CheckAsync();
        for (var i = 0; i < 12; i++) await CheckAsync(OverADay);

        Assert.Single(_audit.Entries, e => e.Action == "organization.domain_lapsed");
        Assert.Single(_audit.Entries, e => e.Action == "organization.domain_missed");
    }

    [Fact]
    public async Task Missed_TheGracePeriodAndIntervalAreOptions()
    {
        _options.GraceDays = 1;
        _options.IntervalHours = 2;
        await SeedAsync();
        await CheckAsync();

        for (var i = 0; i < 7; i++) await CheckAsync(TimeSpan.FromHours(3));
        Assert.Null((await StoredAsync()).LapsedAt);

        await CheckAsync(TimeSpan.FromHours(3));
        Assert.NotNull((await StoredAsync()).LapsedAt);
    }

    [Fact]
    public async Task Missed_AfterAGapLongerThanTheGracePeriod_TheCountAndTheStartBeginAgain()
    {
        await SeedAsync();
        await CheckAsync();
        await CheckAsync(OverADay);

        // Nothing looked for a month, so the two misses say nothing about the time since.
        await CheckAsync(TimeSpan.FromDays(30));

        var claim = await StoredAsync();
        Assert.Null(claim.LapsedAt);
        Assert.Equal(1, claim.MissedChecks);
        Assert.Equal(_clock.GetUtcNow(), claim.FirstMissedAt);

        for (var i = 0; i < 6; i++) await CheckAsync(OverADay);
        Assert.Null((await StoredAsync()).LapsedAt);

        await CheckAsync(OverADay);
        Assert.NotNull((await StoredAsync()).LapsedAt);
    }

    [Fact]
    public async Task Missed_AGapOfExactlyTheGracePeriod_GoesOnCounting()
    {
        await SeedAsync();
        await CheckAsync();

        await CheckAsync(TimeSpan.FromDays(7));

        var claim = await StoredAsync();
        Assert.Equal(2, claim.MissedChecks);
        Assert.Equal(Start, claim.FirstMissedAt);
    }

    [Fact]
    public async Task Missed_WithNoGracePeriod_ThreeChecksStillLapse()
    {
        _options.GraceDays = 0;
        await SeedAsync();
        await CheckAsync();
        await CheckAsync(OverADay);

        await CheckAsync(OverADay);

        Assert.NotNull((await StoredAsync()).LapsedAt);
    }

    // ---- errors -------------------------------------------------------------------------------------

    private static Exception[] Failures() =>
    [
        new DnsResponseException(DnsResponseCode.ConnectionTimeout, "timed out"),
        new DnsResponseException(DnsResponseCode.ServerFailure, "SERVFAIL"),
        new DnsResponseException(DnsResponseCode.Refused, "REFUSED"),
        new TaskCanceledException("an HTTP resolver's own timeout"),
        new InvalidOperationException("no resolver"),
    ];

    public static TheoryData<Exception> LookupFailures => new(Failures());

    /// <summary>Each failure, with the control name answering with a record and with none.</summary>
    public static TheoryData<Exception, bool> LookupFailuresOfOneName
    {
        get
        {
            var data = new TheoryData<Exception, bool>();
            foreach (var failure in Failures())
            {
                data.Add(failure, true);
                data.Add(failure, false);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(LookupFailures))]
    public async Task Failed_WhenNoLookupIsAnswered_NothingChanges_HoweverLongItGoesOn(Exception failure)
    {
        await SeedAsync();
        _dns.Failure = failure;

        DomainRecheckResult result = await CheckAsync();
        for (var i = 0; i < 40; i++) result = await CheckAsync(OverADay);

        var claim = await StoredAsync();
        Assert.Null(claim.FirstMissedAt);
        Assert.Null(claim.LastConfirmedAt);
        Assert.Equal(0, claim.MissedChecks);
        Assert.Null(claim.LapsedAt);
        Assert.Equal(1, result.Failed);
        Assert.Empty(_audit.Entries);
        Assert.Contains(_log.Warnings, w => w.Contains(Domain));
    }

    [Fact]
    public async Task Failed_AFailureBetweenMissesNeitherCountsNorClearsThem()
    {
        await SeedAsync();
        await CheckAsync();
        await CheckAsync(OverADay);

        _dns.Failure = new TimeoutException();
        for (var i = 0; i < 5; i++) await CheckAsync(OverADay);

        var during = await StoredAsync();
        Assert.Equal(2, during.MissedChecks);
        Assert.Equal(Start, during.FirstMissedAt);
        Assert.Null(during.LapsedAt);

        _dns.Failure = null;
        await CheckAsync(OverADay);
        Assert.NotNull((await StoredAsync()).LapsedAt);
    }

    [Fact]
    public async Task Failed_OneClaimThatCannotBeWrittenDoesNotStopTheOthers()
    {
        await SeedAsync("org-a", Claim("a.example"));
        await SeedAsync("org-b", Claim("b.example"));
        // The store throws on the write of the first organisation, and of that one alone.
        var store = new WriteThatThrows(_orgs, "org-a");

        var result = await Operations(orgs: store).RevalidateDomainsAsync(_options, null, default);

        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.Missed);
        Assert.Equal(1, (await StoredAsync("org-b")).MissedChecks);
        // A write that fails is not a lookup that failed, so the control name is not asked.
        Assert.Equal(["_authagonal-org.a.example", "_authagonal-org.b.example"], _dns.Queried);
    }

    [Fact]
    public async Task Failed_EveryDomainThatDidNotCompleteIsNamed_WithItsOrganizationAndAge_InEveryRun()
    {
        var confirmed = Claim("b.example");
        confirmed.LastConfirmedAt = Start.AddDays(-10);
        await SeedAsync("org-a", Claim("a.example"));
        await SeedAsync("org-b", confirmed);
        await SeedAsync("org-c", Claim("c.example", verifiedAt: Start.AddDays(-30)));
        var failure = new TimeoutException();
        _dns.Failure = failure;

        await CheckAsync();

        Assert.Collection(
            _log.Warnings,
            w => AssertNames(w, "a.example", "org-a", 400),
            w => AssertNames(w, "b.example", "org-b", 10),
            w => AssertNames(w, "c.example", "org-c", 30));
        Assert.All(_log.WarningExceptions, e => Assert.Same(failure, e));

        _log.Warnings.Clear();
        await CheckAsync(TimeSpan.FromDays(1));

        Assert.Collection(
            _log.Warnings,
            w => AssertNames(w, "a.example", "org-a", 401),
            w => AssertNames(w, "b.example", "org-b", 11),
            w => AssertNames(w, "c.example", "org-c", 31));

        static void AssertNames(string warning, string domain, string orgId, int days)
        {
            Assert.Contains($"domain {domain} of organization {orgId} did not complete", warning);
            Assert.EndsWith($", {days} days ago.", warning);
        }
    }

    // ---- one name failing ---------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(LookupFailuresOfOneName))]
    public async Task OneNameFailing_IsAMiss_AndTheDomainLapsesAfterTheGracePeriod(
        Exception failure, bool controlHasARecord)
    {
        await SeedAsync();
        if (controlHasARecord) _dns.Publish(ControlName, "v=spf1 -all");
        _dns.Fail(RecordName, failure);

        var first = await CheckAsync();

        Assert.Equal((1, 1, 0), (first.Lookups, first.Missed, first.Failed));
        Assert.Single(_log.Warnings, w => w.Contains(RecordName) && w.Contains(CouldNotBeLookedUp));
        // Recorded, so not looked up again for a day.
        await CheckAsync(TimeSpan.FromHours(1));
        Assert.Equal([RecordName, ControlName], _dns.Queried);

        for (var i = 0; i < 6; i++) await CheckAsync(OverADay);
        Assert.Null((await StoredAsync()).LapsedAt);
        var last = await CheckAsync(OverADay);

        var claim = await StoredAsync();
        Assert.Equal(Start, claim.FirstMissedAt);
        Assert.Equal(_clock.GetUtcNow(), claim.LastMissedAt);
        Assert.Equal(8, claim.MissedChecks);
        Assert.Equal(_clock.GetUtcNow(), claim.LapsedAt);
        Assert.Equal((1, 1, 0), (last.Missed, last.Lapsed, last.Failed));
        Assert.Equal(
            ["organization.domain_missed", "organization.domain_lapsed"],
            _audit.Entries.Select(e => e.Action));
        // One for every check counted, not only the first.
        Assert.Equal(8, _log.Warnings.Count(w => w.Contains("organization org-a") && w.Contains(CountedAsAMiss)));
        var lapsed = Assert.Single(_log.Warnings, w => w.Contains("has lapsed"));
        Assert.Contains(CouldNotBeLookedUp, lapsed);
        Assert.DoesNotContain("was not found", lapsed);
    }

    [Fact]
    public async Task OneNameFailing_AndAnsweredMisses_AreOneRunOfMisses()
    {
        var failure = new DnsResponseException(DnsResponseCode.ServerFailure, "SERVFAIL");
        await SeedAsync();
        _dns.Fail(RecordName, failure);
        await CheckAsync();
        Unpublish();
        await CheckAsync(OverADay);
        _dns.Fail(RecordName, failure);
        await CheckAsync(TimeSpan.FromDays(5));
        Assert.Null((await StoredAsync()).LapsedAt);

        Unpublish();
        await CheckAsync(OverADay);

        var claim = await StoredAsync();
        Assert.Equal(Start, claim.FirstMissedAt);
        Assert.Equal(4, claim.MissedChecks);
        Assert.NotNull(claim.LapsedAt);
        Assert.Equal(
            ["organization.domain_missed", "organization.domain_lapsed"],
            _audit.Entries.Select(e => e.Action));
        Assert.Contains("was not found", Assert.Single(_log.Warnings, w => w.Contains("has lapsed")));
    }

    [Fact]
    public async Task OneNameFailing_TheRecordFoundAfterwardsClearsTheMisses()
    {
        await SeedAsync();
        _dns.Fail(RecordName, new TimeoutException());
        await LapseAsync();

        Publish();
        var result = await CheckAsync(OverADay);

        var claim = await StoredAsync();
        Assert.Null(claim.FirstMissedAt);
        Assert.Null(claim.LastMissedAt);
        Assert.Equal(0, claim.MissedChecks);
        Assert.Null(claim.LapsedAt);
        Assert.Equal(1, result.Recovered);
    }

    [Fact]
    public async Task TheControlName_IsAskedAfterEachFailure_UntilItFailsInThatRun()
    {
        await SeedAsync("org-a", Claim("a.example"));
        await SeedAsync("org-b", Claim("b.example"));
        await SeedAsync("org-c", Claim("c.example"));
        var queried = new List<string>();
        var controlAnswers = 1; // the control name is answered this many times, then not at all
        var dns = new Lookup(name =>
        {
            queried.Add(name);
            if (name == ControlName && controlAnswers-- > 0) return Task.FromResult<IReadOnlyList<string>>([]);
            throw new TimeoutException();
        });

        var result = await Operations(dns).RevalidateDomainsAsync(_options, null, default);

        Assert.Equal(
            [
                "_authagonal-org.a.example", ControlName,
                "_authagonal-org.b.example", ControlName,
                "_authagonal-org.c.example",
            ],
            queried);
        Assert.Equal((1, 2), (result.Missed, result.Failed));
        Assert.Equal(0, (await StoredAsync("org-b")).MissedChecks);
        Assert.Equal(0, (await StoredAsync("org-c")).MissedChecks);

        // The next run asks again. The first organisation's miss was recorded, so it is not due.
        queried.Clear();
        await Operations(dns).RevalidateDomainsAsync(_options, null, default);
        Assert.Equal(["_authagonal-org.b.example", ControlName, "_authagonal-org.c.example"], queried);
    }

    [Fact]
    public async Task ARunWithoutAFailure_DoesNotAskTheControlName()
    {
        await SeedAsync("org-a", Claim());
        await SeedAsync("org-b", Claim("gone.example"));
        Publish();

        var result = await CheckAsync();

        Assert.Equal(1, result.Missed);
        Assert.Equal([RecordName, "_authagonal-org.gone.example"], _dns.Queried);
    }

    [Fact]
    public async Task TheControlName_IsAnOption()
    {
        _options.ControlName = "control.test";
        await SeedAsync();
        _dns.Fail(RecordName, new TimeoutException());

        var result = await CheckAsync();

        Assert.Equal(1, result.Missed);
        Assert.Equal([RecordName, "control.test"], _dns.Queried);
    }

    [Theory]
    [InlineData(RecordName)]
    [InlineData(ControlName)]
    public async Task CancellingTheRunDuringALookup_CountsNothing(string cancelledAt)
    {
        await SeedAsync();
        using var cancelled = new CancellationTokenSource();
        var dns = new Lookup(name =>
        {
            if (name != cancelledAt) throw new TimeoutException();
            cancelled.Cancel();
            throw new OperationCanceledException(cancelled.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Operations(dns).RevalidateDomainsAsync(_options, null, cancelled.Token));

        Assert.Equal(0, (await StoredAsync()).MissedChecks);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task OneNameAnsweredWithAServerFailure_LapsesThroughTheDnsResolver()
    {
        await using var server = new DnsTxtResolverOutcomeTests.FakeNameServer(0, [], [])
        {
            ServerFailureFor = RecordName,
        };
        var dns = DnsTxtResolverOutcomeTests.Resolver(server);
        await SeedAsync();

        for (var i = 0; i < 9; i++)
        {
            await Operations(dns).RevalidateDomainsAsync(_options, null, default);
            _clock.Advance(OverADay);
        }

        var claim = await StoredAsync();
        Assert.Equal(Start, claim.FirstMissedAt);
        Assert.Equal(9, claim.MissedChecks);
        Assert.NotNull(claim.LapsedAt);
    }

    // ---- recovery -----------------------------------------------------------------------------------

    private async Task LapseAsync()
    {
        await CheckAsync();
        await CheckAsync(OverADay);
        await CheckAsync(TimeSpan.FromDays(6));
        Assert.NotNull((await StoredAsync()).LapsedAt);
    }

    [Fact]
    public async Task Recovery_TheNextCheckThatFindsTheRecordLiftsTheLapse()
    {
        await SeedAsync();
        await LapseAsync();

        Publish();
        var result = await CheckAsync(OverADay);

        var claim = await StoredAsync();
        Assert.Null(claim.LapsedAt);
        Assert.Null(claim.FirstMissedAt);
        Assert.Null(claim.LastMissedAt);
        Assert.Equal(0, claim.MissedChecks);
        // Dated on the claim as `verify` dates one: the organization's stamp is from before this check.
        Assert.Equal(_clock.GetUtcNow(), claim.LastConfirmedAt);
        Assert.Equal(1, result.Recovered);
        Assert.Equal("organization.domain_recovered", _audit.Entries[^1].Action);
    }

    [Fact]
    public async Task Recovery_AMissingRecordThatComesBackStartsTheGracePeriodAfresh()
    {
        await SeedAsync();
        await CheckAsync();
        await CheckAsync(OverADay);

        Publish();
        await CheckAsync(OverADay);
        Assert.Equal("organization.domain_recovered", _audit.Entries[^1].Action);

        Unpublish();
        await CheckAsync(TimeSpan.FromDays(8));
        var claim = await StoredAsync();
        Assert.Equal(1, claim.MissedChecks);
        Assert.Equal(_clock.GetUtcNow(), claim.FirstMissedAt);
        Assert.Null(claim.LapsedAt);
    }

    [Fact]
    public async Task Recovery_VerifyLiftsTheLapseAtOnce()
    {
        await SeedAsync();
        await LapseAsync();
        Publish();

        var verified = await Operations().VerifyDomainAsync("org-a", Domain, "admin", default);

        Assert.True(verified.Succeeded);
        Assert.Null(verified.Value!.LapsedAt);
        var claim = await StoredAsync();
        Assert.Null(claim.LapsedAt);
        Assert.Equal(0, claim.MissedChecks);
        Assert.Equal(LongAgo, claim.VerifiedAt);
        Assert.Equal(_clock.GetUtcNow(), claim.LastConfirmedAt);
        Assert.Equal(("admin", "organization.domain_recovered"), (_audit.Entries[^1].Actor, _audit.Entries[^1].Action));
    }

    [Fact]
    public async Task Recovery_AVerifyWhoseReplyIsLost_IsStillAudited()
    {
        await SeedAsync();
        await LapseAsync();
        Publish();
        var before = _audit.Entries.Count;

        var verified = await Operations(orgs: new FirstWriteThrough(new WriteThatAnswersFalse(_orgs), _orgs))
            .VerifyDomainAsync("org-a", Domain, "admin", default);

        Assert.True(verified.Succeeded);
        Assert.Equal("organization.domain_recovered", Assert.Single(_audit.Entries.Skip(before)).Action);
    }

    [Fact]
    public async Task Recovery_TwoOverlappingVerifies_WriteOneAuditRow()
    {
        await SeedAsync();
        await LapseAsync();
        Publish();
        var before = _audit.Entries.Count;
        var other = new WriteThatLoses(_orgs, meanwhile: async () =>
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True((await Operations().VerifyDomainAsync("org-a", Domain, "admin", default)).Succeeded);
        });

        var verified = await Operations(orgs: new FirstWriteThrough(other, _orgs))
            .VerifyDomainAsync("org-a", Domain, "admin", default);

        Assert.True(verified.Succeeded);
        Assert.Equal("organization.domain_recovered", Assert.Single(_audit.Entries.Skip(before)).Action);
    }

    /// <summary>The first write goes to one store and the rest to another: one lost race, then none.</summary>
    private sealed class FirstWriteThrough(IOrganizationStore first, IOrganizationStore rest) : IOrganizationStore
    {
        private int _writes;

        public Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default) =>
            (_writes++ == 0 ? first : rest).TryUpdateAsync(organizationId, change, ct);

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            rest.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            rest.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => rest.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            rest.UpsertAsync(organization, ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            rest.DeleteAsync(organizationId, ct);
    }

    [Fact]
    public async Task Recovery_VerifyOfALapsedDomainWithoutTheRecordIsRefused_AndTheLapseStays()
    {
        await SeedAsync();
        await LapseAsync();
        var lapsedAt = (await StoredAsync()).LapsedAt;

        var refused = await Operations().VerifyDomainAsync("org-a", Domain, "admin", default);

        Assert.False(refused.Succeeded);
        Assert.Equal("verification_failed", refused.Error);
        Assert.Equal(lapsedAt, (await StoredAsync()).LapsedAt);
    }

    // ---- the audit log ------------------------------------------------------------------------------

    [Theory]
    [InlineData("organization.domain_missed")]
    [InlineData("organization.domain_lapsed")]
    [InlineData("organization.domain_recovered")]
    public async Task AnAuditRowThatCannotBeWrittenIsLogged_AndTheCheckStands(string action)
    {
        var audit = new AuditThatFails(action);
        Task<DomainRecheckResult> Check(TimeSpan after)
        {
            _clock.Advance(after);
            return Operations(audit: audit).RevalidateDomainsAsync(_options, null, default);
        }

        await SeedAsync();
        var result = await Check(TimeSpan.Zero);
        if (action == "organization.domain_lapsed")
        {
            await Check(OverADay);
            result = await Check(TimeSpan.FromDays(6));
        }
        else if (action == "organization.domain_recovered")
        {
            Publish();
            result = await Check(OverADay);
        }

        var claim = await StoredAsync();
        switch (action)
        {
            case "organization.domain_missed":
                Assert.Equal((1, 0, 0), (result.Missed, result.Lapsed, result.Recovered));
                Assert.Equal(Start, claim.FirstMissedAt);
                break;
            case "organization.domain_lapsed":
                Assert.Equal((1, 1, 0), (result.Missed, result.Lapsed, result.Recovered));
                Assert.Equal(_clock.GetUtcNow(), claim.LapsedAt);
                break;
            default:
                Assert.Equal((0, 0, 1), (result.Missed, result.Lapsed, result.Recovered));
                Assert.Null(claim.FirstMissedAt);
                Assert.Equal(_clock.GetUtcNow(), claim.LastConfirmedAt);
                break;
        }

        Assert.Equal(0, result.Failed);
        var error = Assert.Single(_log.Errors);
        Assert.Contains($"{action} of organization org-a for domain {Domain} was not written", error.Message);
        Assert.Equal("audit store down", error.Exception?.Message);
        Assert.DoesNotContain(_log.Warnings, w => w.Contains("did not complete"));
    }

    [Fact]
    public async Task TheRechecksAuditRows_NameTheirOrganisation()
    {
        await SeedAsync();
        await LapseAsync();
        Publish();
        await CheckAsync(OverADay);

        Assert.NotEmpty(_audit.EntryRows);
        Assert.All(_audit.EntryRows, row => Assert.Equal("org-a", row.OrganizationId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADomainRecordedAsVerifiedWithoutADnsProof_KeepsNoToken_AndIsNeverLookedUp(bool claimedFirst)
    {
        await _orgs.UpsertAsync(new Organization { Id = "org-a", Slug = "org-a", DisplayName = "org-a" });
        if (claimedFirst)
            Assert.True((await Operations().AddDomainAsync("org-a", Domain, "admin", default)).Succeeded);

        var added = await Operations().AddDomainAsync("org-a", Domain, "admin", default, verified: true);
        for (var i = 0; i < 20; i++) await CheckAsync(OverADay);

        Assert.True(added.Succeeded, added.Error);
        Assert.Empty(_dns.Queried);
        var claim = await StoredAsync();
        Assert.Equal("", claim.VerificationToken);
        Assert.NotNull(claim.VerifiedAt);
        Assert.Null(claim.LapsedAt);
        // No record was ever found for it, so the admin API shows no date of one.
        var shown = (await Operations().GetAsync("org-a", default)).Value!;
        Assert.Null(Assert.Single(shown.Domains).LastConfirmedAt);
    }

    // ---- the claim ----------------------------------------------------------------------------------

    [Fact]
    public async Task ALapsedDomainIsStillHeld_SoNoOtherOrganizationCanClaimIt()
    {
        await SeedAsync();
        await LapseAsync();
        await SeedAsync("org-b", Claim("other.example"));

        var taken = await Operations().AddDomainAsync("org-b", Domain, "admin", default);

        Assert.Equal("domain_taken", taken.Error);
        var claim = await StoredAsync();
        Assert.Equal(LongAgo, claim.VerifiedAt);
        Assert.Equal("tok", claim.VerificationToken);
    }

    // ---- what is not looked up ----------------------------------------------------------------------

    [Fact]
    public async Task AnUnverifiedClaim_AndOneWithNoTokenToLookFor_AreLeftAlone()
    {
        var unverified = Claim("pending.example");
        unverified.VerifiedAt = null;
        await SeedAsync("org-a", unverified, Claim("imported.example", token: ""));

        for (var i = 0; i < 20; i++) await CheckAsync(OverADay);

        Assert.Empty(_dns.Queried);
        Assert.All((await _orgs.GetAsync("org-a"))!.Domains, d => Assert.Null(d.LapsedAt));
    }

    [Fact]
    public async Task SwitchedOff_ALapseAlreadyMadeStays()
    {
        await SeedAsync();
        await LapseAsync();
        var lapsedAt = (await StoredAsync()).LapsedAt;
        _options.Enabled = false;
        Publish();
        var asked = _dns.Queried.Count;

        using var service = Service(new Leadership(true));
        await service.StartAsync(default);
        _clock.Advance(TimeSpan.FromDays(30));
        await service.ExecuteTask!;

        Assert.Equal(asked, _dns.Queried.Count);
        Assert.Equal(lapsedAt, (await StoredAsync()).LapsedAt);
    }

    [Fact]
    public async Task SwitchedOff_NothingIsLookedUp()
    {
        _options.Enabled = false;
        await SeedAsync();

        var result = await CheckAsync();
        await CheckAsync(TimeSpan.FromDays(60));

        Assert.Equal(0, result.Lookups);
        Assert.Empty(_dns.Queried);
        Assert.Null((await StoredAsync()).FirstMissedAt);
    }

    // ---- writes -------------------------------------------------------------------------------------

    private static Organization Copy(Organization org) => new()
    {
        Id = org.Id,
        Slug = org.Slug,
        DisplayName = org.DisplayName,
        AllowAutoMembership = org.AllowAutoMembership,
        Domains = [.. org.Domains],
    };

    [Fact]
    public async Task AnEditMadeWhileTheRecordWasBeingLookedUpIsKept()
    {
        await SeedAsync();
        var dns = new Lookup(async _ =>
        {
            var edited = Copy((await _orgs.GetAsync("org-a"))!);
            edited.DisplayName = "Renamed meanwhile";
            await _orgs.UpsertAsync(edited);
            return [];
        });

        await Operations(dns).RevalidateDomainsAsync(_options, null, default);

        var org = (await _orgs.GetAsync("org-a"))!;
        Assert.Equal("Renamed meanwhile", org.DisplayName);
        Assert.Equal(1, org.Domains.Single().MissedChecks);
    }

    [Fact]
    public async Task AClaimRemovedWhileItWasBeingLookedUpIsNotPutBack()
    {
        await SeedAsync();
        var dns = new Lookup(async _ =>
        {
            var edited = Copy((await _orgs.GetAsync("org-a"))!);
            edited.Domains = [];
            await _orgs.UpsertAsync(edited);
            return [];
        });

        var result = await Operations(dns).RevalidateDomainsAsync(_options, null, default);

        Assert.Empty((await _orgs.GetAsync("org-a"))!.Domains);
        Assert.Empty(_audit.Entries);
        Assert.Equal(0, result.Failed);
        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public async Task AClaimMadeAgainWhileItWasBeingLookedUpIsNotJudgedByTheOldToken()
    {
        await SeedAsync();
        var dns = new Lookup(async _ =>
        {
            var edited = Copy((await _orgs.GetAsync("org-a"))!);
            edited.Domains = [Claim(token: "new-token")];
            await _orgs.UpsertAsync(edited);
            return [];
        });

        await Operations(dns).RevalidateDomainsAsync(_options, null, default);

        Assert.Equal(0, (await StoredAsync()).MissedChecks);
    }

    [Fact]
    public async Task AnOrganizationDeletedWhileItWasBeingLookedUpStaysDeleted()
    {
        await SeedAsync();
        var dns = new Lookup(async _ =>
        {
            await _orgs.DeleteAsync("org-a");
            return [];
        });

        var result = await Operations(dns).RevalidateDomainsAsync(_options, null, default);

        Assert.Null(await _orgs.GetAsync("org-a"));
        Assert.Equal(0, result.Failed);
        Assert.Empty(_log.Warnings);
    }

    [Theory]
    [InlineData("first miss")]
    [InlineData("lapse")]
    [InlineData("recovery")]
    [InlineData("failed lookup counted as a miss")]
    public async Task AWriteTheStoreDoesNotTakeIsNamedAndCountedAsNotCompleted_AndTheDomainIsStillDue(string check)
    {
        await SeedAsync();
        if (check is "lapse" or "recovery")
        {
            await CheckAsync();
            await CheckAsync(OverADay);
            _clock.Advance(TimeSpan.FromDays(6));
        }

        if (check is "recovery") Publish();
        if (check is "failed lookup counted as a miss") _dns.Fail(RecordName, new TimeoutException());
        var before = Fields(await StoredAsync());
        _audit.Entries.Clear();
        _log.Warnings.Clear();
        var store = new WriteThatLoses(_orgs);

        var result = await Operations(orgs: store).RevalidateDomainsAsync(_options, null, default);

        Assert.True(store.ChangeAsked);
        Assert.Equal(new DomainRecheckResult(1, 0, 0, 0, 1, null), result);
        Assert.Equal(before, Fields(await StoredAsync()));
        Assert.Empty(_audit.Entries);
        Assert.Contains($"domain {Domain} of organization org-a was not recorded", Assert.Single(_log.Warnings));

        var next = await CheckAsync();
        Assert.Equal(1, next.Lookups);
        Assert.NotEqual(before, Fields(await StoredAsync()));
    }

    [Theory]
    [InlineData("first miss", "organization.domain_missed", 1, 0, 0)]
    [InlineData("lapse", "organization.domain_lapsed", 1, 1, 0)]
    [InlineData("recovery", "organization.domain_recovered", 0, 0, 1)]
    [InlineData("failed lookup counted as a miss", "organization.domain_missed", 1, 0, 0)]
    public async Task ACheckTheStoreWroteButAnsweredFalseForIsCountedLoggedAndAudited(
        string check, string action, int missed, int lapsed, int recovered)
    {
        await SeedAsync();
        if (check is "lapse" or "recovery")
        {
            await CheckAsync();
            await CheckAsync(OverADay);
            _clock.Advance(TimeSpan.FromDays(6));
        }

        if (check is "recovery") Publish();
        if (check is "failed lookup counted as a miss") _dns.Fail(RecordName, new TimeoutException());
        var before = Fields(await StoredAsync());
        _audit.Entries.Clear();
        _log.Warnings.Clear();

        var result = await Operations(orgs: new WriteThatAnswersFalse(_orgs))
            .RevalidateDomainsAsync(_options, null, default);

        Assert.Equal(new DomainRecheckResult(1, missed, lapsed, recovered, 0, null), result);
        Assert.NotEqual(before, Fields(await StoredAsync()));
        Assert.Equal(action, Assert.Single(_audit.Entries).Action);
        Assert.DoesNotContain(_log.Warnings, warning => warning.Contains("was not recorded"));
        if (check is "first miss") Assert.Contains("was not found", Assert.Single(_log.Warnings));
        if (check is "lapse") Assert.Contains("has lapsed", Assert.Single(_log.Warnings));
        if (check is "failed lookup counted as a miss")
            Assert.Contains(_log.Warnings, warning => warning.Contains(CountedAsAMiss));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANullElementInTheStoredDomainsIsSkipped_AndTheOtherDomainsAreStillChecked(bool storeAnswersFalse)
    {
        await SeedAsync("org-a", null!, Claim());
        await SeedAsync("org-b", Claim("other.com"));
        IOrganizationStore store = storeAnswersFalse ? new WriteThatAnswersFalse(_orgs) : _orgs;

        var result = await Operations(orgs: store).RevalidateDomainsAsync(_options, null, default);

        Assert.Equal(new DomainRecheckResult(2, 2, 0, 0, 0, null), result);
        Assert.Equal(Start, (await _orgs.GetAsync("org-a"))!.Domains[1].FirstMissedAt);
        Assert.Equal(Start, (await StoredAsync("org-b")).FirstMissedAt);
    }

    private static (DateTimeOffset?, DateTimeOffset?, DateTimeOffset?, int, DateTimeOffset?) Fields(OrganizationDomain claim) =>
        (claim.LastConfirmedAt, claim.FirstMissedAt, claim.LastMissedAt, claim.MissedChecks, claim.LapsedAt);

    [Theory]
    [InlineData("organization deleted")]
    [InlineData("claim removed")]
    [InlineData("claim made again")]
    public async Task AWriteLostWhenThereIsNothingLeftToRecordIsNoFailure(string meanwhile)
    {
        await SeedAsync();
        var store = new WriteThatLoses(_orgs, async () =>
        {
            if (meanwhile == "organization deleted")
            {
                await _orgs.DeleteAsync("org-a");
                return;
            }

            var edited = Copy((await _orgs.GetAsync("org-a"))!);
            edited.Domains = meanwhile == "claim removed" ? [] : [Claim(token: "new-token")];
            await _orgs.UpsertAsync(edited);
        });

        var result = await Operations(orgs: store).RevalidateDomainsAsync(_options, null, default);

        Assert.True(store.ChangeAsked);
        Assert.Equal(new DomainRecheckResult(1, 0, 0, 0, 0, null), result);
        Assert.Empty(_log.Warnings);
        Assert.Empty(_audit.Entries);
    }

    [Theory]
    [InlineData("organization.domain_missed")]
    [InlineData("organization.domain_lapsed")]
    public async Task ACheckWrittenByAStoreThatThenThrowsIsStillCountedAndAudited(string action)
    {
        var lapses = action == "organization.domain_lapsed";
        await SeedAsync();
        if (lapses)
        {
            await CheckAsync();
            await CheckAsync(OverADay);
            _clock.Advance(TimeSpan.FromDays(6));
        }

        _audit.Entries.Clear();
        _log.Warnings.Clear();
        var store = new WriteThatThrowsLate(_orgs, writes: true);

        var result = await Operations(orgs: store).RevalidateDomainsAsync(_options, null, default);

        Assert.Equal((1, lapses ? 1 : 0, 0), (result.Missed, result.Lapsed, result.Failed));
        Assert.Equal(action, Assert.Single(_audit.Entries).Action);
        Assert.Equal("change log down", Assert.Single(_log.Errors).Exception?.Message);
        Assert.DoesNotContain(_log.Warnings, w => w.Contains("did not complete"));
    }

    [Fact]
    public async Task AStoreThatThrowsWithoutHavingWrittenHasRecordedNothing()
    {
        await SeedAsync();
        var store = new WriteThatThrowsLate(_orgs, writes: false);

        var result = await Operations(orgs: store).RevalidateDomainsAsync(_options, null, default);

        Assert.Equal((0, 1), (result.Missed, result.Failed));
        Assert.Equal(0, (await StoredAsync()).MissedChecks);
        Assert.Empty(_audit.Entries);
        Assert.Contains("did not complete", Assert.Single(_log.Warnings));
    }

    // ---- bounded runs -------------------------------------------------------------------------------

    [Fact]
    public async Task ARunStopsAtItsLookupLimit_AndTheNextCarriesOnFromThere()
    {
        for (var i = 0; i < 120; i++) await SeedAsync($"org-{i:D3}", Claim($"d{i:D3}.example"));
        _options.MaxLookupsPerRun = 50;

        var first = await Operations().RevalidateDomainsAsync(_options, null, default);
        Assert.Equal(50, first.Lookups);
        Assert.NotNull(first.NextCursor);

        var second = await Operations().RevalidateDomainsAsync(_options, first.NextCursor, default);
        var third = await Operations().RevalidateDomainsAsync(_options, second.NextCursor, default);

        Assert.Equal(20, third.Lookups);
        Assert.Null(third.NextCursor);
        Assert.Equal(120, _dns.Queried.Distinct().Count());
    }

    [Fact]
    public async Task ARunGoesOnPastAPageThatEndsOnAnIdOver1024Bytes()
    {
        // Fifty organisations to a page: 49 with nothing to check, then the long id, which ends the first page.
        for (var i = 0; i < 49; i++)
            await _orgs.UpsertAsync(new Organization { Id = $"org-{i:D2}", Slug = $"s-{i:D2}", DisplayName = "Acme" });
        await _orgs.UpsertAsync(new Organization
        {
            Id = "org-49" + new string('a', 1025), Slug = "s-long", DisplayName = "Acme",
        });
        await SeedAsync("org-99");
        Publish();

        var result = await CheckAsync();

        Assert.Equal(1, result.Lookups);
        Assert.Null(result.NextCursor);
        Assert.Equal([RecordName], _dns.Queried);
        Assert.Equal(Start, (await _orgs.GetAsync("org-99"))!.DomainsCheckedAt);
    }

    // ---- the hosted service -------------------------------------------------------------------------

    private sealed class Leadership(bool isLeader) : ILeaderElection
    {
        public bool IsLeader { get; set; } = isLeader;
        public string NodeId => "node";
        public string? LeaderId => IsLeader ? NodeId : null;
    }

    private OrganizationDomainRecheckService Service(
        ILeaderElection election, FakeTxtResolver? dns = null, IOrganizationStore? orgs = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Operations(dns, orgs: orgs));
        return new OrganizationDomainRecheckService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), election,
            Options.Create(_options), NullLogger<OrganizationDomainRecheckService>.Instance, _clock);
    }

    [Fact]
    public async Task HostedService_OnlyTheLeaderLooksDomainsUp()
    {
        await SeedAsync();
        var leaderDns = new FakeTxtResolver();
        var followerDns = new FakeTxtResolver();
        var follower = new Leadership(false);

        await Service(follower, followerDns).RunOnceAsync(default);
        Assert.Empty(followerDns.Queried);
        await Service(new Leadership(true), leaderDns).RunOnceAsync(default);

        Assert.Single(leaderDns.Queried);
        Assert.Empty(followerDns.Queried);

        // Leadership that moves is picked up on the next run.
        _clock.Advance(OverADay);
        follower.IsLeader = true;
        await Service(follower, followerDns).RunOnceAsync(default);
        Assert.Single(followerDns.Queried);
    }

    [Fact]
    public async Task HostedService_AfterARunThatFailed_StartsFromTheFirstOrganizationAgain()
    {
        await SeedAsync("org-a", Claim("a.example"));
        await SeedAsync("org-b", Claim("b.example"));
        _options.MaxLookupsPerRun = 1;
        var store = new SecondPageFails(_orgs);
        var service = Service(new Leadership(true), orgs: store);

        await service.RunOnceAsync(default); // stops at its limit, after the first page
        await service.RunOnceAsync(default); // the second page cannot be read
        _clock.Advance(OverADay);
        await service.RunOnceAsync(default);

        Assert.Equal([false, true, false], store.Cursors.Select(cursor => cursor is not null));
        Assert.Equal(2, _dns.Queried.Count(name => name == "_authagonal-org.a.example"));
    }

    /// <summary>A store of one organisation to a page, which cannot read any page but the first.</summary>
    private sealed class SecondPageFails(IOrganizationStore inner) : IOrganizationStore
    {
        public List<string?> Cursors { get; } = [];

        public Task<OrganizationPage> ListPageAsync(string? cursor, int limit, CancellationToken ct = default)
        {
            Cursors.Add(cursor);
            return cursor is null
                ? inner.ListPageAsync(null, 1, ct)
                : throw new TimeoutException("the page could not be read");
        }

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            inner.UpsertAsync(organization, ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }

    [Fact]
    public async Task HostedService_RunsAfterTheStartDelay_AndThenEverySweep()
    {
        await SeedAsync();
        _options.IntervalHours = 1;
        var dns = new CountingDns();
        var clock = new TimerCountingClock(_clock);
        var services = new ServiceCollection();
        services.AddScoped(_ => Operations(dns));
        using var service = new OrganizationDomainRecheckService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new Leadership(true),
            Options.Create(_options), NullLogger<OrganizationDomainRecheckService>.Instance, clock);

        await service.StartAsync(default);
        // The service may start on another thread, so the clock only moves once its timer is there to see it.
        await UntilAsync(() => Task.FromResult(clock.Timers >= 1));
        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(0, dns.Count);

        _clock.Advance(TimeSpan.FromMinutes(2));
        // The recorded miss is the end of the first run: moving the clock before it would date it later.
        await UntilAsync(async () => (await StoredAsync()).MissedChecks == 1);

        _clock.Advance(TimeSpan.FromMinutes(120));
        await UntilAsync(() => Task.FromResult(dns.Count >= 2));

        await service.StopAsync(default);
    }

    [Fact]
    public async Task HostedService_SwitchedOff_DoesNothing()
    {
        await SeedAsync();
        _options.Enabled = false;
        using var service = Service(new Leadership(true));

        await service.StartAsync(default);
        _clock.Advance(TimeSpan.FromDays(30));
        await service.ExecuteTask!;

        Assert.Empty(_dns.Queried);
    }

    // ---- options ------------------------------------------------------------------------------------

    [Fact]
    public void Options_AreOnByDefault_Daily_WithSevenDaysGrace()
    {
        var options = new OrganizationDomainRecheckOptions();

        Assert.True(options.Enabled);
        Assert.Equal(24, options.IntervalHours);
        Assert.Equal(7, options.GraceDays);
        Assert.Equal(ControlName, options.ControlName);
    }

    [Fact]
    public async Task Options_BindFromTheOrganizationsDomainRecheckSection()
    {
        await using var factory = new AuthagonalTestFactory();
        factory.Configuration["Organizations:DomainRecheck:Enabled"] = "false";
        factory.Configuration["Organizations:DomainRecheck:GraceDays"] = "14";

        var options = factory.Services.GetRequiredService<IOptions<OrganizationDomainRecheckOptions>>().Value;

        Assert.False(options.Enabled);
        Assert.Equal(14, options.GraceDays);
        Assert.Equal(24, options.IntervalHours);
    }

    [Theory]
    [InlineData("IntervalHours", 0)]
    [InlineData("IntervalHours", 8761)]
    [InlineData("GraceDays", -1)]
    [InlineData("GraceDays", 366)]
    [InlineData("DelayMinutes", -1)]
    [InlineData("DelayMinutes", 43201)]
    [InlineData("SweepIntervalMinutes", 0)]
    [InlineData("SweepIntervalMinutes", 43201)]
    [InlineData("MaxLookupsPerRun", 0)]
    public async Task Options_AValueOutOfRangeStopsTheHostFromStarting(string option, int value)
    {
        await using var factory = new AuthagonalTestFactory();
        factory.Configuration[$"Organizations:DomainRecheck:{option}"] = value.ToString(CultureInfo.InvariantCulture);

        var failure = Assert.Throws<OptionsValidationException>(() => factory.Services);

        Assert.Contains("Organizations:DomainRecheck needs", failure.Message);
    }

    [Theory]
    [InlineData(1, 0, 0, 1, 1)]
    [InlineData(8760, 365, 43200, 43200, int.MaxValue)]
    public async Task Options_TheBoundsThemselvesAreAccepted(
        int intervalHours, int graceDays, int delayMinutes, int sweepIntervalMinutes, int maxLookupsPerRun)
    {
        await using var factory = new AuthagonalTestFactory();
        void Set(string option, int value) => factory.Configuration[$"Organizations:DomainRecheck:{option}"] =
            value.ToString(CultureInfo.InvariantCulture);
        Set("IntervalHours", intervalHours);
        Set("GraceDays", graceDays);
        Set("DelayMinutes", delayMinutes);
        Set("SweepIntervalMinutes", sweepIntervalMinutes);
        Set("MaxLookupsPerRun", maxLookupsPerRun);

        var options = factory.Services.GetRequiredService<IOptions<OrganizationDomainRecheckOptions>>().Value;

        Assert.Equal(intervalHours, options.IntervalHours);
        Assert.Equal(sweepIntervalMinutes, options.SweepIntervalMinutes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Options_ABlankControlNameStopsTheHostFromStarting(string controlName)
    {
        await using var factory = new AuthagonalTestFactory();
        factory.Configuration["Organizations:DomainRecheck:ControlName"] = controlName;

        var failure = Assert.Throws<OptionsValidationException>(() => factory.Services);

        Assert.Contains("Organizations:DomainRecheck:ControlName", failure.Message);
    }

    public static TheoryData<string> NamesThatAreNotDnsNames => new(new[]
    {
        "https://example.com",
        "example..com",
        " example.com",
        "example com",
        new string('a', 64) + ".example",
        string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 62)),
    });

    [Theory]
    [MemberData(nameof(NamesThatAreNotDnsNames))]
    public async Task Options_AControlNameThatIsNotADnsNameStopsTheHostFromStarting(string controlName)
    {
        await using var factory = new AuthagonalTestFactory();
        factory.Configuration["Organizations:DomainRecheck:ControlName"] = controlName;

        var failure = Assert.Throws<OptionsValidationException>(() => factory.Services);

        Assert.Contains("Organizations:DomainRecheck:ControlName", failure.Message);
    }

    public static TheoryData<string> DnsNames => new(new[]
    {
        "example.com.",
        "_probe.internal-zone.example",
        "xn--bcher-kva.example",
        new string('a', 63) + ".example",
        string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 61)) + ".",
    });

    [Theory]
    [MemberData(nameof(DnsNames))]
    public async Task Options_AControlNameThatIsADnsNameIsAccepted(string controlName)
    {
        await using var factory = new AuthagonalTestFactory();
        factory.Configuration["Organizations:DomainRecheck:ControlName"] = controlName;

        var options = factory.Services.GetRequiredService<IOptions<OrganizationDomainRecheckOptions>>().Value;

        Assert.Equal(controlName, options.ControlName);
    }

    // ---- doubles ------------------------------------------------------------------------------------

    private sealed class Lookup(Func<string, Task<IReadOnlyList<string>>> answer) : ITxtResolver
    {
        public Task<IReadOnlyList<string>> ResolveTxtAsync(string name, CancellationToken ct = default) => answer(name);
    }

    private sealed class AuditThatFails(string failingAction) : IAuditLogger
    {
        public Task LogAsync(string actor, string action, string entityType, string? entityId = null,
            string? detail = null, CancellationToken ct = default) =>
            action == failingAction
                ? Task.FromException(new InvalidOperationException("audit store down"))
                : Task.CompletedTask;
    }

    /// <summary>
    /// A store another writer always beats to the row: the change runs, on a copy as a durable store would hand
    /// it, and nothing is written.
    /// </summary>
    private sealed class WriteThatLoses(IOrganizationStore inner, Func<Task>? meanwhile = null) : IOrganizationStore
    {
        public bool ChangeAsked { get; private set; }

        public async Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
        {
            var org = Copy((await inner.GetAsync(organizationId, ct))!);
            org.Domains = [.. org.Domains.Select(d => new OrganizationDomain
            {
                Domain = d.Domain,
                VerificationToken = d.VerificationToken,
                CreatedAt = d.CreatedAt,
                VerifiedAt = d.VerifiedAt,
                LastConfirmedAt = d.LastConfirmedAt,
                FirstMissedAt = d.FirstMissedAt,
                LastMissedAt = d.LastMissedAt,
                MissedChecks = d.MissedChecks,
                LapsedAt = d.LapsedAt,
            })];
            ChangeAsked = change(org);
            if (meanwhile is not null) await meanwhile();
            return false;
        }

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            throw new InvalidOperationException("the re-check writes only through TryUpdateAsync");

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }

    /// <summary>A store that writes and answers false, as when the reply to a write is lost and it is retried.</summary>
    private sealed class WriteThatAnswersFalse(IOrganizationStore inner) : IOrganizationStore
    {
        public async Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
        {
            await inner.TryUpdateAsync(organizationId, change, ct);
            return false;
        }

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            inner.UpsertAsync(organization, ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }

    /// <summary>A store that throws on the write of one organisation.</summary>
    private sealed class WriteThatThrows(IOrganizationStore inner, string failing) : IOrganizationStore
    {
        public Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default) =>
            organizationId == failing
                ? throw new InvalidOperationException("the row could not be written")
                : inner.TryUpdateAsync(organizationId, change, ct);

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            inner.UpsertAsync(organization, ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }

    /// <summary>A store that runs the change and then throws, having written it or not.</summary>
    private sealed class WriteThatThrowsLate(IOrganizationStore inner, bool writes) : IOrganizationStore
    {
        public async Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
        {
            await inner.TryUpdateAsync(organizationId, org => change(org) && writes, ct);
            throw new InvalidOperationException("change log down");
        }

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            inner.UpsertAsync(organization, ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }

    private sealed class CountingDns : ITxtResolver
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Task<IReadOnlyList<string>> ResolveTxtAsync(string name, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _count);
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
    }

    /// <summary>The fake clock, counting the timers made on it.</summary>
    private sealed class TimerCountingClock(FakeTimeProvider inner) : TimeProvider
    {
        private int _timers;

        public int Timers => Volatile.Read(ref _timers);

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(await condition(), "the service did not get there in 30 seconds");
    }

    private sealed class RecordingLogger : ILogger<OrganizationOperations>
    {
        public List<string> Warnings { get; } = [];
        public List<Exception?> WarningExceptions { get; } = [];
        public List<(string Message, Exception? Exception)> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errors.Add((formatter(state, exception), exception));
            if (logLevel != LogLevel.Warning) return;
            Warnings.Add(formatter(state, exception));
            WarningExceptions.Add(exception);
        }
    }
}
