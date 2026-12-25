using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// The account's <c>OrganizationId</c> tag against the membership row for the same organisation: a
/// suspended or removed membership outranks the tag; a tag with no membership row behind it does not
/// need one.
/// </summary>
public sealed class OrganizationTagMembershipTests : IAsyncLifetime
{
    private const string OrgId = "org-acme";
    private const string Email = "member@acme.test";
    private const string Password = "Test1234!";
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
        _factory.OrganizationStore.With(OrgId, "acme", "Acme Corporation");
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task ClearingTheField_OfAnAccountDeletedMeanwhile_Completes()
    {
        var user = await TaggedMemberAsync();

        await OrganizationOperations.ClearTagAsync(
            _factory.OrganizationStore, DeletedBeforeUpdate.Wrap(_factory.UserStore, user.Id), _factory.OrganizationMembershipStore,
            OrgId, user.Id, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        Assert.Null(await _factory.UserStore.GetAsync(user.Id));
    }

    [Fact]
    public async Task ASuspendedMember_IsNotGivenTheTaggedOrganization_AtSignIn()
    {
        var user = await TaggedMemberAsync();
        await SuspendAsync(user.Id);

        var tokens = await SignInAndRedeemAsync();

        AssertOrganization(tokens, expected: null);
    }

    [Fact]
    public async Task ASuspendedMember_IsNotGivenTheTaggedOrganization_OnRefresh()
    {
        var user = await TaggedMemberAsync();
        var tokens = await SignInAndRedeemAsync();
        AssertOrganization(tokens, expected: OrgId);
        await SuspendAsync(user.Id);

        var refreshed = await RefreshAsync(tokens);

        AssertOrganization(refreshed, expected: null);
    }

    [Fact]
    public async Task ARemovedMember_IsNotGivenTheTaggedOrganization_AtSignIn()
    {
        var user = await TaggedMemberAsync();
        await RemoveAsync(user.Id);

        var tokens = await SignInAndRedeemAsync();

        AssertOrganization(tokens, expected: null);
    }

    [Fact]
    public async Task ARemovedMember_IsNotGivenTheTaggedOrganization_OnRefresh()
    {
        var user = await TaggedMemberAsync();
        var tokens = await SignInAndRedeemAsync();
        AssertOrganization(tokens, expected: OrgId);
        await RemoveAsync(user.Id);

        var refreshed = await RefreshAsync(tokens);

        AssertOrganization(refreshed, expected: null);
    }

    [Fact]
    public async Task AMemberTheDirectoryRemoves_IsNotGivenTheTaggedOrganization()
    {
        // The member's address is in a domain the organization has verified.
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = OrgId,
            Slug = "acme",
            DisplayName = "Acme Corporation",
            CreatedAt = DateTimeOffset.UtcNow,
            Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
        });
        var user = await TaggedMemberAsync();
        var tokens = await SignInAndRedeemAsync();
        AssertOrganization(tokens, expected: OrgId);

        await DirectoryRemovesAsync(user.Id);

        AssertOrganization(await RefreshAsync(tokens), expected: null);
        AssertOrganization(await SignInAndRedeemAsync(), expected: null);
        Assert.Null((await _factory.UserStore.GetAsync(user.Id))!.OrganizationId);
    }

    [Fact]
    public async Task ATaggedAccountThatNeverHadAMembership_KeepsItsOrganization()
    {
        await TaggedUserAsync();

        var tokens = await SignInAndRedeemAsync();
        var refreshed = await RefreshAsync(tokens);

        AssertOrganization(tokens, expected: OrgId);
        AssertOrganization(refreshed, expected: OrgId);
    }

    [Fact]
    public async Task AnActiveMember_KeepsItsOrganization()
    {
        await TaggedMemberAsync();

        var tokens = await SignInAndRedeemAsync();
        var refreshed = await RefreshAsync(tokens);

        AssertOrganization(tokens, expected: OrgId);
        AssertOrganization(refreshed, expected: OrgId);
    }

    [Fact]
    public async Task RemovingAMembership_LeavesATagNamingAnotherOrganization()
    {
        var user = await TaggedUserAsync();
        _factory.OrganizationStore.With("org-beta", "beta", "Beta Industries");
        _factory.OrganizationMembershipStore.With("org-beta", user.Id);

        await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/org-beta/members/{user.Id}");

        Assert.Equal(OrgId, (await _factory.UserStore.GetAsync(user.Id))!.OrganizationId);
    }

    [Fact]
    public async Task DeletingAnOrganization_ClearsTheTagOfItsMembers()
    {
        var user = await TaggedMemberAsync();

        await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{OrgId}");

        Assert.Null((await _factory.UserStore.GetAsync(user.Id))!.OrganizationId);
        AssertOrganization(await SignInAndRedeemAsync(), expected: null);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private async Task<AuthUser> TaggedUserAsync()
    {
        var user = await _factory.SeedTestUserAsync(Email, Password);
        user.OrganizationId = OrgId;
        await _factory.UserStore.UpdateAsync(user);
        return user;
    }

    private async Task<AuthUser> TaggedMemberAsync()
    {
        var user = await TaggedUserAsync();
        _factory.OrganizationMembershipStore.With(OrgId, user.Id);
        return user;
    }

    private Task SuspendAsync(string userId) => AdminAsync(HttpMethod.Put,
        $"/api/v1/organizations/{OrgId}/members/{userId}", new { status = "suspended" });

    private Task RemoveAsync(string userId) => AdminAsync(HttpMethod.Delete,
        $"/api/v1/organizations/{OrgId}/members/{userId}");

    // A SCIM DELETE by the organisation's own directory.
    private async Task DirectoryRemovesAsync(string userId)
    {
        var (_, token) = await _factory.SeedScimClientAsync("directory-acme", OrgId, organizationScoped: true);
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/scim/v2/Users/{userId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _client.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent,
            $"DELETE -> {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task AdminAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await _client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode,
            $"{method} {url} -> {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<JsonElement> SignInAndRedeemAsync()
    {
        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var challenge = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var authorize = await _client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope={Uri.EscapeDataString("openid profile offline_access")}&state=xyz" +
            $"&code_challenge={challenge}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var code = HttpUtility.ParseQueryString(new Uri(authorize.Headers.Location!.ToString()).Query)["code"];
        Assert.NotNull(code);

        return await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code!,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["code_verifier"] = Verifier,
        });
    }

    private Task<JsonElement> RefreshAsync(JsonElement tokens) => TokenAsync(new()
    {
        ["grant_type"] = "refresh_token",
        ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!,
        ["client_id"] = AuthagonalTestFactory.TestClientId,
    });

    private async Task<JsonElement> TokenAsync(Dictionary<string, string> form)
    {
        var response = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(form));
        Assert.True(response.IsSuccessStatusCode,
            $"token -> {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static void AssertOrganization(JsonElement tokens, string? expected)
    {
        foreach (var name in new[] { "id_token", "access_token" })
        {
            var token = new JsonWebToken(tokens.GetProperty(name).GetString()!);
            var organization = token.Claims.FirstOrDefault(c => c.Type == "org_id")?.Value;
            Assert.True(expected == organization,
                $"{name}: expected org_id {expected ?? "(none)"}, got {organization ?? "(none)"}");
        }
    }
}
