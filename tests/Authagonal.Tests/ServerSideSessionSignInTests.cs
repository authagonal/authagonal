using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Services;
using Authagonal.Server;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A completed sign-in ends with a session that works, including when the session its request cookie named is
/// removed while the sign-in is in flight.
/// </summary>
[Collection("Azurite")]
public sealed class ServerSideSessionSignInTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private readonly OidcMockHandler _oidcMock = new() { Email = "federated@oidctest.com" };
    private AuthagonalTestFactory _factory = null!;
    private HttpClient _client = null!;
    private bool _revokeDuringNextSignIn;
    private int _revoked;

    public async Task InitializeAsync()
    {
        var storage = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidcMock,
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
                        if (!_revokeDuringNextSignIn) return;

                        // The handler has already read the request cookie's session; remove it before the
                        // ticket is stored.
                        _revokeDuringNextSignIn = false;
                        var registry = context.HttpContext.RequestServices.GetRequiredService<IUserSessionRegistry>();
                        _revoked = await registry.RevokeOthersAsync(context.Principal!.FindFirst("sub")!.Value, null);
                    };
                });
            },
        };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task APasswordSignIn_WhoseCurrentSessionIsRevokedMidRequest_HasAWorkingSession()
    {
        await _factory.SeedTestUserAsync(email: "mid-password@example.com");
        await PasswordSignInAsync("mid-password@example.com");

        _revokeDuringNextSignIn = true;
        await PasswordSignInAsync("mid-password@example.com");

        Assert.Equal(1, _revoked);
        await AssertOneWorkingSessionAsync();
    }

    [Fact]
    public async Task AnOidcSignIn_WhoseCurrentSessionIsRevokedMidRequest_HasAWorkingSession()
    {
        var connectionId = await CreateOidcConnectionAsync();
        await OidcSignInAsync(connectionId);

        _revokeDuringNextSignIn = true;
        await OidcSignInAsync(connectionId);

        Assert.Equal(1, _revoked);
        await AssertOneWorkingSessionAsync();
    }

    [Fact]
    public async Task APasswordSignIn_OverALiveSession_KillsTheOldCookie()
    {
        await _factory.SeedTestUserAsync(email: "again@example.com");
        var copy = await PasswordSignInAsync("again@example.com");

        await PasswordSignInAsync("again@example.com");

        await AssertDeadAsync(copy);
        await AssertOneWorkingSessionAsync();
    }

    [Fact]
    public async Task AnOidcSignIn_OverALiveSession_KillsTheOldCookie()
    {
        var connectionId = await CreateOidcConnectionAsync();
        var copy = await OidcSignInAsync(connectionId);

        await OidcSignInAsync(connectionId);

        await AssertDeadAsync(copy);
        await AssertOneWorkingSessionAsync();
    }

    // A client with no cookie jar, so that the request carries exactly the cookie given.
    private async Task AssertDeadAsync(string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/session");
        request.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Found, (await _factory.CreateClient().SendAsync(request)).StatusCode);
    }

    private async Task AssertOneWorkingSessionAsync()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);

        var sessions = await _client.GetFromJsonAsync<JsonElement>("/api/auth/sessions");
        var session = Assert.Single(sessions.GetProperty("sessions").EnumerateArray());
        Assert.True(session.GetProperty("current").GetBoolean());
    }

    private async Task<string> PasswordSignInAsync(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { email, password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return SessionCookie.From(response);
    }

    private async Task<string> CreateOidcConnectionAsync()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/oidc/connections")
        {
            Content = JsonContent.Create(new
            {
                connectionName = "Test OIDC IdP",
                metadataLocation = $"{_oidcMock.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                allowedDomains = new[] { "oidctest.com" },
                jitProvisioningEnabled = true,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;
    }

    private async Task<string> OidcSignInAsync(string connectionId)
    {
        var login = await _client.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
        var query = HttpUtility.ParseQueryString(login.Headers.Location!.Query);
        _oidcMock.Nonce = query["nonce"]!;

        var callback = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(query["state"]!)}");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.DoesNotContain("error", callback.Headers.Location!.OriginalString);
        return SessionCookie.From(callback);
    }
}

/// <summary>The session cookie a response set, in the form a request sends it back.</summary>
internal static class SessionCookie
{
    public static string From(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie")
            .Single(c => c.Contains(".AspNetCore.Cookies=", StringComparison.Ordinal) && !c.Contains(".AspNetCore.Cookies=;", StringComparison.Ordinal))
            .Split(';')[0];
}
