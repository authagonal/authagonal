using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// An ID token that names the address and says nothing about <c>email_verified</c> leaves it to userinfo,
/// whose explicit <c>false</c> refuses the adoption of an existing account.
/// </summary>
[Collection("Azurite")]
public sealed class UserinfoEmailVerifiedAdoptionTests : IAsyncLifetime
{
    private const string Email = "ceo@acme.com";

    private readonly OidcMockHandler _idp = new() { Email = Email, Subject = "upstream-ceo", OmitEmailVerified = true };
    private readonly UserinfoHandler _userinfo;
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private string _connectionId = null!;

    public UserinfoEmailVerifiedAdoptionTests(AzuriteFixture azurite)
    {
        _userinfo = new UserinfoHandler(_idp);
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _userinfo,
            AzuriteConnectionString = azurite.ConnectionString,
        };
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _connectionId = await CreateConnectionAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData(false)]
    [InlineData("false")]
    public async Task UserinfoSayingTheEmailIsUnverified_RefusesTheAdoption(object emailVerified)
    {
        var account = await _factory.SeedTestUserAsync(email: Email);
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = emailVerified };

        var callback = await FederateAsync();

        Assert.Contains("error=access_denied", callback.Headers.Location!.ToString());
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(account.Id));
        Assert.Equal(1, _userinfo.Calls);
    }

    [Fact]
    public async Task UserinfoNamingNoEmail_SpeaksForTheTokensOne()
    {
        var account = await _factory.SeedTestUserAsync(email: Email);
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email_verified"] = false };

        var callback = await FederateAsync();

        Assert.Contains("error=access_denied", callback.Headers.Location!.ToString());
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(account.Id));
    }

    [Theory]
    [InlineData("verified")]
    [InlineData("no claim")]
    [InlineData("another sub")]
    [InlineData("no sub")]
    [InlineData("another email")]
    [InlineData("fetch fails")]
    public async Task AnythingElseFromUserinfo_StillAdopts(string answer)
    {
        var account = await _factory.SeedTestUserAsync(email: Email);
        _userinfo.Claims = answer switch
        {
            "verified" => new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = true },
            "no claim" => new() { ["sub"] = _idp.Subject, ["email"] = Email },
            "another sub" => new() { ["sub"] = "somebody-else", ["email"] = Email, ["email_verified"] = false },
            "no sub" => new() { ["email"] = Email, ["email_verified"] = false },
            "another email" => new() { ["sub"] = _idp.Subject, ["email"] = "other@acme.com", ["email_verified"] = false },
            _ => null,
        };

        await FederateAsync();

        await AssertAdoptedAsync(account.Id);
        Assert.Equal(1, _userinfo.Calls);
    }

    [Fact]
    public async Task ATokenThatCarriesEmailVerified_DecidesAlone()
    {
        var account = await _factory.SeedTestUserAsync(email: Email);
        _idp.OmitEmailVerified = false;
        _idp.EmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = false };

        await FederateAsync();

        await AssertAdoptedAsync(account.Id);
        Assert.Equal(0, _userinfo.Calls);
    }

    [Fact]
    public async Task AReturningSignIn_DoesNotAskUserinfo()
    {
        var account = await _factory.SeedTestUserAsync(email: Email);
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = true };
        await FederateAsync();
        await AssertAdoptedAsync(account.Id);
        _userinfo.Calls = 0;

        _userinfo.Claims["email_verified"] = false;
        var callback = await FederateAsync();

        Assert.DoesNotContain("error=", callback.Headers.Location!.ToString());
        Assert.Equal(0, _userinfo.Calls);
    }

    [Fact]
    public async Task AnAddressTakenFromUserinfo_IsAskedForOnce()
    {
        var account = await _factory.SeedTestUserAsync(email: Email);
        _idp.Email = "";
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = true };

        await FederateAsync();

        await AssertAdoptedAsync(account.Id);
        Assert.Equal(1, _userinfo.Calls);
    }

    private async Task AssertAdoptedAsync(string userId)
        => Assert.Contains(await _factory.UserStore.GetLoginsAsync(userId), l => l.Provider == $"oidc:{_connectionId}");

    private async Task<HttpResponseMessage> FederateAsync()
    {
        var login = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl=/");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        _idp.Nonce = qs["nonce"]!;

        var callback = await _client.GetAsync(
            $"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(qs["state"]!)}");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        return callback;
    }

    private async Task<string> CreateConnectionAsync()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/oidc/connections")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                connectionName = "Acme IdP",
                metadataLocation = $"{_idp.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                allowedDomains = new[] { "acme.com" },
                jitProvisioningEnabled = true,
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));

        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("connectionId").GetString()!;
    }

    /// <summary>The mock provider with its userinfo answer chosen by the test; null answers 500.</summary>
    private sealed class UserinfoHandler(HttpMessageHandler idp) : DelegatingHandler(idp)
    {
        public Dictionary<string, object>? Claims { get; set; }
        public int Calls { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/userinfo", StringComparison.Ordinal))
                return base.SendAsync(request, ct);

            Calls++;
            return Task.FromResult(Claims is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(Claims), Encoding.UTF8, "application/json"),
                });
        }
    }
}
