using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

[Collection("Azurite")]
public sealed class OidcSsoEndpointTests : IAsyncLifetime
{
    private readonly OidcMockHandler _oidcMock = new();
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private string _connectionId = null!;
    private string _adminToken = null!;

    public OidcSsoEndpointTests(AzuriteFixture azurite)
    {
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidcMock,
            AzuriteConnectionString = azurite.ConnectionString
        };
    }

    public async Task InitializeAsync()
    {
        // Mock IdP asserts an address within the connection's allowed domain (configured below).
        _oidcMock.Email = "oidcuser@oidctest.com";
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);

        _connectionId = await CreateConnectionAsync(["oidctest.com"]);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    // Creates an OIDC connection (optionally with AllowedDomains) and returns its connectionId.
    private async Task<string> CreateConnectionAsync(string[]? allowedDomains)
    {
        var response = await _client.SendAsync(AdminRequest(HttpMethod.Post, "/api/v1/oidc/connections",
            new
            {
                connectionName = "Test OIDC IdP",
                metadataLocation = $"{_oidcMock.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                allowedDomains = allowedDomains ?? Array.Empty<string>(),
                jitProvisioningEnabled = true
            }));
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("connectionId").GetString()!;
    }

    private HttpRequestMessage AdminRequest(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>Each anonymous hit on the login route stores a state row, so the route has a budget.</summary>
    [Fact]
    public async Task OidcLogin_PastItsBudget_IsRefused_AndStoresNoMore()
    {
        var other = await CreateConnectionAsync(["beside.test"]);
        var rows = _factory.Services.GetRequiredKeyedService<TableClient>("OidcStateStore");
        async Task<int> StoredAsync() =>
            await rows.QueryAsync<TableEntity>($"ConnectionId eq '{_connectionId}'").CountAsync();

        for (var i = 0; i < 60; i++)
            Assert.Equal(HttpStatusCode.Redirect, (await _client.GetAsync($"/oidc/{_connectionId}/login")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await _client.GetAsync($"/oidc/{_connectionId}/login")).StatusCode);
        Assert.Equal(60, await StoredAsync());

        Assert.Equal(HttpStatusCode.Redirect, (await _client.GetAsync($"/oidc/{other}/login")).StatusCode);
    }

    [Fact]
    public async Task OidcLogin_RedirectsToIdp()
    {
        var response = await _client.GetAsync($"/oidc/{_connectionId}/login");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var location = response.Headers.Location!.ToString();
        Assert.Contains("oidc-idp.test/authorize", location);
        Assert.Contains("client_id=test-oidc-client", location);
        Assert.Contains("response_type=code", location);
        Assert.Contains("code_challenge=", location);
        Assert.Contains("state=", location);
    }

    [Fact]
    public async Task OidcLogin_WithReturnUrl_StoresIt()
    {
        var response = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl=/dashboard");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // State is stored with returnUrl — we can't inspect it directly but the redirect should work
    }

    [Fact]
    public async Task OidcLogin_WithLoginHint_ForwardsLoginHintToIdp()
    {
        // M7: the straight-to-IdP prefill (authorize appends &loginHint=) must reach the upstream as the
        // standard OIDC login_hint — previously it was silently dropped for OIDC connections.
        var response = await _client.GetAsync($"/oidc/{_connectionId}/login?loginHint={Uri.EscapeDataString("prefill@oidctest.com")}");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("login_hint=prefill%40oidctest.com", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task OidcLogin_InvalidConnection_Returns404()
    {
        var response = await _client.GetAsync("/oidc/nonexistent/login");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task OidcCallback_MissingCode_Returns400()
    {
        var response = await _client.GetAsync("/oidc/callback?state=invalid");
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task OidcCallback_InvalidState_Returns400()
    {
        var response = await _client.GetAsync("/oidc/callback?code=test&state=invalid-state");
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task OidcCallback_IdpError_RedirectsWithError()
    {
        var response = await _client.GetAsync("/oidc/callback?error=access_denied&error_description=User+cancelled");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var location = response.Headers.Location!.ToString();
        Assert.Contains("error=oidc_error", location);
    }

    private const string SignInReturnUrl = "/connect/authorize?client_id=reader&scope=openid&state=a%26b";

    private static (string, string)[] Refused(string? returnUrl) =>
    [
        ("error", "oidc_error"), ("error_description", "User cancelled"),
        .. returnUrl is null ? Array.Empty<(string, string)>() : [("returnUrl", returnUrl)],
    ];

    /// <summary>Leaves for the provider, and returns the state it is to answer with.</summary>
    private async Task<string> LeaveForTheProviderAsync(HttpClient browser, string? returnUrl)
    {
        var login = await browser.GetAsync($"/oidc/{_connectionId}/login"
            + (returnUrl is null ? "" : "?returnUrl=" + Uri.EscapeDataString(returnUrl)));
        var sent = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        _oidcMock.Nonce = sent["nonce"]!;
        return sent["state"]!;
    }

    /// <summary>The provider sends the person back having refused them, or having been cancelled.</summary>
    private static async Task<string> ComeBackRefusedAsync(HttpClient browser, string state)
    {
        var landing = await browser.GetAsync(
            $"/oidc/callback?error=access_denied&error_description=User+cancelled&state={Uri.EscapeDataString(state)}");
        Assert.Equal(HttpStatusCode.Redirect, landing.StatusCode);
        var location = landing.Headers.Location!.ToString();
        Assert.Equal("/login", location.Split('?')[0]);
        return location;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OidcCallback_IdpError_CarriesTheSignInOnTheLanding(bool withSet)
    {
        await _factory.NameClientAsync("reader", withSet);
        var state = await LeaveForTheProviderAsync(_client, SignInReturnUrl);

        var landing = await ComeBackRefusedAsync(_client, state);

        Assert.Equal(Refused(SignInReturnUrl), LoginPageBranding.QueryOf(landing));
        Assert.Equal(withSet ? LoginPageBranding.SetAppName : LoginPageBranding.TenantAppName, await _factory.AppNameAtAsync(landing));
    }

    /// <summary>Cancel at the provider, press Back to its page, and complete there: the same state comes back.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OidcCallback_CancelledThenCompletedAtTheProvider_SignsIn(bool hostHasSets)
    {
        if (hostHasSets) await _factory.NameClientAsync("reader", withSet: true);
        var state = await LeaveForTheProviderAsync(_client, SignInReturnUrl);

        var landing = await ComeBackRefusedAsync(_client, state);
        var completed = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");

        // A host with no sets lands as it did before branding sets.
        Assert.Equal(Refused(hostHasSets ? SignInReturnUrl : null), LoginPageBranding.QueryOf(landing));
        Assert.Equal(HttpStatusCode.Redirect, completed.StatusCode);
        Assert.Equal(SignInReturnUrl, completed.Headers.Location?.ToString());
    }

    /// <summary>
    /// A state this browser did not leave with says nothing about its sign-in, and an error is not a way to end
    /// somebody else's: that one still completes.
    /// </summary>
    [Fact]
    public async Task OidcCallback_IdpErrorWithAStateThatIsNotThisBrowsers_LandsAsBefore_AndLeavesTheStateAlone()
    {
        await _factory.NameClientAsync("reader", withSet: true);
        var state = await LeaveForTheProviderAsync(_client, "/profile?theirs=1");
        var nonce = _oidcMock.Nonce;
        var withoutACookie = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var withItsOwnSignIn = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var ownState = await LeaveForTheProviderAsync(withItsOwnSignIn, SignInReturnUrl);

        Assert.Equal(Refused(null), LoginPageBranding.QueryOf(await ComeBackRefusedAsync(withoutACookie, state)));
        Assert.Equal(Refused(null), LoginPageBranding.QueryOf(await ComeBackRefusedAsync(withItsOwnSignIn, state)));

        // Its own sign-in went on too: the cookie it is bound by is still there.
        Assert.Equal(Refused(SignInReturnUrl), LoginPageBranding.QueryOf(await ComeBackRefusedAsync(withItsOwnSignIn, ownState)));
        _oidcMock.Nonce = nonce;
        var completed = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");
        Assert.Equal("/profile?theirs=1", completed.Headers.Location?.ToString());
    }

    [Fact]
    public async Task OidcCallback_IdpErrorForASignInThatNamedNoReturnUrl_LandsAsBefore()
    {
        var state = await LeaveForTheProviderAsync(_client, returnUrl: null);

        Assert.Equal(Refused(null), LoginPageBranding.QueryOf(await ComeBackRefusedAsync(_client, state)));
    }

    private sealed class UnreadableStateStore(Authagonal.Core.Services.IOidcStateStore inner) : Authagonal.Core.Services.IOidcStateStore
    {
        public Task StoreAsync(string state, string connectionId, string returnUrl, string codeVerifier, string nonce, CancellationToken ct = default) =>
            inner.StoreAsync(state, connectionId, returnUrl, codeVerifier, nonce, ct);

        public Task<Authagonal.Core.Services.OidcStateData?> ConsumeAsync(string state, CancellationToken ct = default) =>
            throw new InvalidOperationException("state store down");

        public Task<Authagonal.Core.Services.OidcStateData?> PeekAsync(string state, CancellationToken ct = default) =>
            throw new InvalidOperationException("state store down");
    }

    /// <summary>The error is the provider's to give and does not wait on the state store.</summary>
    [Fact]
    public async Task OidcCallback_IdpErrorWhileTheStateStoreIsDown_StillLands()
    {
        await using var factory = new AuthagonalTestFactory { WrapOidcStateStore = inner => new UnreadableStateStore(inner) };
        var browser = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.NameClientAsync("reader", withSet: true);
        browser.DefaultRequestHeaders.Add("Cookie", "oidc_state=some-state");

        Assert.Equal(Refused(null), LoginPageBranding.QueryOf(await ComeBackRefusedAsync(browser, "some-state")));
    }

    [Fact]
    public async Task OidcCallback_FullFlow_CreatesUserAndRedirects()
    {
        // Step 1: Initiate login to get state stored
        var loginResponse = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl=/");
        Assert.Equal(HttpStatusCode.Redirect, loginResponse.StatusCode);

        // Extract state and nonce from the redirect URL
        var authorizeUrl = loginResponse.Headers.Location!.ToString();
        var queryString = new Uri(authorizeUrl).Query;
        var qs = HttpUtility.ParseQueryString(queryString);
        var state = qs["state"]!;
        var nonce = qs["nonce"]!;

        // Set the nonce on the mock so the ID token matches
        _oidcMock.Nonce = nonce;

        // Step 2: Simulate IdP callback with the code and state
        var callbackResponse = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");

        // Should redirect to returnUrl (or login page on success)
        Assert.True(
            callbackResponse.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.OK,
            $"Expected redirect or OK, got {callbackResponse.StatusCode}");

        // Verify user was created
        var user = await _factory.UserStore.FindByEmailAsync(_oidcMock.Email);
        Assert.NotNull(user);
        Assert.Equal(_oidcMock.Email, user.Email);
    }

    [Fact]
    public async Task OidcCallback_ExistingUser_LinksExternalLogin()
    {
        // Pre-create the user
        await _factory.SeedTestUserAsync(email: _oidcMock.Email);

        // Run the full OIDC flow
        var loginResponse = await _client.GetAsync($"/oidc/{_connectionId}/login");
        var authorizeUrl = loginResponse.Headers.Location!.ToString();
        var qs = HttpUtility.ParseQueryString(new Uri(authorizeUrl).Query);
        var state = qs["state"]!;
        _oidcMock.Nonce = qs["nonce"]!;

        var callbackResponse = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");

        Assert.True(
            callbackResponse.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.OK,
            $"Expected redirect or OK, got {callbackResponse.StatusCode}");

        // Verify external login was linked
        var logins = await _factory.UserStore.GetLoginsAsync(
            (await _factory.UserStore.FindByEmailAsync(_oidcMock.Email))!.Id);
        Assert.Contains(logins, l => l.Provider.StartsWith("oidc:"));
    }

    [Fact]
    public async Task OidcCallback_DomainAuthorised_NoVerifiedClaim_ExistingUser_Links()
    {
        // F36: matching SAML, the connection's AllowedDomains vouch is the trust anchor for attaching to a
        // pre-existing account. When the domain IS authorised, the IdP's assertion links even if the
        // upstream says nothing about whether the email is verified — the admin has explicitly trusted this
        // IdP for the domain. (An explicit email_verified=false is refused; see ConnectionDomainScopeTests.)
        _oidcMock.OmitEmailVerified = true;
        await _factory.SeedTestUserAsync(email: _oidcMock.Email);

        var loginResponse = await _client.GetAsync($"/oidc/{_connectionId}/login");
        var qs = HttpUtility.ParseQueryString(new Uri(loginResponse.Headers.Location!.ToString()).Query);
        _oidcMock.Nonce = qs["nonce"]!;
        var state = qs["state"]!;

        await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");

        var user = await _factory.UserStore.FindByEmailAsync(_oidcMock.Email);
        var logins = await _factory.UserStore.GetLoginsAsync(user!.Id);
        Assert.Contains(logins, l => l.Provider.StartsWith("oidc:"));
    }

    [Fact]
    public async Task OidcCallback_NotDomainAuthorised_ExistingUser_NotLinked()
    {
        // F36: a connection NOT authorised for the email's domain (empty AllowedDomains) must refuse to
        // attach to a pre-existing local account even on a VERIFIED email — email_verified alone is an
        // upstream-controlled boolean and can't be allowed to seize an existing (possibly admin) account.
        var conn = await CreateConnectionAsync(allowedDomains: null);
        _oidcMock.EmailVerified = true;
        await _factory.SeedTestUserAsync(email: _oidcMock.Email);

        var loginResponse = await _client.GetAsync($"/oidc/{conn}/login");
        var qs = HttpUtility.ParseQueryString(new Uri(loginResponse.Headers.Location!.ToString()).Query);
        _oidcMock.Nonce = qs["nonce"]!;
        var state = qs["state"]!;

        var cb = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");

        // Rejected with access_denied, and no external login attached.
        Assert.Equal(HttpStatusCode.Redirect, cb.StatusCode);
        Assert.Contains("access_denied", cb.Headers.Location!.ToString());
        var user = await _factory.UserStore.FindByEmailAsync(_oidcMock.Email);
        var logins = await _factory.UserStore.GetLoginsAsync(user!.Id);
        Assert.DoesNotContain(logins, l => l.Provider.StartsWith("oidc:"));
    }

    [Fact]
    public async Task OidcCallback_TokenExchangeFails_RedirectsWithError()
    {
        _oidcMock.FailTokenExchange = true;

        var loginResponse = await _client.GetAsync($"/oidc/{_connectionId}/login");
        var authorizeUrl = loginResponse.Headers.Location!.ToString();
        var state = HttpUtility.ParseQueryString(new Uri(authorizeUrl).Query)["state"]!;

        var callbackResponse = await _client.GetAsync($"/oidc/callback?code=bad-code&state={Uri.EscapeDataString(state)}");

        Assert.Equal(HttpStatusCode.Redirect, callbackResponse.StatusCode);
        var location = callbackResponse.Headers.Location!.ToString();
        Assert.Contains("error", location);
    }

    [Fact]
    public async Task OidcCallback_MfaEnrolledUser_RoutesThroughMfaChallenge()
    {
        // F42: a federated login for an MFA-enrolled user is only the FIRST factor — the callback must
        // redirect to the local MFA challenge, not sign a fully-authenticated session.
        var user = await _factory.SeedTestUserAsync(email: _oidcMock.Email);
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Type = MfaCredentialType.Totp,
            Name = "TOTP",
            SecretProtected = "seed",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var loginResponse = await _client.GetAsync($"/oidc/{_connectionId}/login");
        var qs = HttpUtility.ParseQueryString(new Uri(loginResponse.Headers.Location!.ToString()).Query);
        _oidcMock.Nonce = qs["nonce"]!;
        var state = qs["state"]!;

        var cb = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");

        Assert.Equal(HttpStatusCode.Redirect, cb.StatusCode);
        var location = cb.Headers.Location!.ToString();
        Assert.Contains("/mfa-challenge", location);
        Assert.Contains("challengeId=", location);
    }

    /// <summary>
    /// An OIDC sign-in is not a password sign-in: a user flagged PasswordChangeRequired still gets a session
    /// from it. Only the password sign-in is gated.
    /// </summary>
    [Fact]
    public async Task OidcCallback_FlaggedUser_IsNotGated()
    {
        var user = await _factory.SeedTestUserAsync(email: _oidcMock.Email);
        user.PasswordChangeRequired = true;
        await _factory.UserStore.UpdateAsync(user);

        var loginResponse = await _client.GetAsync($"/oidc/{_connectionId}/login");
        var qs = HttpUtility.ParseQueryString(new Uri(loginResponse.Headers.Location!.ToString()).Query);
        _oidcMock.Nonce = qs["nonce"]!;
        var state = qs["state"]!;

        var cb = await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");

        Assert.Equal(HttpStatusCode.Redirect, cb.StatusCode);
        var location = cb.Headers.Location!.ToString();
        Assert.DoesNotContain("error=", location, StringComparison.Ordinal);
        Assert.DoesNotContain("password_change_required", location, StringComparison.Ordinal);
        Assert.True(cb.Headers.Contains("Set-Cookie"), "the OIDC sign-in issues a session");

        var session = await _client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        Assert.Equal(user.Id, (await session.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetString());
        Assert.True((await _factory.UserStore.GetAsync(user.Id))!.PasswordChangeRequired, "federation does not clear it");
    }

    [Fact]
    public async Task OidcCallback_MissingStateCookie_RejectedAsLoginCsrf()
    {
        // F48d: a callback delivered to a DIFFERENT browser (one that never got the oidc_state binding
        // cookie) must be rejected even with an otherwise-valid state — the login-CSRF defense.
        var loginResponse = await _client.GetAsync($"/oidc/{_connectionId}/login");
        var qs = HttpUtility.ParseQueryString(new Uri(loginResponse.Headers.Location!.ToString()).Query);
        var state = qs["state"]!;

        var otherBrowser = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var cb = await otherBrowser.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(state)}");

        Assert.Equal(HttpStatusCode.BadRequest, cb.StatusCode);
        var json = await cb.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_state", json.GetProperty("error").GetString());
    }

    // -------------------------------------------------------------------------------------------
    // F215 — OIDC Core §3.1.3.7 steps 4-5: azp and the multi-audience case.
    //
    // This path had no coverage at all, which is how a fix that READ correctly shipped as dead code:
    // it counted audiences with `audClaim is IEnumerable<string>`, but IdentityModel surfaces a
    // repeated claim as a List<object> and a single one as a string, so the count was always 1 and
    // `audiences > 1` never ran. Nothing failed. The three tests below fix that, and the ordering
    // matters — the accepted case is what proves the refusals are about azp rather than about the
    // harness failing to produce a usable multi-audience token.
    // -------------------------------------------------------------------------------------------

    /// <summary>
    /// aud names this client AND another party, with no azp. ValidAudience is satisfied by ANY
    /// matching entry, so IdentityModel passes it; §3.1.3.7 step 4 says the RP must not.
    /// </summary>
    [Fact]
    public async Task OidcCallback_MultiAudienceIdTokenWithoutAzp_IsRefused()
    {
        _oidcMock.Audiences = ["test-oidc-client", "some-other-rp"];
        _oidcMock.Azp = null;

        var cb = await CompleteCallbackAsync();

        await AssertRefusedWithoutCreatingUserAsync(cb);
    }

    /// <summary>
    /// azp names a different party, so the token was authorized for someone else even though this
    /// client is in aud. Refused wherever azp appears, single- or multi-audience.
    /// </summary>
    [Fact]
    public async Task OidcCallback_AzpForAnotherParty_IsRefused()
    {
        _oidcMock.Audiences = ["test-oidc-client"];
        _oidcMock.Azp = "some-other-rp";

        var cb = await CompleteCallbackAsync();

        await AssertRefusedWithoutCreatingUserAsync(cb);
    }

    /// <summary>
    /// The counterweight, and the reason the two refusals above mean anything: the same multi-audience
    /// token WITH a correct azp is accepted and provisions the user. Without this, both tests above
    /// would pass just as happily against a harness that emitted an unusable token, or against a fix
    /// that refused every multi-audience token outright.
    /// </summary>
    [Fact]
    public async Task OidcCallback_MultiAudienceWithMatchingAzp_IsAccepted()
    {
        _oidcMock.Audiences = ["test-oidc-client", "some-other-rp"];
        _oidcMock.Azp = "test-oidc-client";

        var cb = await CompleteCallbackAsync();

        Assert.Equal(HttpStatusCode.Redirect, cb.StatusCode);
        Assert.DoesNotContain("error=", cb.Headers.Location!.ToString());
        Assert.NotNull(await _factory.UserStore.FindByEmailAsync(_oidcMock.Email));
    }

    /// <summary>Drives login -> callback with the nonce wired up, the way the full-flow test does.</summary>
    private async Task<HttpResponseMessage> CompleteCallbackAsync()
    {
        var loginResponse = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl=/");
        var qs = HttpUtility.ParseQueryString(new Uri(loginResponse.Headers.Location!.ToString()).Query);
        _oidcMock.Nonce = qs["nonce"]!;

        return await _client.GetAsync(
            $"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(qs["state"]!)}");
    }

    /// <summary>
    /// The redirect carries oidc_error AND no account was provisioned. The second half is the load-
    /// bearing one: error_description is deliberately generic, so the status alone cannot tell an azp
    /// refusal from any other validation failure, but a JIT-provisioned user is created only if the
    /// callback ran to completion.
    /// </summary>
    private async Task AssertRefusedWithoutCreatingUserAsync(HttpResponseMessage cb)
    {
        Assert.Equal(HttpStatusCode.Redirect, cb.StatusCode);
        var location = cb.Headers.Location!.ToString();
        Assert.Contains("error=oidc_error", location);
        Assert.Null(await _factory.UserStore.FindByEmailAsync(_oidcMock.Email));
    }

    [Fact]
    public async Task SsoCheck_OidcDomain_ReturnsSsoRequired()
    {
        var response = await _client.GetAsync("/api/auth/sso-check?email=user@oidctest.com");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("ssoRequired").GetBoolean());
    }

    [Fact]
    public async Task OidcLogin_ForwardsStandardScopes_DropsCustom()
    {
        // F40: only STANDARD OIDC scopes ride to the upstream — the downstream RP's custom API scope
        // (projects-api.read) is dropped, since a strict IdP like Google 400s invalid_scope on it and the
        // upstream only needs to identify the user. profile/email are forwarded because they're standard.
        var originalAuthorize = "/connect/authorize?client_id=foo&scope=openid+profile+email+projects-api.read&response_type=code";
        var encoded = Uri.EscapeDataString(originalAuthorize);
        var response = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl={encoded}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var qs = HttpUtility.ParseQueryString(new Uri(response.Headers.Location!.ToString()).Query);
        var scopes = qs["scope"]!.Split(' ');
        Assert.Contains("openid", scopes);
        Assert.Contains("profile", scopes);
        Assert.Contains("email", scopes);
        Assert.DoesNotContain("projects-api.read", scopes);
    }

    [Fact]
    public async Task OidcLogin_NoReturnUrlScope_FallsBackToBaseline()
    {
        var response = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl=/dashboard");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var qs = HttpUtility.ParseQueryString(new Uri(response.Headers.Location!.ToString()).Query);
        Assert.Equal("openid profile email", qs["scope"]);
    }

    [Fact]
    public async Task OidcLogin_ForwardedScope_AlwaysIncludesOpenid()
    {
        // If the downstream RP asked only for a custom scope (no standard ones), the upstream still needs
        // openid to mint an id_token we can validate — it's added back, and the custom scope is dropped (F40).
        var originalAuthorize = "/connect/authorize?client_id=foo&scope=projects-api.read&response_type=code";
        var encoded = Uri.EscapeDataString(originalAuthorize);
        var response = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl={encoded}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var qs = HttpUtility.ParseQueryString(new Uri(response.Headers.Location!.ToString()).Query);
        var scopes = qs["scope"]!.Split(' ');
        Assert.Contains("openid", scopes);
        Assert.DoesNotContain("projects-api.read", scopes);
    }

    [Fact]
    public async Task OidcLogin_ForwardsWhitelistedPassthroughParam()
    {
        // Configure a separate connection with link_token in PassthroughParams.
        // Admin API doesn't expose PUT for OIDC connections so we create a fresh one.
        var createResponse = await _client.SendAsync(AdminRequest(HttpMethod.Post, "/api/v1/oidc/connections",
            new
            {
                connectionName = "Test OIDC IdP With Passthrough",
                metadataLocation = $"{_oidcMock.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                allowedDomains = Array.Empty<string>(),
                passthroughParams = new[] { "link_token" }
            }));
        createResponse.EnsureSuccessStatusCode();
        var passthroughConnId = (await createResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("connectionId").GetString()!;

        // Original /authorize URL carries link_token=tok-123. /oidc/login should
        // pull it off the returnUrl and forward to the upstream authorize URL.
        var originalAuthorize = "/connect/authorize?client_id=foo&scope=openid&link_token=tok-123";
        var encoded = Uri.EscapeDataString(originalAuthorize);
        var response = await _client.GetAsync($"/oidc/{passthroughConnId}/login?returnUrl={encoded}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var qs = HttpUtility.ParseQueryString(new Uri(response.Headers.Location!.ToString()).Query);
        Assert.Equal("tok-123", qs["link_token"]);
    }

    [Fact]
    public async Task OidcLogin_DropsNonWhitelistedParams()
    {
        // Default connection has no passthroughParams. An incoming `link_token`
        // should NOT reach the upstream URL — only the whitelist flows through.
        var originalAuthorize = "/connect/authorize?client_id=foo&scope=openid&link_token=secret-leak";
        var encoded = Uri.EscapeDataString(originalAuthorize);
        var response = await _client.GetAsync($"/oidc/{_connectionId}/login?returnUrl={encoded}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var qs = HttpUtility.ParseQueryString(new Uri(response.Headers.Location!.ToString()).Query);
        Assert.Null(qs["link_token"]);
    }

    /// <summary>
    /// Provisioning refuses a user the OIDC callback has just created: 400 provisioning_rejected, the user is
    /// rolled back out of every store, and the same sign-in made again (a fresh login and callback, since the
    /// state is single-use), once provisioning succeeds, creates the user.
    /// </summary>
    [Fact]
    public async Task OidcCallback_NewUser_ProvisioningFailure_LeavesUserInNoPlace_Answers400_AndRetrySucceeds()
    {
        _factory.RefuseAfterARecord();

        var refused = await CompleteCallbackAsync();

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("provisioning_rejected", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        await _factory.AssertUserInNoPlaceAsync(_factory.Provisioning.Provisioned.Single(), _oidcMock.Email);

        _factory.ProvisionSuccessfully();
        var retry = await CompleteCallbackAsync();

        Assert.Equal(HttpStatusCode.Redirect, retry.StatusCode);
        Assert.DoesNotContain("error=", retry.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.NotNull(await _factory.UserStore.FindByEmailAsync(_oidcMock.Email));
    }
}
