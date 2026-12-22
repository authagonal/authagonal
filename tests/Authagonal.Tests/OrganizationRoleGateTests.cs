using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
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
    }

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
        if (!s.NoMembership) f.OrganizationMembershipStore.With(OrgA, user.Id, s.Status, s.MembershipRoles);
        if (s.OtherOrganizationRoles is not null)
            f.OrganizationMembershipStore.With(OrgB, user.Id, MembershipStatus.Active, s.OtherOrganizationRoles);
        user.Roles = [.. s.UserRoles];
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

    [Fact]
    public async Task SelectOnce_AnswersOnce_ForTheConnectionOrganization_AndNotAgainAfterTheMembershipChanges()
    {
        var orgs = new WritableOrganizationStore().With(OrgA, SlugA, "Acme");
        var members = new WritableOrganizationMembershipStore().With(OrgA, "u1", MembershipStatus.Active, ["Administrator"]);
        var selector = new OrganizationSelector(orgs, members, NullLogger<OrganizationSelector>.Instance);
        var user = new AuthUser { Id = "u1", Email = "u@x.test", NormalizedEmail = "U@X.TEST" };

        var first = await selector.SelectOnceAsync(user, null, null, connectionOrganizationId: OrgA);
        Assert.True(first.ExplicitlySelected);
        Assert.Equal(["Administrator"], first.MembershipRoles);

        members.With(OrgA, "u1", MembershipStatus.Suspended, ["Administrator"]);
        var second = await selector.SelectOnceAsync(user, null, null, connectionOrganizationId: OrgA);
        Assert.Same(first, second);
    }
}
