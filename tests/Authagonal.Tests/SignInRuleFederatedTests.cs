using Authagonal.Core.Stores;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Fido2NetLib;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Tests;

// Organisation sign-in rules at the federated callbacks (OIDC callback, SAML ACS), and the `sign_in_method`
// cookie claim every way in leaves on the session. Three test classes share one harness:
//   SignInRuleFederatedOidcTests   - items A (OIDC callback refusals/passes), C2, C6, D (OIDC)
//   SignInRuleFederatedSamlTests   - items B (SAML ACS), C3
//   SignInRuleFederatedClaimTests  - items C1, C4, C5, C7, D (password)
// Every class name starts with "SignInRuleFederated" so one filter catches them all.

/// <summary>
/// The host plus everything the three classes need to drive it: admin set-up, the OIDC and SAML ways in, the
/// PKCE code flow, and a recorder of every principal the cookie handler is handed.
/// </summary>
/// <remarks>
/// <b>Capturing the principal.</b> The brief suggested decorating <c>IAuthenticationService</c> through
/// <c>WebApplicationFactory.WithWebHostBuilder</c>. <see cref="AuthagonalTestFactory"/> is not a
/// WebApplicationFactory (it builds its own WebApplication and is sealed), so there is no service hook after
/// the host has started. Instead this wraps <c>CookieAuthenticationOptions.Events.OnSigningIn</c> on the
/// started host's cached options instance. That event is raised by the cookie handler from
/// <c>HandleSignInAsync(user, properties)</c> with the very <see cref="ClaimsPrincipal"/> that
/// <c>HttpContext.SignInAsync</c> was given, so it records the same thing a decorator would, and delegates to
/// the product's own handler (which stamps the session start), changing nothing else.
/// </remarks>
internal sealed class FederatedRuleHarness : IAsyncDisposable
{
    public const string Password = "Test1234!";
    public const string RedirectUri = "https://app.test/callback";
    public const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";
    public const string SpEntityId = "https://sp.test/sign-in-rule-federated";

    public OidcMockHandler Oidc { get; } = new();
    public AuthagonalTestFactory Factory { get; }

    /// <summary>The principals handed to the cookie handler's SignIn, in order.</summary>
    public ConcurrentQueue<ClaimsPrincipal> SignIns { get; } = new();

    public HttpClient Client { get; private set; } = null!;
    private string _adminToken = null!;

    public FederatedRuleHarness(string? azuriteConnectionString, Action<AuthOptions>? configureAuth = null)
    {
        Factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = Oidc,
            AzuriteConnectionString = azuriteConnectionString,
            ConfigureAuthOptions = configureAuth,
        };
    }

    public async Task StartAsync()
    {
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Factory.SeedTestDataAsync();
        _adminToken = await Factory.GetAdminTokenAsync(Client);

        // Record every principal the cookie handler signs in. The options instance is the one the handler
        // reads (IOptionsMonitor caches one per scheme name), so wrapping its event applies to every sign-in.
        var options = Factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var inner = options.Events.OnSigningIn;
        options.Events.OnSigningIn = async context =>
        {
            SignIns.Enqueue(context.Principal!);
            await inner(context);
        };
    }

    public ValueTask DisposeAsync() => Factory.DisposeAsync();

    public HttpClient NewClient() =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    // ----- what the cookie handler was given -----------------------------------------------------------------

    /// <summary>Asserts exactly one sign-in happened since the last <c>SignIns.Clear()</c> and exactly one
    /// <c>sign_in_method</c> claim is on it, and returns that claim's value.</summary>
    public string SingleSignInMethod()
    {
        var principal = Assert.Single(SignIns);
        var methods = principal.FindAll(CookieSignInHelper.SignInMethodClaim).Select(c => c.Value).ToList();
        return Assert.Single(methods);
    }

    // ----- admin set-up ---------------------------------------------------------------------------------------

    private Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return Client.SendAsync(request);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<string> IdOfAsync(HttpResponseMessage response, string property)
    {
        Assert.True(response.IsSuccessStatusCode, $"admin call answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await JsonAsync(response)).GetProperty(property).GetString()!;
    }

    public async Task<string> CreateOrgAsync(string slug, string verifiedDomain)
    {
        var orgId = await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/organizations", new { slug, name = slug }), "id");
        var domain = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = verifiedDomain, verified = true });
        Assert.Equal(HttpStatusCode.Created, domain.StatusCode);
        return orgId;
    }

    /// <summary>A tenant-level OIDC connection on the mock IdP. JIT is on and both test domains are allowed.</summary>
    public async Task<string> CreateOidcAsync(string name, bool? challengeMfaAfterLogin = null, bool claimDomains = true, string? organizationId = null) =>
        await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = name,
            metadataLocation = $"{Oidc.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
            // A domain maps to one connection, so a connection that is only named in a rule claims none.
            allowedDomains = claimDomains ? new[] { "acme.test", "other.test" } : Array.Empty<string>(),
            jitProvisioningEnabled = true,
            challengeMfaAfterLogin,
            organizationId,
        }), "connectionId");

    /// <summary>A tenant-level SAML connection with pasted IdP metadata, so the ACS can validate a response.</summary>
    public async Task<string> CreateSamlAsync(string name) =>
        await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = name,
            entityId = SpEntityId,
            metadataXml = SamlTestHelper.BuildIdpMetadata(),
            allowedDomains = new[] { "acme.test" },
            jitProvisioningEnabled = true,
        }), "connectionId");

    public async Task PutRuleAsync(string orgId, object body) =>
        Assert.Equal(HttpStatusCode.OK,
            (await AdminAsync(HttpMethod.Put, $"/api/v1/organizations/{orgId}/sign-in-rules", body)).StatusCode);

    public Task PutRuleAsync(string orgId, params string[] methods) => PutRuleAsync(orgId, (object)new { methods });

    // ----- the OIDC way in ------------------------------------------------------------------------------------

    /// <summary>Login redirect, then the callback with the nonce wired up, as the sibling OIDC tests do.</summary>
    public async Task<HttpResponseMessage> OidcCallbackAsync(HttpClient client, string connectionId, string returnUrl = "/")
    {
        var login = await client.GetAsync($"/oidc/{connectionId}/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        Oidc.Nonce = query["nonce"]!;

        return await client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(query["state"]!)}");
    }

    // ----- the SAML way in ------------------------------------------------------------------------------------

    /// <summary>Login redirect (for the AuthnRequest id), then the ACS post of a signed response for <paramref name="email"/>.</summary>
    public async Task<HttpResponseMessage> SamlAcsAsync(HttpClient client, string connectionId, string email)
    {
        var login = await client.GetAsync($"/saml/{connectionId}/login");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var requestId = ExtractRequestId(login.Headers.Location!.ToString());

        var response = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs",
            SpEntityId,
            email,
            inResponseTo: requestId,
            email: email);

        return await client.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
    }

    /// <summary>Pulls the AuthnRequest id out of the deflated SAMLRequest on the login redirect.</summary>
    private static string ExtractRequestId(string redirectUrl)
    {
        var query = HttpUtility.ParseQueryString(new Uri(redirectUrl).Query);
        using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        var doc = new XmlDocument();
        doc.LoadXml(reader.ReadToEnd());
        return doc.DocumentElement!.Attributes["ID"]!.Value;
    }

    // ----- redirects ------------------------------------------------------------------------------------------

    /// <summary>The query of a redirect's Location, which may be relative (<c>/?error=...</c>).</summary>
    public static System.Collections.Specialized.NameValueCollection QueryOf(HttpResponseMessage redirect)
    {
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        var location = redirect.Headers.Location!.OriginalString;
        var at = location.IndexOf('?');
        return HttpUtility.ParseQueryString(at < 0 ? "" : location[(at + 1)..]);
    }

    /// <summary>Asserts a refusal by redirect: the error code, a non-empty description, and no session.</summary>
    public async Task<string> AssertRefusedAsync(HttpClient client, HttpResponseMessage redirect, string expectedError)
    {
        var query = QueryOf(redirect);
        Assert.Equal(expectedError, query["error"]);
        var description = query["error_description"];
        Assert.False(string.IsNullOrWhiteSpace(description));

        // No session: nothing was handed to the cookie handler, and the client cannot read /api/auth/session.
        Assert.Empty(SignIns);
        Assert.NotEqual(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);
        return description!;
    }

    // ----- MFA ------------------------------------------------------------------------------------------------

    public TotpService Totp => Factory.Services.GetRequiredService<TotpService>();

    /// <summary>Marks <paramref name="user"/> MFA-enrolled with a confirmed TOTP credential; returns its secret.</summary>
    public async Task<byte[]> EnrolTotpAsync(AuthUser user)
    {
        user.MfaEnabled = true;
        await Factory.UserStore.UpdateAsync(user);

        var secret = Totp.GenerateSecret();
        await Factory.MfaStore.CreateCredentialAsync(new MfaCredential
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

    public Task<HttpResponseMessage> VerifyTotpAsync(HttpClient client, string challengeId, byte[] secret) =>
        client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = Totp.GenerateCode(secret) });

    // ----- PKCE code flow, with the session cookie the client holds -------------------------------------------

    /// <summary>Authorize with the client's session cookie and redeem the code. Returns the token response.</summary>
    public async Task<JsonElement> AuthorizeAndRedeemAsync(HttpClient client)
    {
        var authorize = $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&response_type=code&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope={Uri.EscapeDataString("openid profile email")}&state=xyz" +
            $"&code_challenge={Challenge(Verifier)}&code_challenge_method=S256";

        var response = await client.GetAsync(authorize);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.StartsWith(RedirectUri, location);
        var code = HttpUtility.ParseQueryString(new Uri(location).Query)["code"];
        Assert.False(string.IsNullOrEmpty(code), $"authorize did not return a code: {location}");

        var token = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code!,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["code_verifier"] = Verifier,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        return await JsonAsync(token);
    }

    private static string Challenge(string verifier)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(verifier));
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Decodes the access_token and id_token and asserts neither carries a claim whose type contains
    /// <c>sign_in_method</c>, nor the string anywhere in its payload; and that the tokens are about
    /// <paramref name="expectedSubject"/>, so the check is not made against an empty or foreign token.
    /// </summary>
    public static void AssertNoSignInMethodOnTokens(JsonElement tokens, string expectedSubject)
    {
        foreach (var name in new[] { "access_token", "id_token" })
        {
            var raw = tokens.GetProperty(name).GetString();
            Assert.False(string.IsNullOrEmpty(raw), $"{name} missing from the token response");
            var jwt = new JsonWebToken(raw);

            Assert.Equal(expectedSubject, jwt.Claims.First(c => c.Type == "sub").Value);
            Assert.True(jwt.Claims.Count() > 3, $"{name} carries suspiciously few claims");
            Assert.DoesNotContain(jwt.Claims, c => c.Type.Contains("sign_in_method", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("sign_in_method",
                Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(raw.Split('.')[1])), StringComparison.OrdinalIgnoreCase);
        }
    }
}

// =====================================================================================================================
// A, C2, C6, D (OIDC)
// =====================================================================================================================

[Collection("Azurite")]
public sealed class SignInRuleFederatedOidcTests : IAsyncLifetime
{
    private readonly FederatedRuleHarness _h;

    public SignInRuleFederatedOidcTests(AzuriteFixture azurite) =>
        _h = new FederatedRuleHarness(azurite.ConnectionString);

    public async Task InitializeAsync()
    {
        _h.Oidc.Email = "alice@acme.test";
        await _h.StartAsync();
    }

    public Task DisposeAsync() => _h.DisposeAsync().AsTask();

    // ----- A1 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A1_AConnectionTheRuleDoesNotAllow_IsRefused_NamesTheAllowedOne_CreatesNoUser_AndNoSession()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var used = await _h.CreateOidcAsync("Other IdP");
        var allowed = await _h.CreateOidcAsync("Acme Entra", claimDomains: false);
        await _h.PutRuleAsync(orgId, allowed);

        var client = _h.NewClient();
        var callback = await _h.OidcCallbackAsync(client, used);

        var description = await _h.AssertRefusedAsync(client, callback, "sign_in_method_not_allowed");
        Assert.Contains("Acme Entra", description);
        Assert.Null(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));
    }

    [Fact]
    public async Task A1b_ARefusalInARelyingPartySignIn_ReachesTheLoginPageAsACode_AndNotInTheReturnUrl()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var used = await _h.CreateOidcAsync("Other IdP");
        var allowed = await _h.CreateOidcAsync("Acme Entra", claimDomains: false);
        await _h.PutRuleAsync(orgId, allowed);

        var client = _h.NewClient();
        var authorizeUrl = "/connect/authorize?client_id=test-client" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            "&response_type=code&scope=openid&state=s&code_challenge=Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4&code_challenge_method=S256";

        // The callback refuses and sends the person back to authorize, as the real round trip does.
        var callback = await _h.OidcCallbackAsync(client, used, authorizeUrl);
        var back = callback.Headers.Location!.OriginalString;
        Assert.StartsWith("/connect/authorize", back);

        // Authorize has no session, so it sends the person on to the login app: with the code, and a returnUrl that
        // is the original request alone.
        var toLogin = await client.GetAsync(back);
        Assert.Equal(HttpStatusCode.Redirect, toLogin.StatusCode);
        var loginQuery = FederatedRuleHarness.QueryOf(toLogin);
        Assert.Equal("sign_in_method_not_allowed", loginQuery["error"]);
        Assert.DoesNotContain("error=", loginQuery["returnUrl"]);
        Assert.Equal(authorizeUrl, loginQuery["returnUrl"]);
    }

    [Fact]
    public async Task A1c_ARefusalAfterAnEarlierFailedSignIn_StillReachesTheLoginPage()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var used = await _h.CreateOidcAsync("Other IdP");
        var allowed = await _h.CreateOidcAsync("Acme Entra", claimDomains: false);
        await _h.PutRuleAsync(orgId, allowed);

        var client = _h.NewClient();
        var authorizeUrl = "/connect/authorize?client_id=test-client" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            "&response_type=code&scope=openid&state=s&code_challenge=Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4&code_challenge_method=S256";

        // The return address an earlier, failed federated sign-in left behind.
        var callback = await _h.OidcCallbackAsync(client, used, authorizeUrl + "&error=access_denied&error_description=x");
        var toLogin = await client.GetAsync(callback.Headers.Location!.OriginalString);

        var loginQuery = FederatedRuleHarness.QueryOf(toLogin);
        Assert.Equal("sign_in_method_not_allowed", loginQuery["error"]);
        Assert.Equal(authorizeUrl, loginQuery["returnUrl"]);
    }

    // A sign-in routed to an organisation's own connection has no idp_hint, and its refusal still goes to the application.
    [Fact]
    public async Task A1d_ARefusalInAnOrganisationRoutedSignIn_GoesToTheApplication()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var conn = await _h.CreateOidcAsync("Acme Entra", organizationId: orgId);
        await _h.PutRuleAsync(orgId, new
        {
            methods = new[] { conn },
            tenantPins = new Dictionary<string, string[]> { [conn] = ["tenant-1"] },
        });
        _h.Oidc.ExtraIdTokenClaims["tid"] = "tenant-2";

        var client = _h.NewClient();
        var authorizeUrl = "/connect/authorize?client_id=test-client" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            $"&response_type=code&scope=openid&state=s&organization={orgId}" +
            "&code_challenge=Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4&code_challenge_method=S256";

        var routed = await client.GetAsync(authorizeUrl);
        Assert.StartsWith($"/oidc/{conn}/login", routed.Headers.Location!.OriginalString);

        var callback = await _h.OidcCallbackAsync(client, conn, authorizeUrl);
        var toApplication = await client.GetAsync(callback.Headers.Location!.OriginalString);

        Assert.StartsWith("https://app.test:443/callback?", toApplication.Headers.Location!.OriginalString);
        Assert.Equal("sign_in_account_not_managed", FederatedRuleHarness.QueryOf(toApplication)["error"]);
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(1, "&login_hint=alice%40acme.test")]
    [InlineData(2, "&login_hint=alice%40acme.test")]
    public async Task A1e_AnOrganisationRoutedSignIn_IsNotSentToAConnectionTheRuleLeavesOut(int connections, string hint)
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        await _h.CreateOidcAsync("Acme Entra", organizationId: orgId);
        if (connections > 1)
            await _h.CreateOidcAsync("Acme Other", claimDomains: false, organizationId: orgId);
        await _h.PutRuleAsync(orgId, "password");

        var routed = await _h.NewClient().GetAsync("/connect/authorize?client_id=test-client" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            $"&response_type=code&scope=openid&state=s&organization={orgId}{hint}" +
            "&code_challenge=Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4&code_challenge_method=S256");

        Assert.Equal(HttpStatusCode.Redirect, routed.StatusCode);
        Assert.StartsWith("/login?", routed.Headers.Location!.OriginalString);
    }

    // ----- A2 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A2_AConnectionTheRuleAllows_SignsIn_AndTheUserExists()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var conn = await _h.CreateOidcAsync("Acme Entra");
        await _h.PutRuleAsync(orgId, conn);

        var client = _h.NewClient();
        var callback = await _h.OidcCallbackAsync(client, conn);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.DoesNotContain("error=", callback.Headers.Location!.OriginalString);
        Assert.NotNull(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));
        Assert.Equal(conn, _h.SingleSignInMethod());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A2b_AConnectionMovedToAnotherOrganisation_IsRefused_AndTheRulesOwnPasses(bool moved)
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var other = await _h.CreateOrgAsync("beta", "beta.test");
        var conn = await _h.CreateOidcAsync("Acme Entra", organizationId: orgId);
        await _h.PutRuleAsync(orgId, conn);
        if (moved)
        {
            var store = _h.Factory.Services.GetRequiredService<IOidcProviderStore>();
            var config = (await store.GetAsync(conn))!;
            config.OrganizationId = other;
            await store.UpsertAsync(config);
        }

        var client = _h.NewClient();
        var callback = await _h.OidcCallbackAsync(client, conn);

        if (moved)
        {
            await _h.AssertRefusedAsync(client, callback, "sign_in_method_not_allowed");
            Assert.Null(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));
        }
        else
        {
            Assert.DoesNotContain("error=", callback.Headers.Location!.OriginalString);
            Assert.Equal(conn, _h.SingleSignInMethod());
        }
    }

    // ----- A3 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A3_ATenantPin_RefusesAnotherTenantAsNotManaged_AndAdmitsThePinnedOneIgnoringCase()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var conn = await _h.CreateOidcAsync("Acme Entra");
        await _h.PutRuleAsync(orgId, new
        {
            methods = new[] { conn },
            tenantPins = new Dictionary<string, string[]> { [conn] = ["tenant-1"] },
        });

        // tid of another tenant: refused as not managed, nothing created.
        _h.Oidc.ExtraIdTokenClaims["tid"] = "tenant-2";
        var wrongClient = _h.NewClient();
        var refused = await _h.OidcCallbackAsync(wrongClient, conn);
        await _h.AssertRefusedAsync(wrongClient, refused, "sign_in_account_not_managed");
        Assert.Null(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));

        // tid of the pinned tenant in another case: signs in.
        _h.Oidc.ExtraIdTokenClaims["tid"] = "TENANT-1";
        var client = _h.NewClient();
        var callback = await _h.OidcCallbackAsync(client, conn);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.DoesNotContain("error=", callback.Headers.Location!.OriginalString);
        Assert.NotNull(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));
        Assert.Equal(conn, _h.SingleSignInMethod());
    }

    // ----- A4 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A4_ALinkedUsersStoredEmailDecides_NotTheEmailTheUpstreamNowAsserts()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var conn = await _h.CreateOidcAsync("Other IdP");
        var allowed = await _h.CreateOidcAsync("Acme Entra", claimDomains: false);

        // No rule yet: alice signs in as alice@acme.test, which creates and links her (sub is the mock's fixed Subject).
        var first = await _h.OidcCallbackAsync(_h.NewClient(), conn);
        Assert.DoesNotContain("error=", first.Headers.Location!.OriginalString);
        var alice = await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test");
        Assert.NotNull(alice);

        // Now acme.test has a rule that leaves this connection out.
        await _h.PutRuleAsync(orgId, allowed);
        _h.SignIns.Clear();

        // The upstream now asserts an address outside the rule's domain, for the same sub. The rule is judged
        // on the stored address (alice@acme.test), so she is still refused.
        _h.Oidc.Email = "alice@other.test";
        var client = _h.NewClient();
        var second = await _h.OidcCallbackAsync(client, conn);

        await _h.AssertRefusedAsync(client, second, "sign_in_method_not_allowed");
        Assert.Null(await _h.Factory.UserStore.FindByEmailAsync("alice@other.test"));
    }

    // ----- C2 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task C2_OidcCallback_LeavesTheConnectionIdAsTheSingleSignInMethodClaim()
    {
        var conn = await _h.CreateOidcAsync("Acme Entra");

        var callback = await _h.OidcCallbackAsync(_h.NewClient(), conn);

        Assert.DoesNotContain("error=", callback.Headers.Location!.OriginalString);
        Assert.Equal(conn, _h.SingleSignInMethod());
    }

    // ----- C6 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task C6_AnOidcSignInParkedOnAnMfaChallenge_LeavesTheConnectionIdOnceTheCodeIsVerified()
    {
        var conn = await _h.CreateOidcAsync("Acme Entra", challengeMfaAfterLogin: true);

        // First sign-in creates and links the user (nothing to challenge yet).
        var first = await _h.OidcCallbackAsync(_h.NewClient(), conn);
        Assert.DoesNotContain("error=", first.Headers.Location!.OriginalString);
        var user = await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test");
        Assert.NotNull(user);
        var secret = await _h.EnrolTotpAsync(user!);
        _h.SignIns.Clear();

        // Second sign-in through the same connection is parked on an MFA challenge: no session yet.
        var client = _h.NewClient();
        var callback = await _h.OidcCallbackAsync(client, conn);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var location = callback.Headers.Location!.OriginalString;
        Assert.Contains("/mfa-challenge", location);
        var challengeId = FederatedRuleHarness.QueryOf(callback)["challengeId"];
        Assert.False(string.IsNullOrEmpty(challengeId), $"no challengeId in {location}");
        Assert.Empty(_h.SignIns);

        var verify = await _h.VerifyTotpAsync(client, challengeId!, secret);

        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        Assert.Equal(conn, _h.SingleSignInMethod());
    }

    // ----- D (OIDC) -------------------------------------------------------------------------------------------

    [Fact]
    public async Task D_AfterAnOidcSignIn_NeitherTheAccessTokenNorTheIdTokenCarriesTheSignInMethod()
    {
        var conn = await _h.CreateOidcAsync("Acme Entra");
        var client = _h.NewClient();

        var callback = await _h.OidcCallbackAsync(client, conn);
        Assert.DoesNotContain("error=", callback.Headers.Location!.OriginalString);
        Assert.Equal(conn, _h.SingleSignInMethod()); // the claim IS on the session, so its absence below means something
        var user = await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test");

        var tokens = await _h.AuthorizeAndRedeemAsync(client);

        FederatedRuleHarness.AssertNoSignInMethodOnTokens(tokens, user!.Id);
    }
}

// =====================================================================================================================
// B, C3
// =====================================================================================================================

[Collection("Azurite")]
public sealed class SignInRuleFederatedSamlTests : IAsyncLifetime
{
    private readonly FederatedRuleHarness _h;

    public SignInRuleFederatedSamlTests(AzuriteFixture azurite) =>
        _h = new FederatedRuleHarness(azurite.ConnectionString);

    public Task InitializeAsync() => _h.StartAsync();

    public Task DisposeAsync() => _h.DisposeAsync().AsTask();

    [Fact]
    public async Task B1_ASamlConnectionTheRuleDoesNotAllow_IsRefused_AndCreatesNoUser()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var saml = await _h.CreateSamlAsync("Acme ADFS");
        var allowed = await _h.CreateOidcAsync("Acme Entra", claimDomains: false);
        await _h.PutRuleAsync(orgId, allowed);

        var client = _h.NewClient();
        var acs = await _h.SamlAcsAsync(client, saml, "alice@acme.test");

        var description = await _h.AssertRefusedAsync(client, acs, "sign_in_method_not_allowed");
        Assert.Contains("Acme Entra", description);
        Assert.Null(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task B1b_ARefusalThatNamedNoReturnUrl_GoesToTheLoginApp(bool idpInitiated)
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var saml = await _h.CreateSamlAsync("Acme ADFS");
        var allowed = await _h.CreateOidcAsync("Acme Entra", claimDomains: false);
        await _h.PutRuleAsync(orgId, allowed);
        var client = _h.NewClient();

        HttpResponseMessage acs;
        if (idpInitiated)
        {
            var store = _h.Factory.Services.GetRequiredService<ISamlProviderStore>();
            var config = (await store.GetAsync(saml))!;
            config.AllowUnsolicitedResponses = true;
            await store.UpsertAsync(config);
            var response = SamlTestHelper.BuildSignedResponse(
                $"{AuthagonalTestFactory.TestIssuer}/saml/{saml}/acs",
                FederatedRuleHarness.SpEntityId, "alice@acme.test", inResponseTo: null, email: "alice@acme.test");
            acs = await client.PostAsync($"/saml/{saml}/acs",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
        }
        else
        {
            acs = await _h.SamlAcsAsync(client, saml, "alice@acme.test");
        }

        await _h.AssertRefusedAsync(client, acs, "sign_in_method_not_allowed");
        Assert.StartsWith("/login?error=sign_in_method_not_allowed", acs.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task B2_ASamlConnectionTheRuleAllows_SignsIn_AndTheUserExists()
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var saml = await _h.CreateSamlAsync("Acme ADFS");
        await _h.PutRuleAsync(orgId, saml);

        var acs = await _h.SamlAcsAsync(_h.NewClient(), saml, "alice@acme.test");

        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        Assert.DoesNotContain("error=", acs.Headers.Location!.OriginalString);
        Assert.NotNull(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task B2b_AConnectionMovedToAnotherOrganisation_IsRefused_AndTheRulesOwnPasses(bool moved)
    {
        var orgId = await _h.CreateOrgAsync("acme", "acme.test");
        var other = await _h.CreateOrgAsync("beta", "beta.test");
        var saml = await _h.CreateSamlAsync("Acme ADFS");
        var store = _h.Factory.Services.GetRequiredService<ISamlProviderStore>();
        var config = (await store.GetAsync(saml))!;
        config.OrganizationId = orgId;
        await store.UpsertAsync(config);
        await _h.PutRuleAsync(orgId, saml);
        if (moved)
        {
            config = (await store.GetAsync(saml))!;
            config.OrganizationId = other;
            await store.UpsertAsync(config);
        }

        var client = _h.NewClient();
        var acs = await _h.SamlAcsAsync(client, saml, "alice@acme.test");

        if (moved)
        {
            await _h.AssertRefusedAsync(client, acs, "sign_in_method_not_allowed");
            Assert.Null(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));
        }
        else
        {
            Assert.DoesNotContain("error=", acs.Headers.Location!.OriginalString);
            Assert.NotNull(await _h.Factory.UserStore.FindByEmailAsync("alice@acme.test"));
        }
    }

    [Fact]
    public async Task C3_SamlAcs_LeavesTheConnectionIdAsTheSingleSignInMethodClaim()
    {
        var saml = await _h.CreateSamlAsync("Acme ADFS");

        var acs = await _h.SamlAcsAsync(_h.NewClient(), saml, "alice@acme.test");

        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        Assert.DoesNotContain("error=", acs.Headers.Location!.OriginalString);
        Assert.Equal(saml, _h.SingleSignInMethod());
    }
}

// =====================================================================================================================
// C1, C4, C5, C7, D (password)
// =====================================================================================================================

public sealed class SignInRuleFederatedClaimTests : IAsyncLifetime
{
    private const string RpId = "test.authagonal.local";
    private const string Origin = "https://test.authagonal.local";

    private readonly FederatedRuleHarness _h = new(null, o => o.WebAuthnAllowedHosts = [RpId]);

    public Task InitializeAsync() => _h.StartAsync();

    public Task DisposeAsync() => _h.DisposeAsync().AsTask();

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    // ----- C1 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task C1_PasswordLogin_LeavesPasswordAsTheSingleSignInMethodClaim()
    {
        await _h.Factory.SeedTestUserAsync("alice@acme.test", FederatedRuleHarness.Password);

        var login = await _h.NewClient().PostAsJsonAsync("/api/auth/login",
            new { email = "alice@acme.test", password = FederatedRuleHarness.Password });

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal("password", _h.SingleSignInMethod());
    }

    // ----- C4 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task C4_PasswordLoginThenTotpVerify_LeavesPassword()
    {
        var user = await _h.Factory.SeedTestUserAsync("alice@acme.test", FederatedRuleHarness.Password);
        var secret = await _h.EnrolTotpAsync(user);

        var client = _h.NewClient();
        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email = user.Email, password = FederatedRuleHarness.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = await JsonAsync(login);
        Assert.True(body.GetProperty("mfaRequired").GetBoolean());
        Assert.Empty(_h.SignIns); // the password alone gave no session

        var verify = await _h.VerifyTotpAsync(client, body.GetProperty("challengeId").GetString()!, secret);

        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        Assert.Equal("password", _h.SingleSignInMethod());
    }

    // ----- C5 -------------------------------------------------------------------------------------------------

    private HttpClient CreateWebAuthnClient()
    {
        var client = _h.NewClient();
        client.BaseAddress = new Uri(Origin + "/");
        return client;
    }

    /// <summary>A user with TOTP and an enrolled passkey (the enrolment sign-ins are cleared from the recorder).</summary>
    private async Task<(AuthUser User, VirtualAuthenticator Authenticator)> UserWithPasskeyAsync()
    {
        var user = await _h.Factory.SeedTestUserAsync("alice@acme.test", FederatedRuleHarness.Password);
        var secret = await _h.EnrolTotpAsync(user);

        var client = CreateWebAuthnClient();
        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email = user.Email, password = FederatedRuleHarness.Password });
        login.EnsureSuccessStatusCode();
        var challengeId = (await JsonAsync(login)).GetProperty("challengeId").GetString()!;
        (await _h.VerifyTotpAsync(client, challengeId, secret)).EnsureSuccessStatusCode();

        var authenticator = new VirtualAuthenticator(RpId, Origin);
        var setup = await client.PostAsync("/api/auth/mfa/webauthn/setup", null);
        setup.EnsureSuccessStatusCode();
        var setupJson = await JsonAsync(setup);
        var options = CredentialCreateOptions.FromJson(setupJson.GetProperty("options").GetRawText());
        var confirm = await client.PostAsJsonAsync("/api/auth/mfa/webauthn/confirm", new
        {
            setupToken = setupJson.GetProperty("setupToken").GetString(),
            attestationResponse = JsonSerializer.Serialize(authenticator.Attestation(options.Challenge)),
        });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        return (user, authenticator);
    }

    [Fact]
    public async Task C5_PasswordlessComplete_LeavesPasskeyAsTheSingleSignInMethodClaim()
    {
        var (user, authenticator) = await UserWithPasskeyAsync();
        _h.SignIns.Clear(); // the enrolment above signed in once as password

        var anonymous = CreateWebAuthnClient();
        var begin = await anonymous.PostAsync("/api/auth/mfa/passwordless/begin", null);
        begin.EnsureSuccessStatusCode();
        var json = await JsonAsync(begin);
        var options = AssertionOptions.FromJson(json.GetProperty("options").GetRawText());
        var assertion = authenticator.Assertion(options.Challenge, signCount: 1, userHandle: Encoding.UTF8.GetBytes(user.Id));

        var complete = await anonymous.PostAsJsonAsync("/api/auth/mfa/passwordless/complete", new
        {
            challengeId = json.GetProperty("challengeId").GetString(),
            assertion = JsonSerializer.Serialize(assertion),
        });

        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        Assert.Equal("passkey", _h.SingleSignInMethod());
    }

    // ----- C7 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task C7_ATotpSetupCompletedAfterAPasswordLoginThatRequiresEnrolment_LeavesPassword()
    {
        const string RequiredClient = "mfa-required-client";
        await _h.Factory.ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = RequiredClient,
            ClientName = "MFA required",
            RequireClientSecret = false,
            RequirePkce = true,
            AllowedGrantTypes = ["authorization_code"],
            RedirectUris = [FederatedRuleHarness.RedirectUri],
            AllowedScopes = ["openid"],
            MfaPolicy = MfaPolicy.Required,
        });
        var user = await _h.Factory.SeedTestUserAsync("alice@acme.test", FederatedRuleHarness.Password);

        // The client rides in the returnUrl; the user is not enrolled, so login answers with a setup token, no session.
        var client = _h.NewClient();
        var returnUrl = Uri.EscapeDataString($"/connect/authorize?client_id={RequiredClient}");
        var login = await client.PostAsJsonAsync($"/api/auth/login?returnUrl={returnUrl}",
            new { email = user.Email, password = FederatedRuleHarness.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginJson = await JsonAsync(login);
        Assert.True(loginJson.GetProperty("mfaSetupRequired").GetBoolean());
        var enrolmentToken = loginJson.GetProperty("setupToken").GetString()!;
        Assert.Empty(_h.SignIns);

        Task<HttpResponseMessage> PostWithToken(string url, object? body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("X-MFA-Setup-Token", enrolmentToken);
            request.Headers.Add("Origin", AuthagonalTestFactory.TestIssuer);
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            return client.SendAsync(request);
        }

        var setup = await PostWithToken("/api/auth/mfa/totp/setup", null);
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        var pendingId = (await JsonAsync(setup)).GetProperty("setupToken").GetString()!;
        var pending = await _h.Factory.MfaStore.GetCredentialAsync(user.Id, pendingId);
        var secret = Convert.FromBase64String(pending!.SecretProtected!); // PlaintextSecretProvider in tests

        var confirm = await PostWithToken("/api/auth/mfa/totp/confirm",
            new { setupToken = pendingId, code = _h.Totp.GenerateCode(secret) });

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Equal("password", _h.SingleSignInMethod());
    }

    // ----- D (password) ---------------------------------------------------------------------------------------

    [Fact]
    public async Task D_AfterAPasswordLogin_NeitherTheAccessTokenNorTheIdTokenCarriesTheSignInMethod()
    {
        var user = await _h.Factory.SeedTestUserAsync("alice@acme.test", FederatedRuleHarness.Password);
        var client = _h.NewClient();

        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email = user.Email, password = FederatedRuleHarness.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal("password", _h.SingleSignInMethod()); // the claim IS on the session, so its absence below means something

        var tokens = await _h.AuthorizeAndRedeemAsync(client);

        FederatedRuleHarness.AssertNoSignInMethodOnTokens(tokens, user.Id);
    }
}
