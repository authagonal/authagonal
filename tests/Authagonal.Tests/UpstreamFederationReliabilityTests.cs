using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Oidc;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Tests;

/// <summary>Federated login across an upstream key rotation and an upstream discovery outage.</summary>
[Collection("Azurite")]
public sealed class UpstreamFederationReliabilityTests : IAsyncLifetime
{
    private const string Issuer = RotatingIdp.Issuer;

    private readonly RotatingIdp _idp = new();
    private readonly AuthagonalTestFactory _factory;
    private readonly Warnings _warnings = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;
    private string _connectionId = null!;
    private string MetadataUrl => $"{Issuer}/.well-known/openid-configuration";

    public UpstreamFederationReliabilityTests(AzuriteFixture azurite)
    {
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _idp,
            AzuriteConnectionString = azurite.ConnectionString,
            ConfigureServicesBeforeCore = services => services.AddSingleton<ILoggerProvider>(_warnings),
        };
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/oidc/connections");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        req.Content = new StringContent(JsonSerializer.Serialize(new
        {
            connectionName = "Rot IdP", metadataLocation = MetadataUrl, clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret", redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
            allowedDomains = new[] { "oidctest.com" }, jitProvisioningEnabled = true,
        }), Encoding.UTF8, "application/json");
        var r = await _client.SendAsync(req);
        r.EnsureSuccessStatusCode();
        _connectionId = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>One full federated login; returns the callback response.</summary>
    private async Task<HttpResponseMessage> FederatedLoginAsync()
    {
        var login = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl=/");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        _idp.Nonce = qs["nonce"]!;
        return await _client.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}");
    }

    private void ExpireDiscoveryCache() =>
        // An expired MemoryCache entry is indistinguishable from an absent one to TryGetValue.
        _factory.Services.GetRequiredService<IMemoryCache>().Remove($"oidc-discovery:{MetadataUrl}");

    [Fact]
    public async Task KeyRotation_LoginWithTheNewKidSucceeds()
    {
        var first = await FederatedLoginAsync();
        Assert.DoesNotContain("oidc_error", first.Headers.Location?.ToString() ?? "");
        Assert.Equal(1, _idp.JwksFetches);

        // IdP rotates: signs with K2, and its JWKS now lists [K1, K2].
        _idp.PublishK2 = true;
        _idp.ActiveKid = "k2";

        var second = await FederatedLoginAsync();
        var loc = second.Headers.Location?.ToString() ?? "";
        Assert.True(!loc.Contains("oidc_error"),
            $"2nd login after rotation failed: {(int)second.StatusCode} {loc}; JWKS fetches={_idp.JwksFetches}");
    }

    [Fact]
    public async Task KeyRotation_AfterTheCacheExpires_LoginSucceeds()
    {
        var first = await FederatedLoginAsync();
        Assert.DoesNotContain("oidc_error", first.Headers.Location?.ToString() ?? "");
        _idp.PublishK2 = true;
        _idp.ActiveKid = "k2";
        ExpireDiscoveryCache(); // what the 60-minute TTL would eventually do
        var second = await FederatedLoginAsync();
        var loc = second.Headers.Location?.ToString() ?? "";
        Assert.True(!loc.Contains("oidc_error"), $"control failed: {loc}");
        Assert.Equal(2, _idp.JwksFetches);
    }

    [Fact]
    public async Task LoginLeg_CacheExpiredAndIdpDown_UsesTheLastDocument()
    {
        var warm = await _client.GetAsync($"/oidc/{_connectionId}/login");
        Assert.Equal(HttpStatusCode.Redirect, warm.StatusCode);

        ExpireDiscoveryCache();
        _idp.Down = true;

        HttpResponseMessage resp = await _client.GetAsync($"/oidc/{_connectionId}/login");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.Redirect,
            $"login during outage: status={(int)resp.StatusCode} body={body}");
        // A failed start is a redirect too; only this one goes to the upstream.
        Assert.StartsWith($"{Issuer}/authorize?", resp.Headers.Location!.OriginalString);
    }

    private const string FailedToStart =
        "error=oidc_error&error_description=Failed%20to%20fetch%20provider%20configuration";

    [Theory]
    [InlineData("", "/login?")]
    [InlineData("?returnUrl=/", "/?")]
    [InlineData("?returnUrl=/account", "/account?")]
    [InlineData("?returnUrl=https://elsewhere.test/", "/login?")]
    public async Task LoginLeg_NothingCachedAndIdpDown_RedirectsWithTheCallbackLegsError(string query, string expected)
    {
        _idp.Down = true;

        // Twice: the second is answered from the remembered failure, without asking the upstream again.
        for (var i = 0; i < 2; i++)
        {
            var response = await _client.GetAsync($"/oidc/{_connectionId}/login{query}");

            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(expected + FailedToStart, response.Headers.Location!.OriginalString);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        Assert.Equal(1, _idp.DiscoveryFetches);
        Assert.Equal(2, _warnings.Lines.Count(l => l.Level == LogLevel.Warning
            && l.Category == typeof(Program).FullName && l.Message.Contains(_connectionId)));
    }

    [Theory]
    [InlineData("<html><body>Down for maintenance</body></html>")]
    [InlineData("")]
    [InlineData("{}")]
    public async Task LoginLeg_NothingCachedAndJwksIsNotJson_RedirectsWithTheError(string body)
    {
        _idp.JwksBody = body;

        var response = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl=/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/?" + FailedToStart, response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"error":"temporarily_unavailable"}""")]
    [InlineData("""{"keys":null}""")]
    public async Task LoginLeg_CacheExpiredAndJwksHasNoKeysArray_UsesTheLastKeys(string body)
    {
        async Task AssertSignsInAsync()
        {
            var response = await FederatedLoginAsync();
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.DoesNotContain("oidc_error", response.Headers.Location!.OriginalString);
        }

        await AssertSignsInAsync();
        ExpireDiscoveryCache();
        _idp.JwksBody = body;

        await AssertSignsInAsync();
        Assert.Equal(2, _idp.JwksFetches);

        _idp.JwksBody = null;
        await AssertSignsInAsync();
    }

    [Fact]
    public async Task CallbackLeg_ARefetchThatFindsNoJson_IsAnErrorRedirect()
    {
        await FederatedLoginAsync();
        _idp.ActiveKid = "k2";
        _idp.JwksBody = "<html></html>";

        var second = await FederatedLoginAsync();

        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.Contains("ID%20token%20validation%20failed", second.Headers.Location!.OriginalString);
    }

    // What an earlier failed attempt left on returnUrl, what stays of it, and where the new pair goes.
    public static TheoryData<string, string, string> EarlierErrors => new()
    {
        { "/account?error=old&error_description=Old%20text", "/account?", "" },
        {
            "/connect/authorize?b=2%20x+y&error=old&a=1&error_description=old&a=1&error_uri=u&errors&Error=K"
            + "&next=%2Fp%3Ferror%3Dnested&error=older&e=",
            "/connect/authorize?b=2%20x+y&a=1&a=1&error_uri=u&errors&Error=K&next=%2Fp%3Ferror%3Dnested&e=&",
            ""
        },
        { "/account?error%5Fdescription=old&error&x=1#error=kept", "/account?x=1&", "#error=kept" },
    };

    [Theory]
    [MemberData(nameof(EarlierErrors))]
    public async Task LoginLeg_AReturnUrlFromAnEarlierFailure_CarriesOnlyTheNewError(
        string returnUrl, string before, string after)
    {
        _idp.Down = true;

        var response = await _client.GetAsync(
            $"/oidc/{_connectionId}/login?returnUrl={Uri.EscapeDataString(returnUrl)}");

        Assert.Equal(before + FailedToStart + after, response.Headers.Location!.OriginalString);
    }

    [Theory]
    [MemberData(nameof(EarlierErrors))]
    public async Task SamlAcs_ARelayStateFromAnEarlierFailure_CarriesOnlyTheNewError(
        string relayState, string before, string after)
    {
        await _factory.SamlProviderStore.UpsertAsync(new SamlProviderConfig
        {
            ConnectionId = "acme",
            ConnectionName = "Acme",
            EntityId = "urn:acme",
            MetadataXml = SamlTestHelper.BuildIdpMetadata(),
        });

        // Over the size cap, the shortest way to the endpoint's error redirect.
        var response = await _client.PostAsync("/saml/acme/acs", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["SAMLResponse"] = Convert.ToBase64String(new byte[512 * 1024 + 1]),
            ["RelayState"] = relayState,
        }));

        Assert.Equal(
            before + "error=saml_error&error_description=SAML%20response%20is%20too%20large." + after,
            response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("http://rot-idp.test/.well-known/openid-configuration")] // not https
    [InlineData("https://rot-idp.test/wrong-path")]                      // the upstream says there is nothing there
    [InlineData("https://rot-idp.test/tenant/.well-known/openid-configuration")] // the document names another issuer
    public async Task LoginLeg_AMisconfiguredConnection_IsStillAServerError(string metadataLocation)
    {
        var config = (await _factory.OidcProviderStore.GetAsync(_connectionId))!;
        config.MetadataLocation = metadataLocation;
        await _factory.OidcProviderStore.UpsertAsync(config);

        HttpStatusCode status;
        try
        {
            status = (await _client.GetAsync($"/oidc/{_connectionId}/login")).StatusCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            status = HttpStatusCode.InternalServerError; // the test server rethrows what the pipeline did not handle
        }

        Assert.Equal(HttpStatusCode.InternalServerError, status);
    }

    [Fact]
    public async Task LoginLeg_AnUnknownConnection_IsStillNotFound()
    {
        _idp.Down = true;
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/oidc/no-such-connection/login")).StatusCode);
    }

    /// <summary>Follows the browser until it leaves this server, reaches the login app, or stops being redirected.</summary>
    private async Task<List<string>> FollowAsync(string url)
    {
        var trail = new List<string> { url };
        while (trail.Count <= 10)
        {
            if (url.StartsWith("https://app.test", StringComparison.Ordinal)
                || url.StartsWith("/login?", StringComparison.Ordinal))
                return trail;

            var response = await _client.GetAsync(url);
            if (response.Headers.Location is not { } location)
                return trail;
            url = location.OriginalString;
            trail.Add(url);
        }

        Assert.Fail("redirect loop: " + string.Join(" -> ", trail));
        return trail;
    }

    private static string Authorize(string extra) =>
        $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code&scope=openid&state=s1"
        + $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}"
        + $"&code_challenge={new string('a', 43)}&code_challenge_method=S256{extra}";

    /// <summary>authorize, the connection, authorize again with the error, and then <paramref name="end"/>.</summary>
    private void AssertOneRoundTrip(List<string> trail, string connectionId, string end)
    {
        var seen = string.Join(" -> ", trail);
        Assert.True(trail.Count == 4, seen);
        Assert.StartsWith($"/oidc/{connectionId}/login?", trail[1]);
        Assert.StartsWith("/connect/authorize?", trail[2]);
        Assert.EndsWith("&" + FailedToStart, trail[2]);
        Assert.StartsWith(end, trail[3]);
    }

    [Fact]
    public async Task LoginLeg_IdpDownWithAnIdpHint_GivesTheRelyingPartyTheError()
    {
        _idp.Down = true;

        var trail = await FollowAsync(Authorize($"&idp_hint={_connectionId}"));

        AssertOneRoundTrip(trail, _connectionId, "https://app.test:443/callback?");
        Assert.Contains("error=oidc_error", trail[3]);
        Assert.Contains("state=s1", trail[3]);
    }

    [Fact]
    public async Task LoginLeg_IdpDownForAnOrganisationsOnlyConnection_GivesTheRelyingPartyTheError()
    {
        _factory.OrganizationStore.With("org-1", "org-one", "Org One");
        var config = (await _factory.OidcProviderStore.GetAsync(_connectionId))!;
        config.OrganizationId = "org-1";
        config.AllowedDomains = [];
        await _factory.OidcProviderStore.UpsertAsync(config);
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.RestrictedToOrganizationIds = ["org-1"];
        await _factory.ClientStore.UpsertAsync(client);
        _idp.Down = true;

        var trail = await FollowAsync(Authorize(""));

        AssertOneRoundTrip(trail, _connectionId, "https://app.test:443/callback?");
        Assert.Contains("error=oidc_error", trail[3]);
    }

    [Fact]
    public async Task LoginLeg_IdpDownWithALoginHint_StopsAtTheLoginPage()
    {
        _idp.Down = true;

        var trail = await FollowAsync(Authorize("&login_hint=rotuser@oidctest.com"));

        AssertOneRoundTrip(trail, _connectionId, "/login?returnUrl=");
        Assert.Contains("error%3Doidc_error", trail[3]);
    }

    [Fact]
    public async Task CallbackLeg_CacheExpiredAndIdpDown_CompletesTheLogin()
    {
        var login = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl=/");
        var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        _idp.Nonce = qs["nonce"]!;
        ExpireDiscoveryCache();
        _idp.Down = true;
        var cb = await _client.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}");
        Assert.True(!(cb.Headers.Location?.ToString() ?? "").Contains("oidc_error"),
            $"callback during outage: status={(int)cb.StatusCode} location={cb.Headers.Location}");
    }

    [Fact]
    public async Task TwentyConcurrentLoginsAfterExpiry_FetchDiscoveryOnce()
    {
        await _client.GetAsync($"/oidc/{_connectionId}/login");
        ExpireDiscoveryCache();
        var before = _idp.DiscoveryFetches;
        var tasks = Enumerable.Range(0, 20).Select(_ => _client.GetAsync($"/oidc/{_connectionId}/login")).ToArray();
        await Task.WhenAll(tasks);
        var fetches = _idp.DiscoveryFetches - before;
        Assert.True(fetches == 1, $"discovery fetches for 20 concurrent post-expiry logins = {fetches} (JWKS total {_idp.JwksFetches})");
    }

    [Fact]
    public async Task KeyRotationUnderTheSameKid_LoginSucceeds()
    {
        await FederatedLoginAsync();
        _idp.ReuseKid = true;

        var second = await FederatedLoginAsync();

        Assert.DoesNotContain("oidc_error", second.Headers.Location?.ToString() ?? "");
        Assert.Equal(2, _idp.JwksFetches);
    }

    [Fact]
    public async Task TokenSignedWithAnUnpublishedKey_IsRefused_AndRefetchesOnlyOnce()
    {
        await FederatedLoginAsync();
        _idp.SignUnpublished = true;

        for (var i = 0; i < 3; i++)
        {
            var refused = await FederatedLoginAsync();
            Assert.Contains("ID%20token%20validation%20failed", refused.Headers.Location?.ToString());
        }

        Assert.Equal(2, _idp.JwksFetches);
    }
}

/// <summary>Keeps each log record with its level and category.</summary>
internal sealed class Warnings : ILoggerProvider
{
    public readonly ConcurrentQueue<(LogLevel Level, string Category, string Message)> Lines = new();
    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);
    public void Dispose() { }

    private sealed class Sink(Warnings owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => owner.Lines.Enqueue((logLevel, category, formatter(state, exception)));
    }
}

/// <summary>The caching rules of <see cref="OidcDiscoveryClient"/>, on a clock the test moves.</summary>
public sealed class OidcDiscoveryCacheTests
{
    private const string Url = $"{RotatingIdp.Issuer}/.well-known/openid-configuration";

    private sealed class Clock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private readonly RotatingIdp _idp = new();
    private readonly Clock _clock = new();

    private OidcDiscoveryClient Client(TimeSpan? fetchTimeout = null) =>
        new(new Factory(_idp), new MemoryCache(new MemoryCacheOptions { Clock = _clock }),
            Options.Create(new CacheOptions()))
        {
            FetchTimeout = fetchTimeout ?? TimeSpan.FromSeconds(30),
        };

    private void Advance(TimeSpan by) => _clock.UtcNow += by;

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ACacheLifetimeBelowAMinuteIsReadAsOneMinute(int minutes)
    {
        var client = new OidcDiscoveryClient(new Factory(_idp), new MemoryCache(new MemoryCacheOptions { Clock = _clock }),
            Options.Create(new CacheOptions { OidcDiscoveryCacheMinutes = minutes }));

        await client.GetDiscoveryAsync(Url);
        await client.GetDiscoveryAsync(Url);
        Assert.Equal(1, _idp.DiscoveryFetches);

        Advance(TimeSpan.FromSeconds(61));
        await client.GetDiscoveryAsync(Url);
        Assert.Equal(2, _idp.DiscoveryFetches);
    }

    [Fact]
    public async Task TheLastDocumentIsServedForADayPastItsExpiry_AndNoLonger()
    {
        var client = Client();
        var first = await client.GetDiscoveryAsync(Url);
        _idp.Down = true;

        Advance(TimeSpan.FromHours(24));
        Assert.Same(first, await client.GetDiscoveryAsync(Url));

        Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetDiscoveryAsync(Url));
    }

    [Theory]
    [InlineData("""{"keys":["x"]}""")]
    [InlineData("""{"keys":[null]}""")]
    [InlineData("""{"keys":[1,true,[]]}""")]
    public async Task AKeysArrayWithNoKeyInIt_KeepsTheLastDocument(string body)
    {
        var client = Client();
        var first = await client.GetDiscoveryAsync(Url);
        _idp.JwksBody = body;

        Advance(TimeSpan.FromMinutes(61));

        Assert.Same(first, await client.GetDiscoveryAsync(Url));
        Assert.Equal(2, _idp.JwksFetches);
    }

    [Fact]
    public async Task AnEmptyKeySet_IsTakenAsTheUpstreamHavingNoKeys()
    {
        var client = Client();
        await client.GetDiscoveryAsync(Url);
        _idp.JwksBody = """{"keys":[]}""";

        Advance(TimeSpan.FromMinutes(61));

        Assert.Empty((await client.GetDiscoveryAsync(Url)).SigningKeys);
    }

    /// <summary>An object in the array is a key to the library, usable or not.</summary>
    [Theory]
    [InlineData("""{"keys":[{"kty":"unknown","kid":"u1"}]}""")]
    [InlineData("""{"keys":[{}]}""")]
    [InlineData("""{"keys":["x",{"kty":"unknown","kid":"u1"}]}""")]
    public async Task AKeySetWithAnUnusableKey_IsTakenAsGiven(string body)
    {
        var client = Client();
        var first = await client.GetDiscoveryAsync(Url);
        _idp.JwksBody = body;

        Advance(TimeSpan.FromMinutes(61));
        var second = await client.GetDiscoveryAsync(Url);

        Assert.NotSame(first, second);
        Assert.Single(second.SigningKeys);
    }

    [Fact]
    public async Task AFailedFetchIsNotRepeatedStraightAway()
    {
        var client = Client();
        _idp.Down = true;

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetDiscoveryAsync(Url));
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetDiscoveryAsync(Url));
        Assert.Equal(1, _idp.DiscoveryFetches);

        _idp.Down = false;
        Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(RotatingIdp.Issuer, (await client.GetDiscoveryAsync(Url)).Issuer);
        Assert.Equal(2, _idp.DiscoveryFetches);
    }

    [Fact]
    public async Task OneCallersCancellationDoesNotFailTheOthers()
    {
        var client = Client();
        _idp.Gate = new TaskCompletionSource();
        using var cancel = new CancellationTokenSource();

        var cancelled = client.GetDiscoveryAsync(Url, cancel.Token);
        var waiting = client.GetDiscoveryAsync(Url);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        _idp.Gate.SetResult();
        Assert.Equal(RotatingIdp.Issuer, (await waiting).Issuer);
        Assert.Equal(1, _idp.DiscoveryFetches);
    }

    [Fact]
    public async Task ABodyThatNeverEndsIsAbandoned_AndALaterCallFetchesAgain()
    {
        var client = Client(TimeSpan.FromMilliseconds(300));
        _idp.HangBody = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetDiscoveryAsync(Url).WaitAsync(TimeSpan.FromMinutes(1)));

        _idp.HangBody = false;
        client.FetchTimeout = TimeSpan.FromSeconds(30); // a loaded runner must not time out the good fetch
        Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(RotatingIdp.Issuer, (await client.GetDiscoveryAsync(Url)).Issuer);
    }

    [Fact]
    public async Task UnverifiedTokensRefetchOncePerCooldown_AndShareTheResult()
    {
        var client = Client();
        var stale = await client.GetDiscoveryAsync(Url);
        _idp.PublishK2 = true;

        var shared = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.TryRefetchAsync(Url, stale)));

        Assert.All(shared, document => Assert.Equal(2, document!.SigningKeys.Count));
        Assert.Equal(2, _idp.DiscoveryFetches);

        var current = await client.GetDiscoveryAsync(Url);
        Assert.Null(await client.TryRefetchAsync(Url, current));
        Assert.Equal(2, _idp.DiscoveryFetches);

        Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        Assert.NotNull(await client.TryRefetchAsync(Url, current));
        Assert.Equal(3, _idp.DiscoveryFetches);
    }

    [Fact]
    public async Task ARefetchedDocumentIsCheckedLikeTheFirst()
    {
        var client = Client();
        var first = await client.GetDiscoveryAsync(Url);
        _idp.DocumentIssuer = "https://someone-else.test";

        Assert.Null(await client.TryRefetchAsync(Url, first));
        Assert.Same(first, await client.GetDiscoveryAsync(Url));
    }

    [Fact]
    public async Task ARefetchThatFailsIsRetriedAfterTheShortWait()
    {
        var client = Client();
        var stale = await client.GetDiscoveryAsync(Url);
        _idp.Down = true;
        Assert.Null(await client.TryRefetchAsync(Url, stale));

        _idp.Down = false;
        _idp.PublishK2 = true;
        Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2, (await client.TryRefetchAsync(Url, stale))!.SigningKeys.Count);
    }
}

/// <summary>A fake IdP that can rotate its signing key and go down. Counts discovery and JWKS fetches.</summary>
internal sealed class RotatingIdp : HttpMessageHandler
{
    public const string Issuer = "https://rot-idp.test";
    private const string Email = "rotuser@oidctest.com";

    public readonly RSA K1 = RSA.Create(2048);
    public readonly RSA K2 = RSA.Create(2048);
    public volatile string ActiveKid = "k1";
    public volatile bool PublishK2 = false;      // JWKS returns [K1] until set, then [K1, K2]
    public volatile bool Down = false;           // discovery + JWKS answer 503
    public volatile bool ReuseKid = false;       // rotate to K2 under the kid "k1"
    public volatile bool SignUnpublished = false; // sign with a key the JWKS never lists
    public volatile bool HangBody = false;       // discovery answers headers and no end of body
    public volatile string? JwksBody;             // jwks_uri answers 200 with this instead
    public volatile string DocumentIssuer = Issuer;
    public TaskCompletionSource? Gate;           // discovery answers once this completes
    private readonly RSA _unpublished = RSA.Create(2048);
    public string? Nonce;
    public int DiscoveryFetches, JwksFetches;

    private RSA Active => ActiveKid == "k1" ? K1 : K2;

    private static object Jwk(string kid, RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        return new { kty = "RSA", use = "sig", kid, alg = "RS256",
            n = Base64UrlEncoder.Encode(p.Modulus!), e = Base64UrlEncoder.Encode(p.Exponent!) };
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode s = HttpStatusCode.OK) =>
        new(s) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/.well-known/openid-configuration"))
        {
            Interlocked.Increment(ref DiscoveryFetches);
            await Task.Delay(50, ct); // widen the single-flight window
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            if (Down) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (HangBody) return new HttpResponseMessage { Content = new StreamContent(new NeverEndingStream()) };
            return Json(new Dictionary<string, object>
            {
                ["issuer"] = DocumentIssuer,
                ["authorization_endpoint"] = $"{Issuer}/authorize",
                ["token_endpoint"] = $"{Issuer}/token",
                ["jwks_uri"] = $"{Issuer}/jwks",
                ["userinfo_endpoint"] = $"{Issuer}/userinfo",
            });
        }
        if (path.EndsWith("/jwks"))
        {
            Interlocked.Increment(ref JwksFetches);
            if (Down) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (JwksBody is { } body) return new HttpResponseMessage { Content = new StringContent(body) };
            var keys = ReuseKid ? new[] { Jwk("k1", K2) }
                : PublishK2 ? new[] { Jwk("k1", K1), Jwk("k2", K2) }
                : new[] { Jwk("k1", K1) };
            return Json(new { keys });
        }
        if (path.EndsWith("/token"))
        {
            var now = DateTime.UtcNow;
            var h = new JsonWebTokenHandler();
            var (rsa, kid) = SignUnpublished ? (_unpublished, "k9") : ReuseKid ? (K2, "k1") : (Active, ActiveKid);
            var creds = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = kid }, SecurityAlgorithms.RsaSha256);
            var claims = new Dictionary<string, object>
                { ["sub"] = "rot-sub-1", ["email"] = Email, ["email_verified"] = true, ["name"] = "Rot User" };
            if (Nonce is not null) claims["nonce"] = Nonce;
            var id = h.CreateToken(new SecurityTokenDescriptor
            { Issuer = Issuer, Audience = "test-oidc-client", IssuedAt = now, Expires = now.AddHours(1), SigningCredentials = creds, Claims = claims });
            return Json(new { access_token = id, id_token = id, token_type = "Bearer", expires_in = 3600 });
        }
        if (path.EndsWith("/userinfo"))
            return Json(new { sub = "rot-sub-1", email = Email, email_verified = true, name = "Rot User" });
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

internal sealed class NeverEndingStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return 0;
    }
}
