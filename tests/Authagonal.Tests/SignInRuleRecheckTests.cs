using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Protocol;
using Authagonal.Protocol.Models;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// U-4's re-check of an existing session against the organisation sign-in rule, through the host (D-5, D-6):
/// /connect/authorize ends a cookie session whose method the rule no longer allows; a refresh of such a session
/// is refused without revoking the grant; an administrator's token is exempt; a tenant pin is judged again;
/// and the method the session is remembered by never leaves in a token. Rules are written through the admin API,
/// which drops the rule snapshot, so each change is seen at once.
/// </summary>
[Collection("Azurite")]
public sealed class SignInRuleRecheckTests : IAsyncLifetime
{
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";
    private const string Pw = "Test1234!";
    private const string UserEmail = "p@acme.test";

    private readonly OidcMockHandler _oidc = new();
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public SignInRuleRecheckTests(AzuriteFixture azurite)
    {
        _factory = new AuthagonalTestFactory { OidcHttpHandler = _oidc, AzuriteConnectionString = azurite.ConnectionString };
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    // ----- admin set-up --------------------------------------------------------------------------------------

    private Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> IdOfAsync(HttpResponseMessage response, string property)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"admin call answered {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty(property).GetString()!;
    }

    /// <summary>An organisation with a verified acme.test and the rule given; returns its id.</summary>
    private async Task<string> OrgWithRuleAsync(object rule)
    {
        var orgId = await IdOfAsync(
            await AdminAsync(HttpMethod.Post, "/api/v1/organizations", new { slug = "acme", name = "Acme" }), "id");
        var domain = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains",
            new { domain = "acme.test", verified = true });
        Assert.Equal(HttpStatusCode.Created, domain.StatusCode);
        await PutRuleAsync(orgId, rule);
        return orgId;
    }

    private static object Rule(string[] methods, Dictionary<string, string[]>? tenantPins = null) =>
        new { methods, tenantPins = tenantPins ?? new Dictionary<string, string[]>(), hostedDomainPins = Array.Empty<string>() };

    private async Task PutRuleAsync(string orgId, object rule)
    {
        var response = await AdminAsync(HttpMethod.Put, $"/api/v1/organizations/{orgId}/sign-in-rules", rule);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"PUT sign-in-rules -> {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task ClearRuleAsync(string orgId) =>
        Assert.Equal(HttpStatusCode.NoContent,
            (await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{orgId}/sign-in-rules")).StatusCode);

    /// <summary>A tenant-level OIDC connection on the mock IdP that claims no SSO domain.</summary>
    private async Task<string> CreateOidcAsync(string name) =>
        await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = name,
            metadataLocation = $"{_oidc.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            allowedDomains = Array.Empty<string>(),
            jitProvisioningEnabled = true,
        }), "connectionId");

    // ----- the ways in ---------------------------------------------------------------------------------------

    private async Task PasswordSessionAsync(string email = UserEmail)
    {
        await _factory.SeedTestUserAsync(email);
        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email, password = Pw });
        Assert.True(login.StatusCode == HttpStatusCode.OK,
            $"password login -> {(int)login.StatusCode}: {await login.Content.ReadAsStringAsync()}");
    }

    /// <summary>The connection's login redirect, then the callback with the nonce wired up (cookie on the client).</summary>
    private async Task OidcSessionAsync(string connectionId, string email)
    {
        _oidc.Email = email;
        var login = await _client.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        _oidc.Nonce = query["nonce"]!;
        var callback = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(query["state"]!)}");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.DoesNotContain("error=", callback.Headers.Location!.OriginalString);
    }

    // ----- authorize, redeem, refresh ------------------------------------------------------------------------

    private static string Challenge(string verifier) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string AuthorizeUrl(string? extra = null) =>
        $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
        $"&scope={Uri.EscapeDataString("openid profile offline_access")}&state=xyz&code_challenge={Challenge(Verifier)}&code_challenge_method=S256" +
        (string.IsNullOrEmpty(extra) ? "" : "&" + extra);

    private static System.Collections.Specialized.NameValueCollection QueryOf(HttpResponseMessage response)
    {
        var location = response.Headers.Location?.AbsoluteUri ?? "";
        var i = location.IndexOf('?');
        return HttpUtility.ParseQueryString(i < 0 ? "" : location[(i + 1)..]);
    }

    private static bool IsClientRedirect(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.Redirect
        && (response.Headers.Location?.AbsoluteUri ?? "").StartsWith(RedirectUri, StringComparison.Ordinal);

    /// <summary>prompt=none against the cookie session: the redirect, unexamined.</summary>
    private Task<HttpResponseMessage> AuthorizeNoneAsync() => _client.GetAsync(AuthorizeUrl("prompt=none"));

    private async Task AssertCodeIssuedAsync(HttpResponseMessage response, string what)
    {
        Assert.True(IsClientRedirect(response), $"{what}: wanted a redirect to the client, got {(int)response.StatusCode} [{response.Headers.Location?.AbsoluteUri}]");
        Assert.False(string.IsNullOrEmpty(QueryOf(response)["code"]), $"{what}: no code in {response.Headers.Location}");
        await Task.CompletedTask;
    }

    private static void AssertLoginRequired(HttpResponseMessage response, string what)
    {
        Assert.True(IsClientRedirect(response), $"{what}: wanted a redirect to the client, got {(int)response.StatusCode} {response.Headers.Location}");
        var query = QueryOf(response);
        Assert.Equal("login_required", query["error"]);
        Assert.Null(query["code"]);
        Assert.Equal("xyz", query["state"]);
    }

    private async Task<JsonElement> RedeemAsync(string code)
    {
        var response = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["code_verifier"] = Verifier,
        }));
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"redeem -> {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await JsonAsync(response);
    }

    /// <summary>Authorize with the session cookie, redeem the code; the token response.</summary>
    private async Task<JsonElement> AuthorizeAndRedeemAsync()
    {
        var response = await _client.GetAsync(AuthorizeUrl());
        await AssertCodeIssuedAsync(response, "authorize with a live session");
        return await RedeemAsync(QueryOf(response)["code"]!);
    }

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));

    private static string RefreshOf(JsonElement tokens) => tokens.GetProperty("refresh_token").GetString()!;

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string what)
    {
        var status = (int)response.StatusCode;
        Assert.True(status is >= 400 and < 500, $"{what}: wanted a 4xx, got {status}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<JsonElement> AssertRefreshedAsync(HttpResponseMessage response, string what)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"{what}: wanted 200, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await JsonAsync(response);
    }

    /// <summary>The stored refresh grant's Data, as the store holds it (this host's store keeps it in the clear).</summary>
    private async Task<string> GrantDataAsync(string handle)
    {
        var grant = await _factory.GrantStore.GetAsync(handle);
        Assert.NotNull(grant);
        return grant.Data;
    }

    // ===== H1: prompt=none, a password session ===================================================================

    [Fact]
    public async Task H1_PromptNone_PasswordSession_IsLoginRequired_OnceTheRuleDropsPassword_AndStaysSoWhenTheRuleIsCleared()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();

        await AssertCodeIssuedAsync(await AuthorizeNoneAsync(), "prompt=none while the rule allows password");

        await PutRuleAsync(orgId, Rule([conn]));
        AssertLoginRequired(await AuthorizeNoneAsync(), "prompt=none after the rule dropped password");

        // The cookie was signed out, not just refused once: no rule at all does not bring it back.
        await ClearRuleAsync(orgId);
        AssertLoginRequired(await AuthorizeNoneAsync(), "prompt=none after the rule was cleared");
    }

    // ===== H2: interactive =====================================================================================

    [Fact]
    public async Task H2_Interactive_PasswordSession_GoesToTheLoginApp_WithTheUsersAddressAsLoginHint()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();
        await PutRuleAsync(orgId, Rule([conn]));

        var response = await _client.GetAsync(AuthorizeUrl());

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.OriginalString;
        Assert.False(location.StartsWith(RedirectUri, StringComparison.Ordinal), $"not a redirect to the client: {location}");
        Assert.Contains("/login", location);
        Assert.Contains("returnUrl=", location);
        Assert.Contains($"login_hint={Uri.EscapeDataString(UserEmail)}", location);
    }

    [Fact]
    public async Task H2_Interactive_TheRequestsOwnLoginHint_Stays()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();
        await PutRuleAsync(orgId, Rule([conn]));

        var response = await _client.GetAsync(AuthorizeUrl($"login_hint={Uri.EscapeDataString("someone@else.test")}"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.OriginalString;
        Assert.Contains("/login", location);
        Assert.Contains($"login_hint={Uri.EscapeDataString("someone@else.test")}", location);
        Assert.DoesNotContain(Uri.EscapeDataString(UserEmail), location);
    }

    // ===== H3: a method that is still allowed ==================================================================

    [Fact]
    public async Task H3_ASessionWhoseMethodIsStillAllowed_KeepsGettingCodes_AfterARuleChange()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();

        await PutRuleAsync(orgId, Rule(["password"]));

        await AssertCodeIssuedAsync(await AuthorizeNoneAsync(), "prompt=none after a rule change that still allows password");
        await AssertCodeIssuedAsync(await _client.GetAsync(AuthorizeUrl()), "interactive authorize after the same change");
    }

    // ===== H4: refresh, refused without revoking ===============================================================

    [Fact]
    public async Task H4_Refresh_IsRefusedWhileTheRuleLeavesPasswordOut_AndTheSameTokenWorksOnceItIsPutBack()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();
        var refreshToken = RefreshOf(await AuthorizeAndRedeemAsync());

        // How the session signed in is remembered in the grant, and nowhere else it can be read from.
        Assert.Contains("\"SignInMethod\":\"password\"", await GrantDataAsync(refreshToken));

        await PutRuleAsync(orgId, Rule([conn]));
        await AssertRefusedAsync(await RefreshAsync(refreshToken), "refresh with password dropped");
        await AssertRefusedAsync(await RefreshAsync(refreshToken), "the same refresh, again");
        Assert.NotNull(await _factory.GrantStore.GetAsync(refreshToken));

        await PutRuleAsync(orgId, Rule(["password", conn]));
        var refreshed = await AssertRefreshedAsync(await RefreshAsync(refreshToken), "the same refresh token once the rule is put back");

        // The method is carried across the rotation.
        Assert.Contains("\"SignInMethod\":\"password\"", await GrantDataAsync(RefreshOf(refreshed)));
    }

    [Fact]
    public async Task H4_ARetryOfARotatedRefreshToken_RefusedByTheRule_IsInvalidGrant()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();
        var refreshToken = RefreshOf(await AuthorizeAndRedeemAsync());
        // Off by default on this host; without it the retry below is a replay.
        _factory.Services.GetRequiredService<IOptions<Authagonal.Protocol.AuthagonalProtocolOptions>>().Value
            .RefreshTokenReuseGraceSeconds = 30;
        await AssertRefreshedAsync(await RefreshAsync(refreshToken), "the rotation");

        await PutRuleAsync(orgId, Rule([conn]));
        var retry = await RefreshAsync(refreshToken);

        Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
        Assert.Equal("invalid_grant", (await JsonAsync(retry)).GetProperty("error").GetString());

        await PutRuleAsync(orgId, Rule(["password", conn]));
        await AssertRefreshedAsync(await RefreshAsync(refreshToken), "the same retry once the rule is put back");
    }

    // ===== H5: an administrator's token ========================================================================

    [Fact]
    public async Task H5_AnAdminMintedToken_RefreshesUnderARuleThatLeavesPasswordOut_AndStaysAdmin()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        await OrgWithRuleAsync(Rule([conn]));
        var user = await _factory.SeedTestUserAsync(UserEmail);

        var mint = await AdminAsync(HttpMethod.Post,
            $"/api/v1/token?clientId={AuthagonalTestFactory.TestClientId}&userId={user.Id}&scopes={Uri.EscapeDataString("openid offline_access")}");
        Assert.True(mint.StatusCode == HttpStatusCode.OK, $"admin mint -> {(int)mint.StatusCode}: {await mint.Content.ReadAsStringAsync()}");
        var refreshToken = RefreshOf(await JsonAsync(mint));
        Assert.Contains($"\"SignInMethod\":\"{Authagonal.Server.Services.SignInRuleService.AdminSignInMethod}\"", await GrantDataAsync(refreshToken));

        var first = await AssertRefreshedAsync(await RefreshAsync(refreshToken), "refresh of an admin-minted token under a rule without password");
        Assert.Contains($"\"SignInMethod\":\"{Authagonal.Server.Services.SignInRuleService.AdminSignInMethod}\"", await GrantDataAsync(RefreshOf(first)));

        // And again, off the rotated token.
        await AssertRefreshedAsync(await RefreshAsync(RefreshOf(first)), "the rotated token's refresh");
    }

    // ===== H6: a federated session and its tenant pin ==========================================================

    [Fact]
    public async Task H6_AnOidcSession_RefreshesWhileItsTenantPinMatches_AndIsRefusedWhenThePinMovesAway()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule([conn], new() { [conn] = ["tenant-1"] }));
        _oidc.ExtraIdTokenClaims["tid"] = "tenant-1";
        await OidcSessionAsync(conn, UserEmail);

        var refreshToken = RefreshOf(await AuthorizeAndRedeemAsync());
        Assert.Contains($"\"SignInMethod\":\"{conn}\"", await GrantDataAsync(refreshToken));

        var refreshed = await AssertRefreshedAsync(await RefreshAsync(refreshToken), "refresh while the pin matches the upstream tid");
        var rotated = RefreshOf(refreshed);

        await PutRuleAsync(orgId, Rule([conn], new() { [conn] = ["tenant-9"] }));
        await AssertRefusedAsync(await RefreshAsync(rotated), "refresh after the pin moved to tenant-9");

        // Refused by the rule, not by a revoked grant: the pin back, and the same token refreshes.
        await PutRuleAsync(orgId, Rule([conn], new() { [conn] = ["TENANT-1"] }));
        await AssertRefreshedAsync(await RefreshAsync(rotated), "the same token once the pin is back (ignoring case)");
    }

    // ===== H7: never emitted ===================================================================================

    private static string[] Leaks(string text) =>
        new[] { "sign_in_method", "SignInMethod", "signinmethod", "SignInTenantId", "SignInHostedDomain" }
            .Where(k => text.Contains(k, StringComparison.OrdinalIgnoreCase))
            .ToArray();

    private static string PayloadOf(string jwt)
    {
        var part = jwt.Split('.')[1];
        var padded = part.Replace('-', '+').Replace('_', '/').PadRight(part.Length + (4 - part.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    private static void AssertNoMethodIn(JsonElement tokens, string what)
    {
        Assert.Empty(Leaks(tokens.GetRawText()));
        foreach (var name in new[] { "access_token", "id_token" })
        {
            Assert.True(tokens.TryGetProperty(name, out var jwt), $"{what}: no {name} in the response");
            var payload = PayloadOf(jwt.GetString()!);
            Assert.True(Leaks(payload).Length == 0, $"{what}: {name} carries the method: {payload}");
        }
    }

    [Fact]
    public async Task H7_NoTokenCarriesTheSignInMethod_NotAtRedemption_NotAtRefresh_NotAtIntrospection_NotAtUserinfo()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();

        var tokens = await AuthorizeAndRedeemAsync();
        AssertNoMethodIn(tokens, "the redemption");
        // The test would pass vacuously if the method were not there to leak.
        Assert.Contains("\"SignInMethod\":\"password\"", await GrantDataAsync(RefreshOf(tokens)));

        // Introspection needs the caller to authenticate, so the host's confidential client does, and it answers
        // active:false for a token whose audience the caller does not serve: this client serves the SPA's audience.
        // A refresh retires the access token it replaces, so each token is introspected before that.
        var resourceServer = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        resourceServer.Audiences = ["https://api.test/v1"];
        await _factory.ClientStore.UpsertAsync(resourceServer);
        async Task AssertIntrospectionCleanAsync(string accessToken, string what)
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                $"{AuthagonalTestFactory.AdminClientId}:{AuthagonalTestFactory.AdminClientSecret}"));
            var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = accessToken }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            var response = await _client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{what}: introspect -> {(int)response.StatusCode}: {text}");
            Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("active").GetBoolean(), $"{what}: the access token is active: {text}");
            Assert.Empty(Leaks(text));
        }

        await AssertIntrospectionCleanAsync(tokens.GetProperty("access_token").GetString()!, "the redemption's access token");

        var refreshed = await AssertRefreshedAsync(await RefreshAsync(RefreshOf(tokens)), "refresh");
        AssertNoMethodIn(refreshed, "the refresh");
        await AssertIntrospectionCleanAsync(refreshed.GetProperty("access_token").GetString()!, "the refresh's access token");

        var userinfo = await _client.GetAsync("/connect/userinfo");
        Assert.Empty(Leaks(await userinfo.Content.ReadAsStringAsync()));
        var bearer = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshed.GetProperty("access_token").GetString()!);
        var userinfoWithToken = await _client.SendAsync(bearer);
        var userinfoText = await userinfoWithToken.Content.ReadAsStringAsync();
        Assert.True(userinfoWithToken.StatusCode == HttpStatusCode.OK, $"userinfo -> {(int)userinfoWithToken.StatusCode}: {userinfoText}");
        Assert.Empty(Leaks(userinfoText));
    }

    // ===== H8: the device grant ================================================================================

    [Fact]
    public async Task H8_DeviceGrant_CarriesTheApprovingSessionsMethod_SoItsRefreshIsRefusedOnceTheRuleDropsPassword()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();

        // The admin client is the host's device client; it needs the refresh_token grant and offline_access.
        var deviceClient = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        deviceClient.AllowedGrantTypes = ["client_credentials", GrantTypes.DeviceCode, "refresh_token"];
        deviceClient.AllowedScopes = ["openid", "profile", "email", "offline_access", AuthagonalTestFactory.AdminScope];
        deviceClient.AllowOfflineAccess = true;
        await _factory.ClientStore.UpsertAsync(deviceClient);

        var authorization = await _client.PostAsync("/connect/deviceauthorization", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            ["scope"] = "openid offline_access",
        }));
        Assert.True(authorization.StatusCode == HttpStatusCode.OK,
            $"device authorization -> {(int)authorization.StatusCode}: {await authorization.Content.ReadAsStringAsync()}");
        var codes = await JsonAsync(authorization);
        var deviceCode = codes.GetProperty("device_code").GetString()!;

        var approve = await _client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = codes.GetProperty("user_code").GetString()!,
        }));
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);

        // The approval keeps the approving cookie's method on the device record, until the device polls.
        var pending = await _factory.GrantStore.GetAsync($"device:{deviceCode}");
        Assert.NotNull(pending);
        // (The device record is written through the host's camel-case context, unlike the protocol's grants.)
        Assert.Matches("(?i)\"signInMethod\":\"password\"", pending.Data);

        var redeemed = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCode,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        }));
        var tokens = await AssertRefreshedAsync(redeemed, "redeeming the approved device code");
        Assert.True(tokens.TryGetProperty("refresh_token", out var refresh), $"no refresh token on the device grant: {tokens.GetRawText()}");
        var refreshToken = refresh.GetString()!;
        Assert.Contains("\"SignInMethod\":\"password\"", await GrantDataAsync(refreshToken));
        Assert.Empty(Leaks(tokens.GetRawText()));

        Task<HttpResponseMessage> DeviceRefreshAsync() =>
            _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = AuthagonalTestFactory.AdminClientId,
                ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            }));

        await PutRuleAsync(orgId, Rule([conn]));
        await AssertRefusedAsync(await DeviceRefreshAsync(), "the device grant's refresh with password dropped");

        await PutRuleAsync(orgId, Rule(["password", conn]));
        await AssertRefreshedAsync(await DeviceRefreshAsync(), "the same device refresh once the rule is put back");
    }

    // ===== H10: the device flow under a tenant pin, and its approval re-checked ================================

    /// <summary>The admin client as the host's device client: the device grant, refresh_token and offline_access.</summary>
    private async Task AllowDeviceFlowAsync()
    {
        var deviceClient = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        deviceClient.AllowedGrantTypes = ["client_credentials", GrantTypes.DeviceCode, "refresh_token"];
        deviceClient.AllowedScopes = ["openid", "profile", "email", "offline_access", AuthagonalTestFactory.AdminScope];
        deviceClient.AllowOfflineAccess = true;
        await _factory.ClientStore.UpsertAsync(deviceClient);
    }

    /// <summary>Starts a device authorization; its device_code and user_code.</summary>
    private async Task<(string DeviceCode, string UserCode)> StartDeviceAsync()
    {
        var authorization = await _client.PostAsync("/connect/deviceauthorization", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            ["scope"] = "openid offline_access",
        }));
        Assert.True(authorization.StatusCode == HttpStatusCode.OK,
            $"device authorization -> {(int)authorization.StatusCode}: {await authorization.Content.ReadAsStringAsync()}");
        var codes = await JsonAsync(authorization);
        return (codes.GetProperty("device_code").GetString()!, codes.GetProperty("user_code").GetString()!);
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, string userCode) =>
        client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(new Dictionary<string, string> { ["user_code"] = userCode }));

    /// <summary>Redeems the approved device code; the refresh token it came with.</summary>
    private async Task<string> RedeemDeviceAsync(string deviceCode)
    {
        var redeemed = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCode,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        }));
        var tokens = await AssertRefreshedAsync(redeemed, "redeeming the approved device code");
        Assert.Empty(Leaks(tokens.GetRawText()));
        Assert.True(tokens.TryGetProperty("refresh_token", out var refresh), $"no refresh token on the device grant: {tokens.GetRawText()}");
        return refresh.GetString()!;
    }

    private Task<HttpResponseMessage> DeviceRefreshAsync(string refreshToken) =>
        _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        }));

    private static async Task AssertAccessDeniedAsync(HttpResponseMessage response, string what)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
            $"{what}: wanted a refusal, got {(int)response.StatusCode}: {text}");
        // OidcRejection.AccessDenied answers a refresh on the wire as invalid_grant, and leaves the grant standing.
        Assert.Equal("invalid_grant", JsonDocument.Parse(text).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task H10_DeviceGrant_ThroughAnOidcConnection_UnderATenantPinItMatches_RefreshesAndCarriesTheTenant()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        await OrgWithRuleAsync(Rule([conn], new() { [conn] = ["tenant-1"] }));
        _oidc.ExtraIdTokenClaims["tid"] = "tenant-1";
        await OidcSessionAsync(conn, UserEmail);
        await AllowDeviceFlowAsync();

        var (deviceCode, userCode) = await StartDeviceAsync();
        var approve = await ApproveAsync(_client, userCode);
        Assert.True(approve.StatusCode == HttpStatusCode.OK, $"approve -> {(int)approve.StatusCode}: {await approve.Content.ReadAsStringAsync()}");

        // The approving cookie's tid is on the device record (a host-context, camel-case row), until the device polls.
        var pending = await _factory.GrantStore.GetAsync($"device:{deviceCode}");
        Assert.NotNull(pending);
        Assert.Matches("(?i)\"signInTenantId\":\"tenant-1\"", pending.Data);

        var refreshToken = await RedeemDeviceAsync(deviceCode);
        var grantData = await GrantDataAsync(refreshToken);
        Assert.Contains("\"SignInTenantId\":\"tenant-1\"", grantData);

        var refreshed = await AssertRefreshedAsync(await DeviceRefreshAsync(refreshToken), "refresh of a device grant whose tid matches the pin");
        Assert.Empty(Leaks(refreshed.GetRawText()));
        // And carried across the rotation.
        Assert.Contains("\"SignInTenantId\":\"tenant-1\"", await GrantDataAsync(RefreshOf(refreshed)));
    }

    [Fact]
    public async Task H10_DeviceGrant_WhoseTenantThePinNoLongerNames_IsAccessDeniedAtRefresh_WithoutRevokingTheGrant()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule([conn], new() { [conn] = ["tenant-1"] }));
        _oidc.ExtraIdTokenClaims["tid"] = "tenant-1";
        await OidcSessionAsync(conn, UserEmail);
        await AllowDeviceFlowAsync();
        var (deviceCode, userCode) = await StartDeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(_client, userCode)).StatusCode);
        var refreshToken = await RedeemDeviceAsync(deviceCode);

        await PutRuleAsync(orgId, Rule([conn], new() { [conn] = ["tenant-9"] }));
        await AssertAccessDeniedAsync(await DeviceRefreshAsync(refreshToken), "refresh with the pin moved to tenant-9");
        await AssertAccessDeniedAsync(await DeviceRefreshAsync(refreshToken), "the same refresh, again");
        Assert.NotNull(await _factory.GrantStore.GetAsync(refreshToken));

        // Refused by the rule, not by a revoked grant.
        await PutRuleAsync(orgId, Rule([conn], new() { [conn] = ["tenant-1"] }));
        await AssertRefreshedAsync(await DeviceRefreshAsync(refreshToken), "the same token once the pin is back");
    }

    [Fact]
    public async Task H10_DeviceGrant_ThroughAnOidcConnection_UnderAHostedDomainPin_RefreshesWhileItMatches()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        // A hosted-domain pin names the connection; the hd must then be one of the organisation's verified domains.
        await OrgWithRuleAsync(new { methods = new[] { conn }, tenantPins = new Dictionary<string, string[]>(), hostedDomainPins = new[] { conn } });
        _oidc.ExtraIdTokenClaims["hd"] = "acme.test";
        await OidcSessionAsync(conn, UserEmail);
        await AllowDeviceFlowAsync();
        var (deviceCode, userCode) = await StartDeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(_client, userCode)).StatusCode);
        var refreshToken = await RedeemDeviceAsync(deviceCode);
        Assert.Contains("\"SignInHostedDomain\":\"acme.test\"", await GrantDataAsync(refreshToken));

        var refreshed = await AssertRefreshedAsync(await DeviceRefreshAsync(refreshToken), "refresh while the hosted-domain pin matches");
        Assert.Contains("\"SignInHostedDomain\":\"acme.test\"", await GrantDataAsync(RefreshOf(refreshed)));
    }

    /// <summary>Rewrites the device record as the code before this change wrote it: none of the sign-in fields.</summary>
    private async Task RewriteDeviceRecordAsPreChangeAsync(string deviceCode)
    {
        var grant = await _factory.GrantStore.GetAsync($"device:{deviceCode}");
        Assert.NotNull(grant);
        var node = System.Text.Json.Nodes.JsonNode.Parse(grant.Data)!.AsObject();
        foreach (var key in node.Select(kv => kv.Key).Where(k =>
                     k.StartsWith("signIn", StringComparison.OrdinalIgnoreCase)).ToList())
            node.Remove(key);
        grant.Key = $"device:{deviceCode}"; // a grant read back carries no key
        grant.Data = node.ToJsonString();
        await _factory.GrantStore.StoreAsync(grant);
        Assert.DoesNotContain("signIn", (await _factory.GrantStore.GetAsync($"device:{deviceCode}"))!.Data, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task H10_APreChangeDeviceRecord_ReadsBackNull_CountsAsPassword_AndRefreshesAsBefore()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();
        await AllowDeviceFlowAsync();
        var (deviceCode, userCode) = await StartDeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(_client, userCode)).StatusCode);
        await RewriteDeviceRecordAsPreChangeAsync(deviceCode);

        var refreshToken = await RedeemDeviceAsync(deviceCode);
        var grantData = await GrantDataAsync(refreshToken);
        Assert.DoesNotContain("\"SignInMethod\":\"", grantData);
        Assert.DoesNotContain("\"SignInTenantId\":\"", grantData);
        Assert.DoesNotContain("\"SignInHostedDomain\":\"", grantData);

        await AssertRefreshedAsync(await DeviceRefreshAsync(refreshToken), "a pre-change device record under a rule allowing password");

        await PutRuleAsync(orgId, Rule([conn]));
        await AssertAccessDeniedAsync(await DeviceRefreshAsync(refreshToken), "a pre-change device record under a rule allowing only the connection");
    }

    [Fact]
    public async Task H11_DeviceApproval_IsRefused_AsAnUnauthenticatedCallerIs_WhenTheCookiesMethodIsNoLongerAllowed_AndWritesNothing()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();
        await AllowDeviceFlowAsync();
        var (deviceCode, userCode) = await StartDeviceAsync();
        var before = await _factory.GrantStore.GetAsync($"device:{deviceCode}");
        Assert.NotNull(before);

        await PutRuleAsync(orgId, Rule([conn]));
        var refused = await ApproveAsync(_client, userCode);

        // What it answers a caller with no session.
        var anonymous = await ApproveAsync(_factory.CreateClient(new() { AllowAutoRedirect = false }), userCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(await anonymous.Content.ReadAsStringAsync(), await refused.Content.ReadAsStringAsync());

        // Nothing written: the device record is as it was, and the user code is still unspent.
        var after = await _factory.GrantStore.GetAsync($"device:{deviceCode}");
        Assert.NotNull(after);
        Assert.Equal(before.Data, after.Data);
        Assert.Null(after.SubjectId);
        var userCodeGrant = await _factory.GrantStore.GetAsync($"device_user:{userCode.Replace("-", "")}");
        Assert.NotNull(userCodeGrant);
        Assert.Null(userCodeGrant.ConsumedAt);

        // The cookie was signed out, so it stays ended when the rule changes back.
        await ClearRuleAsync(orgId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ApproveAsync(_client, userCode)).StatusCode);
        AssertLoginRequired(await AuthorizeNoneAsync(), "prompt=none after the approval ended the session");
    }

    [Fact]
    public async Task H11_DeviceApproval_IsRefused_WhenTheCookiesTenantIsNoLongerThePinnedOne()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule([conn], new() { [conn] = ["tenant-1"] }));
        _oidc.ExtraIdTokenClaims["tid"] = "tenant-1";
        await OidcSessionAsync(conn, UserEmail);
        await AllowDeviceFlowAsync();
        var (_, userCode) = await StartDeviceAsync();

        await PutRuleAsync(orgId, Rule([conn], new() { [conn] = ["tenant-9"] }));

        Assert.Equal(HttpStatusCode.Unauthorized, (await ApproveAsync(_client, userCode)).StatusCode);
    }

    [Fact]
    public async Task H11_DeviceApproval_IsAllowed_WithNoRuleAnywhere_AndWhereTheRuleAllowsTheMethod()
    {
        await PasswordSessionAsync();
        await AllowDeviceFlowAsync();

        var (_, none) = await StartDeviceAsync();
        var noRule = await ApproveAsync(_client, none);
        Assert.True(noRule.StatusCode == HttpStatusCode.OK, $"approve with no rule -> {(int)noRule.StatusCode}: {await noRule.Content.ReadAsStringAsync()}");

        // A rule that holds the user's address and allows password: approval goes through.
        var conn = await CreateOidcAsync("Acme Entra");
        await OrgWithRuleAsync(Rule(["password", conn]));
        var (_, allowed) = await StartDeviceAsync();
        var withRule = await ApproveAsync(_client, allowed);
        Assert.True(withRule.StatusCode == HttpStatusCode.OK, $"approve under a rule allowing password -> {(int)withRule.StatusCode}: {await withRule.Content.ReadAsStringAsync()}");
    }

    // ===== H9: a refresh grant from before the change ==========================================================

    /// <summary>Rewrites the stored refresh grant as the code before U-4 wrote it: no method, no upstream connection.</summary>
    private async Task RewriteAsPreChangeAsync(string handle)
    {
        var grant = await _factory.GrantStore.GetAsync(handle);
        Assert.NotNull(grant);
        var data = JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.RefreshTokenData);
        Assert.NotNull(data);
        data.Subject = data.Subject with { SignInMethod = null, UpstreamConnectionId = null, UpstreamRefreshToken = null };
        grant.Key = handle; // a grant read back carries no key
        grant.Data = JsonSerializer.Serialize(data, ProtocolJsonContext.Default.RefreshTokenData);
        // The rewritten form is not just null in the property: the old writer never wrote the key at all.
        var node = System.Text.Json.Nodes.JsonNode.Parse(grant.Data)!.AsObject();
        node["Subject"]!.AsObject().Remove("SignInMethod");
        grant.Data = node.ToJsonString();
        await _factory.GrantStore.StoreAsync(grant);

        var stored = await _factory.GrantStore.GetAsync(handle);
        Assert.DoesNotContain("SignInMethod", stored!.Data);
    }

    [Fact]
    public async Task H9_APreChangeRefreshGrant_CountsAsPassword_RefreshesUnderARuleAllowingPassword_AndIsRefusedUnderAConnectionOnlyRule()
    {
        var conn = await CreateOidcAsync("Acme Entra");
        var orgId = await OrgWithRuleAsync(Rule(["password", conn]));
        await PasswordSessionAsync();
        var refreshToken = RefreshOf(await AuthorizeAndRedeemAsync());
        await RewriteAsPreChangeAsync(refreshToken);

        await PutRuleAsync(orgId, Rule([conn]));
        await AssertRefusedAsync(await RefreshAsync(refreshToken), "a pre-change grant under a rule allowing only an OIDC connection");

        await PutRuleAsync(orgId, Rule(["password"]));
        var refreshed = await AssertRefreshedAsync(await RefreshAsync(refreshToken), "a pre-change grant under a rule allowing password");

        // Nothing at refresh can re-read how the session signed in: the successor still has no method.
        Assert.DoesNotContain("\"SignInMethod\":\"", await GrantDataAsync(RefreshOf(refreshed)));
    }
}
