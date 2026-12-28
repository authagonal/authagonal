using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server;
using Authagonal.Server.Services.OrganizationEvents;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Authagonal.Tests;

/// <summary>
/// Organisation event capture and delivery (D-2, D-4, D-6, D-7) on a bare service collection, with the
/// dispatcher driven one pass at a time against a clock the test moves.
/// </summary>
public sealed class OrganizationEventCaptureTests
{
    private const string Org = "org_cap";

    // ---------------------------------------------------------------------------------------------
    // Rig
    // ---------------------------------------------------------------------------------------------

    private enum Fault { None, StoreThenThrow, ThrowBeforeStore, Gate }

    /// <summary>A membership store that can fail around its write, or hold it until released.</summary>
    private sealed class FaultyMembershipStore(IOrganizationMembershipStore inner) : IOrganizationMembershipStore
    {
        public IOrganizationMembershipStore Inner => inner;
        public Fault Mode { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, userId, ct);
        public Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default) =>
            inner.ListByUserAsync(userId, ct);
        public Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default) =>
            inner.ListByOrganizationAsync(organizationId, ct);

        public async Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
        {
            if (Mode == Fault.ThrowBeforeStore) throw new IOException("refused before storing");
            if (Mode == Fault.Gate)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
            await inner.UpsertAsync(membership, ct);
            if (Mode == Fault.StoreThenThrow) throw new IOException("stored, then the connection dropped");
        }

        public Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, userId, ct);
    }

    private sealed class Leader : ILeaderElection
    {
        public bool IsLeader { get; set; }
        public string NodeId => "node";
        public string? LeaderId => IsLeader ? NodeId : null;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public WritableOrganizationStore OrgsInner { get; } = new();
        public WritableOrganizationMembershipStore MembersRaw { get; } = new();
        public FaultyMembershipStore MembersInner { get; }
        public OrganizationEventLog Log { get; } = new();
        public ManualTimeProvider Clock { get; } = new();
        public ServiceProvider Sp { get; }

        public Rig(Action<OrganizationEventOptions>? configure = null, Action<IServiceCollection>? before = null)
        {
            MembersInner = new FaultyMembershipStore(MembersRaw);
            var s = new ServiceCollection().AddLogging();
            s.AddSingleton<TimeProvider>(Clock);
            s.AddSingleton<IOrganizationStore>(OrgsInner);
            s.AddSingleton<IOrganizationMembershipStore>(MembersInner);
            s.AddSingleton(Log);
            before?.Invoke(s);
            s.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>(o =>
            {
                o.RetryInitialDelay = TimeSpan.FromSeconds(1);
                o.RetryMaxDelay = TimeSpan.FromSeconds(4);
                configure?.Invoke(o);
            });
            Sp = s.BuildServiceProvider();
        }

        public IOrganizationStore Orgs => Sp.GetRequiredService<IOrganizationStore>();
        public IOrganizationMembershipStore Members => Sp.GetRequiredService<IOrganizationMembershipStore>();
        public IOrganizationEventStore Store => Sp.GetRequiredService<IOrganizationEventStore>();
        public OrganizationEventOptions Options => Sp.GetRequiredService<OrganizationEventOptions>();
        public OrganizationEventDispatcher Dispatcher =>
            Sp.GetServices<IHostedService>().OfType<OrganizationEventDispatcher>().Single();

        /// <summary>One dispatcher pass.</summary>
        public Task PumpAsync() => Dispatcher.RunOnceAsync(CancellationToken.None);

        public IReadOnlyList<string> Types => Log.Delivered.Select(e => e.Type).ToList();

        public ValueTask DisposeAsync() => Sp.DisposeAsync();
    }

    private static OrganizationMembership Mem(string user, string status, params string[] roles) => new()
    {
        OrganizationId = Org, UserId = user, Status = status, Roles = [.. roles],
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static OrganizationDomain Dom(string name, DateTimeOffset? verified = null, string token = "tok") => new()
    {
        Domain = name, VerificationToken = token, CreatedAt = DateTimeOffset.UtcNow, VerifiedAt = verified,
    };

    private static Organization OrgRow(string name = "Acme", params OrganizationDomain[] domains) => new()
    {
        Id = Org, Slug = "cap", DisplayName = name, CreatedAt = DateTimeOffset.UtcNow, Domains = [.. domains],
    };

    private static (string? Status, string[] Roles) Parse(string spec)
    {
        if (spec is "" or "-") return (null, []);
        var parts = spec.Split(':');
        return (parts[0], parts.Length > 1 ? parts[1].Split(',') : []);
    }

    // ---------------------------------------------------------------------------------------------
    // D-4, membership: each row, written through the decorated store
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", "invited:Member", OrganizationEventTypes.MemberInvited)]
    [InlineData("active:Member", "invited:Member", OrganizationEventTypes.MemberInvited)]
    [InlineData("suspended:Member", "invited:Member", OrganizationEventTypes.MemberInvited)]
    [InlineData("", "active:Member", OrganizationEventTypes.MemberJoined)]
    [InlineData("invited:Member", "active:Member", OrganizationEventTypes.MemberJoined)]
    [InlineData("suspended:Member", "active:Member", OrganizationEventTypes.MemberJoined)]
    [InlineData("", "suspended:Member", OrganizationEventTypes.MemberSuspended)]
    [InlineData("invited:Member", "suspended:Member", OrganizationEventTypes.MemberSuspended)]
    [InlineData("active:Member", "suspended:Member", OrganizationEventTypes.MemberSuspended)]
    [InlineData("active:Member", "-", OrganizationEventTypes.MemberRemoved)]
    [InlineData("invited:Member", "-", OrganizationEventTypes.MemberRemoved)]
    [InlineData("active:Member", "active:Member,Administrator", OrganizationEventTypes.MemberRolesChanged)]
    [InlineData("suspended:Member", "suspended:Administrator", OrganizationEventTypes.MemberRolesChanged)]
    [InlineData("active:Member,Administrator", "active:Administrator,Member", "")]
    [InlineData("active:Member", "active:Member,Member", "")]
    [InlineData("active:Member", "suspended:Administrator", OrganizationEventTypes.MemberSuspended)]
    [InlineData("suspended:Member", "active:AccountOwner", OrganizationEventTypes.MemberJoined)]
    [InlineData("active:Member", "active:Member", "")]
    [InlineData("", "-", "")]
    public async Task MembershipWrite_FiresTheD4Event(string before, string after, string expected)
    {
        await using var rig = new Rig();
        var (bs, br) = Parse(before);
        if (bs is not null) await rig.MembersRaw.UpsertAsync(Mem("u1", bs, br));

        if (after == "-") await rig.Members.DeleteAsync(Org, "u1");
        else
        {
            var (s, r) = Parse(after);
            var row = Mem("u1", s!, r);
            row.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1); // a timestamp alone is never a change
            await rig.Members.UpsertAsync(row);
        }
        await rig.PumpAsync();

        Assert.Equal(expected == "" ? Array.Empty<string>() : new[] { expected }, rig.Types);
        if (expected == "") return;

        var evt = rig.Log.Delivered.Single();
        Assert.Equal(Org, evt.OrganizationId);
        Assert.Equal("u1", evt.Membership!.UserId);
        Assert.Null(evt.Organization);
        Assert.Null(evt.Domain);
        Assert.Equal(1, evt.Version);
        // removed carries the membership as it was; every other type the membership as it is now
        var carried = Parse(after == "-" ? before : after);
        Assert.Equal(carried.Status, evt.Membership.Status);
        Assert.Equal(carried.Roles.Order(), evt.Membership.Roles.Order());
    }

    // ---------------------------------------------------------------------------------------------
    // D-4, organisation and domains
    // ---------------------------------------------------------------------------------------------

    public static TheoryData<string, Func<Organization?>, Func<Organization?>, string[]> OrganizationRows()
    {
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var verified = t0.AddDays(1);
        return new()
        {
            { "absent -> present", () => null, () => OrgRow(), [OrganizationEventTypes.Created] },
            { "present -> absent", () => OrgRow(), () => null, [OrganizationEventTypes.Deleted] },
            { "renamed", () => OrgRow(), () => OrgRow("Renamed"), [OrganizationEventTypes.Updated] },
            { "disabled", () => OrgRow(), () => { var o = OrgRow(); o.Enabled = false; return o; }, [OrganizationEventTypes.Updated] },
            { "metadata changed", () => OrgRow(), () => { var o = OrgRow(); o.Metadata["k"] = "v"; return o; }, [OrganizationEventTypes.Updated] },
            { "metadata reordered", () => { var o = OrgRow(); o.Metadata["a"] = "1"; o.Metadata["b"] = "2"; return o; },
                () => { var o = OrgRow(); o.Metadata["b"] = "2"; o.Metadata["a"] = "1"; return o; }, [] },
            { "UpdatedAt only", () => OrgRow(), () => { var o = OrgRow(); o.UpdatedAt = DateTimeOffset.UtcNow.AddDays(1); return o; }, [] },
            { "CreatedAt only", () => OrgRow(), () => { var o = OrgRow(); o.CreatedAt = t0; return o; }, [] },
            { "domain added unverified", () => OrgRow(), () => OrgRow("Acme", Dom("a.test")), [OrganizationEventTypes.Updated] },
            { "domain added verified", () => OrgRow(), () => OrgRow("Acme", Dom("a.test", verified)),
                [OrganizationEventTypes.Updated, OrganizationEventTypes.DomainVerified] },
            { "domain verified, its CreatedAt differs", () => OrgRow("Acme", Dom("a.test")),
                () => { var o = OrgRow("Acme", Dom("a.test", verified)); o.Domains[0].CreatedAt = t0; o.UpdatedAt = DateTimeOffset.UtcNow; return o; },
                [OrganizationEventTypes.DomainVerified] },
            { "two domains verified", () => OrgRow("Acme", Dom("a.test"), Dom("b.test")),
                () => OrgRow("Acme", Dom("a.test", verified), Dom("b.test", verified)),
                [OrganizationEventTypes.DomainVerified, OrganizationEventTypes.DomainVerified] },
            { "domain removed", () => OrgRow("Acme", Dom("a.test", verified)), () => OrgRow("Acme"), [OrganizationEventTypes.DomainRemoved] },
            { "domain removed and renamed", () => OrgRow("Acme", Dom("a.test")), () => OrgRow("Renamed"),
                [OrganizationEventTypes.Updated, OrganizationEventTypes.DomainRemoved] },
            { "domain token changed", () => OrgRow("Acme", Dom("a.test")), () => OrgRow("Acme", Dom("a.test", token: "other")),
                [OrganizationEventTypes.Updated] },
            { "domain un-verified", () => OrgRow("Acme", Dom("a.test", verified)), () => OrgRow("Acme", Dom("a.test")),
                [OrganizationEventTypes.Updated] },
            { "domain re-verified unchanged", () => OrgRow("Acme", Dom("a.test", verified)), () => OrgRow("Acme", Dom("a.test", verified)), [] },
            { "domain name case", () => OrgRow("Acme", Dom("A.test")), () => OrgRow("Acme", Dom("a.TEST")), [] },
        };
    }

    [Theory]
    [MemberData(nameof(OrganizationRows))]
    public async Task OrganizationWrite_FiresTheD4Events(string label, Func<Organization?> before, Func<Organization?> after, string[] expected)
    {
        await using var rig = new Rig();
        if (before() is { } b) await rig.OrgsInner.UpsertAsync(b);
        if (after() is { } a) await rig.Orgs.UpsertAsync(a);
        else await rig.Orgs.DeleteAsync(Org);
        await rig.PumpAsync();

        Assert.True(expected.SequenceEqual(rig.Types), $"{label}: expected [{string.Join(",", expected)}], got [{string.Join(",", rig.Types)}]");
        var events = rig.Log.Delivered;
        Assert.All(events, e => Assert.Equal(Org, e.OrganizationId));
        Assert.All(events, e => Assert.NotNull(e.Organization));
        Assert.All(events, e => Assert.Null(e.Membership));
        // one write, several events: each its own id and version, increasing in delivery order
        Assert.Equal(events.Count, events.Select(e => e.Id).Distinct().Count());
        Assert.True(events.Zip(events.Skip(1)).All(p => p.First.Version < p.Second.Version), label);
        foreach (var e in events.Where(e => e.Type.StartsWith("organization.domain.", StringComparison.Ordinal)))
            Assert.NotNull(e.Domain);
    }

    [Fact]
    public async Task Deleted_CarriesTheOrganisationAsItWas_DomainRemoved_TheDomainAsItWas()
    {
        await using var rig = new Rig();
        var verified = DateTimeOffset.UtcNow.AddDays(-1);
        await rig.OrgsInner.UpsertAsync(OrgRow("Before", Dom("a.test", verified), Dom("b.test")));

        await rig.Orgs.UpsertAsync(OrgRow("Before", Dom("b.test")));
        await rig.Orgs.DeleteAsync(Org);
        await rig.PumpAsync();

        Assert.Equal([OrganizationEventTypes.DomainRemoved, OrganizationEventTypes.Deleted], rig.Types);
        var removed = rig.Log.Delivered[0];
        Assert.Equal("a.test", removed.Domain!.Domain);
        Assert.Equal(verified, removed.Domain.VerifiedAt);
        var deleted = rig.Log.Delivered[1];
        Assert.Equal("Before", deleted.Organization!.DisplayName);
        Assert.Equal(["b.test"], deleted.Organization.Domains.Select(d => d.Domain));
        Assert.True(deleted.Version > removed.Version);
    }

    [Fact]
    public async Task DomainVerified_CarriesTheVerifiedDomainAndTheOrganisationAfter()
    {
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow("Acme", Dom("a.test")));
        var at = DateTimeOffset.UtcNow;

        await rig.Orgs.UpsertAsync(OrgRow("Acme", Dom("a.test", at)));
        await rig.PumpAsync();

        var e = Assert.Single(rig.Log.Delivered);
        Assert.Equal(OrganizationEventTypes.DomainVerified, e.Type);
        Assert.Equal("a.test", e.Domain!.Domain);
        Assert.Equal(at, e.Domain.VerifiedAt);
        Assert.Equal(at, e.Organization!.Domains.Single().VerifiedAt);
    }

    [Fact]
    public async Task AFieldTheDiffDoesNotName_StillCountsAsAnUpdate()
    {
        // R-1: fields added to Organization later are compared without a change to the diff. BrandingJson
        // stands in for one: nothing in the diff names it.
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow());
        var o = OrgRow();
        o.BrandingJson = "{\"primary\":\"#000\"}";

        await rig.Orgs.UpsertAsync(o);
        await rig.PumpAsync();

        Assert.Equal([OrganizationEventTypes.Updated], rig.Types);
    }

    // ---------------------------------------------------------------------------------------------
    // D-6: copies in and out
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EditingWhatWasRead_ThenWritingIt_IsSeenAsAChange()
    {
        // The writable test store keeps live instances, as OrganizationOperations' read-edit-write relies
        // on: without copies the edit would reach the stored row before the decorator read the state
        // before, and the write would look like no change.
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow());
        await rig.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Invited, "Member"));

        var org = (await rig.Orgs.GetAsync(Org))!;
        org.DisplayName = "Edited";
        Assert.Equal("Acme", (await rig.OrgsInner.GetAsync(Org))!.DisplayName);
        await rig.Orgs.UpsertAsync(org);

        var m = (await rig.Members.GetAsync(Org, "u1"))!;
        m.Status = MembershipStatus.Active;
        Assert.Equal(MembershipStatus.Invited, (await rig.MembersRaw.GetAsync(Org, "u1"))!.Status);
        await rig.Members.UpsertAsync(m);

        // and the caller's object is not the stored one either
        m.Status = MembershipStatus.Suspended;
        Assert.Equal(MembershipStatus.Active, (await rig.MembersRaw.GetAsync(Org, "u1"))!.Status);

        await rig.PumpAsync();
        Assert.Equal([OrganizationEventTypes.Updated, OrganizationEventTypes.MemberJoined], rig.Types);
    }

    [Fact]
    public async Task Reads_PassThrough_AsCopies_IncludingThePagedListings()
    {
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow());
        await rig.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));

        Assert.NotSame(await rig.OrgsInner.GetAsync(Org), await rig.Orgs.GetAsync(Org));
        Assert.Equal("Acme", (await rig.Orgs.GetBySlugAsync("cap"))!.DisplayName);
        Assert.Single(await rig.Orgs.ListAsync());
        Assert.Equal(Org, (await rig.Orgs.ListPageAsync(null, 10)).Items.Single().Id);
        Assert.Single(await rig.Members.ListByUserAsync("u1"));
        Assert.Single(await rig.Members.ListByOrganizationAsync(Org));
        var page = await rig.Members.ListByOrganizationPageAsync(Org, null, 10);
        Assert.NotSame((await rig.MembersRaw.GetAsync(Org, "u1")), page.Items.Single());

        await rig.PumpAsync();
        Assert.Empty(rig.Log.Delivered);
    }

    // ---------------------------------------------------------------------------------------------
    // D-6: the two crash windows
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task InnerWriteStoredThenThrew_TheCallerSeesTheError_AndTheEventComesAfterPendingTimeout()
    {
        await using var rig = new Rig();
        rig.MembersInner.Mode = Fault.StoreThenThrow;

        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member")));
        rig.MembersInner.Mode = Fault.None;

        await rig.PumpAsync();
        Assert.Empty(rig.Log.Delivered); // a pending entry is never delivered
        Assert.Single(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));

        rig.Clock.Advance(rig.Options.PendingTimeout - TimeSpan.FromSeconds(1));
        await rig.PumpAsync();
        Assert.Empty(rig.Log.Delivered);

        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.PumpAsync();
        var e = Assert.Single(rig.Log.Delivered);
        Assert.Equal(OrganizationEventTypes.MemberJoined, e.Type);
        Assert.Equal("u1", e.Membership!.UserId);

        // An entry stays behind for a write that lands later, and goes once none could.
        rig.Clock.Advance(OrganizationEventRecorder.LongestWrite);
        await rig.PumpAsync();
        Assert.Single(rig.Log.Delivered);
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    [Fact]
    public async Task InnerWriteThrewBeforeStoring_NothingIsEverAnnounced_AndThePendingEntryIsDropped()
    {
        await using var rig = new Rig();
        rig.MembersInner.Mode = Fault.ThrowBeforeStore;

        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member")));

        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        await rig.PumpAsync();
        rig.Clock.Advance(TimeSpan.FromHours(1));
        await rig.PumpAsync();

        Assert.Empty(rig.Log.Delivered);
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    [Fact]
    public async Task TwoWritesThatStoredNothing_AnnounceNothing()
    {
        await using var rig = new Rig();
        await rig.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));
        rig.MembersInner.Mode = Fault.ThrowBeforeStore;

        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Admin")));
        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Admin")));

        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        await rig.PumpAsync();
        rig.Clock.Advance(TimeSpan.FromHours(1));
        await rig.PumpAsync();

        Assert.Empty(rig.Log.Delivered);
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    [Fact]
    public async Task ADispatcherThatLosesLeadershipStopsBeforeTheNextEvent()
    {
        var leader = new Leader { IsLeader = true };
        await using var rig = new Rig(before: s => s.AddSingleton<ILeaderElection>(leader));
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Invited, "Member"));
        await rig.Members.UpsertAsync(Mem("u2", MembershipStatus.Invited, "Member"));
        rig.Log.OnAttempt = (_, _) => leader.IsLeader = false;

        await rig.PumpAsync();

        Assert.Single(rig.Log.Delivered);
    }

    [Fact]
    public async Task AnotherNodesWriteStillInFlight_KeepsItsPendingEntry_AndItsChangeIsAnnounced()
    {
        await using var rig = new Rig();
        // The other node's recorder: its subject locks are its own, so the dispatcher here holds none of them.
        var elsewhere = new OrganizationEventRecorder(
            rig.Store, rig.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<OrganizationEventRecorder>.Instance);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = elsewhere.WriteMembershipAsync(Org, "u1",
            c => rig.MembersRaw.GetAsync(Org, "u1", c),
            async c =>
            {
                entered.SetResult();
                await release.Task;
                await rig.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"), c);
                throw new IOException("stored, then the connection dropped");
            },
            CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(5));
        await rig.PumpAsync();
        release.SetResult();
        await Assert.ThrowsAsync<IOException>(() => write);
        await rig.PumpAsync();

        Assert.Equal(OrganizationEventTypes.MemberJoined, Assert.Single(rig.Log.Delivered).Type);
    }

    [Fact]
    public async Task AnotherNodesSlowWrite_OvertakenByASecondWrite_IsStillAnnounced_WhenItsOwnCommitFails()
    {
        await using var rig = new Rig();
        var elsewhere = new OrganizationEventRecorder(
            rig.Store, rig.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<OrganizationEventRecorder>.Instance);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = elsewhere.WriteMembershipAsync(Org, "u1",
            c => rig.MembersRaw.GetAsync(Org, "u1", c),
            async c =>
            {
                entered.SetResult();
                await release.Task;
                await rig.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"), c);
                throw new IOException("stored, then the connection dropped");
            },
            CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // A second node's write to the same membership takes a version before the dispatcher looks.
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Suspended, "Member"));

        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(5));
        await rig.PumpAsync();
        release.SetResult();
        await Assert.ThrowsAsync<IOException>(() => write);
        await rig.PumpAsync();

        Assert.Equal(MembershipStatus.Active, (await HighestAsync(rig)).Membership!.Status);

        // What is left behind announces nothing again, and goes once no write could still be under way.
        var count = (await rig.Store.ListByOrganizationAsync(Org, null, 100)).Items.Count;
        await rig.PumpAsync();
        await rig.PumpAsync();
        rig.Clock.Advance(OrganizationEventRecorder.LongestWrite);
        await rig.PumpAsync();
        Assert.Equal(count, (await rig.Store.ListByOrganizationAsync(Org, null, 100)).Items.Count);
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    [Fact]
    public async Task AFailedWriteThenASuccessfulOne_AnnouncesEachChangeOnce()
    {
        await using var rig = new Rig();
        rig.MembersInner.Mode = Fault.ThrowBeforeStore;
        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member")));
        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member")));
        rig.MembersInner.Mode = Fault.None;
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member")); // the retry
        await rig.PumpAsync();

        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        await rig.PumpAsync();
        Assert.Equal([OrganizationEventTypes.MemberJoined], rig.Types);

        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Suspended, "Member"));
        await rig.PumpAsync();
        await rig.PumpAsync();
        rig.Clock.Advance(OrganizationEventRecorder.LongestWrite);
        await rig.PumpAsync();

        Assert.Equal([OrganizationEventTypes.MemberJoined, OrganizationEventTypes.MemberSuspended], rig.Types);
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    [Theory]
    [InlineData(false, OrganizationEventTypes.MemberSuspended)]
    [InlineData(true, OrganizationEventTypes.MemberRemoved)]
    public async Task AFailedWrite_AnnouncesNoRolesChange_ThatALaterStatusEventCarried(bool remove, string left)
    {
        await using var rig = new Rig();
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "r0"));
        rig.MembersInner.Mode = Fault.ThrowBeforeStore;
        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "r1")));
        rig.MembersInner.Mode = Fault.None;
        if (remove) await rig.Members.DeleteAsync(Org, "u1");
        else await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Suspended, "r0"));
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "r1")); // joined, carrying r1
        await SettleAsync(rig);

        Assert.Equal([OrganizationEventTypes.MemberJoined, left, OrganizationEventTypes.MemberJoined], rig.Types);
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    [Fact]
    public async Task AStoredRolesChangeWhoseCommitNeverCame_IsStillAnnounced_AfterOtherEvents()
    {
        await using var rig = new Rig();
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "r0"));
        rig.MembersInner.Mode = Fault.ThrowBeforeStore;
        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "r1")));
        rig.MembersInner.Mode = Fault.None;
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Suspended, "r0"));
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "r0"));
        rig.MembersInner.Mode = Fault.StoreThenThrow;
        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "r1")));
        await SettleAsync(rig);

        Assert.Equal(
            [OrganizationEventTypes.MemberJoined, OrganizationEventTypes.MemberSuspended,
             OrganizationEventTypes.MemberJoined, OrganizationEventTypes.MemberRolesChanged],
            rig.Types);
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    [Fact]
    public async Task ADispatcherResolvedWrite_DoesNotMakeTheNextWriteAnnouncedTwice()
    {
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow());
        // A writer that died after its inner write, for the organisation subject.
        await rig.Store.RecordPendingAsync(new PendingOrganizationEvent
        {
            Id = "died", OrganizationId = Org, RecordedAt = rig.Clock.GetUtcNow(), OrganizationBefore = OrgRow("Old"),
        });
        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        await rig.PumpAsync();
        Assert.Equal([OrganizationEventTypes.Updated], rig.Types);

        await rig.Orgs.UpsertAsync(OrgRow("Renamed"));
        await rig.PumpAsync();
        await rig.PumpAsync();

        Assert.Equal([OrganizationEventTypes.Updated, OrganizationEventTypes.Updated], rig.Types);
    }

    private sealed class FailingCommitStore : IOrganizationEventStore
    {
        private readonly InMemoryOrganizationEventStore _s = new();
        public int FailOnCommit { get; set; }
        private int _n;
        public Task RecordPendingAsync(PendingOrganizationEvent e, CancellationToken ct = default) => _s.RecordPendingAsync(e, ct);
        public Task<IReadOnlyList<PendingOrganizationEvent>> ListPendingAsync(DateTimeOffset b, int l, CancellationToken ct = default) => _s.ListPendingAsync(b, l, ct);
        public Task RemovePendingAsync(string id, CancellationToken ct = default) => _s.RemovePendingAsync(id, ct);
        public Task<long> GetVersionAsync(string o, string? u, CancellationToken ct = default) => _s.GetVersionAsync(o, u, ct);
        public Task<long> IncrementVersionAsync(string o, string? u, int c = 1, CancellationToken ct = default) => _s.IncrementVersionAsync(o, u, c, ct);
        public Task<bool> CommitAsync(OrganizationEvent e, CancellationToken ct = default) =>
            ++_n == FailOnCommit ? throw new IOException("commit throttled") : _s.CommitAsync(e, ct);
        public Task<IReadOnlyList<CommittedOrganizationEvent>> ListUndeliveredAsync(int l, CancellationToken ct = default) => _s.ListUndeliveredAsync(l, ct);
        public Task MarkDeliveredAsync(CommittedOrganizationEvent c, DateTimeOffset at, CancellationToken ct = default) => _s.MarkDeliveredAsync(c, at, ct);
        public Task<OrganizationEventPage> ListByOrganizationAsync(string o, string? c, int l, CancellationToken ct = default) => _s.ListByOrganizationAsync(o, c, l, ct);
        public Task<int> PurgeDeliveredAsync(DateTimeOffset b, CancellationToken ct = default) => _s.PurgeDeliveredAsync(b, ct);
    }

    private static async Task SettleAsync(Rig rig)
    {
        await rig.PumpAsync();
        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        await rig.PumpAsync();
        await rig.PumpAsync();
        rig.Clock.Advance(OrganizationEventRecorder.LongestWrite);
        await rig.PumpAsync();
        await rig.PumpAsync();
    }

    [Fact]
    public async Task AStoredThenThrewSuspension_IsStillAnnounced_AfterALaterRoleChange()
    {
        await using var rig = new Rig();
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));
        rig.MembersInner.Mode = Fault.StoreThenThrow;
        await Assert.ThrowsAsync<IOException>(() => rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Suspended, "Member")));
        rig.MembersInner.Mode = Fault.None;
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Suspended, "Admin"));
        await SettleAsync(rig);
        Assert.Contains(OrganizationEventTypes.MemberSuspended, rig.Types);
    }

    [Fact]
    public async Task AStoredDomainVerification_IsStillAnnounced_AfterALaterRename()
    {
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow("Acme", Dom("a.test", DateTimeOffset.UnixEpoch)));
        await rig.Store.RecordPendingAsync(new PendingOrganizationEvent
        {
            Id = "died", OrganizationId = Org, RecordedAt = rig.Clock.GetUtcNow(), OrganizationBefore = OrgRow("Acme", Dom("a.test")),
        });
        await rig.Orgs.UpsertAsync(OrgRow("Renamed", Dom("a.test", DateTimeOffset.UnixEpoch)));
        await SettleAsync(rig);
        Assert.Contains(OrganizationEventTypes.DomainVerified, rig.Types);
    }

    [Fact]
    public async Task AWriteWhoseSecondCommitFailed_AnnouncesBothChangesOnce()
    {
        var store = new FailingCommitStore { FailOnCommit = 2 };
        await using var rig = new Rig(before: s => s.AddSingleton<IOrganizationEventStore>(store));
        await rig.OrgsInner.UpsertAsync(OrgRow("Acme", Dom("a.test"), Dom("b.test")));
        await rig.Orgs.UpsertAsync(OrgRow("Acme"));
        await SettleAsync(rig);
        Assert.Equal([OrganizationEventTypes.DomainRemoved, OrganizationEventTypes.DomainRemoved], rig.Types);
    }

    [Fact]
    public async Task TwoAbandonedEntriesForOneSubject_AreNotAnnouncedAgainOnEveryPass()
    {
        await using var rig = new Rig();
        foreach (var id in new[] { "first", "second" })
        {
            await rig.Store.RecordPendingAsync(new PendingOrganizationEvent
            {
                Id = id, OrganizationId = Org, UserId = "u1", RecordedAt = rig.Clock.GetUtcNow(),
            });
        }
        await rig.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));

        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        for (var i = 0; i < 3; i++) await rig.PumpAsync();
        var count = (await rig.Store.ListByOrganizationAsync(Org, null, 100)).Items.Count;
        for (var i = 0; i < 5; i++) await rig.PumpAsync();

        Assert.Equal(count, (await rig.Store.ListByOrganizationAsync(Org, null, 100)).Items.Count);
        Assert.Single(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    [Fact]
    public async Task ProcessDiedBetweenPendingAndCommit_TheDispatcherResolvesTheEntry_Once()
    {
        await using var rig = new Rig();
        // What a writer that died after its inner write leaves behind: the pending entry and the rows.
        var memberEntry = new PendingOrganizationEvent
        {
            Id = "pending-m", OrganizationId = Org, UserId = "u1", RecordedAt = rig.Clock.GetUtcNow(),
        };
        var orgEntry = new PendingOrganizationEvent
        {
            Id = "pending-o", OrganizationId = Org, RecordedAt = rig.Clock.GetUtcNow(),
        };
        await rig.Store.RecordPendingAsync(memberEntry);
        await rig.Store.RecordPendingAsync(orgEntry);
        await rig.OrgsInner.UpsertAsync(OrgRow());
        await rig.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));

        await rig.PumpAsync();
        Assert.Empty(rig.Log.Delivered);

        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        await rig.PumpAsync();
        Assert.Equal(
            [OrganizationEventTypes.Created, OrganizationEventTypes.MemberJoined],
            rig.Types.Order(StringComparer.Ordinal));
        rig.Clock.Advance(OrganizationEventRecorder.LongestWrite);
        await rig.PumpAsync();
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));

        // The same entry resolved again (its writer's commit arriving late, or a second dispatcher)
        // commits the same event ids, which the store keeps once.
        await rig.Store.RecordPendingAsync(memberEntry);
        await rig.Store.RecordPendingAsync(orgEntry);
        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        await rig.PumpAsync();
        Assert.Equal(2, rig.Log.Delivered.Count);
        Assert.Equal(2, (await rig.Store.ListByOrganizationAsync(Org, null, 50)).Items.Count);
    }

    [Fact]
    public async Task AWriteInFlight_IsNotAnnounced_AndItsPendingEntryIsNotResolvedUnderIt()
    {
        await using var rig = new Rig();
        rig.MembersInner.Mode = Fault.Gate;

        var write = rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));
        await rig.MembersInner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        rig.Clock.Advance(rig.Options.PendingTimeout + TimeSpan.FromSeconds(5));
        await rig.PumpAsync();
        Assert.Empty(rig.Log.Delivered);
        Assert.Single(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));

        rig.MembersInner.Release.SetResult();
        await write;
        await rig.PumpAsync();
        await rig.PumpAsync();

        var e = Assert.Single(rig.Log.Delivered);
        Assert.Equal(OrganizationEventTypes.MemberJoined, e.Type);
        Assert.Empty(await rig.Store.ListPendingAsync(DateTimeOffset.MaxValue, 10));
    }

    // ---------------------------------------------------------------------------------------------
    // D-6: delivery order, retry, head-of-line wait
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ASinkThatThrows_GetsTheSameEventAgain_AfterADoublingCappedBackoff_AndLaterEventsWait()
    {
        await using var rig = new Rig(); // RetryInitialDelay 1 s, RetryMaxDelay 4 s
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Invited, "Member"));
        await rig.Members.UpsertAsync(Mem("u2", MembershipStatus.Invited, "Member"));
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));
        var committed = (await rig.Store.ListUndeliveredAsync(10)).Select(c => c.Event.Id).ToList();
        Assert.Equal(3, committed.Count);

        var head = committed[0];
        rig.Log.OnAttempt = (e, n) =>
        {
            if (e.Id == head && n <= 5) throw new InvalidOperationException("sink down");
        };

        // attempt n fails; attempt n+1 is allowed only after min(1 s * 2^(n-1), 4 s)
        await rig.PumpAsync(); // attempt 1
        foreach (var wait in new[] { 1, 2, 4, 4, 4 })
        {
            var attempts = rig.Log.Attempts.Count;
            rig.Clock.Advance(TimeSpan.FromSeconds(wait) - TimeSpan.FromMilliseconds(1));
            await rig.PumpAsync();
            Assert.Equal(attempts, rig.Log.Attempts.Count); // still waiting: nothing offered, not even later events
            rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await rig.PumpAsync();
        }

        Assert.Equal(
            new[] { (head, 1), (head, 2), (head, 3), (head, 4), (head, 5), (head, 6), (committed[1], 1), (committed[2], 1) },
            rig.Log.Attempts.Select(a => (a.Id, a.Attempt)));
        Assert.Equal(committed, rig.Log.Delivered.Select(e => e.Id));
        Assert.Equal(1, rig.Log.MaxConcurrentCalls);
        Assert.Empty(await rig.Store.ListUndeliveredAsync(10));
    }

    [Fact]
    public async Task EachFailingEvent_StartsItsBackoffAtTheInitialDelay()
    {
        await using var rig = new Rig();
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));
        await rig.Members.UpsertAsync(Mem("u2", MembershipStatus.Active, "Member"));
        rig.Log.OnAttempt = (_, n) => { if (n == 1) throw new InvalidOperationException("first try fails"); };

        await rig.PumpAsync();                 // u1 #1 fails
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await rig.PumpAsync();                 // u1 #2 taken, u2 #1 fails
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await rig.PumpAsync();                 // u2 #2 after 1 s, not 2 s

        Assert.Equal(["u1", "u2"], rig.Log.Delivered.Select(e => e.Membership!.UserId));
    }

    [Fact]
    public async Task OnlyTheLeaderDispatches()
    {
        var leader = new Leader { IsLeader = false };
        await using var rig = new Rig(before: s => s.AddSingleton<ILeaderElection>(leader));
        await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));

        await rig.PumpAsync();
        Assert.Empty(rig.Log.Delivered);

        leader.IsLeader = true;
        await rig.PumpAsync();
        Assert.Equal([OrganizationEventTypes.MemberJoined], rig.Types);
    }

    [Fact]
    public async Task TheHostedDispatcher_Delivers_WithoutBeingDriven()
    {
        await using var rig = new Rig(o => o.PollInterval = TimeSpan.FromMilliseconds(50));
        await rig.Dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));
            var got = await rig.Log.WaitForCountAsync(Org, 1, TimeSpan.FromSeconds(10));
            Assert.Equal(OrganizationEventTypes.MemberJoined, got.Single().Type);
        }
        finally
        {
            await rig.Dispatcher.StopAsync(CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // D-6: concurrent writers
    // ---------------------------------------------------------------------------------------------

    /// <summary>A second node over the same stores: its own recorder and lock, one version counter.</summary>
    private static Rig SecondNode(Rig first) => new(before: s => s
        .AddSingleton<IOrganizationStore>(first.OrgsInner)
        .AddSingleton<IOrganizationMembershipStore>(first.MembersRaw)
        .AddSingleton(first.Store));

    private static async Task<Task> HeldWriteAsync(Rig node, OrganizationMembership write)
    {
        node.MembersInner.Mode = Fault.Gate;
        var held = node.Members.UpsertAsync(write);
        await node.MembersInner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return held;
    }

    private static async Task<OrganizationEvent> HighestAsync(Rig rig) =>
        (await rig.Store.ListByOrganizationAsync(Org, null, 100)).Items.MaxBy(e => e.Version)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoNodes_AWriteThatUndoesAnothersChange_IsAnnounced(bool otherRemoves)
    {
        await using var a = new Rig();
        await using var b = SecondNode(a);
        await a.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));

        // A saves the member as it read it; B changes it between A's read and A's write.
        var held = await HeldWriteAsync(a, Mem("u1", MembershipStatus.Active, "Member"));
        if (otherRemoves) await b.Members.DeleteAsync(Org, "u1");
        else await b.Members.UpsertAsync(Mem("u1", MembershipStatus.Suspended, "Member"));
        a.MembersInner.Release.SetResult();
        await held;

        var highest = await HighestAsync(a);
        Assert.Equal(OrganizationEventTypes.MemberJoined, highest.Type);
        Assert.Equal(MembershipStatus.Active, highest.Membership!.Status);
    }

    [Fact]
    public async Task TwoNodes_AWriteStillInFlightWhenAnotherNodeResolvesItsEntry_IsStillAnnounced()
    {
        await using var a = new Rig();
        await using var b = SecondNode(a);
        await a.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));

        var held = await HeldWriteAsync(a, Mem("u1", MembershipStatus.Active, "Member", "r1"));
        await b.Members.UpsertAsync(Mem("u1", MembershipStatus.Suspended, "Member"));
        b.Clock.Advance(b.Options.PendingTimeout + TimeSpan.FromSeconds(1));
        await b.PumpAsync();
        a.MembersInner.Release.SetResult();
        await held;

        var highest = await HighestAsync(a);
        Assert.Equal(MembershipStatus.Active, highest.Membership!.Status);
        Assert.Contains("r1", highest.Membership.Roles);
    }

    [Fact]
    public async Task ConcurrentWritersOnOneMembership_DistinctIncreasingVersions_TheHighestCarriesTheStoredState()
    {
        await using var rig = new Rig();
        await rig.MembersRaw.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member"));

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            rig.Members.UpsertAsync(Mem("u1", MembershipStatus.Active, "Member", $"r{i}")))));
        await rig.PumpAsync();

        var events = rig.Log.Delivered;
        Assert.Equal(12, events.Count);
        Assert.All(events, e => Assert.Equal(OrganizationEventTypes.MemberRolesChanged, e.Type));
        Assert.True(events.Zip(events.Skip(1)).All(p => p.First.Version < p.Second.Version),
            $"versions in delivery order: {string.Join(",", events.Select(e => e.Version))}");
        var stored = (await rig.MembersRaw.GetAsync(Org, "u1"))!;
        Assert.Equal(stored.Roles.Order(), events.MaxBy(e => e.Version)!.Membership!.Roles.Order());
    }

    [Fact]
    public async Task ConcurrentWritersOnDifferentSubjects_EachAnnouncedOnce()
    {
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow());

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            await rig.Members.UpsertAsync(Mem($"u{i}", MembershipStatus.Active, "Member"));
            if (i % 5 == 0) await rig.Orgs.UpsertAsync(OrgRow($"Name{i}"));
        })));
        await rig.PumpAsync();

        var members = rig.Log.Delivered.Where(e => e.Membership is not null).ToList();
        Assert.Equal(20, members.Count);
        Assert.Equal(20, members.Select(e => e.Membership!.UserId).Distinct().Count());
        Assert.All(members, e => Assert.Equal(1, e.Version));
        var orgEvents = rig.Log.Delivered.Where(e => e.Membership is null).ToList();
        Assert.True(orgEvents.Zip(orgEvents.Skip(1)).All(p => p.First.Version < p.Second.Version));
        Assert.Equal((await rig.OrgsInner.GetAsync(Org))!.DisplayName, orgEvents.MaxBy(e => e.Version)!.Organization!.DisplayName);
    }

    // ---------------------------------------------------------------------------------------------
    // Retention
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task DeliveredEventsArePurgedAfterRetention_UndeliveredNever()
    {
        await using var rig = new Rig(o => o.Retention = TimeSpan.FromDays(30));
        await rig.Members.UpsertAsync(Mem("old", MembershipStatus.Active, "Member"));
        await rig.PumpAsync();
        rig.Log.OnAttempt = (e, _) => { if (e.Membership!.UserId == "stuck") throw new InvalidOperationException(); };
        await rig.Members.UpsertAsync(Mem("stuck", MembershipStatus.Active, "Member"));
        await rig.PumpAsync();

        rig.Clock.Advance(TimeSpan.FromDays(31));
        await rig.PumpAsync();

        var left = (await rig.Store.ListByOrganizationAsync(Org, null, 50)).Items;
        Assert.Equal(["stuck"], left.Select(e => e.Membership!.UserId));
        Assert.Single(await rig.Store.ListUndeliveredAsync(10));
    }

    // ---------------------------------------------------------------------------------------------
    // D-2: registration
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void WithoutTheCall_NothingIsRegisteredOrDecorated()
    {
        var orgs = new WritableOrganizationStore();
        var members = new WritableOrganizationMembershipStore();
        using var sp = new ServiceCollection().AddLogging()
            .AddSingleton<IOrganizationStore>(orgs)
            .AddSingleton<IOrganizationMembershipStore>(members)
            .BuildServiceProvider();

        Assert.Same(orgs, sp.GetRequiredService<IOrganizationStore>());
        Assert.Same(members, sp.GetRequiredService<IOrganizationMembershipStore>());
        Assert.Null(sp.GetService<IOrganizationEventStore>());
        Assert.Null(sp.GetService<OrganizationEventOptions>());
        Assert.Empty(sp.GetServices<IHostedService>());
    }

    [Fact]
    public void BeforeTheStoresAreRegistered_ItThrows_NamingTheOrder()
    {
        var s = new ServiceCollection().AddSingleton<IOrganizationStore>(new WritableOrganizationStore());
        var ex = Assert.Throws<InvalidOperationException>(() => s.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>());
        Assert.Contains(nameof(IOrganizationMembershipStore), ex.Message);
        Assert.Contains("after AddAuthagonal", ex.Message);
    }

    [Fact]
    public void CalledTwice_ItThrows()
    {
        var s = new ServiceCollection()
            .AddSingleton<IOrganizationStore>(new WritableOrganizationStore())
            .AddSingleton<IOrganizationMembershipStore>(new WritableOrganizationMembershipStore());
        s.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>();
        Assert.Throws<InvalidOperationException>(() => s.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>());
    }

    [Fact]
    public void ImpossibleSettings_AreRefused()
    {
        var s = new ServiceCollection()
            .AddSingleton<IOrganizationStore>(new WritableOrganizationStore())
            .AddSingleton<IOrganizationMembershipStore>(new WritableOrganizationMembershipStore());
        Assert.Throws<ArgumentOutOfRangeException>(() => s.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>(o =>
        {
            o.RetryInitialDelay = TimeSpan.FromMinutes(10);
            o.RetryMaxDelay = TimeSpan.FromMinutes(1);
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>(o =>
            o.PollInterval = TimeSpan.Zero));
    }

    [Theory]
    [InlineData(nameof(OrganizationEventOptions.PendingTimeout))]
    [InlineData(nameof(OrganizationEventOptions.PollInterval))]
    [InlineData(nameof(OrganizationEventOptions.RetryInitialDelay))]
    [InlineData(nameof(OrganizationEventOptions.RetryMaxDelay))]
    [InlineData(nameof(OrganizationEventOptions.Retention))]
    public void ASettingTooLargeForDatesAndWaits_IsRefused(string setting)
    {
        var options = new OrganizationEventOptions { RetryMaxDelay = TimeSpan.MaxValue };
        if (setting != nameof(OrganizationEventOptions.RetryInitialDelay))
            options.RetryMaxDelay = TimeSpan.FromMinutes(5);
        typeof(OrganizationEventOptions).GetProperty(setting)!.SetValue(options, TimeSpan.MaxValue);

        var refused = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        Assert.Equal(setting, refused.ParamName);
    }

    [Fact]
    public void ARetentionShorterThanAWriteCanLast_IsRefused()
    {
        var options = new OrganizationEventOptions
        {
            Retention = OrganizationEventRecorder.LongestWrite - TimeSpan.FromTicks(1),
        };
        var refused = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        Assert.Equal(nameof(OrganizationEventOptions.Retention), refused.ParamName);

        // The same hour the recorder keeps an old entry for: the two must not drift.
        new OrganizationEventOptions { Retention = OrganizationEventRecorder.LongestWrite }.Validate();
    }

    [Fact]
    public void TheDefaults_AreD6s()
    {
        var o = new OrganizationEventOptions();
        Assert.Equal(TimeSpan.FromSeconds(30), o.PendingTimeout);
        Assert.Equal(TimeSpan.FromSeconds(2), o.PollInterval);
        Assert.Equal(TimeSpan.FromSeconds(1), o.RetryInitialDelay);
        Assert.Equal(TimeSpan.FromMinutes(5), o.RetryMaxDelay);
        Assert.Equal(TimeSpan.FromDays(30), o.Retention);
    }

    [Fact]
    public async Task TheCall_DecoratesTheLastRegistration_KeepsAProvidersEventStore_AndRegistersTheConfiguredOptions()
    {
        var first = new WritableOrganizationStore();
        var last = new WritableOrganizationStore().With("org_last", "last", "Last");
        var provided = new InMemoryOrganizationEventStore();
        var s = new ServiceCollection().AddLogging()
            .AddSingleton<IOrganizationStore>(first)
            .AddSingleton<IOrganizationStore>(last)
            .AddSingleton<IOrganizationMembershipStore>(new WritableOrganizationMembershipStore())
            .AddSingleton<IOrganizationEventStore>(provided);
        s.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>(o => o.PendingTimeout = TimeSpan.FromSeconds(7));
        s.AddSingleton(new OrganizationEventLog());
        await using var sp = s.BuildServiceProvider();

        var store = Assert.IsType<EventingOrganizationStore>(sp.GetRequiredService<IOrganizationStore>());
        Assert.Same(last, store.Inner);
        Assert.Single(sp.GetServices<IOrganizationStore>(), x => x is EventingOrganizationStore);
        Assert.Same(provided, sp.GetRequiredService<IOrganizationEventStore>());
        Assert.Equal(TimeSpan.FromSeconds(7), sp.GetRequiredService<OrganizationEventOptions>().PendingTimeout);
        Assert.Single(sp.GetServices<IHostedService>().OfType<OrganizationEventDispatcher>());
        using var scope = sp.CreateScope();
        Assert.IsType<RecordingOrganizationEventSink>(scope.ServiceProvider.GetRequiredService<IOrganizationEventSink>());
    }

    [Fact]
    public async Task AScopedStoreRegisteredByType_StaysScoped_AndIsDisposedWithItsScope()
    {
        var s = new ServiceCollection().AddLogging()
            .AddSingleton<IOrganizationStore>(new WritableOrganizationStore())
            .AddScoped<IOrganizationMembershipStore, DisposableMembershipStore>();
        s.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>();
        await using var sp = s.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        DisposableMembershipStore inner;
        await using (var scope = sp.CreateAsyncScope())
        {
            var a = scope.ServiceProvider.GetRequiredService<IOrganizationMembershipStore>();
            Assert.Same(a, scope.ServiceProvider.GetRequiredService<IOrganizationMembershipStore>());
            inner = Assert.IsType<DisposableMembershipStore>(Assert.IsType<EventingOrganizationMembershipStore>(a).Inner);
            await using var other = sp.CreateAsyncScope();
            Assert.NotSame(a, other.ServiceProvider.GetRequiredService<IOrganizationMembershipStore>());
        }
        Assert.True(inner.Disposed);
    }

    public sealed class DisposableMembershipStore : IOrganizationMembershipStore, IDisposable
    {
        private readonly WritableOrganizationMembershipStore _inner = new();
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
        public Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default) => _inner.GetAsync(organizationId, userId, ct);
        public Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default) => _inner.ListByUserAsync(userId, ct);
        public Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default) => _inner.ListByOrganizationAsync(organizationId, ct);
        public Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default) => _inner.UpsertAsync(membership, ct);
        public Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default) => _inner.DeleteAsync(organizationId, userId, ct);
    }

    // ---------------------------------------------------------------------------------------------
    // D-7: the in-memory store's contract
    // ---------------------------------------------------------------------------------------------

    private static OrganizationEvent Evt(string id, string org = Org, long version = 1) => new()
    {
        Id = id, Type = OrganizationEventTypes.Updated, OrganizationId = org, Version = version,
        OccurredAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task InMemoryStore_CommitIsIdempotentById_AndListsInCommitOrder()
    {
        var store = new InMemoryOrganizationEventStore();
        Assert.True(await store.CommitAsync(Evt("a")));
        Assert.True(await store.CommitAsync(Evt("b")));
        Assert.False(await store.CommitAsync(Evt("a", version: 9)));

        var undelivered = await store.ListUndeliveredAsync(10);
        Assert.Equal(["a", "b"], undelivered.Select(c => c.Event.Id));
        Assert.True(undelivered[0].Sequence < undelivered[1].Sequence);
        Assert.Equal(1, undelivered[0].Event.Version);

        await store.MarkDeliveredAsync(undelivered[0], DateTimeOffset.UtcNow);
        await store.MarkDeliveredAsync(undelivered[0], DateTimeOffset.UtcNow);
        Assert.Equal(["b"], (await store.ListUndeliveredAsync(10)).Select(c => c.Event.Id));
    }

    [Fact]
    public async Task InMemoryStore_IncrementReservesNonOverlappingRanges_PerSubject()
    {
        var store = new InMemoryOrganizationEventStore();
        Assert.Equal(1, await store.IncrementVersionAsync(Org, null));
        Assert.Equal(4, await store.IncrementVersionAsync(Org, null, 3));
        Assert.Equal(1, await store.IncrementVersionAsync(Org, "u1"));
        Assert.Equal(1, await store.IncrementVersionAsync("org_other", null));

        var tops = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => store.IncrementVersionAsync(Org, "u2", 2))));
        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i * 2), tops.Order());
    }

    [Fact]
    public async Task InMemoryStore_ListsAnOrganisationNewestFirst_InPages()
    {
        var store = new InMemoryOrganizationEventStore();
        for (var i = 0; i < 5; i++) await store.CommitAsync(Evt($"e{i}"));
        await store.CommitAsync(Evt("other", "org_other"));

        var p1 = await store.ListByOrganizationAsync(Org, null, 2);
        Assert.Equal(["e4", "e3"], p1.Items.Select(e => e.Id));
        var p2 = await store.ListByOrganizationAsync(Org, p1.NextCursor, 2);
        Assert.Equal(["e2", "e1"], p2.Items.Select(e => e.Id));
        var p3 = await store.ListByOrganizationAsync(Org, p2.NextCursor, 2);
        Assert.Equal(["e0"], p3.Items.Select(e => e.Id));
        Assert.Null(p3.NextCursor);
        Assert.Empty((await store.ListByOrganizationAsync("org_none", null, 10)).Items);
        await Assert.ThrowsAsync<ArgumentException>(() => store.ListByOrganizationAsync(Org, "not-a-cursor", 2));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.ListByOrganizationAsync(Org, KeysetCursor.Encode("not-a-number"), 2));
    }

    [Fact]
    public async Task AConditionalUpdate_IsTheInnerStoresOwn_AndPutsNoDeletedOrganisationBack()
    {
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow("Acme"));

        var written = await rig.Orgs.TryUpdateAsync(Org, row =>
        {
            rig.OrgsInner.DeleteAsync(Org).GetAwaiter().GetResult();
            row.DisplayName = "Renamed";
            return true;
        });

        Assert.False(written);
        Assert.Null(await rig.OrgsInner.GetAsync(Org));
    }

    [Fact]
    public async Task ARecheckThatOnlyNotesWhenADomainWasFoundOrMissed_FiresNoEvent_AndALapseDoes()
    {
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow("Acme", Dom("acme.com", DateTimeOffset.UtcNow)));
        var at = DateTimeOffset.UtcNow;

        Assert.True(await rig.Orgs.TryUpdateAsync(Org, row =>
        {
            var claim = row.Domains[0];
            (claim.LastConfirmedAt, claim.FirstMissedAt, claim.LastMissedAt, claim.MissedChecks) = (at, at, at, 1);
            return true;
        }));
        await rig.PumpAsync();
        Assert.Empty(rig.Types);

        Assert.True(await rig.Orgs.TryUpdateAsync(Org, row =>
        {
            row.DomainsCheckedAt = at;
            return true;
        }));
        await rig.PumpAsync();
        Assert.Empty(rig.Types);

        Assert.True(await rig.Orgs.TryUpdateAsync(Org, row =>
        {
            row.Domains[0].LapsedAt = at;
            return true;
        }));
        await rig.PumpAsync();
        Assert.Equal([OrganizationEventTypes.Updated], rig.Types);
    }

    [Fact]
    public async Task ANullAmongTheStoredDomains_DoesNotStopTheEvent()
    {
        await using var rig = new Rig();
        await rig.OrgsInner.UpsertAsync(OrgRow("Acme", Dom("acme.com"), null!));

        await rig.Orgs.UpsertAsync(OrgRow("Renamed", Dom("acme.com"), null!));
        await rig.PumpAsync();

        Assert.Equal([OrganizationEventTypes.Updated], rig.Types);
    }

    [Fact]
    public async Task InMemoryStore_PendingEntries_ListOldestFirstBeforeACutoff_AndAreCopies()
    {
        var store = new InMemoryOrganizationEventStore();
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var mem = new OrganizationMembership { OrganizationId = Org, UserId = "u1", Status = MembershipStatus.Active };
        await store.RecordPendingAsync(new PendingOrganizationEvent { Id = "late", OrganizationId = Org, RecordedAt = t.AddSeconds(20) });
        await store.RecordPendingAsync(new PendingOrganizationEvent { Id = "early", OrganizationId = Org, UserId = "u1", RecordedAt = t, MembershipBefore = mem });
        mem.Status = MembershipStatus.Suspended;

        Assert.Equal(["early"], (await store.ListPendingAsync(t.AddSeconds(20), 10)).Select(p => p.Id));
        var all = await store.ListPendingAsync(t.AddSeconds(21), 10);
        Assert.Equal(["early", "late"], all.Select(p => p.Id));
        Assert.Equal(MembershipStatus.Active, all[0].MembershipBefore!.Status);
        Assert.True(all[0].IsMembership);
        Assert.False(all[1].IsMembership);

        await store.RemovePendingAsync("early");
        await store.RemovePendingAsync("never-there");
        Assert.Equal(["late"], (await store.ListPendingAsync(DateTimeOffset.MaxValue, 10)).Select(p => p.Id));
    }
}
