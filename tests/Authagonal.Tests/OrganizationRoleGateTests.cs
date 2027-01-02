using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Role-gated scopes at <c>/connect/authorize</c> honour the roles of the active membership of an
/// EXPLICITLY selected organisation, the roles the code's token will carry in <c>roles</c> (D-1).
/// Sits beside <see cref="ScopeRoleGateTests"/>, whose flow it follows.
/// </summary>
public sealed class OrganizationRoleGateTests
{
    private const string Redirect = "https://app.test/callback";
    private const string Staff = "staff-admin";
    private const string OrgA = "org-a", SlugA = "acme", OrgB = "org-b";

    private sealed record Outcome(string[] Scopes, string[] Roles, string? Error);

    private sealed class Setup
    {
        public string[] MembershipRoles { get; init; } = [];
        public string Status { get; init; } = MembershipStatus.Active;
        public string[] UserRoles { get; init; } = [];
        public string[] ScopeAllowedRoles { get; init; } = ["Administrator"];
        public string? OrganizationParam { get; init; }
        public bool InheritOrganization { get; init; }
        public bool RestrictClientToOrgA { get; init; }
        public bool NoMembership { get; init; }
        /// <summary>Roles of a membership in a second organisation, which must never reach a token for the first.</summary>
        public string[]? OtherOrganizationRoles { get; init; }
        /// <summary>Seeds OrgA with a verified exact domain (the test user's, example.com) and AllowAutoMembership set to this value.</summary>
        public bool? AutoMembership { get; init; }
        /// <summary>A SCIM group, with the user in it, mapped to this role (the user is given no direct role).</summary>
        public string? GroupMappedRole { get; init; }
    }

    private static Organization AutoOrganization(bool allowAutoMembership) => new()
    {
        Id = OrgA, Slug = SlugA, DisplayName = "Acme Corporation", Enabled = true,
        RequireMembershipForTokens = true, AllowAutoMembership = allowAutoMembership,
        Domains = [new OrganizationDomain { Domain = "example.com", VerificationToken = "t", CreatedAt = DateTimeOffset.UtcNow, VerifiedAt = DateTimeOffset.UtcNow }],
    };

    private static async Task<Outcome> RunAsync(Setup s)
    {
        await using var f = new AuthagonalTestFactory();
        var http = f.CreateClient(new() { AllowAutoRedirect = false });
        await f.SeedTestDataAsync();
        var user = await f.SeedTestUserAsync();
        await f.ScopeStore.CreateAsync(new Scope { Name = Staff, AllowedRoles = [.. s.ScopeAllowedRoles] });
        var tc = (await f.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        tc.AllowedScopes = [.. tc.AllowedScopes, Staff, StandardScopes.Roles];
        if (s.RestrictClientToOrgA) tc.RestrictedToOrganizationIds = [OrgA];
        await f.ClientStore.UpsertAsync(tc);
        f.OrganizationStore.With(OrgA, SlugA, "Acme Corporation");
        f.OrganizationStore.With(OrgB, "other", "Other");
        if (s.AutoMembership is { } auto) await f.OrganizationStore.ForceAsync(AutoOrganization(auto));
        if (!s.NoMembership) f.OrganizationMembershipStore.With(OrgA, user.Id, s.Status, s.MembershipRoles);
        if (s.OtherOrganizationRoles is not null)
            f.OrganizationMembershipStore.With(OrgB, user.Id, MembershipStatus.Active, s.OtherOrganizationRoles);
        user.Roles = [.. s.UserRoles];
        if (s.GroupMappedRole is { } mapped)
        {
            await f.ScimGroupStore.CreateAsync(new ScimGroup { Id = "grp-1", DisplayName = "Staff", MemberUserIds = [user.Id], CreatedAt = DateTimeOffset.UtcNow });
            await f.ScimGroupRoleMappingStore.SetAsync(new ScimGroupRoleMapping { GroupId = "grp-1", Role = mapped });
        }
        if (s.InheritOrganization) user.OrganizationId = OrgA;
        await f.UserStore.UpdateAsync(user);
        var login = await http.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var url = $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
                  $"&response_type=code&scope={Uri.EscapeDataString($"openid roles {Staff}")}&state=s1&code_challenge={challenge}&code_challenge_method=S256" +
                  (s.OrganizationParam is null ? "" : $"&organization={s.OrganizationParam}");
        var authorize = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var q = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query);
        if (q["code"] is not { } code) return new Outcome([], [], q["error"] ?? "none");

        var token = await http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect,
            ["code_verifier"] = verifier, ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var body = await token.Content.ReadFromJsonAsync<JsonElement>();
        var scopes = body.GetProperty("scope").GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var roles = new List<string>();
        foreach (var name in new[] { "id_token", "access_token" })
            if (body.TryGetProperty(name, out var t) && t.GetString() is { } jwt) roles.AddRange(RolesOf(jwt));
        return new Outcome(scopes, [.. roles.Distinct()], null);
    }

    private static IEnumerable<string> RolesOf(string jwt)
    {
        var p = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
        using var doc = JsonDocument.Parse(Convert.FromBase64String(p));
        if (!doc.RootElement.TryGetProperty("roles", out var r)) yield break;
        if (r.ValueKind == JsonValueKind.Array) foreach (var x in r.EnumerateArray()) yield return x.GetString()!;
        else if (r.ValueKind == JsonValueKind.String) yield return r.GetString()!;
    }

    [Theory]
    [InlineData("Administrator")]
    [InlineData("AccountOwner")]
    public async Task OrganizationParameter_ActiveMembershipRole_KeepsTheGatedScope_AndTheTokenCarriesTheRole(string role)
    {
        var r = await RunAsync(new Setup { MembershipRoles = [role], ScopeAllowedRoles = [role], OrganizationParam = SlugA });
        Assert.Contains(Staff, r.Scopes);
        Assert.Contains(role, r.Roles);
    }

    [Fact]
    public async Task ScimGroupMappedRole_KeepsTheGatedScope_AsTheTokenCarriesTheRole()
    {
        var r = await RunAsync(new Setup { GroupMappedRole = "Administrator", OrganizationParam = SlugA });
        Assert.Null(r.Error);
        Assert.Contains(Staff, r.Scopes);
        Assert.Contains("Administrator", r.Roles);
    }

    [Fact]
    public async Task ScimGroupMappedRole_WithNoOrganisationSelected_LeavesTheGateOnTheAccountsOwnRoles()
    {
        var r = await RunAsync(new Setup { GroupMappedRole = "Administrator", NoMembership = true });
        Assert.Null(r.Error);
        Assert.DoesNotContain(Staff, r.Scopes);
    }

    /// <summary>
    /// A device client restricted to one organisation: the token exchange selects that organisation, so the
    /// token carries the member's membership roles, and the approval gates must grant the same scope.
    /// </summary>
    private static async Task<(HttpStatusCode Approve, string[] Scopes, string[] Roles)> RunDeviceAsync(
        string[] membershipRoles, bool approveOnly = false, string[]? groupRoles = null,
        Func<AuthagonalTestFactory, AuthUser, Task>? seed = null, bool restrictToOrgA = true)
    {
        await using var f = new AuthagonalTestFactory();
        var http = f.CreateClient(new() { AllowAutoRedirect = false });
        await f.SeedTestDataAsync();
        var user = await f.SeedTestUserAsync();
        await f.ScopeStore.CreateAsync(new Scope { Name = Staff, AllowedRoles = ["Administrator"] });
        var dc = (await f.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        dc.AllowedGrantTypes = ["client_credentials", GrantTypes.DeviceCode];
        dc.AllowedScopes = ["openid", Staff, StandardScopes.Roles];
        if (restrictToOrgA) dc.RestrictedToOrganizationIds = [OrgA];
        await f.ClientStore.UpsertAsync(dc);
        f.OrganizationStore.With(OrgA, SlugA, "Acme Corporation");
        f.OrganizationMembershipStore.With(OrgA, user.Id, MembershipStatus.Active, membershipRoles);
        if (seed is not null) await seed(f, user);
        await ((IOrganizationMembershipStore)f.OrganizationMembershipStore).SetGroupRolesAsync(OrgA, user.Id, groupRoles ?? [], DateTimeOffset.UtcNow);
        var login = await http.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var codes = await http.PostAsync("/connect/deviceauthorization", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.AdminClientId, ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            ["scope"] = $"openid roles {Staff}",
        }));
        Assert.Equal(HttpStatusCode.OK, codes.StatusCode);
        var cj = await codes.Content.ReadFromJsonAsync<JsonElement>();
        var info = await http.GetAsync($"/api/auth/device/info?user_code={Uri.EscapeDataString(cj.GetProperty("user_code").GetString()!)}");
        Assert.Equal(HttpStatusCode.OK, info.StatusCode);
        var infoScopes = (await info.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("scopes").EnumerateArray().Select(x => x.GetString()!).ToArray();

        var approve = await http.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = cj.GetProperty("user_code").GetString()! }));
        if (approve.StatusCode != HttpStatusCode.OK) return (approve.StatusCode, infoScopes, []);

        var token = await http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode, ["device_code"] = cj.GetProperty("device_code").GetString()!,
            ["client_id"] = AuthagonalTestFactory.AdminClientId, ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var body = await token.Content.ReadFromJsonAsync<JsonElement>();
        var scopes = body.GetProperty("scope").GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var roles = new List<string>();
        foreach (var name in new[] { "id_token", "access_token" })
            if (body.TryGetProperty(name, out var t) && t.GetString() is { } jwt) roles.AddRange(RolesOf(jwt));
        return (approve.StatusCode, scopes, [.. infoScopes.Concat(roles).Distinct()]);
    }

    [Fact]
    public async Task DeviceClientRestrictedToOneOrganisation_MembershipRole_KeepsTheGatedScope_AtInfoAndApproval()
    {
        var (status, scopes, seen) = await RunDeviceAsync(["Administrator"]);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(Staff, scopes);
        Assert.Contains("Administrator", seen);
        Assert.Contains(Staff, seen); // the info screen offered it too
    }

    /// <summary>The same when the person's groups in the organisation give the role.</summary>
    [Fact]
    public async Task DeviceClientRestrictedToOneOrganisation_RoleGivenByAGroup_KeepsTheGatedScope_AtInfoAndApproval()
    {
        var (status, scopes, seen) = await RunDeviceAsync(["Member"], groupRoles: ["Administrator"]);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(Staff, scopes);
        Assert.Contains("Administrator", seen);
        Assert.Contains(Staff, seen); // the info screen offered it too
    }

    [Fact]
    public async Task DeviceClientRestrictedToOneOrganisation_MemberRole_StillDropsTheAdministratorScope()
    {
        var (status, scopes, _) = await RunDeviceAsync(["Member"]);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(Staff, scopes);
    }

    /// <summary>A group holding <paramref name="member"/> (or else the user), which the tenant's mapping gives the Administrator role.</summary>
    private static Func<AuthagonalTestFactory, AuthUser, Task> MappedGroup(string? owner = null, string? member = null) =>
        async (f, user) =>
        {
            await f.ScimGroupStore.CreateAsync(new ScimGroup { Id = "grp-1", DisplayName = "Staff", OrganizationId = owner, MemberUserIds = [member ?? user.Id], CreatedAt = DateTimeOffset.UtcNow });
            await f.ScimGroupRoleMappingStore.SetAsync(new ScimGroupRoleMapping { GroupId = "grp-1", Role = "Administrator" });
        };

    /// <summary>The same when the tenant's mapping of a SCIM group gives the role, as at authorize.</summary>
    [Fact]
    public async Task DeviceClientRestrictedToOneOrganisation_ScimGroupMappedRole_KeepsTheGatedScope_AtInfoAndApproval()
    {
        var (status, scopes, seen) = await RunDeviceAsync(["Member"], seed: MappedGroup());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(Staff, scopes);
        Assert.Contains("Administrator", seen);
        Assert.Contains(Staff, seen); // the info screen offered it too
    }

    [Fact]
    public async Task DeviceClientWithNoOrganisationSelected_ScimGroupMappedRole_LeavesTheGatesOnTheAccountsOwnRoles()
    {
        var (status, scopes, seen) = await RunDeviceAsync(["Member"], seed: MappedGroup(), restrictToOrgA: false);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(Staff, scopes);
        Assert.DoesNotContain(Staff, seen);
    }

    /// <summary>A mapping the token does not read: an organisation's own group, and a group the person is not in.</summary>
    [Theory]
    [InlineData("organization:" + OrgA, null)]
    [InlineData(null, "somebody-else")]
    public async Task DeviceClientRestrictedToOneOrganisation_MappedRoleTheTokenDoesNotCarry_StillDropsTheScope(string? owner, string? member)
    {
        var (status, scopes, seen) = await RunDeviceAsync(["Member"], seed: MappedGroup(owner, member));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(Staff, scopes);
        Assert.DoesNotContain(Staff, seen); // nor did the info screen offer it
        Assert.DoesNotContain("Administrator", seen);
    }

    [Fact]
    public async Task OrganizationParameter_ById_KeepsTheGatedScope()
    {
        var r = await RunAsync(new Setup { MembershipRoles = ["Administrator"], OrganizationParam = OrgA });
        Assert.Contains(Staff, r.Scopes);
    }

    [Fact]
    public async Task SingleEntryClientRestriction_ActiveMembershipRole_KeepsTheGatedScope()
    {
        var r = await RunAsync(new Setup { MembershipRoles = ["Administrator"], RestrictClientToOrgA = true });
        Assert.Contains(Staff, r.Scopes);
        Assert.Contains("Administrator", r.Roles);
    }

    [Fact]
    public async Task MemberRole_DoesNotUnlockAnAdministratorScope_ButStillSignsInWithTheRole()
    {
        var r = await RunAsync(new Setup { MembershipRoles = ["Member"], OrganizationParam = SlugA });
        Assert.DoesNotContain(Staff, r.Scopes);
        Assert.Contains("openid", r.Scopes);
        Assert.Contains("Member", r.Roles);
    }

    [Fact]
    public async Task AccountOwnRoles_StillCount_AlongsideTheMembershipRoles()
    {
        var r = await RunAsync(new Setup { UserRoles = ["Administrator"], MembershipRoles = ["Member"], OrganizationParam = SlugA });
        Assert.Contains(Staff, r.Scopes);
        Assert.Contains("Member", r.Roles);
        Assert.Contains("Administrator", r.Roles);
    }

    [Fact]
    public async Task NoOrganizationSelected_TheGateIsAsAtTheBase()
    {
        var r = await RunAsync(new Setup { MembershipRoles = ["Administrator"] });
        Assert.DoesNotContain(Staff, r.Scopes);
        Assert.DoesNotContain("Administrator", r.Roles);
    }

    [Fact]
    public async Task NoOrganizationSelected_AccountRoleStillUnlocks()
    {
        var r = await RunAsync(new Setup { UserRoles = ["Administrator"] });
        Assert.Contains(Staff, r.Scopes);
    }

    [Fact]
    public async Task OrganizationOnlyInheritedFromTheAccount_ContributesNoRoleToTheGate()
    {
        var r = await RunAsync(new Setup { MembershipRoles = ["Administrator"], InheritOrganization = true });
        Assert.DoesNotContain(Staff, r.Scopes);
        Assert.DoesNotContain("Administrator", r.Roles);
    }

    [Theory]
    [InlineData(MembershipStatus.Invited)]
    [InlineData(MembershipStatus.Suspended)]
    public async Task InvitedOrSuspendedMembership_AddsNoRole(string status)
    {
        // RequireMembershipForTokens is on, so the request itself is refused; either way no role reaches a gate or a token.
        var r = await RunAsync(new Setup { MembershipRoles = ["Administrator"], Status = status, OrganizationParam = SlugA });
        Assert.DoesNotContain(Staff, r.Scopes);
        Assert.DoesNotContain("Administrator", r.Roles);
    }

    [Fact]
    public async Task InvitedMembershipWithRole_ThatWillAutoJoin_KeepsTheGatedScope_AndTheTokenCarriesTheRole()
    {
        var r = await RunAsync(new Setup
        {
            MembershipRoles = ["Administrator"], Status = MembershipStatus.Invited,
            AutoMembership = true, OrganizationParam = SlugA,
        });
        Assert.Null(r.Error);
        Assert.Contains(Staff, r.Scopes);
        Assert.Contains("Administrator", r.Roles);
    }

    [Fact]
    public async Task InvitedMembershipWithRole_WithoutAutoMembership_DropsTheGatedScope()
    {
        var r = await RunAsync(new Setup
        {
            MembershipRoles = ["Administrator"], Status = MembershipStatus.Invited,
            AutoMembership = false, OrganizationParam = SlugA,
        });
        Assert.DoesNotContain(Staff, r.Scopes);
        Assert.DoesNotContain("Administrator", r.Roles);
    }

    [Fact]
    public async Task NoMembershipAtAll_AddsNoRole()
    {
        var r = await RunAsync(new Setup { NoMembership = true, OrganizationParam = SlugA });
        Assert.DoesNotContain(Staff, r.Scopes);
    }

    [Fact]
    public async Task ARoleHeldInAnotherOrganization_DoesNotReachThisOnesGate()
    {
        var r = await RunAsync(new Setup { MembershipRoles = ["Member"], OtherOrganizationRoles = ["Administrator"], OrganizationParam = SlugA });
        Assert.DoesNotContain(Staff, r.Scopes);
        Assert.DoesNotContain("Administrator", r.Roles);
    }

    [Fact]
    public async Task ReservedPrefixRole_IsStrippedBeforeTheGate()
    {
        var r = await RunAsync(new Setup { MembershipRoles = ["tenant:admin"], ScopeAllowedRoles = ["tenant:admin"], OrganizationParam = SlugA });
        Assert.DoesNotContain(Staff, r.Scopes);
        Assert.DoesNotContain("tenant:admin", r.Roles);
    }

    // ---- the read-only lookup the gate uses ----

    private static (OrganizationSelector Selector, WritableOrganizationStore Orgs, WritableOrganizationMembershipStore Members) Peeker()
    {
        var orgs = new WritableOrganizationStore().With(OrgA, SlugA, "Acme");
        var members = new WritableOrganizationMembershipStore().With(OrgA, "u1", MembershipStatus.Active, "Administrator", "tenant:admin");
        return (new OrganizationSelector(orgs, members, NullLogger<OrganizationSelector>.Instance), orgs, members);
    }

    private static AuthUser U() => new() { Id = "u1", Email = "u@x.test", NormalizedEmail = "U@X.TEST" };

    [Fact]
    public async Task Peek_ConnectionOrganization_ReturnsGrantableRoles_WithReservedPrefixStripped()
    {
        var (sel, _, _) = Peeker();
        Assert.Equal(["Administrator"], await sel.PeekGrantableRolesAsync(U(), null, null, connectionOrganizationId: OrgA));
    }

    [Fact]
    public async Task Peek_Parameter_ByRestriction_AndNoSelection()
    {
        var (sel, _, _) = Peeker();
        Assert.Equal(["Administrator"], await sel.PeekGrantableRolesAsync(U(), null, SlugA));
        var restricted = new OAuthClient { ClientId = "c", RestrictedToOrganizationIds = [OrgA] };
        Assert.Equal(["Administrator"], await sel.PeekGrantableRolesAsync(U(), restricted, null));
        Assert.Empty(await sel.PeekGrantableRolesAsync(U(), null, null));
        var inherited = U(); inherited.OrganizationId = OrgA;
        Assert.Empty(await sel.PeekGrantableRolesAsync(inherited, null, null));
    }

    [Fact]
    public async Task Peek_AddsNothing_WhenUnresolvable_Disabled_NotPermitted_Mismatched_OrNotActive()
    {
        var (sel, orgs, members) = Peeker();
        Assert.Empty(await sel.PeekGrantableRolesAsync(U(), null, "nope"));
        Assert.Empty(await sel.PeekGrantableRolesAsync(U(), null, null, connectionOrganizationId: "gone"));
        // the connection's organisation and a parameter naming another one: refused later, no role here
        orgs.With(OrgB, "other", "Other");
        Assert.Empty(await sel.PeekGrantableRolesAsync(U(), null, "other", connectionOrganizationId: OrgA));
        var elsewhere = new OAuthClient { ClientId = "c", RestrictedToOrganizationIds = [OrgB] };
        Assert.Empty(await sel.PeekGrantableRolesAsync(U(), elsewhere, SlugA));
        members.With(OrgA, "u1", MembershipStatus.Suspended, "Administrator");
        Assert.Empty(await sel.PeekGrantableRolesAsync(U(), null, SlugA));
        members.With(OrgA, "u1", MembershipStatus.Active, "Administrator");
        orgs.With(OrgA, SlugA, "Acme", enabled: false);
        Assert.Empty(await sel.PeekGrantableRolesAsync(U(), null, SlugA));
    }

    [Fact]
    public async Task Peek_CountsTheRolesOfAnInvitationAnAutoJoinWillAccept_AndWritesNothing()
    {
        var orgs = new WritableOrganizationStore();
        await orgs.ForceAsync(AutoOrganization(true));
        var members = new WritableOrganizationMembershipStore().With(OrgA, "u1", MembershipStatus.Invited, "Administrator");
        var sel = new OrganizationSelector(orgs, members, NullLogger<OrganizationSelector>.Instance);
        var user = U(); user.Email = "u@example.com"; user.EmailConfirmed = true;
        Assert.Equal(["Administrator"], await sel.PeekGrantableRolesAsync(user, null, SlugA));
        var row = await members.GetAsync(OrgA, "u1");
        Assert.Equal(MembershipStatus.Invited, row!.Status);
        Assert.Null(row.JoinedAt);
    }

    [Fact]
    public async Task Peek_NeverWrites_EvenWhenAutoMembershipWouldJoin()
    {
        var orgs = new WritableOrganizationStore();
        await orgs.ForceAsync(new Organization
        {
            Id = OrgA, Slug = SlugA, DisplayName = "Acme", Enabled = true, AllowAutoMembership = true,
            Domains = [new OrganizationDomain { Domain = "x.test", VerificationToken = "t", CreatedAt = DateTimeOffset.UtcNow, VerifiedAt = DateTimeOffset.UtcNow }],
        });
        var members = new WritableOrganizationMembershipStore();
        var sel = new OrganizationSelector(orgs, members, NullLogger<OrganizationSelector>.Instance);
        var user = U(); user.EmailConfirmed = true;
        Assert.Empty(await sel.PeekGrantableRolesAsync(user, null, SlugA));
        Assert.Null(await members.GetAsync(OrgA, "u1"));
    }

    // ---- the base's behaviour before consent, kept (QA scenarios S1, S3, S4) ----

    private static async Task<(AuthagonalTestFactory F, HttpClient Http, AuthUser User)> StartConsentAsync()
    {
        var f = new AuthagonalTestFactory();
        var http = f.CreateClient(new() { AllowAutoRedirect = false });
        await f.SeedTestDataAsync();
        var user = await f.SeedTestUserAsync();
        var tc = (await f.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        tc.RequireConsent = true;
        await f.ClientStore.UpsertAsync(tc);
        await f.OrganizationStore.ForceAsync(new Organization
        {
            Id = OrgA, Slug = SlugA, DisplayName = "Acme", Enabled = true, RequireMembershipForTokens = true,
            AllowAutoMembership = true, CreatedAt = DateTimeOffset.UtcNow,
            Domains = [new OrganizationDomain { Domain = "example.com", VerificationToken = "t", CreatedAt = DateTimeOffset.UtcNow.AddDays(-1), VerifiedAt = DateTimeOffset.UtcNow.AddDays(-1) }],
        });
        var login = await http.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return (f, http, user);
    }

    private static string ConsentUrl(string org, string extra = "")
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
               $"&response_type=code&scope=openid&state=s1&code_challenge={challenge}&code_challenge_method=S256&organization={org}{extra}";
    }

    [Fact]
    public async Task S1_ConsentRedirect_OnTheFirstLeg_WritesNoAutoJoinMembership()
    {
        var (f, http, user) = await StartConsentAsync();
        await using var _ = f;
        var r = await http.GetAsync(ConsentUrl(SlugA));
        Assert.Contains("/consent", r.Headers.Location!.ToString());
        Assert.Null(await f.OrganizationMembershipStore.GetAsync(OrgA, user.Id));
    }

    [Fact]
    public async Task S3_UnknownOrganization_OnAConsentClient_RedirectsToConsentFirst()
    {
        var (f, http, _) = await StartConsentAsync();
        await using var _f = f;
        var r = await http.GetAsync(ConsentUrl("nope"));
        Assert.Contains("/consent", r.Headers.Location!.ToString());
    }

    [Fact]
    public async Task S4_UnknownOrganization_WithPromptNone_OnAConsentClient_IsConsentRequired()
    {
        var (f, http, _) = await StartConsentAsync();
        await using var _f = f;
        var r = await http.GetAsync(ConsentUrl("nope", "&prompt=none"));
        Assert.Equal("consent_required", HttpUtility.ParseQueryString(r.Headers.Location!.Query)["error"]);
    }
}
