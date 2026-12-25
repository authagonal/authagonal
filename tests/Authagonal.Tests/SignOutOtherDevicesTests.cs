using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// "Sign out other devices" ends a device signed in with the device flow even when this browser approved it, and
/// keeps what the browser itself signed in to.
/// </summary>
[Collection("Azurite")]
public sealed class SignOutOtherDevicesTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private AuthagonalTestFactory _factory = null!;
    private string _email = "";
    private string _userId = "";
    private string _lastSid = "";

    private sealed record Tokens(string Access, string Refresh);

    public async Task InitializeAsync()
    {
        var storage = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        _factory = new AuthagonalTestFactory
        {
            AzuriteConnectionString = azurite.ConnectionString,
            ConfigureServices = services =>
            {
                services.AddAuthagonalServerSideSessions(storage);
                services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
                {
                    var signingIn = options.Events.OnSigningIn;
                    options.Events.OnSigningIn = async context =>
                    {
                        await signingIn(context);
                        _lastSid = context.Principal!.FindFirst("sid")!.Value;
                    };
                });
            },
        };
        _factory.CreateClient().Dispose();
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync(email: $"devices+{Guid.NewGuid():N}@example.com");
        (_userId, _email) = (user.Id, user.Email);

        var device = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        device.AllowedGrantTypes = [GrantTypes.DeviceCode, "refresh_token"];
        device.AllowedScopes = ["openid", "offline_access"];
        device.AllowOfflineAccess = true;
        await _factory.ClientStore.UpsertAsync(device);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<HttpClient> SignInAsync()
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = _email, password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    /// <summary>What a relying party signed in to through this browser holds.</summary>
    private static async Task<Tokens> BrowserGrantAsync(HttpClient browser)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var authorize = await browser.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            "&response_type=code&scope=openid+offline_access&state=t" +
            $"&code_challenge={Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))}&code_challenge_method=S256");
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"]!;

        return await TokensAsync(browser, new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://app.test/callback",
            ["code_verifier"] = verifier,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        });
    }

    /// <summary>What a device approved from this browser holds.</summary>
    private async Task<Tokens> DeviceGrantAsync(HttpClient browser)
    {
        var device = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var codes = await (await device.PostAsync("/connect/deviceauthorization", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["client_id"] = AuthagonalTestFactory.AdminClientId,
                ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
                ["scope"] = "openid offline_access",
            }))).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = codes.GetProperty("user_code").GetString()! }))).StatusCode);

        return await TokensAsync(device, new()
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = codes.GetProperty("device_code").GetString()!,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        });
    }

    private static async Task<Tokens> TokensAsync(HttpClient client, Dictionary<string, string> form)
    {
        var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(form));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new Tokens(json.GetProperty("access_token").GetString()!, json.GetProperty("refresh_token").GetString()!);
    }

    private Task<HttpResponseMessage> RefreshAsync(string clientId, string? secret, string token)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = token,
            ["client_id"] = clientId,
        };
        if (secret is not null) form["client_secret"] = secret;
        return _factory.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    private Task<bool> IsRevokedAsync(string accessToken) =>
        _factory.RevokedTokenStore.IsRevokedAsync(new JsonWebTokenHandler().ReadJsonWebToken(accessToken).Id);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeviceApprovedFromThisBrowser_IsSignedOutWithTheOthers(bool rotatedFirst)
    {
        var browser = await SignInAsync();
        var mine = await BrowserGrantAsync(browser);
        var device = await DeviceGrantAsync(browser);
        if (rotatedFirst)
        {
            var rotated = await (await RefreshAsync(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret, device.Refresh))
                .Content.ReadFromJsonAsync<JsonElement>();
            device = new Tokens(rotated.GetProperty("access_token").GetString()!, rotated.GetProperty("refresh_token").GetString()!);
        }

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/api/auth/sessions/revoke-others", null)).StatusCode);

        var refused = await RefreshAsync(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret, device.Refresh);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("invalid_grant", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.True(await IsRevokedAsync(device.Access));
        Assert.False(await IsRevokedAsync(mine.Access));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(AuthagonalTestFactory.TestClientId, null, mine.Refresh)).StatusCode);
    }

    /// <summary>A grant written by a release that did not record where it came from is taken to be a device's.</summary>
    [Fact]
    public async Task AGrantThatDoesNotSayWhereItCameFrom_IsSignedOutWithTheOthers()
    {
        var browser = await SignInAsync();
        var mine = await BrowserGrantAsync(browser);
        var grants = _factory.Services.GetRequiredService<IGrantStore>();
        var older = "older-" + Guid.NewGuid().ToString("N");
        await grants.StoreAsync(new PersistedGrant
        {
            Key = older,
            Type = PersistedGrantTypes.RefreshToken,
            SubjectId = _userId,
            SessionId = _lastSid,
            ClientId = "test-client",
            Data = $$$"""{"Scopes":["openid"],"SubjectId":"{{{_userId}}}","ClientId":"test-client","Subject":{"SubjectId":"{{{_userId}}}"}}""",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        });

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/api/auth/sessions/revoke-others", null)).StatusCode);

        Assert.Null(await grants.GetAsync(older));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(AuthagonalTestFactory.TestClientId, null, mine.Refresh)).StatusCode);
    }
}
