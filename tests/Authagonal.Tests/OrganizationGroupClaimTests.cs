using System.Net;
using System.Net.Http.Headers;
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

namespace Authagonal.Tests;

/// <summary>
/// What an organisation's own groups are worth in a token and at userinfo: named only in one issued for that
/// organisation, giving their roles only there, and never read by the tenant's own mapping of groups to roles.
/// </summary>
public sealed class OrganizationGroupClaimTests : IAsyncLifetime
{
    private const string Redirect = "https://app.test/callback";
    private const string Staff = "staff-admin";
    private const string OrgA = "org-a", OrgB = "org-b";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _http = null!;
    private AuthUser _user = null!;

    public async Task InitializeAsync()
    {
        _http = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _user = await _factory.SeedTestUserAsync();
        await _factory.ScopeStore.CreateAsync(new Scope { Name = Staff, AllowedRoles = ["Administrator"] });
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedScopes = [.. client.AllowedScopes, Staff, StandardScopes.Roles, StandardScopes.Groups];
        client.IncludeGroupsInTokens = true;
        await _factory.ClientStore.UpsertAsync(client);

        foreach (var (id, slug) in new[] { (OrgA, "acme"), (OrgB, "labs") })
        {
            _factory.OrganizationStore.With(id, slug, slug);
            _factory.OrganizationMembershipStore.With(id, _user.Id, MembershipStatus.Active, "Member");
        }
        await ((IOrganizationMembershipStore)_factory.OrganizationMembershipStore).SetGroupRolesAsync(OrgA, _user.Id, ["Administrator"], DateTimeOffset.UtcNow);

        await GroupAsync("Tenant staff", null, "Operator");
        await GroupAsync("Directory staff", "hr", "Clerk");
        await GroupAsync("Acme reviewers", $"organization:{OrgA}", "Superuser");
        await GroupAsync("Labs reviewers", $"organization:{OrgB}", "Superuser");
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>A group the user is in, which somebody has also put in the tenant's own mapping.</summary>
    private async Task GroupAsync(string name, string? owner, string mappedRole)
    {
        await _factory.ScimGroupStore.CreateAsync(new ScimGroup
        {
            Id = name, DisplayName = name, OrganizationId = owner, MemberUserIds = [_user.Id], CreatedAt = DateTimeOffset.UtcNow,
        });
        await _factory.ScimGroupRoleMappingStore.SetAsync(new ScimGroupRoleMapping { GroupId = name, Role = mappedRole });
    }

    private async Task<(string[] Scopes, string[] Roles, string[] Groups, string AccessToken)> SignInAsync(string? organization)
    {
        var login = await _http.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var verifier = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var authorize = await _http.GetAsync($"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&response_type=code&scope={Uri.EscapeDataString($"openid roles groups {Staff}")}&state=s1&code_challenge={challenge}&code_challenge_method=S256" +
            (organization is null ? "" : $"&organization={organization}"));
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"];
        Assert.NotNull(code);

        var token = await _http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect,
            ["code_verifier"] = verifier, ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var body = await token.Content.ReadFromJsonAsync<JsonElement>();
        var access = body.GetProperty("access_token").GetString()!;
        var claims = Claims(access);
        return (body.GetProperty("scope").GetString()!.Split(' '), Values(claims, "roles"), Values(claims, "groups"), access);
    }

    private static JsonElement Claims(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        return JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '='))).RootElement;
    }

    private static string[] Values(JsonElement claims, string name) =>
        !claims.TryGetProperty(name, out var claim) ? []
        : claim.ValueKind == JsonValueKind.Array ? [.. claim.EnumerateArray().Select(value => value.GetString()!).Order(StringComparer.Ordinal)]
        : [claim.GetString()!];

    private async Task<string[]> AtUserinfoAsync(string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var claims = await response.Content.ReadFromJsonAsync<JsonElement>();
        return claims.TryGetProperty("groups", out var groups)
            ? [.. groups.EnumerateArray().Select(group => group.GetProperty("name").GetString()!).Order(StringComparer.Ordinal)]
            : [];
    }

    [Fact]
    public async Task ATokenForTheOrganisation_NamesItsGroups_AndCarriesTheRolesTheyGive()
    {
        var token = await SignInAsync("acme");

        Assert.Equal(["Acme reviewers", "Directory staff", "Tenant staff"], token.Groups);
        // Its own mapping, through the membership. The tenant's reads the other two groups and not this one.
        Assert.Equal(["Administrator", "Clerk", "Member", "Operator"], token.Roles);
        Assert.Contains(Staff, token.Scopes);
        Assert.Equal(token.Groups, await AtUserinfoAsync(token.AccessToken));

        // Userinfo is asked later, and a suspended person's place in the group is kept but not shown.
        _factory.OrganizationMembershipStore.With(OrgA, _user.Id, MembershipStatus.Suspended, "Member");
        Assert.Equal(["Directory staff", "Tenant staff"], await AtUserinfoAsync(token.AccessToken));
    }

    [Theory]
    [InlineData("labs", new[] { "Directory staff", "Labs reviewers", "Tenant staff" }, new[] { "Clerk", "Member", "Operator" })]
    [InlineData(null, new[] { "Directory staff", "Tenant staff" }, new[] { "Clerk", "Operator" })]
    public async Task AnyOtherToken_KnowsNothingOfThem(string? organization, string[] groups, string[] roles)
    {
        var token = await SignInAsync(organization);

        Assert.Equal(groups, token.Groups);
        Assert.Equal(roles, token.Roles);
        Assert.DoesNotContain(Staff, token.Scopes);
        Assert.Equal(groups, await AtUserinfoAsync(token.AccessToken));
    }

    [Fact]
    public async Task AGroupBeingDeleted_IsNamedNowhere_AndTheOthersStillAre()
    {
        var earlier = await SignInAsync("acme");
        Assert.Contains("Acme reviewers", earlier.Groups);

        // How a deletion leaves the group until every provisioning app has confirmed it.
        var group = (await _factory.ScimGroupStore.GetAsync("Acme reviewers"))!;
        group.Unconfirmed = new() { Changes = [new() { At = DateTimeOffset.UtcNow, Deleted = true }] };
        await _factory.ScimGroupStore.UpdateAsync(group);

        Assert.Equal(["Directory staff", "Tenant staff"], await AtUserinfoAsync(earlier.AccessToken));
        Assert.Equal(["Directory staff", "Tenant staff"], (await SignInAsync("acme")).Groups);
    }

    [Fact]
    public async Task ATenantMappingOfAnOrganisationsGroup_OpensNoGatedScope()
    {
        await _factory.ScimGroupRoleMappingStore.SetAsync(new ScimGroupRoleMapping { GroupId = "Labs reviewers", Role = "Administrator" });
        Assert.DoesNotContain(Staff, (await SignInAsync("labs")).Scopes);
        Assert.DoesNotContain(Staff, (await SignInAsync(null)).Scopes);

        await _factory.ScimGroupRoleMappingStore.SetAsync(new ScimGroupRoleMapping { GroupId = "Tenant staff", Role = "Administrator" });
        Assert.Contains(Staff, (await SignInAsync("labs")).Scopes);
        // With no organisation selected the gate reads the account's own roles alone.
        Assert.DoesNotContain(Staff, (await SignInAsync(null)).Scopes);
    }

    [Theory]
    [InlineData(MembershipStatus.Active, true)]
    [InlineData(MembershipStatus.Suspended, false)]
    [InlineData(MembershipStatus.Invited, false)]
    [InlineData(null, false)]
    public async Task AnOrganisationsGroups_AreNamedWhileTheMembershipIsActive(string? status, bool named)
    {
        await _factory.OrganizationMembershipStore.DeleteAsync(OrgA, _user.Id);
        if (status is not null)
            _factory.OrganizationMembershipStore.With(OrgA, _user.Id, status);

        var groups = await OrganizationGroups.ForTokenAsync(
            await _factory.ScimGroupStore.GetGroupsByUserIdAsync(_user.Id), _user.Id, OrgA, _factory.OrganizationMembershipStore, default);

        Assert.Equal(named, groups.Any(group => group.Id == "Acme reviewers"));
        Assert.Equal(named ? 3 : 2, groups.Count);
    }
}
