using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Saml;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Tests;

/// <summary>
/// What a client asks about the freshness of a sign-in (<c>prompt=login</c>, <c>max_age</c>) reaches the
/// identity provider the sign-in is delegated to, and the session records when that provider says it
/// authenticated the user.
/// </summary>
[Collection("Azurite")]
public sealed class UpstreamAuthenticationDemandTests : IAsyncLifetime
{
    private const string Saml = "saml";
    private const string Oidc = "oidc";
    private const string SamlSpEntityId = "https://sp.test/demand";
    private const string SamlEmail = "demand@example.com";
    private const string OidcEmail = "demand@oidctest.com";
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "upstream-demand-code-verifier-0123456789-abcdefghij";

    private readonly OidcMockHandler _oidcMock = new() { Email = OidcEmail };
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private string _adminToken = null!;
    private string _samlConnectionId = null!;
    private string _oidcConnectionId = null!;

    public UpstreamAuthenticationDemandTests(AzuriteFixture azurite)
    {
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidcMock,
            AzuriteConnectionString = azurite.ConnectionString,
        };
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);

        _samlConnectionId = await CreateConnectionAsync("/api/v1/saml/connections", new
        {
            connectionName = "Demand SAML IdP",
            entityId = SamlSpEntityId,
            metadataXml = SamlTestHelper.BuildIdpMetadata(),
            allowedDomains = new[] { "example.com" },
            jitProvisioningEnabled = true,
        });
        _oidcConnectionId = await CreateConnectionAsync("/api/v1/oidc/connections", new
        {
            connectionName = "Demand OIDC IdP",
            metadataLocation = $"{_oidcMock.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
            allowedDomains = new[] { "oidctest.com" },
            jitProvisioningEnabled = true,
        });
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    // ── what the identity provider is asked ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("&prompt=login")]
    [InlineData("&max_age=300")]
    [InlineData("&max_age=0")]
    public async Task ASamlRequestForcesAuthenticationWhenTheClientAsksForAFreshSignIn(string demand)
    {
        var sent = await StartAsync(Browser(), Saml, demand);

        Assert.Equal("true", AuthnRequestOf(sent).GetAttribute("ForceAuthn"));
    }

    [Fact]
    public async Task ASamlRequestDoesNotForceAuthenticationWhenNothingIsAsked()
    {
        var sent = await StartAsync(Browser(), Saml, "");

        Assert.False(AuthnRequestOf(sent).HasAttribute("ForceAuthn"));
    }

    [Theory]
    [InlineData("&prompt=login", "login", "0")]
    [InlineData("&prompt=login&max_age=300", "login", "300")]
    [InlineData("&max_age=300", null, "300")]
    [InlineData("&max_age=0", "login", "0")]
    public async Task TheUpstreamOidcRequestCarriesTheDemand(string demand, string? prompt, string? maxAge)
    {
        var sent = await StartAsync(Browser(), Oidc, demand);
        var query = HttpUtility.ParseQueryString(sent.Query);

        Assert.Equal(prompt, query["prompt"]);
        Assert.Equal(maxAge, query["max_age"]);
    }

    [Fact]
    public async Task APassthroughMaxAgeIsNotSentBesideTheOneThatGoesWithPromptLogin()
    {
        var connection = (await _factory.OidcProviderStore.GetAsync(_oidcConnectionId))!;
        connection.PassthroughParams = ["max_age"];
        await _factory.OidcProviderStore.UpsertAsync(connection);

        var returnUrl = Uri.EscapeDataString("/connect/authorize?upstream_reauth=login");
        var response = await Browser().GetAsync($"/oidc/{_oidcConnectionId}/login?returnUrl={returnUrl}&max_age=600");

        Assert.Equal("0", HttpUtility.ParseQueryString(response.Headers.Location!.Query)["max_age"]);
    }

    [Fact]
    public async Task TheUpstreamOidcRequestCarriesNoDemandWhenNothingIsAsked()
    {
        var sent = await StartAsync(Browser(), Oidc, "");
        var query = HttpUtility.ParseQueryString(sent.Query);

        Assert.Null(query["prompt"]);
        Assert.Null(query["max_age"]);
    }

    // ── what the session records ─────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task AuthTimeIsWhenTheIdentityProviderSaysTheUserAuthenticated(string protocol)
    {
        var authenticatedAt = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();

        var browser = Browser();
        var sent = await StartAsync(browser, protocol, "");
        var back = await AnswerAsync(browser, protocol, sent, authenticatedAt);
        var result = await FinishAsync(browser, back);

        Assert.Equal(authenticatedAt, await AuthTimeOfAsync(result));
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task AuthTimeSurvivesTheSecondFactorStep(string protocol)
    {
        // The first sign-in provisions the user; the second factor is enrolled afterwards.
        var first = Browser();
        await AnswerAsync(first, protocol, await StartAsync(first, protocol, ""), authenticatedAt: null);
        var secret = await EnrolTotpAsync(protocol == Saml ? SamlEmail : OidcEmail);

        var authenticatedAt = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        var browser = Browser();
        var challenged = await AnswerAsync(browser, protocol, await StartAsync(browser, protocol, ""), authenticatedAt);
        Assert.Contains("/mfa-challenge?", challenged, StringComparison.Ordinal);
        var challenge = HttpUtility.ParseQueryString(challenged[challenged.IndexOf('?')..]);

        var verified = await browser.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId = challenge["challengeId"],
            method = "totp",
            code = _factory.Services.GetRequiredService<TotpService>().GenerateCode(secret),
        });
        Assert.True(verified.IsSuccessStatusCode, await verified.Content.ReadAsStringAsync());

        var result = await FinishAsync(browser, challenge["returnUrl"]!);

        Assert.Equal(authenticatedAt, await AuthTimeOfAsync(result));
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task AnAuthenticationTimeInTheFutureIsReadAsNow(string protocol)
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var browser = Browser();
        var sent = await StartAsync(browser, protocol, "");
        var back = await AnswerAsync(browser, protocol, sent, DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds());
        var result = await FinishAsync(browser, back);

        Assert.InRange(await AuthTimeOfAsync(result), before, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    // ── a sign-in too old for the request ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(Saml, "&max_age=300")]
    [InlineData(Oidc, "&max_age=300")]
    [InlineData(Saml, "&prompt=login")]
    [InlineData(Oidc, "&prompt=login")]
    public async Task ASignInTooOldForTheRequestEndsInLoginRequiredAtTheClient(string protocol, string demand)
    {
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, demand);
        var back = await AnswerAsync(browser, protocol, sent, DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds());

        var result = await FinishAsync(browser, back);

        Assert.StartsWith(RedirectUri, result, StringComparison.Ordinal);
        var query = HttpUtility.ParseQueryString(new Uri(result).Query);
        Assert.Equal("login_required", query["error"]);
        Assert.Equal("s1", query["state"]);
        Assert.Null(query["code"]);
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task ASignInWithinMaxAgeIssuesACode(string protocol)
    {
        var authenticatedAt = DateTimeOffset.UtcNow.AddSeconds(-60).ToUnixTimeSeconds();
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, "&max_age=300");
        var back = await AnswerAsync(browser, protocol, sent, authenticatedAt);

        var result = await FinishAsync(browser, back);

        Assert.Equal(authenticatedAt, await AuthTimeOfAsync(result));
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task ASignInInsideTheClockToleranceIsNotSentRoundAgain(string protocol)
    {
        var authenticatedAt = DateTimeOffset.UtcNow.AddSeconds(-90).ToUnixTimeSeconds();
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, "&max_age=60");
        var back = await AnswerAsync(browser, protocol, sent, authenticatedAt);

        var result = await FinishAsync(browser, back);

        Assert.Equal(authenticatedAt, await AuthTimeOfAsync(result));
    }

    [Fact]
    public async Task AConsentDemandStaysOnTheReturnUrlWhenMaxAgeIsHandedToSignIn()
    {
        var sent = await StartAsync(Browser(), Oidc, "&max_age=300&prompt=consent");
        var browser = Browser();
        var back = await AnswerAsync(browser, Oidc, await StartAsync(browser, Oidc, "&max_age=300&prompt=consent"),
            authenticatedAt: Now());

        Assert.Equal("300", HttpUtility.ParseQueryString(sent.Query)["max_age"]);
        Assert.Contains("prompt=consent", back, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task MaxAgeZeroAsksTheIdentityProviderOnce(string protocol)
    {
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, "&max_age=0");
        var back = await AnswerAsync(browser, protocol, sent, Now());

        var result = await FinishAsync(browser, back);

        Assert.StartsWith($"{RedirectUri}?code=", result, StringComparison.Ordinal);
    }

    // ── a provider that does not say when it authenticated the user ──────────────────────────────────

    [Theory]
    [InlineData(Saml, "&prompt=login")]
    [InlineData(Oidc, "&prompt=login")]
    [InlineData(Saml, "&max_age=300")]
    [InlineData(Oidc, "&max_age=300")]
    [InlineData(Saml, "&max_age=0")]
    [InlineData(Oidc, "&max_age=0")]
    public async Task AnUnstatedAuthenticationTimeCannotAnswerARequestForAFreshSignIn(string protocol, string demand)
    {
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, demand);
        var back = await AnswerAsync(browser, protocol, sent, authenticatedAt: null);

        var result = await FinishAsync(browser, back);

        AssertLoginRequired(result);
        Assert.Null(await _factory.UserStore.FindByEmailAsync(protocol == Saml ? SamlEmail : OidcEmail));
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task ASignInThatAsksForNothingNeedsNoStatedTime(string protocol)
    {
        var before = Now();
        var browser = Browser();
        var back = await AnswerAsync(browser, protocol, await StartAsync(browser, protocol, ""), authenticatedAt: null);

        var result = await FinishAsync(browser, back);

        Assert.InRange(await AuthTimeOfAsync(result), before, Now());
    }

    [Fact]
    public async Task AProviderThatIsMadeToStateTheTimeAnswersPromptLogin()
    {
        var first = Browser();
        var refused = await FinishAsync(first, await AnswerAsync(
            first, Oidc, await StartAsync(first, Oidc, "&prompt=login"), authenticatedAt: null));
        AssertLoginRequired(refused);

        var authenticatedAt = Now();
        var browser = Browser();
        var result = await FinishAsync(browser, await AnswerAsync(
            browser, Oidc, await StartAsync(browser, Oidc, "&prompt=login"), authenticatedAt));

        Assert.Equal(authenticatedAt, await AuthTimeOfAsync(result));
    }

    [Theory]
    [InlineData(Saml, "&prompt=login")]
    [InlineData(Oidc, "&prompt=login")]
    [InlineData(Saml, "&max_age=300")]
    [InlineData(Oidc, "&max_age=300")]
    public async Task AConnectionCanAcceptAnUnstatedAuthenticationTime(string protocol, string demand)
    {
        await AllowUnstatedAuthTimeAsync(protocol);
        var before = Now();
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, demand);
        var back = await AnswerAsync(browser, protocol, sent, authenticatedAt: null);

        var result = await FinishAsync(browser, back);

        Assert.InRange(await AuthTimeOfAsync(result), before, Now());
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task AConnectionThatAcceptsAnUnstatedTimeStillRefusesAStatedOldOne(string protocol)
    {
        await AllowUnstatedAuthTimeAsync(protocol);
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, "&max_age=300");
        var back = await AnswerAsync(browser, protocol, sent, DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds());

        AssertLoginRequired(await FinishAsync(browser, back));
    }

    [Theory]
    [InlineData(Saml, "&prompt=login", "not-a-time")]
    [InlineData(Saml, "&max_age=300", "")]
    [InlineData(Saml, "&max_age=300", "1969-01-01T00:00:00Z")]
    [InlineData(Oidc, "&prompt=login", "not-a-time")]
    [InlineData(Oidc, "&max_age=300", "0")]
    public async Task AConnectionThatAcceptsAnUnstatedTimeStillRefusesOneThatIsNotATime(
        string protocol, string demand, string stated)
    {
        await AllowUnstatedAuthTimeAsync(protocol);
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, demand);
        string back;
        if (protocol == Saml)
        {
            var response = SamlTestHelper.BuildSignedResponse(
                $"{AuthagonalTestFactory.TestIssuer}/saml/{_samlConnectionId}/acs", SamlSpEntityId, SamlEmail,
                inResponseTo: AuthnRequestOf(sent).GetAttribute("ID"),
                email: SamlEmail, signAssertion: true, rawAuthnInstant: stated);
            back = await LocationOfAsync(await browser.PostAsync($"/saml/{_samlConnectionId}/acs",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response })));
        }
        else
        {
            back = await AnswerOidcAsync(browser, sent, long.TryParse(stated, out var seconds) ? seconds : stated);
        }

        // Refused at the callback, or at the authorize request it returns to.
        AssertLoginRequired(back.StartsWith(RedirectUri, StringComparison.Ordinal) ? back : await FinishAsync(browser, back));
    }

    [Theory]
    [InlineData(Saml, "prompt", "login", "")]
    [InlineData(Oidc, "prompt", "login", "")]
    [InlineData(Saml, "max_age", "300", "")]
    [InlineData(Oidc, "max_age", "300", "")]
    [InlineData(Saml, "prompt", "login", "removed")]
    [InlineData(Oidc, "prompt", "login", "removed")]
    [InlineData(Saml, "max_age", "300", "removed")]
    [InlineData(Oidc, "max_age", "300", "removed")]
    public async Task APushedDemandIsNotAnsweredByAnUnstatedTime(string protocol, string key, string value, string edit)
    {
        var browser = Browser();
        var sent = await StartPushedAsync(browser, protocol, (key, value), edit == "removed" ? WithoutCarriedDemand : null);
        var back = await AnswerAsync(browser, protocol, sent, authenticatedAt: null);

        AssertLoginRequired(await FinishAsync(browser, back));
    }

    [Theory]
    [InlineData(Saml, "prompt", "login")]
    [InlineData(Oidc, "prompt", "login")]
    [InlineData(Saml, "max_age", "300")]
    [InlineData(Oidc, "max_age", "300")]
    public async Task APushedRequestOnAConnectionThatAcceptsAnUnstatedTimeGetsACode(string protocol, string key, string value)
    {
        await AllowUnstatedAuthTimeAsync(protocol);
        var browser = Browser();
        var sent = await StartPushedAsync(browser, protocol, (key, value));
        var back = await AnswerAsync(browser, protocol, sent, authenticatedAt: null);

        var result = await FinishAsync(browser, back);

        Assert.StartsWith($"{RedirectUri}?code=", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task ASessionWithNoStatedTimeDoesNotAnswerALaterMaxAge(string protocol)
    {
        var browser = Browser();
        await FinishAsync(browser, await AnswerAsync(browser, protocol, await StartAsync(browser, protocol, ""), authenticatedAt: null));
        var query = string.Join('&', AuthorizeParameters(protocol).Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

        // Without interaction it cannot be answered at all; with it, the provider is asked again.
        AssertLoginRequired(await LocationOfAsync(await browser.GetAsync($"/connect/authorize?{query}&max_age=3600&prompt=none")));
        var authenticatedAt = Now();
        var sent = await StartAsync(browser, protocol, "&max_age=3600");
        var result = await FinishAsync(browser, await AnswerAsync(browser, protocol, sent, authenticatedAt));

        Assert.Equal(authenticatedAt, await AuthTimeOfAsync(result));
    }

    // ── changing the setting on an existing OIDC connection ──────────────────────────────────────────

    [Fact]
    public async Task TheSettingCanBeChangedOnAnExistingOidcConnection()
    {
        var url = $"/api/v1/oidc/connections/{_oidcConnectionId}";

        // As the SAML update route does, a field it does not take is ignored.
        var updated = await AdminAsync(HttpMethod.Put, url, new { allowUnstatedAuthTime = true, clientId = "another-client" });
        var body = await updated.Content.ReadAsStringAsync();
        Assert.True(updated.IsSuccessStatusCode, body);
        Assert.True(JsonDocument.Parse(body).RootElement.GetProperty("allowUnstatedAuthTime").GetBoolean());
        Assert.Equal("", JsonDocument.Parse(body).RootElement.GetProperty("clientSecret").GetString());

        var stored = await _factory.OidcProviderStore.GetAsync(_oidcConnectionId);
        Assert.True(stored!.AllowUnstatedAuthTime);
        Assert.Equal("test-oidc-client", stored.ClientId);
        Assert.NotEqual("", stored.ClientSecret);

        // Absent leaves it as it is.
        (await AdminAsync(HttpMethod.Put, url, new { })).EnsureSuccessStatusCode();
        Assert.True((await _factory.OidcProviderStore.GetAsync(_oidcConnectionId))!.AllowUnstatedAuthTime);

        (await AdminAsync(HttpMethod.Put, url, new { allowUnstatedAuthTime = false })).EnsureSuccessStatusCode();
        Assert.False((await _factory.OidcProviderStore.GetAsync(_oidcConnectionId))!.AllowUnstatedAuthTime);
    }

    [Fact]
    public async Task ChangingAnOidcConnectionNeedsAnAdministratorAndAnExistingConnection()
    {
        var missing = await AdminAsync(HttpMethod.Put, "/api/v1/oidc/connections/none", new { allowUnstatedAuthTime = true });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var anonymous = await _client.PutAsJsonAsync(
            $"/api/v1/oidc/connections/{_oidcConnectionId}", new { allowUnstatedAuthTime = true });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.False((await _factory.OidcProviderStore.GetAsync(_oidcConnectionId))!.AllowUnstatedAuthTime);
    }

    // ── pushed requests, whose demand is not on the authorize URL ────────────────────────────────────

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task APushedPromptLoginRequestCompletesWhenTheUpstreamClockIsBehind(string protocol)
    {
        var browser = Browser();
        var sent = await StartPushedAsync(browser, protocol, ("prompt", "login"));
        var back = await AnswerAsync(browser, protocol, sent, DateTimeOffset.UtcNow.AddSeconds(-90).ToUnixTimeSeconds());

        var result = await FinishAsync(browser, back);

        Assert.StartsWith($"{RedirectUri}?code=", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Saml, "prompt", "select_account")]
    [InlineData(Oidc, "prompt", "select_account")]
    [InlineData(Saml, "max_age", "0")]
    [InlineData(Oidc, "max_age", "0")]
    public async Task APushedRequestCompletesAfterOneRoundTrip(string protocol, string key, string value)
    {
        var browser = Browser();
        var sent = await StartPushedAsync(browser, protocol, (key, value));
        var back = await AnswerAsync(browser, protocol, sent, DateTimeOffset.UtcNow.AddSeconds(-90).ToUnixTimeSeconds());

        var result = await FinishAsync(browser, back);

        Assert.StartsWith($"{RedirectUri}?code=", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task APushedRequestForAFreshSignInReachesTheIdentityProvider(string protocol)
    {
        var sent = await StartPushedAsync(Browser(), protocol, ("max_age", "300"));

        if (protocol == Saml)
            Assert.Equal("true", AuthnRequestOf(sent).GetAttribute("ForceAuthn"));
        else
            Assert.Equal("300", HttpUtility.ParseQueryString(sent.Query)["max_age"]);
    }

    /// <summary>
    /// The demand reaches the provider on a URL the browser holds, and a browser that drops it there gets an
    /// old sign-in accepted. The pushed request still asks for it, so authorize does not issue a code on it.
    /// </summary>
    [Theory]
    [InlineData(Saml, "prompt", "login", true)]
    [InlineData(Oidc, "prompt", "login", true)]
    [InlineData(Saml, "max_age", "300", true)]
    [InlineData(Oidc, "max_age", "300", true)]
    [InlineData(Saml, "prompt", "login", false)]
    [InlineData(Oidc, "prompt", "login", false)]
    [InlineData(Saml, "max_age", "300", false)]
    [InlineData(Oidc, "max_age", "300", false)]
    public async Task APushedDemandHoldsWhateverTheBrowserCarries(string protocol, string key, string value, bool edited)
    {
        var browser = Browser();
        var sent = await StartPushedAsync(browser, protocol, (key, value), edited ? WithoutCarriedDemand : null);
        var back = await AnswerAsync(browser, protocol, sent, DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds());

        var result = await FinishAsync(browser, back);

        Assert.StartsWith(RedirectUri, result, StringComparison.Ordinal);
        var query = HttpUtility.ParseQueryString(new Uri(result).Query);
        Assert.Equal("login_required", query["error"]);
        Assert.Equal("s1", query["state"]);
        Assert.Null(query["code"]);
    }

    [Theory]
    [InlineData(Saml)]
    [InlineData(Oidc)]
    public async Task ASessionFromBeforeThePushGoesBackToTheIdentityProvider(string protocol)
    {
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, "");
        await FinishAsync(browser, await AnswerAsync(browser, protocol, sent, DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds()));
        await Task.Delay(TimeSpan.FromSeconds(1.1)); // the two times are compared in whole seconds

        await StartPushedAsync(browser, protocol, ("max_age", "300"));
    }

    // ── the names the demand travels under are the server's ─────────────────────────────────────────

    [Theory]
    [InlineData(Saml, "&upstream_age_limit=999999999")]
    [InlineData(Oidc, "&upstream_age_limit=999999999")]
    [InlineData(Oidc, "&upstream_age_limit=x")]
    [InlineData(Oidc, "&Upstream_Age_Limit=999999999&upstream_age_limit=999999999")]
    [InlineData(Oidc, "&upstream%5Fage%5Flimit=999999999")]
    public async Task AValueTheClientPutThereDoesNotReplaceWhatItAsked(string protocol, string supplied)
    {
        var browser = Browser();
        var sent = await StartAsync(browser, protocol, "&max_age=300" + supplied);
        if (protocol == Oidc)
            Assert.Equal("300", HttpUtility.ParseQueryString(sent.Query)["max_age"]);
        var back = await AnswerAsync(browser, protocol, sent, DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds());

        var result = await FinishAsync(browser, back);

        Assert.Equal("login_required", HttpUtility.ParseQueryString(new Uri(result).Query)["error"]);
    }

    [Fact]
    public async Task AValueTheClientAddsToAPushedRequestDoesNotReplaceWhatWasPushed()
    {
        var sent = await StartPushedAsync(Browser(), Oidc, ("max_age", "300"), appended: "&upstream_age_limit=999999999");

        Assert.Equal("300", HttpUtility.ParseQueryString(sent.Query)["max_age"]);
    }

    [Fact]
    public async Task AValueTheClientPutThereIsRemovedWhenNothingIsAsked()
    {
        var sent = await StartAsync(Browser(), Oidc, "&upstream_reauth=login&upstream_age_limit=60");
        var query = HttpUtility.ParseQueryString(sent.Query);

        Assert.Null(query["prompt"]);
        Assert.Null(query["max_age"]);
    }

    /// <summary>
    /// <c>max_age</c> is taken off the return URL on the way out, so when the round fails and the browser is
    /// back at authorize, what is under the server's own name is the only record of it.
    /// </summary>
    [Fact]
    public async Task TheDemandSurvivesAFailedRoundThatEndsOnTheSignInPage()
    {
        var parameters = AuthorizeParameters(Oidc);
        parameters.Remove("idp_hint");
        parameters["login_hint"] = OidcEmail;
        parameters["max_age"] = "300";
        var browser = Browser();
        var sent = await FollowToProviderAsync(browser, Oidc, AuthorizeUrlOf(parameters));
        var query = HttpUtility.ParseQueryString(sent.Query);
        _oidcMock.Nonce = "not-the-nonce-that-was-sent";
        var back = await LocationOfAsync(await browser.GetAsync(
            $"/oidc/callback?code=upstream-code&state={Uri.EscapeDataString(query["state"]!)}"));
        Assert.Contains("error=oidc_error", back, StringComparison.Ordinal);

        var card = await LocationOfAsync(await browser.GetAsync(back));

        Assert.StartsWith("/login?returnUrl=", card, StringComparison.Ordinal);
        var returnUrl = HttpUtility.ParseQueryString(card[card.IndexOf('?')..])["returnUrl"]!;
        Assert.Contains("upstream_age_limit=300", returnUrl, StringComparison.Ordinal);
    }

    // ── auth_time written some other way ─────────────────────────────────────────────────────────────

    public static TheoryData<string> WrittenForms => new() { "fraction", "fraction-in-a-string", "integer-in-a-string" };

    private static object Written(string form, long seconds) => form switch
    {
        "fraction" => seconds + 0.5,
        "fraction-in-a-string" => $"{seconds}.5",
        _ => $"{seconds}",
    };

    [Theory]
    [MemberData(nameof(WrittenForms))]
    public async Task AnAuthTimeThatIsNotAnIntegerIsStillRead(string form)
    {
        var authenticatedAt = DateTimeOffset.UtcNow.AddSeconds(-60).ToUnixTimeSeconds();
        var browser = Browser();
        var sent = await StartAsync(browser, Oidc, "&max_age=300");

        var result = await FinishAsync(browser, await AnswerOidcAsync(browser, sent, Written(form, authenticatedAt)));

        Assert.Equal(authenticatedAt, await AuthTimeOfAsync(result));
    }

    [Theory]
    [MemberData(nameof(WrittenForms))]
    public async Task AnOldAuthTimeThatIsNotAnIntegerIsStillTooOld(string form)
    {
        var authenticatedAt = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        var browser = Browser();
        var sent = await StartAsync(browser, Oidc, "&max_age=300");

        var result = await FinishAsync(browser, await AnswerOidcAsync(browser, sent, Written(form, authenticatedAt)));

        Assert.Equal("login_required", HttpUtility.ParseQueryString(new Uri(result).Query)["error"]);
    }

    public static TheoryData<string> NotTimes => new() { "word", "empty", "NaN", "boolean", "object", "array", "null" };

    private static object NotATime(string kind) => kind switch
    {
        "word" => "yesterday",
        "empty" => "",
        "NaN" => "NaN",
        "boolean" => true,
        "object" => new Dictionary<string, object> { ["value"] = 1 },
        "null" => JsonDocument.Parse("null").RootElement,
        _ => new[] { 1, 2 },
    };

    [Theory]
    [MemberData(nameof(NotTimes))]
    public async Task AnAuthTimeThatIsNotANumberDoesNotMeetADemand(string kind)
    {
        var browser = Browser();
        var sent = await StartAsync(browser, Oidc, "&max_age=300");

        var result = await FinishAsync(browser, await AnswerOidcAsync(browser, sent, NotATime(kind)));

        Assert.Equal("login_required", HttpUtility.ParseQueryString(new Uri(result).Query)["error"]);
    }

    [Theory]
    [MemberData(nameof(NotTimes))]
    public async Task AnAuthTimeThatIsNotANumberReadsAsMissingWhenNothingIsAsked(string kind)
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var browser = Browser();
        var sent = await StartAsync(browser, Oidc, "");

        var result = await FinishAsync(browser, await AnswerOidcAsync(browser, sent, NotATime(kind)));

        Assert.InRange(await AuthTimeOfAsync(result), before, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData("prompt", "login")]
    [InlineData("max_age", "300")]
    public async Task AnAuthTimeThatIsNotANumberDoesNotMeetAPushedDemandTheBrowserDropped(string key, string value)
    {
        var browser = Browser();
        var sent = await StartPushedAsync(browser, Oidc, (key, value), WithoutCarriedDemand);

        var result = await FinishAsync(browser, await AnswerOidcAsync(browser, sent, "yesterday"));

        Assert.Equal("login_required", HttpUtility.ParseQueryString(new Uri(result).Query)["error"]);
    }

    // ── a session that still owes a second factor ────────────────────────────────────────────────────

    /// <summary>
    /// The second-factor redirects sign the session out and send the browser to sign in again, possibly
    /// through an identity provider, so their return URL says what was asked as the sign-in redirect's does.
    /// </summary>
    [Theory]
    [InlineData("enrolled", false)]
    [InlineData("enrolled", true)]
    [InlineData("required", false)]
    [InlineData("required", true)]
    public async Task ASecondFactorRedirectCarriesTheDemand(string reason, bool pushed)
    {
        var browser = await SignedInWithoutASecondFactorAsync(reason);
        var parameters = AuthorizeParameters(Oidc);
        parameters.Remove("idp_hint");
        parameters["max_age"] = "300";

        var authorizeUrl = pushed ? await PushAsync(browser, parameters) : AuthorizeUrlOf(parameters);
        var location = await LocationOfAsync(await browser.GetAsync(authorizeUrl));

        Assert.Equal("300", UpstreamAgeLimitOf(location));
    }

    /// <summary>
    /// A return from the sign-in asks nothing by name any more: <c>max_age</c> was taken off on the way out.
    /// </summary>
    [Theory]
    [InlineData("enrolled")]
    [InlineData("required")]
    public async Task ASecondFactorRedirectKeepsTheDemandTheSignInReturnedWith(string reason)
    {
        var browser = await SignedInWithoutASecondFactorAsync(reason);
        var parameters = AuthorizeParameters(Oidc);
        parameters.Remove("idp_hint");
        parameters["upstream_age_limit"] = "300";

        var location = await LocationOfAsync(await browser.GetAsync(AuthorizeUrlOf(parameters)));

        Assert.Equal("300", UpstreamAgeLimitOf(location));
    }

    private async Task<HttpClient> SignedInWithoutASecondFactorAsync(string reason)
    {
        const string email = "local@local.test";
        var user = await _factory.SeedTestUserAsync(email, "Test1234!");
        var browser = Browser();
        var login = await browser.PostAsJsonAsync("/api/auth/login", new { email, password = "Test1234!" });
        Assert.True(login.IsSuccessStatusCode, await login.Content.ReadAsStringAsync());

        if (reason == "enrolled")
        {
            var stored = (await _factory.UserStore.GetAsync(user.Id))!;
            stored.MfaEnabled = true;
            await _factory.UserStore.UpdateAsync(stored);
        }
        else
        {
            var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
            client.MfaPolicy = MfaPolicy.Required;
            await _factory.ClientStore.UpsertAsync(client);
        }
        return browser;
    }

    private static string? UpstreamAgeLimitOf(string signInRedirect)
    {
        Assert.StartsWith("/login?returnUrl=", signInRedirect, StringComparison.Ordinal);
        var returnUrl = HttpUtility.ParseQueryString(signInRedirect[signInRedirect.IndexOf('?')..])["returnUrl"]!;
        return HttpUtility.ParseQueryString(returnUrl[returnUrl.IndexOf('?')..])["upstream_age_limit"];
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────

    private HttpClient Browser() => _factory.CreateClient(new() { AllowAutoRedirect = false });

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private async Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object body)
    {
        var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        return await _client.SendAsync(request);
    }

    private async Task AllowUnstatedAuthTimeAsync(string protocol)
    {
        var connectionId = protocol == Saml ? _samlConnectionId : _oidcConnectionId;
        var response = await AdminAsync(HttpMethod.Put, $"/api/v1/{protocol}/connections/{connectionId}",
            new { allowUnstatedAuthTime = true });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static void AssertLoginRequired(string result)
    {
        Assert.StartsWith(RedirectUri, result, StringComparison.Ordinal);
        var query = HttpUtility.ParseQueryString(new Uri(result).Query);
        Assert.Equal("login_required", query["error"]);
        Assert.Equal("s1", query["state"]);
        Assert.Null(query["code"]);
    }

    private async Task<string> CreateConnectionAsync(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        var response = await _client.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, json);
        return JsonDocument.Parse(json).RootElement.GetProperty("connectionId").GetString()!;
    }

    private static string Challenge => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    private Dictionary<string, string> AuthorizeParameters(string protocol)
    {
        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri,
            ["scope"] = "openid",
            ["state"] = "s1",
            ["code_challenge"] = Challenge,
            ["code_challenge_method"] = "S256",
        };
        // SAML is reached through the domain of the hinted address, OIDC through the client naming it.
        if (protocol == Saml) parameters["login_hint"] = SamlEmail;
        else parameters["idp_hint"] = _oidcConnectionId;
        return parameters;
    }

    /// <summary>Runs authorize and the federation login, returning the URL sent to the identity provider.</summary>
    private Task<Uri> StartAsync(HttpClient browser, string protocol, string demand)
    {
        var query = string.Join('&', AuthorizeParameters(protocol)
            .Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        return FollowToProviderAsync(browser, protocol, $"/connect/authorize?{query}{demand}");
    }

    private async Task<Uri> StartPushedAsync(HttpClient browser, string protocol, (string Key, string Value) demand,
        Func<string, string>? editInBrowser = null, string appended = "")
    {
        var parameters = AuthorizeParameters(protocol);
        parameters[demand.Key] = demand.Value;

        return await FollowToProviderAsync(browser, protocol,
            await PushAsync(browser, parameters) + appended, editInBrowser);
    }

    /// <summary>Pushes the request and returns the authorize URL that redeems it.</summary>
    private static async Task<string> PushAsync(HttpClient browser, Dictionary<string, string> parameters)
    {
        var pushed = await browser.PostAsync("/connect/par", new FormUrlEncodedContent(parameters));
        var json = await pushed.Content.ReadAsStringAsync();
        Assert.True(pushed.IsSuccessStatusCode, json);
        var requestUri = JsonDocument.Parse(json).RootElement.GetProperty("request_uri").GetString()!;
        return $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&request_uri={Uri.EscapeDataString(requestUri)}";
    }

    private static string AuthorizeUrlOf(Dictionary<string, string> parameters) =>
        "/connect/authorize?" + string.Join('&', parameters.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

    private async Task<Uri> FollowToProviderAsync(HttpClient browser, string protocol, string authorizeUrl,
        Func<string, string>? editInBrowser = null)
    {
        var authorize = await browser.GetAsync(authorizeUrl);
        var federationLogin = await LocationOfAsync(authorize);
        var connectionId = protocol == Saml ? _samlConnectionId : _oidcConnectionId;
        Assert.StartsWith($"/{protocol}/{connectionId}/login?", federationLogin, StringComparison.Ordinal);

        return new Uri(await LocationOfAsync(await browser.GetAsync(editInBrowser?.Invoke(federationLogin) ?? federationLogin)));
    }

    /// <summary>The federation login URL with the demand taken off its return URL.</summary>
    private static string WithoutCarriedDemand(string federationLogin)
    {
        var queryStart = federationLogin.IndexOf('?');
        var query = HttpUtility.ParseQueryString(federationLogin[queryStart..]);
        var returnUrl = query["returnUrl"]!;
        Assert.Contains("upstream_", returnUrl, StringComparison.Ordinal);
        query["returnUrl"] = Regex.Replace(returnUrl, "&upstream_(reauth|age_limit)=[^&]*", "");
        return $"{federationLogin[..queryStart]}?{query}";
    }

    /// <summary>
    /// Plays the identity provider's answer and returns where this server sends the browser next.
    /// A null <paramref name="authenticatedAt"/> is a provider that does not say when it authenticated.
    /// </summary>
    private async Task<string> AnswerAsync(HttpClient browser, string protocol, Uri sent, long? authenticatedAt)
    {
        if (protocol == Saml)
        {
            var response = SamlTestHelper.BuildSignedResponse(
                $"{AuthagonalTestFactory.TestIssuer}/saml/{_samlConnectionId}/acs", SamlSpEntityId, SamlEmail,
                inResponseTo: AuthnRequestOf(sent).GetAttribute("ID"),
                email: SamlEmail, signAssertion: true,
                authnInstant: authenticatedAt is { } at ? DateTimeOffset.FromUnixTimeSeconds(at) : null,
                includeAuthnInstant: authenticatedAt is not null);
            return await LocationOfAsync(await browser.PostAsync($"/saml/{_samlConnectionId}/acs",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response })));
        }

        return await AnswerOidcAsync(browser, sent, authenticatedAt);
    }

    /// <summary>Plays the OIDC provider's answer with <c>auth_time</c> written as given; null leaves it out.</summary>
    private async Task<string> AnswerOidcAsync(HttpClient browser, Uri sent, object? authTime)
    {
        var query = HttpUtility.ParseQueryString(sent.Query);
        _oidcMock.Nonce = query["nonce"];
        _oidcMock.ExtraIdTokenClaims.Remove("auth_time");
        if (authTime is not null)
            _oidcMock.ExtraIdTokenClaims["auth_time"] = authTime;
        return await LocationOfAsync(await browser.GetAsync(
            $"/oidc/callback?code=upstream-code&state={Uri.EscapeDataString(query["state"]!)}"));
    }

    /// <summary>Returns the browser to authorize and reports where that sends it.</summary>
    private static async Task<string> FinishAsync(HttpClient browser, string back)
    {
        Assert.StartsWith("/connect/authorize?", back, StringComparison.Ordinal);
        return await LocationOfAsync(await browser.GetAsync(back));
    }

    private static async Task<string> LocationOfAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Redirect,
            $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return response.Headers.Location!.ToString();
    }

    private static XmlElement AuthnRequestOf(Uri sent)
    {
        var document = new XmlDocument();
        document.LoadXml(SamlRedirectBinding.Inflate(HttpUtility.ParseQueryString(sent.Query)["SAMLRequest"]!));
        return document.DocumentElement!;
    }

    /// <summary>Redeems the code in a callback redirect and reads <c>auth_time</c> from the ID token.</summary>
    private async Task<long> AuthTimeOfAsync(string callback)
    {
        Assert.StartsWith($"{RedirectUri}?code=", callback, StringComparison.Ordinal);
        var code = HttpUtility.ParseQueryString(new Uri(callback).Query)["code"]!;

        var response = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["code_verifier"] = Verifier,
                ["client_id"] = AuthagonalTestFactory.TestClientId,
            }));
        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, json);

        var idToken = JsonDocument.Parse(json).RootElement.GetProperty("id_token").GetString()!;
        var payload = Base64UrlEncoder.Decode(idToken.Split('.')[1]);
        return JsonDocument.Parse(payload).RootElement.GetProperty("auth_time").GetInt64();
    }

    private async Task<byte[]> EnrolTotpAsync(string email)
    {
        var user = await _factory.UserStore.FindByEmailAsync(email);
        Assert.NotNull(user);
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var secret = _factory.Services.GetRequiredService<TotpService>().GenerateSecret();
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(secret), // PlaintextSecretProvider in tests
            CreatedAt = DateTimeOffset.UtcNow,
        });
        return secret;
    }
}
