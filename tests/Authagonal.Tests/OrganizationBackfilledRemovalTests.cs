using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// An account tagged with a free-text <c>OrganizationId</c> and then migrated by the real backfill: the
/// organisation has a new <c>org_...</c> id while the account keeps the old value.
/// </summary>
public abstract class BackfilledOrganizationTestBase : IAsyncLifetime
{
    protected const string Legacy = "Acme Corp";
    private const string Email = "member@acme.test";
    private const string Password = "Test1234!";
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";

    private protected readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    protected async Task<AuthUser> TaggedUserAsync(string tag = Legacy)
    {
        var user = await _factory.SeedTestUserAsync(Email, Password);
        user.OrganizationId = tag;
        await _factory.UserStore.UpdateAsync(user);
        return user;
    }

    /// <summary>A tagged account after the real backfill, with the organisation it created.</summary>
    protected async Task<(AuthUser User, Organization Organization)> BackfilledMemberAsync()
    {
        var user = await TaggedUserAsync();
        await BackfillAsync();
        var organization = (await _factory.OrganizationStore.GetBySlugAsync("acme-corp"))!;
        Assert.NotNull(await _factory.OrganizationMembershipStore.GetAsync(organization.Id, user.Id));
        return (user, organization);
    }

    protected Task BackfillAsync() =>
        AdminAsync(HttpMethod.Post, "/api/v1/organizations/backfill", new { dryRun = false });

    protected async Task AdminAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await _client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode,
            $"{method} {url} -> {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    protected async Task<JsonElement> SignInAndRedeemAsync()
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

    protected Task<JsonElement> RefreshAsync(JsonElement tokens) => TokenAsync(new()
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

    protected static void AssertOrganization(JsonElement tokens, string? expected)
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

/// <summary>
/// Removing a member of a backfilled organisation takes the legacy tag with it, as removing a member whose
/// tag is the organisation's id does.
/// </summary>
public sealed class OrganizationBackfilledRemovalTests : BackfilledOrganizationTestBase
{
    [Fact]
    public async Task ARemovedMember_GetsNoOrgId_AtSignIn()
    {
        var (user, organization) = await BackfilledMemberAsync();
        await RemoveAsync(organization.Id, user.Id);

        AssertOrganization(await SignInAndRedeemAsync(), expected: null);
    }

    [Fact]
    public async Task ARemovedMember_GetsNoOrgId_OnRefresh()
    {
        var (user, organization) = await BackfilledMemberAsync();
        var tokens = await SignInAndRedeemAsync();
        AssertOrganization(tokens, expected: Legacy);
        await RemoveAsync(organization.Id, user.Id);

        AssertOrganization(await RefreshAsync(tokens), expected: null);
    }

    // The address is in no verified domain of the organisation, so the account keeps the legacy value, which
    // the directory's removal outranks.
    [Fact]
    public async Task AMemberTheDirectoryRemoved_GetsNoOrgId_AtSignIn()
    {
        var (user, organization) = await BackfilledMemberAsync();
        await DirectoryRemovesAsync(organization.Id, user.Id);

        AssertOrganization(await SignInAndRedeemAsync(), expected: null);
    }

    [Fact]
    public async Task AMemberTheDirectoryRemoved_GetsNoOrgId_OnRefresh()
    {
        var (user, organization) = await BackfilledMemberAsync();
        var tokens = await SignInAndRedeemAsync();
        AssertOrganization(tokens, expected: Legacy);
        await DirectoryRemovesAsync(organization.Id, user.Id);

        AssertOrganization(await RefreshAsync(tokens), expected: null);
    }

    [Fact]
    public async Task RunningTheBackfillAgain_DoesNotAddARemovedMemberBack()
    {
        var (user, organization) = await BackfilledMemberAsync();
        await RemoveAsync(organization.Id, user.Id);

        await BackfillAsync();

        Assert.Empty(await _factory.OrganizationMembershipStore.ListByUserAsync(user.Id));
    }

    [Fact]
    public async Task DeletingABackfilledOrganization_ClearsTheLegacyTagOfItsMembers()
    {
        var (user, organization) = await BackfilledMemberAsync();

        await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{organization.Id}");

        Assert.Null((await _factory.UserStore.GetAsync(user.Id))!.OrganizationId);
        AssertOrganization(await SignInAndRedeemAsync(), expected: null);
    }

    /// <summary>
    /// The backfill groups every tag, ids of existing organisations included, so it can make a second
    /// organisation stamped with such an id. Removing that one must not take the account out of the first.
    /// </summary>
    [Fact]
    public async Task DeletingAnOrganizationStampedWithAnotherOrganizationsId_LeavesTheTag()
    {
        _factory.OrganizationStore.With("org-beta", "beta", "Beta Industries");
        var user = await TaggedUserAsync("org-beta");
        await BackfillAsync();
        var duplicate = (await _factory.OrganizationStore.GetBySlugAsync("org-beta-2"))!;

        await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{duplicate.Id}");

        Assert.Equal("org-beta", (await _factory.UserStore.GetAsync(user.Id))!.OrganizationId);
    }

    [Fact]
    public async Task AMemberAddedBackAfterTheOrganizationWasRenamed_GetsItsId()
    {
        // Tagged with the organization's name, which is all that says the tag is its own until it is renamed.
        var organization = new Organization { Id = "org-acme", Slug = "acme", DisplayName = Legacy, CreatedAt = DateTimeOffset.UtcNow };
        await _factory.OrganizationStore.UpsertAsync(organization);
        var user = await TaggedUserAsync();
        await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{organization.Id}/members", new { userId = user.Id });
        await RemoveAsync(organization.Id, user.Id);
        await AdminAsync(HttpMethod.Put, $"/api/v1/organizations/{organization.Id}", new { name = "Acme Limited" });
        Assert.Equal("Acme Limited", (await _factory.OrganizationStore.GetAsync(organization.Id))!.DisplayName);

        await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{organization.Id}/members", new { userId = user.Id });

        AssertOrganization(await SignInAndRedeemAsync(), expected: organization.Id);
        Assert.Equal(organization.Id, (await _factory.UserStore.GetAsync(user.Id))!.OrganizationId);
    }

    private Task RemoveAsync(string organizationId, string userId) =>
        AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{organizationId}/members/{userId}");

    // A SCIM DELETE by the organisation's own directory.
    private async Task DirectoryRemovesAsync(string organizationId, string userId)
    {
        var (_, token) = await _factory.SeedScimClientAsync("directory", organizationId, organizationScoped: true);
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/scim/v2/Users/{userId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _factory.CreateClient().SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent,
            $"DELETE -> {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }
}
