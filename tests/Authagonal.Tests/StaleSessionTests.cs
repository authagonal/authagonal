using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Authority;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// A session cookie that predates a change of the account's security stamp buys nothing: not a code, not
/// a device approval and not a consent. All on default options, where the cookie handler itself compares
/// the stamp only every 30 minutes.
/// </summary>
public sealed class StaleSessionTests : IAsyncLifetime
{
    private const string Email = "stale@example.com";
    private const string Password = "Test1234!";
    private const string ConsentClientId = "stale-consent-client";
    private const string AgentClientId = "stale-agent";
    private const string RedirectUri = "https://app.test/callback";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private AuthUser _user = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();

        var device = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        device.AllowedGrantTypes = ["client_credentials", GrantTypes.DeviceCode];
        device.AllowedScopes = ["openid", "profile"];
        await _factory.ClientStore.UpsertAsync(device);

        await _factory.ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = ConsentClientId,
            ClientName = "Consent SPA",
            RequireClientSecret = false,
            RequirePkce = true,
            RequireConsent = true,
            AllowedGrantTypes = ["authorization_code"],
            RedirectUris = [RedirectUri],
            AllowedScopes = ["openid", "profile"],
        });

        await _factory.AgentProfileStore.UpsertAsync(new AgentProfile
        {
            ClientId = AgentClientId,
            Mode = AgentMode.Both,
            Ceiling = AuthoritySet.Of(new AuthorityGrant { Type = "email", Actions = ["read"] }),
        });

        _user = await _factory.SeedTestUserAsync(Email, Password);
        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task ACurrentSessionGetsACode()
    {
        Assert.Contains("code=", await LocationOfAsync(await AuthorizeAsync(AuthagonalTestFactory.TestClientId)));
        Assert.Contains("code=", await LocationOfAsync(await AuthorizeAsync(AuthagonalTestFactory.TestClientId)));
    }

    [Fact]
    public async Task AStaleSessionIsSentToSignInWithTheRequestKept_AndSignedOut()
    {
        Assert.Contains("code=", await LocationOfAsync(await AuthorizeAsync(AuthagonalTestFactory.TestClientId)));
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
        await RotateStampAsync();

        var location = await LocationOfAsync(await AuthorizeAsync(AuthagonalTestFactory.TestClientId));

        Assert.StartsWith("/login?returnUrl=", location, StringComparison.Ordinal);
        var returnUrl = HttpUtility.ParseQueryString(location[location.IndexOf('?')..])["returnUrl"]!;
        Assert.StartsWith("/connect/authorize?", returnUrl, StringComparison.Ordinal);
        Assert.Contains("state=xyz", returnUrl, StringComparison.Ordinal);
        // The cookie is gone, so the authorization challenge answers this route.
        Assert.Equal(HttpStatusCode.Found, (await _client.GetAsync("/api/auth/session")).StatusCode);
    }

    /// <summary>The account has a factor the session did not prove, which alone would answer
    /// <c>interaction_required</c>: the stamp is compared first.</summary>
    [Fact]
    public async Task AStaleSessionUnderPromptNoneIsToldToSignIn()
    {
        Assert.Contains("code=", await LocationOfAsync(await AuthorizeAsync(AuthagonalTestFactory.TestClientId)));
        await RotateStampAsync(mfaEnabled: true);

        var location = await LocationOfAsync(await AuthorizeAsync(AuthagonalTestFactory.TestClientId, "&prompt=none"));

        Assert.StartsWith(RedirectUri, location, StringComparison.Ordinal);
        Assert.Equal("login_required", HttpUtility.ParseQueryString(new Uri(location).Query)["error"]);
    }

    [Fact]
    public async Task AStaleSessionCannotApproveADevice()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
        var started = await (await _client.PostAsync("/connect/deviceauthorization", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["client_id"] = AuthagonalTestFactory.AdminClientId,
                ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
                ["scope"] = "openid profile",
            }))).Content.ReadFromJsonAsync<JsonElement>();
        await RotateStampAsync();

        var approve = await _client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = started.GetProperty("user_code").GetString()! }));

        Assert.Equal(HttpStatusCode.Unauthorized, approve.StatusCode);
        var poll = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = started.GetProperty("device_code").GetString()!,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        }));
        Assert.Contains("authorization_pending", await poll.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStaleSessionCannotRecordConsent()
    {
        var offered = await LocationOfAsync(await AuthorizeAsync(ConsentClientId));
        Assert.Contains("/consent?", offered, StringComparison.Ordinal);
        await RotateStampAsync();

        var response = await _client.PostAsJsonAsync("/consent", new
        {
            clientId = ConsentClientId,
            decision = "approve",
            scopes = new[] { "openid" },
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(await _factory.GrantStore.GetAsync($"consent:{_user.Id}:{ConsentClientId}"));
    }

    [Fact]
    public async Task AStaleSessionCannotGrantAnAgentStandingConsent()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
        await RotateStampAsync();

        var response = await _client.PostAsJsonAsync("/consent/agents", new { clientId = AgentClientId });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(await _factory.GrantStore.GetAsync(AgentConsent.Key(_user.Id, AgentClientId)));
    }

    [Fact]
    public async Task AStaleSessionCannotResolveAnApproval()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
        const string id = "stale-approval";
        await _factory.GrantStore.StoreAsync(new PersistedGrant
        {
            Key = Approval.Key(id),
            Type = Approval.GrantType,
            SubjectId = _user.Id,
            ClientId = AgentClientId,
            Data = Approval.Serialize(new ApprovalData
            {
                Id = id,
                ClientId = AgentClientId,
                SubjectId = _user.Id,
                RequestHash = "hash",
                CreatedAt = DateTimeOffset.UtcNow,
            }),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        });
        await RotateStampAsync();

        var response = await _client.PostAsJsonAsync($"/approvals/{id}", new { decision = "approve" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var stored = await _factory.GrantStore.GetAsync(Approval.Key(id));
        Assert.Equal(ApprovalStatus.Pending, Approval.Parse(stored!.Data)!.Status);
    }

    private async Task RotateStampAsync(bool mfaEnabled = false)
    {
        var user = (await _factory.UserStore.GetAsync(_user.Id))!;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        user.MfaEnabled = mfaEnabled;
        await _factory.UserStore.UpdateAsync(user);
    }

    private Task<HttpResponseMessage> AuthorizeAsync(string clientId, string extra = "") =>
        _client.GetAsync(
            $"/connect/authorize?client_id={clientId}&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&scope=openid&state=xyz" +
            $"&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256{extra}");

    private static async Task<string> LocationOfAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Redirect,
            $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return response.Headers.Location!.ToString();
    }
}
