using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// U-2's rule service over in-memory stores: finding an address's rule through verified domains (D-2), the
/// snapshot it is found in (its age, its drop on this process's writes, its tenant key, D-12's no-read
/// path), judging a sign-in against it (D-3) and the refusal's words (D-4).
/// </summary>
public sealed class SignInRuleServiceTests
{
    private const string Actor = "admin@example.test";
    private static CancellationToken Ct => CancellationToken.None;

    private readonly CountingOrganizationStore _orgs = new(new WritableOrganizationStore());
    private readonly InMemoryOidcProviderStore _oidc = new();
    private readonly InMemorySamlProviderStore _saml = new();
    private readonly ManualClock _clock = new();
    private readonly CacheOptions _cache = new();
    private readonly SignInRuleSnapshots _snapshots;
    private ITenantContext _tenant = new TestTenantContext("https://test.authagonal.local");

    public SignInRuleServiceTests()
    {
        _snapshots = new SignInRuleSnapshots(Options.Create(_cache), _clock);
    }

    private SignInRuleService Service() => new(_orgs, _oidc, _saml, _tenant, _snapshots);

    private OrganizationSignInRulesOperations RuleOps() =>
        new(_orgs, _oidc, _saml, new RecordingAuditLogger(), _snapshots, _tenant);

    private OrganizationOperations OrgOps() =>
        new(_orgs, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), new RecordingAuditLogger(),
            new FakeTxtResolver(), NullLogger<OrganizationOperations>.Instance, _snapshots, _tenant);

    /// <summary>An organisation written straight to the store, as another process's write arrives.</summary>
    private async Task<Organization> SeedAsync(
        string id, OrganizationSignInRules? rule, string[] verified, string[]? unverified = null, bool enabled = true)
    {
        var org = new Organization
        {
            Id = id,
            Slug = id,
            DisplayName = id,
            Enabled = enabled,
            SignInRules = rule,
            Domains =
            [
                .. verified.Select(d => new OrganizationDomain { Domain = d, VerifiedAt = DateTimeOffset.UtcNow }),
                .. (unverified ?? []).Select(d => new OrganizationDomain { Domain = d }),
            ],
        };
        await _orgs.UpsertAsync(org, Ct);
        return org;
    }

    private static OrganizationSignInRules Rule(
        string[] methods, Dictionary<string, List<string>>? tenantPins = null, string[]? hostedDomainPins = null) =>
        new() { Methods = [.. methods], TenantPins = tenantPins ?? [], HostedDomainPins = [.. hostedDomainPins ?? []] };

    private async Task<string> OidcAsync(string id, string name, string? organizationId = null)
    {
        await _oidc.UpsertAsync(new OidcProviderConfig { ConnectionId = id, ConnectionName = name, OrganizationId = organizationId }, Ct);
        return id;
    }

    private async Task<string> SamlAsync(string id, string name, string? organizationId = null)
    {
        await _saml.UpsertAsync(new SamlProviderConfig { ConnectionId = id, ConnectionName = name, OrganizationId = organizationId }, Ct);
        return id;
    }

    private Task<SignInRuleMatch?> FindAsync(string? email) => Service().FindAsync(email, Ct);

    // ----- finding (D-2) -------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AConnectionStoredWithABlankOrganisation_IsTenantLevel_ToTheRule(string blank)
    {
        var org = await SeedAsync("org-acme", null, ["acme.test"]);
        var oidc = await OidcAsync("oidc-blank", "Entra", blank);
        var saml = await SamlAsync("saml-blank", "ADFS", blank);

        var set = await RuleOps().SetSignInRulesAsync(org.Id, Rule([oidc, saml]), Actor, Ct);

        Assert.True(set.Succeeded);
        foreach (var id in new[] { oidc, saml })
            Assert.True((await Service().EvaluateConnectionAsync("p@acme.test", id, blank, ct: Ct)).IsAllowed);
    }

    [Fact]
    public async Task ASubdomainAddress_IsHeldByItsVerifiedParent()
    {
        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);

        Assert.Equal("org-acme", (await FindAsync("p@acme.test"))?.OrganizationId);
        Assert.Equal("org-acme", (await FindAsync("p@eng.acme.test"))?.OrganizationId);
        Assert.Equal("org-acme", (await FindAsync("p@a.b.eng.acme.test"))?.OrganizationId);
    }

    [Fact]
    public async Task AnAddressSpeltWithALongS_IsHeldByTheDomainTheStoresReadItAs()
    {
        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);

        Assert.Equal("org-acme", (await FindAsync("p@acme.te\u017Ft"))?.OrganizationId);
    }

    [Fact]
    public async Task AnAddressOfVeryManyLabels_IsStillHeld_AndAnswersQuickly()
    {
        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);
        var email = "p@" + string.Concat(Enumerable.Repeat("a.", 100_000)) + "acme.test";
        var other = "p@" + string.Concat(Enumerable.Repeat("a.", 100_000)) + "a";

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("org-acme", (await FindAsync(email))?.OrganizationId);
        Assert.Null(await FindAsync(other));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task TheLongestVerifiedDomainWins()
    {
        await SeedAsync("org-parent", Rule(["password"]), ["acme.test"]);
        await SeedAsync("org-child", Rule(["passkey"]), ["eng.acme.test"]);

        Assert.Equal("org-child", (await FindAsync("p@eng.acme.test"))?.OrganizationId);
        Assert.Equal("org-child", (await FindAsync("p@x.eng.acme.test"))?.OrganizationId);
        Assert.Equal("org-parent", (await FindAsync("p@sales.acme.test"))?.OrganizationId);
        Assert.Equal("org-parent", (await FindAsync("p@acme.test"))?.OrganizationId);
    }

    [Fact]
    public async Task AnUnverifiedDomain_HoldsNobody()
    {
        await SeedAsync("org-acme", Rule(["password"]), verified: [], unverified: ["acme.test"]);
        Assert.Null(await FindAsync("p@acme.test"));

        // An unverified longer domain does not take an address from a verified parent either.
        await SeedAsync("org-parent", Rule(["passkey"]), ["parent.test"]);
        await SeedAsync("org-child", Rule(["password"]), verified: [], unverified: ["eng.parent.test"]);
        _snapshots.Drop(_tenant);
        Assert.Equal("org-parent", (await FindAsync("p@eng.parent.test"))?.OrganizationId);
    }

    [Fact]
    public async Task AnOrganisationWithNoRule_IsIgnored_EvenOnALongerVerifiedDomain()
    {
        await SeedAsync("org-rule", Rule(["password"]), ["acme.test"]);
        await SeedAsync("org-norule", rule: null, ["eng.acme.test"]);

        Assert.Equal("org-rule", (await FindAsync("p@eng.acme.test"))?.OrganizationId);
        Assert.Null(await FindAsync("p@other.test"));
    }

    [Fact]
    public async Task ADisabledOrganisationsRule_StillHolds()
    {
        await SeedAsync("org-off", Rule(["password"]), ["off.test"], enabled: false);
        Assert.Equal("org-off", (await FindAsync("p@off.test"))?.OrganizationId);
    }

    [Fact]
    public async Task TheAddressesDomain_IsNormalised_AndOnlyWholeLabelsMatch()
    {
        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);

        Assert.Equal("org-acme", (await FindAsync("P.Person@ENG.Acme.Test."))?.OrganizationId);
        Assert.Equal("org-acme", (await FindAsync("  p@acme.test "))?.OrganizationId);
        Assert.Null(await FindAsync("p@notacme.test"));
        Assert.Null(await FindAsync("p@acme.test.evil"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-email")]
    [InlineData("@")]
    [InlineData("p@")]
    public async Task AnAddressWithNoDomain_IsHeldByNothing_AndReadsNoStore(string? email)
    {
        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);

        Assert.Null(await FindAsync(email));
        Assert.True((await Service().EvaluateAsync(email, "password", ct: Ct)).IsAllowed);
        Assert.Equal(0, _orgs.ListCalls);
    }

    [Fact]
    public async Task ADomainsHolder_IsTheLongestVerifiedClaim_WithOrWithoutARule_EnabledOrNot()
    {
        await SeedAsync("org-parent", Rule(["password"]), ["acme.test"], unverified: ["globex.test"]);
        await SeedAsync("org-child", rule: null, ["eng.acme.test"], enabled: false);

        var service = Service();
        Assert.Equal("org-parent", await service.DomainHolderAsync("P@Sales.Acme.Test", Ct));
        Assert.Equal("org-child", await service.DomainHolderAsync("p@x.eng.acme.test", Ct));
        Assert.Null(await service.DomainHolderAsync("p@notacme.test", Ct));
        Assert.Null(await service.DomainHolderAsync("p@globex.test", Ct));
        Assert.Null(await service.DomainHolderAsync("no-domain", Ct));

        // Sign-in is unmoved: with no rule of its own, the longer claim still follows its parent's.
        Assert.Equal("org-parent", (await FindAsync("p@eng.acme.test"))?.OrganizationId);
    }

    [Fact]
    public async Task ADomainVerifiedOnThisProcess_IsHeldAtOnce_WithNoRuleAnywhere()
    {
        await SeedAsync("org-acme", rule: null, verified: [], unverified: ["acme.test"]);
        Assert.Null(await Service().DomainHolderAsync("p@acme.test", Ct));

        Assert.True((await OrgOps().AddDomainAsync("org-acme", "acme.test", Actor, Ct, verified: true)).Succeeded);

        Assert.Equal("org-acme", await Service().DomainHolderAsync("p@acme.test", Ct));
    }

    [Fact]
    public async Task TwoOrganisationsHoldingOneVerifiedDomain_TheOrdinallyLowerIdKeepsIt()
    {
        // The stores refuse this; a legacy row may still hold it. The answer must at least be stable.
        await SeedAsync("org-b", Rule(["passkey"]), ["dup.test"]);
        await SeedAsync("org-a", Rule(["password"]), ["dup.test"]);
        Assert.Equal("org-a", (await FindAsync("p@dup.test"))?.OrganizationId);
    }

    [Fact]
    public async Task TheMatchIsACopy_AStoredOrganisationChangedInPlaceDoesNotReachIt()
    {
        var org = await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);
        var match = await FindAsync("p@acme.test");

        org.SignInRules!.Methods.Add("passkey");
        org.SignInRules.HostedDomainPins.Add("x");

        Assert.Equal(["password"], match!.Methods);
        Assert.Empty(match.HostedDomainPins);
    }

    // ----- the snapshot ----------------------------------------------------------------------

    [Fact]
    public async Task NoOrganisationHasARule_EverythingIsAllowed_AndTheStoreIsListedOncePerWindow()
    {
        await SeedAsync("org-norule", rule: null, ["acme.test"]);
        var service = Service();

        for (var i = 0; i < 5; i++)
        {
            var decision = await service.EvaluateAsync("p@acme.test", "password", ct: Ct);
            Assert.True(decision.IsAllowed);
            Assert.Null(decision.Rule);
            Assert.Null(decision.Error);
        }

        Assert.Equal(1, _orgs.ListCalls);
        Assert.Equal(0, _orgs.GetCalls);
    }

    [Fact]
    public async Task AWriteByAnotherRoute_IsSeenOnceTheSnapshotAgesOut()
    {
        Assert.Equal(30, _cache.SignInRulesCacheSeconds);
        Assert.Null(await FindAsync("p@acme.test"));

        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);
        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Null(await FindAsync("p@acme.test"));
        Assert.Equal(1, _orgs.ListCalls);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("org-acme", (await FindAsync("p@acme.test"))?.OrganizationId);
        Assert.Equal(2, _orgs.ListCalls);
    }

    [Fact]
    public async Task TheAgeIsASetting_ZeroListsOnEverySignIn()
    {
        _cache.SignInRulesCacheSeconds = 0;
        await FindAsync("p@acme.test");
        await FindAsync("p@acme.test");
        await FindAsync("p@acme.test");
        Assert.Equal(3, _orgs.ListCalls);
    }

    [Fact]
    public async Task SettingAndClearingARule_ThroughTheOperations_IsSeenAtOnce()
    {
        var org = await SeedAsync("org-acme", rule: null, ["acme.test"]);
        Assert.Null(await FindAsync("p@acme.test"));

        var set = await RuleOps().SetSignInRulesAsync(org.Id, Rule(["password"]), Actor, Ct);
        Assert.True(set.Succeeded, set.Error);
        Assert.Equal("org-acme", (await FindAsync("p@acme.test"))?.OrganizationId);

        var cleared = await RuleOps().ClearSignInRulesAsync(org.Id, Actor, Ct);
        Assert.True(cleared.Succeeded, cleared.Error);
        Assert.Null(await FindAsync("p@acme.test"));
        Assert.Equal(3, _orgs.ListCalls);
    }

    [Fact]
    public async Task AddingVerifyingAndRemovingADomain_AndDeletingTheOrganisation_ThroughTheOperations_AreSeenAtOnce()
    {
        var created = await OrgOps().CreateAsync("acme", "Acme", null, null, null, null, null, Actor, Ct);
        Assert.True(created.Succeeded, created.Error);
        var orgId = created.Value!.Id;
        Assert.True((await RuleOps().SetSignInRulesAsync(orgId, Rule(["password"]), Actor, Ct)).Succeeded);

        // Added unverified: holds nobody.
        Assert.True((await OrgOps().AddDomainAsync(orgId, "acme.test", Actor, Ct)).Succeeded);
        Assert.Null(await FindAsync("p@acme.test"));

        // The same claim stamped verified (D-10): held at once.
        Assert.True((await OrgOps().AddDomainAsync(orgId, "acme.test", Actor, Ct, verified: true)).Succeeded);
        Assert.Equal(orgId, (await FindAsync("p@acme.test"))?.OrganizationId);

        // A new claim added already verified: held at once.
        Assert.True((await OrgOps().AddDomainAsync(orgId, "acme2.test", Actor, Ct, verified: true)).Succeeded);
        Assert.Equal(orgId, (await FindAsync("p@acme2.test"))?.OrganizationId);

        // Removed: free at once.
        Assert.True((await OrgOps().RemoveDomainAsync(orgId, "acme2.test", Actor, Ct)).Succeeded);
        Assert.Null(await FindAsync("p@acme2.test"));

        // Disabling the organisation is a write that changes nothing here; deleting it frees the domain at once.
        Assert.True((await OrgOps().UpdateAsync(orgId, null, null, null, false, null, null, null, Actor, Ct)).Succeeded);
        Assert.Equal(orgId, (await FindAsync("p@acme.test"))?.OrganizationId);
        Assert.True((await OrgOps().DeleteAsync(orgId, Actor, Ct)).Succeeded);
        Assert.Null(await FindAsync("p@acme.test"));
    }

    [Fact]
    public async Task ADomainVerifiedByItsTxtRecord_IsSeenAtOnce()
    {
        var dns = new FakeTxtResolver();
        var ops = new OrganizationOperations(_orgs, new WritableOrganizationMembershipStore(), new InMemoryUserStore(),
            new RecordingAuditLogger(), dns, NullLogger<OrganizationOperations>.Instance, _snapshots, _tenant);
        var orgId = (await ops.CreateAsync("acme", "Acme", null, null, null, null, null, Actor, Ct)).Value!.Id;
        Assert.True((await RuleOps().SetSignInRulesAsync(orgId, Rule(["password"]), Actor, Ct)).Succeeded);
        var claim = (await ops.AddDomainAsync(orgId, "acme.test", Actor, Ct)).Value!;
        Assert.Null(await FindAsync("p@acme.test"));

        dns.Publish(claim.RecordName, claim.RecordValue);
        var verified = await ops.VerifyDomainAsync(orgId, "acme.test", Actor, Ct);
        Assert.True(verified.Succeeded, verified.Error);
        Assert.Equal(orgId, (await FindAsync("p@acme.test"))?.OrganizationId);
    }

    [Fact]
    public async Task OperationsBuiltWithoutTheSnapshots_StillWork_AndTheWriteIsSeenWhenTheSnapshotAgesOut()
    {
        var bare = new OrganizationSignInRulesOperations(_orgs, _oidc, _saml, new RecordingAuditLogger());
        var org = await SeedAsync("org-acme", rule: null, ["acme.test"]);
        Assert.Null(await FindAsync("p@acme.test"));

        Assert.True((await bare.SetSignInRulesAsync(org.Id, Rule(["password"]), Actor, Ct)).Succeeded);
        Assert.Null(await FindAsync("p@acme.test"));

        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("org-acme", (await FindAsync("p@acme.test"))?.OrganizationId);
    }

    [Fact]
    public async Task ServiceInvalidate_DropsThisTenantsSnapshot()
    {
        Assert.Null(await FindAsync("p@acme.test"));
        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);
        Service().Invalidate();
        Assert.Equal("org-acme", (await FindAsync("p@acme.test"))?.OrganizationId);
    }

    [Fact]
    public async Task EachTenantAndEnvHasItsOwnSnapshot()
    {
        var acmeStore = new CountingOrganizationStore(new WritableOrganizationStore());
        await acmeStore.UpsertAsync(new Organization
        {
            Id = "org-acme", Slug = "acme", DisplayName = "Acme", SignInRules = Rule(["password"]),
            Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
        });
        var emptyStore = new CountingOrganizationStore(new WritableOrganizationStore());

        var tenantA = new Tenant("tenant-a", "live");
        var tenantASandbox = new Tenant("tenant-a", "test1");
        var tenantB = new Tenant("tenant-b", "live");

        var a = new SignInRuleService(acmeStore, _oidc, _saml, tenantA, _snapshots);
        var aSandbox = new SignInRuleService(emptyStore, _oidc, _saml, tenantASandbox, _snapshots);
        var b = new SignInRuleService(emptyStore, _oidc, _saml, tenantB, _snapshots);

        Assert.NotNull(await a.FindAsync("p@acme.test", Ct));
        Assert.Null(await aSandbox.FindAsync("p@acme.test", Ct));
        Assert.Null(await b.FindAsync("p@acme.test", Ct));

        // Dropping one tenant's leaves the others'.
        _snapshots.Drop(tenantB);
        Assert.NotNull(await a.FindAsync("p@acme.test", Ct));
        Assert.Equal(1, acmeStore.ListCalls);
        Assert.Null(await b.FindAsync("p@acme.test", Ct));
        Assert.Equal(3, emptyStore.ListCalls);

        // A null tenant drops them all.
        _snapshots.Drop(null);
        Assert.NotNull(await a.FindAsync("p@acme.test", Ct));
        Assert.Equal(2, acmeStore.ListCalls);
    }

    [Fact]
    public async Task AStoreThatFails_FailsTheSignIn_AndNothingIsKept()
    {
        await SeedAsync("org-acme", Rule(["passkey"]), ["acme.test"]);
        _orgs.FailNextList = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().EvaluateAsync("p@acme.test", "password", ct: Ct));

        var decision = await Service().EvaluateAsync("p@acme.test", "password", ct: Ct);
        Assert.Equal(SignInRuleOutcome.NotAllowed, decision.Outcome);
    }

    [Fact]
    public async Task AListingTakenBeforeADrop_IsNotKeptForTheNextSignIn()
    {
        var release = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        _orgs.BeforeList = async () => { entered.TrySetResult(); await release.Task; };

        var first = FindAsync("p@acme.test");
        await entered.Task;
        _orgs.BeforeList = null;

        // The write lands while the first listing is still out; it dropped the snapshot.
        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);
        _snapshots.Drop(_tenant);
        release.SetResult();
        await first;

        Assert.Equal("org-acme", (await FindAsync("p@acme.test"))?.OrganizationId);
        Assert.Equal(2, _orgs.ListCalls);
    }

    [Fact]
    public async Task ConcurrentSignIns_ShareOneRebuild()
    {
        await SeedAsync("org-acme", Rule(["password"]), ["acme.test"]);
        var release = new TaskCompletionSource();
        _orgs.BeforeList = () => release.Task;

        var lookups = Enumerable.Range(0, 8).Select(_ => FindAsync("p@acme.test")).ToList();
        release.SetResult();
        var found = await Task.WhenAll(lookups);

        Assert.All(found, m => Assert.Equal("org-acme", m?.OrganizationId));
        Assert.Equal(1, _orgs.ListCalls);
    }

    // ----- judging (D-3) -----------------------------------------------------------------------

    private async Task<SignInRuleMatch> MatchAsync(OrganizationSignInRules rule, params string[] verified)
    {
        await SeedAsync("org-acme", rule, verified.Length == 0 ? ["acme.test"] : verified);
        return (await FindAsync($"p@{(verified.Length == 0 ? "acme.test" : verified[0])}"))!;
    }

    [Fact]
    public async Task NoRule_IsAllowed()
    {
        var decision = await Service().EvaluateAsync("p@free.test", "password", ct: Ct);
        Assert.Equal(SignInRuleOutcome.Allowed, decision.Outcome);
        Assert.Same(SignInRuleDecision.NoRule, decision);
        Assert.Empty(decision.AllowedMethods);
    }

    [Theory]
    [InlineData("password", SignInRuleOutcome.Allowed)]
    [InlineData("conn-entra", SignInRuleOutcome.Allowed)]
    [InlineData("passkey", SignInRuleOutcome.NotAllowed)]
    [InlineData("conn-other", SignInRuleOutcome.NotAllowed)]
    [InlineData("Password", SignInRuleOutcome.NotAllowed)]
    [InlineData("", SignInRuleOutcome.NotAllowed)]
    public async Task AMethodNotInTheRule_IsNotAllowed(string method, SignInRuleOutcome expected)
    {
        var rule = await MatchAsync(Rule(["password", "conn-entra"]));
        Assert.Equal(expected, SignInRuleService.Judge(rule, method, null, null));
    }

    [Theory]
    [InlineData("tid-1", SignInRuleOutcome.Allowed)]
    [InlineData("TID-2", SignInRuleOutcome.Allowed)]
    [InlineData(" tid-1 ", SignInRuleOutcome.Allowed)]
    [InlineData("tid-3", SignInRuleOutcome.NotManaged)]
    [InlineData("", SignInRuleOutcome.NotManaged)]
    [InlineData(null, SignInRuleOutcome.NotManaged)]
    public async Task ATenantPin_AdmitsOnlyItsTenants_IgnoringCase(string? tid, SignInRuleOutcome expected)
    {
        var rule = await MatchAsync(Rule(["password", "conn-entra", "conn-okta"],
            tenantPins: new() { ["conn-entra"] = ["tid-1", "tid-2"] }));

        Assert.Equal(expected, SignInRuleService.Judge(rule, "conn-entra", tid, null));
        // The pin is the pinned connection's alone.
        Assert.Equal(SignInRuleOutcome.Allowed, SignInRuleService.Judge(rule, "conn-okta", tid, null));
        Assert.Equal(SignInRuleOutcome.Allowed, SignInRuleService.Judge(rule, "password", null, null));
    }

    [Theory]
    [InlineData("acme.test", SignInRuleOutcome.Allowed)]
    [InlineData("ACME.test.", SignInRuleOutcome.Allowed)]
    [InlineData("acme2.test", SignInRuleOutcome.Allowed)]
    [InlineData("pending.test", SignInRuleOutcome.NotManaged)]
    [InlineData("gmail.com", SignInRuleOutcome.NotManaged)]
    [InlineData("eng.acme.test", SignInRuleOutcome.NotManaged)]
    [InlineData("", SignInRuleOutcome.NotManaged)]
    [InlineData(null, SignInRuleOutcome.NotManaged)]
    public async Task AHostedDomainPin_AdmitsOnlyTheOrganisationsVerifiedDomains(string? hd, SignInRuleOutcome expected)
    {
        await SeedAsync("org-acme", Rule(["conn-google", "conn-other"], hostedDomainPins: ["conn-google"]),
            ["acme.test", "acme2.test"], unverified: ["pending.test"]);
        var rule = (await FindAsync("p@acme.test"))!;

        Assert.Equal(expected, SignInRuleService.Judge(rule, "conn-google", null, hd));
        Assert.Equal(SignInRuleOutcome.Allowed, SignInRuleService.Judge(rule, "conn-other", null, hd));
    }

    [Fact]
    public async Task BothPins_MustHold()
    {
        var rule = await MatchAsync(Rule(["conn-x"], tenantPins: new() { ["conn-x"] = ["tid-1"] }, hostedDomainPins: ["conn-x"]));

        Assert.Equal(SignInRuleOutcome.Allowed, SignInRuleService.Judge(rule, "conn-x", "tid-1", "acme.test"));
        Assert.Equal(SignInRuleOutcome.NotManaged, SignInRuleService.Judge(rule, "conn-x", "tid-1", null));
        Assert.Equal(SignInRuleOutcome.NotManaged, SignInRuleService.Judge(rule, "conn-x", null, "acme.test"));
        // A method not allowed is NotAllowed before any pin is read.
        Assert.Equal(SignInRuleOutcome.NotAllowed, SignInRuleService.Judge(rule, "password", "tid-1", "acme.test"));
    }

    [Fact]
    public async Task ATenantPinWithNoTenants_AdmitsNobody()
    {
        var rule = await MatchAsync(Rule(["conn-x"], tenantPins: new() { ["conn-x"] = [] }));
        Assert.Equal(SignInRuleOutcome.NotManaged, SignInRuleService.Judge(rule, "conn-x", "anything", null));
    }

    [Fact]
    public async Task ARuleWithNoMethods_RefusesEverything_WithTheEmptySentence()
    {
        await SeedAsync("org-acme", Rule([]), ["acme.test"]);
        var decision = await Service().EvaluateAsync("p@acme.test", "password", ct: Ct);

        Assert.Equal(SignInRuleOutcome.NotAllowed, decision.Outcome);
        Assert.Empty(decision.AllowedMethods);
        Assert.Equal("Your organization requires you to sign in with a method your organization allows.", decision.ErrorDescription);
    }

    [Fact]
    public async Task AnAllowedSignIn_ReadsNoConnectionStore()
    {
        var oidc = new CountingOidcStore(_oidc);
        await OidcAsync("conn-entra", "Acme Entra");
        await SeedAsync("org-acme", Rule(["password", "conn-entra"]), ["acme.test"]);
        var service = new SignInRuleService(_orgs, oidc, _saml, _tenant, _snapshots);

        var decision = await service.EvaluateAsync("p@acme.test", "conn-entra", ct: Ct);

        Assert.True(decision.IsAllowed);
        Assert.Equal("org-acme", decision.Rule?.OrganizationId);
        Assert.Null(decision.Error);
        Assert.Null(decision.ErrorDescription);
        Assert.Empty(decision.AllowedMethods);
        Assert.Equal(0, oidc.Gets);
    }

    [Fact]
    public async Task NotAllowed_CarriesTheCode_TheSentence_AndTheAllowedMethods()
    {
        await OidcAsync("conn-entra", "Acme Entra");
        await SamlAsync("conn-okta", "Acme Okta");
        await SeedAsync("org-acme", Rule(["conn-entra", "conn-okta"]), ["acme.test"]);

        var decision = await Service().EvaluateAsync("p@acme.test", "password", ct: Ct);

        Assert.False(decision.IsAllowed);
        Assert.Equal(SignInRuleOutcome.NotAllowed, decision.Outcome);
        Assert.Equal("sign_in_method_not_allowed", decision.Error);
        Assert.Equal(SignInRuleService.NotAllowedError, decision.Error);
        Assert.Equal("Your organization requires you to sign in with Acme Entra or Acme Okta.", decision.ErrorDescription);
        Assert.Equal(
            [("conn-entra", "oidc", "Acme Entra"), ("conn-okta", "saml", "Acme Okta")],
            decision.AllowedMethods.Select(m => (m.Id, m.Type, m.Name)));
    }

    [Fact]
    public async Task NotManaged_NamesTheConnectionsAccount()
    {
        await OidcAsync("conn-entra", "Acme Entra");
        await SeedAsync("org-acme", Rule(["conn-entra", "password"], tenantPins: new() { ["conn-entra"] = ["tid-1"] }), ["acme.test"]);

        var decision = await Service().EvaluateAsync("p@acme.test", "conn-entra", tenantId: "tid-other", ct: Ct);

        Assert.Equal(SignInRuleOutcome.NotManaged, decision.Outcome);
        Assert.Equal("sign_in_account_not_managed", decision.Error);
        Assert.Equal(SignInRuleService.NotManagedError, decision.Error);
        Assert.Equal("Your organization requires you to sign in with your organization's Acme Entra account.", decision.ErrorDescription);
        Assert.Equal(["conn-entra", "password"], decision.AllowedMethods.Select(m => m.Id));
    }

    [Fact]
    public async Task NotManaged_ForAConnectionNoLongerStored_NamesItById()
    {
        await SeedAsync("org-acme", Rule(["conn-gone"], hostedDomainPins: ["conn-gone"]), ["acme.test"]);
        var decision = await Service().EvaluateAsync("p@acme.test", "conn-gone", hostedDomain: "gmail.com", ct: Ct);

        Assert.Equal(SignInRuleOutcome.NotManaged, decision.Outcome);
        Assert.Equal("Your organization requires you to sign in with your organization's conn-gone account.", decision.ErrorDescription);
    }

    // ----- the allowed methods, as the lookup and a refusal list them ---------------------------

    [Fact]
    public async Task AllowedMethods_AreConnectionsInTheRulesOrder_ThenPasskey_ThenPassword()
    {
        await OidcAsync("conn-entra", "Acme Entra");
        await SamlAsync("conn-okta", "Acme Okta");
        await OidcAsync("conn-own", "Acme Own", organizationId: "org-acme");
        await SeedAsync("org-acme", Rule(["password", "conn-okta", "passkey", "conn-own", "conn-entra"]), ["acme.test"]);

        var methods = await Service().DescribeAllowedMethodsAsync((await FindAsync("p@acme.test"))!, Ct);

        Assert.Equal(
            [
                ("conn-okta", "saml", "Acme Okta"),
                ("conn-own", "oidc", "Acme Own"),
                ("conn-entra", "oidc", "Acme Entra"),
                ("passkey", "passkey", "Passkey"),
                ("password", "password", "Email and password"),
            ],
            methods.Select(m => (m.Id, m.Type, m.Name)));
    }

    [Fact]
    public async Task ARulesSamlConnection_IsListed_WhenAnotherOrganisationsOidcConnectionHasItsId()
    {
        await OidcAsync("x", "Theirs", organizationId: "org-other");
        await SamlAsync("x", "Ours");
        await SeedAsync("org-acme", Rule(["x"]), ["acme.test"]);

        var methods = await Service().DescribeAllowedMethodsAsync((await FindAsync("p@acme.test"))!, Ct);

        var method = Assert.Single(methods);
        Assert.Equal(("x", SignInMethodOption.Saml, "Ours"), (method.Id, method.Type, method.Name));
    }

    [Fact]
    public async Task AllowedMethods_LeaveOutAConnectionThatIsGone_OrBelongsToAnotherOrganisation()
    {
        await OidcAsync("conn-theirs", "Their Entra", organizationId: "org-other");
        await SamlAsync("conn-theirs-saml", "Their Okta", organizationId: "org-other");
        await OidcAsync("conn-blank", "  ");
        await SeedAsync("org-acme", Rule(["conn-gone", "conn-theirs", "conn-theirs-saml", "conn-blank", "password"]), ["acme.test"]);

        var methods = await Service().DescribeAllowedMethodsAsync((await FindAsync("p@acme.test"))!, Ct);

        Assert.Equal([("conn-blank", "oidc", "conn-blank"), ("password", "password", "Email and password")],
            methods.Select(m => (m.Id, m.Type, m.Name)));
    }

    // ----- the sentences (D-4) -----------------------------------------------------------------

    private static SignInMethodOption Option(string id, string type, string name) => new() { Id = id, Type = type, Name = name };
    private static readonly SignInMethodOption Entra = Option("c1", "oidc", "Acme Entra");
    private static readonly SignInMethodOption Okta = Option("c2", "saml", "Acme Okta");
    private static readonly SignInMethodOption Google = Option("c3", "oidc", "Acme Google");
    private static readonly SignInMethodOption Passkey = Option("passkey", "passkey", "Passkey");
    private static readonly SignInMethodOption Password = Option("password", "password", "Email and password");

    [Fact]
    public void NotAllowedSentences()
    {
        Assert.Equal("Your organization requires you to sign in with Acme Okta.",
            SignInRuleMessages.NotAllowed([Okta]));
        Assert.Equal("Your organization requires you to sign in with Acme Entra or Acme Okta.",
            SignInRuleMessages.NotAllowed([Entra, Okta]));
        Assert.Equal("Your organization requires you to sign in with Acme Entra, Acme Okta or Acme Google.",
            SignInRuleMessages.NotAllowed([Entra, Okta, Google]));
        Assert.Equal("Your organization requires you to sign in with your email and password.",
            SignInRuleMessages.NotAllowed([Password]));
        Assert.Equal("Your organization requires you to sign in with a passkey.",
            SignInRuleMessages.NotAllowed([Passkey]));
        Assert.Equal("Your organization requires you to sign in with a passkey or your email and password.",
            SignInRuleMessages.NotAllowed([Password, Passkey]));
        Assert.Equal("Your organization requires you to sign in with Acme Entra, a passkey or your email and password.",
            SignInRuleMessages.NotAllowed([Password, Entra, Passkey]));
        Assert.Equal("Your organization requires you to sign in with Acme Okta, Acme Entra, a passkey or your email and password.",
            SignInRuleMessages.NotAllowed([Password, Okta, Passkey, Entra]));
        Assert.Equal("Your organization requires you to sign in with a method your organization allows.",
            SignInRuleMessages.NotAllowed([]));
    }

    [Fact]
    public void NotManagedSentence()
    {
        Assert.Equal("Your organization requires you to sign in with your organization's Acme Entra account.",
            SignInRuleMessages.NotManaged("Acme Entra"));
    }

    [Fact]
    public void DomainAndParents_WalksUpTheLabels()
    {
        Assert.Equal(["a.b.c", "b.c", "c"], SignInRuleService.DomainAndParents("a.b.c"));
        Assert.Equal(["localhost"], SignInRuleService.DomainAndParents("localhost"));
        Assert.Equal("eng.acme.test", SignInRuleService.DomainOf("P@Eng.Acme.Test."));
        Assert.Null(SignInRuleService.DomainOf("p@"));
    }

    // ----- fakes -----------------------------------------------------------------------------

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class Tenant(string tenantId, string env) : ITenantContext
    {
        public string TenantId => tenantId;
        public string Issuer => "https://test.authagonal.local";
        public string Env => env;
    }

    private sealed class CountingOrganizationStore(IOrganizationStore inner) : IOrganizationStore
    {
        private int _listCalls;
        private int _getCalls;
        public int ListCalls => Volatile.Read(ref _listCalls);
        public int GetCalls => Volatile.Read(ref _getCalls);
        public bool FailNextList { get; set; }
        public Func<Task>? BeforeList { get; set; }

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _getCalls);
            return inner.GetAsync(organizationId, ct);
        }

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _getCalls);
            return inner.GetBySlugAsync(slug, ct);
        }

        public async Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _listCalls);
            if (BeforeList is { } before)
                await before();
            if (FailNextList)
            {
                FailNextList = false;
                throw new InvalidOperationException("store unavailable");
            }
            return await inner.ListAsync(ct);
        }

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) => inner.UpsertAsync(organization, ct);
        public Task DeleteAsync(string organizationId, CancellationToken ct = default) => inner.DeleteAsync(organizationId, ct);
    }

    private sealed class CountingOidcStore(IOidcProviderStore inner) : IOidcProviderStore
    {
        public int Gets;

        public Task<OidcProviderConfig?> GetAsync(string connectionId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Gets);
            return inner.GetAsync(connectionId, ct);
        }

        public Task<IReadOnlyList<OidcProviderConfig>> GetAllAsync(CancellationToken ct = default) => inner.GetAllAsync(ct);
        public Task<IReadOnlyList<OidcProviderConfig>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default) =>
            inner.ListByOrganizationAsync(organizationId, ct);
        public Task UpsertAsync(OidcProviderConfig config, CancellationToken ct = default) => inner.UpsertAsync(config, ct);
        public Task DeleteAsync(string connectionId, CancellationToken ct = default) => inner.DeleteAsync(connectionId, ct);
    }
}
