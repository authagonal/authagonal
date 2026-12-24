using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;
using Fido2NetLib;
using Microsoft.Extensions.DependencyInjection;
using Authagonal.Server.Services;

namespace Authagonal.Tests;

/// <summary>
/// Organisation sign-in rules enforced over HTTP: password login, passwordless (passkey) completion,
/// registration (the rule, then a tenant-level connection's registration domains), forgot-password and
/// reset-password. Rules are written through the admin API; the rule service drops its snapshot on every such
/// write, so each test sees its own rule at once.
/// </summary>
public sealed class SignInRuleEnforcementTests : IAsyncLifetime
{
    private const string RpId = "test.authagonal.local";
    private const string Origin = "https://test.authagonal.local";
    private const string Password = "Test1234!";
    private const string NewPassword = "NewPass1234!";

    private readonly AuthagonalTestFactory _factory = new()
    {
        ConfigureAuthOptions = o =>
        {
            o.WebAuthnAllowedHosts = [RpId];
            // Several registrations from the one test address in a single test.
            o.MaxRegistrationsPerIp = 1000;
        },
    };

    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    // ----- admin set-up, in the style of SignInMethodsEndpointTests -----------------------------------------

    private Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<string> IdOfAsync(HttpResponseMessage response, string property, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return (await JsonAsync(response)).GetProperty(property).GetString()!;
    }

    private async Task<string> CreateOrgAsync(string slug, string verifiedDomain)
    {
        var orgId = await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/organizations", new { slug, name = slug }), "id", HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Created,
            (await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = verifiedDomain, verified = true })).StatusCode);
        return orgId;
    }

    private async Task<string> CreateOidcAsync(string name, string? organizationId = null, string[]? registrationDomains = null) =>
        await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = name,
            metadataLocation = "https://idp.test/.well-known/openid-configuration",
            clientId = $"client-{name}",
            clientSecret = "secret",
            redirectUrl = "https://test.authagonal.local/oidc/callback",
            organizationId,
            registrationDomains,
        }), "connectionId", HttpStatusCode.Created);

    private async Task<string> CreateSamlAsync(string name, string? organizationId = null, string[]? registrationDomains = null) =>
        await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = name,
            entityId = $"https://{name.ToLowerInvariant()}.test/saml",
            metadataLocation = $"https://{name.ToLowerInvariant()}.test/metadata",
            organizationId,
            registrationDomains,
        }), "connectionId", HttpStatusCode.Created);

    /// <summary>Acme with a verified acme.test, a tenant-level OIDC connection and an organisation-owned SAML one.</summary>
    private async Task<(string OrgId, string Entra, string Okta)> AcmeAsync()
    {
        var orgId = await CreateOrgAsync("acme", "acme.test");
        var entra = await CreateOidcAsync("Acme Entra");
        var okta = await CreateSamlAsync("Okta", orgId);
        return (orgId, entra, okta);
    }

    private async Task PutRuleAsync(string orgId, params string[] methods) =>
        Assert.Equal(HttpStatusCode.OK,
            (await AdminAsync(HttpMethod.Put, $"/api/v1/organizations/{orgId}/sign-in-rules", new { methods })).StatusCode);

    private async Task ClearRuleAsync(string orgId) =>
        Assert.Equal(HttpStatusCode.NoContent,
            (await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{orgId}/sign-in-rules")).StatusCode);

    [Fact]
    public async Task AnAddressSpeltWithALongS_IsRefusedAtLoginAndRegistration()
    {
        var (orgId, entra, _) = await AcmeAsync();
        await _factory.SeedTestUserAsync(email: "p@acme.test", password: Password);
        await PutRuleAsync(orgId, entra);

        var login = await LoginAsync("p@acme.te\u017Ft");
        Assert.Equal("sign_in_method_not_allowed", (await JsonAsync(login)).GetProperty("error").GetString());
        Assert.NotEqual(HttpStatusCode.OK, (await RegisterAsync("new@acme.te\u017Ft")).StatusCode);
        Assert.Null(await _factory.UserStore.FindByEmailAsync("new@acme.te\u017Ft"));
    }

    // ----- the ways in ---------------------------------------------------------------------------------------

    private Task<HttpResponseMessage> LoginAsync(string email, string password = Password) =>
        _client.PostAsJsonAsync("/api/auth/login", new { email, password });

    private Task<HttpResponseMessage> RegisterAsync(string email) =>
        _client.PostAsJsonAsync("/api/auth/register", new { email, password = NewPassword });

    private Task<HttpResponseMessage> ForgotAsync(string email) =>
        _client.PostAsJsonAsync("/api/auth/forgot-password", new { email });

    private int ResetEmailsTo(string email) =>
        _factory.EmailService.SentEmails.Count(e => e.Type == "password_reset" && e.Email == email);

    private static async Task AssertNotAllowedAsync(HttpResponseMessage response, params string[] expectedAllowedIds)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal("sign_in_method_not_allowed", json.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("error_description").GetString()));
        var allowed = json.GetProperty("allowedMethods");
        Assert.Equal(JsonValueKind.Array, allowed.ValueKind);
        Assert.Equal(expectedAllowedIds.OrderBy(i => i, StringComparer.Ordinal),
            allowed.EnumerateArray().Select(m => m.GetProperty("id").GetString()!).OrderBy(i => i, StringComparer.Ordinal));
    }

    private static string LoginRoute(string protocol, string connectionId, string email) =>
        $"/{protocol}/{Uri.EscapeDataString(connectionId)}/login?loginHint={Uri.EscapeDataString(email)}";

    /// <summary>Asserts the 409 <c>sso_required</c> and returns its <c>redirectUrl</c>.</summary>
    private static async Task<string> AssertSsoRequiredAsync(HttpResponseMessage response, string expectedRedirect)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal("sso_required", json.GetProperty("error").GetString());
        var redirect = json.GetProperty("redirectUrl").GetString()!;
        Assert.Equal(expectedRedirect, redirect);
        return redirect;
    }

    // ===== a. password login, a rule without password ==========================================================

    [Fact]
    public async Task PasswordLogin_UnderARuleAllowingOnlyAnOidcConnection_Is403_ForARightAndAWrongPassword()
    {
        var (orgId, entra, _) = await AcmeAsync();
        await _factory.SeedTestUserAsync("alice@acme.test", Password);
        await PutRuleAsync(orgId, entra);

        await AssertNotAllowedAsync(await LoginAsync("alice@acme.test", Password), entra);
        await AssertNotAllowedAsync(await LoginAsync("alice@acme.test", "WrongPassword1!"), entra);
    }

    // ===== b. password login, a rule allowing password =========================================================

    [Fact]
    public async Task PasswordLogin_UnderARuleAllowingPassword_Is200_AndOutsideTheRulesDomainIs200()
    {
        var (orgId, entra, _) = await AcmeAsync();
        await _factory.SeedTestUserAsync("alice@acme.test", Password);
        await _factory.SeedTestUserAsync("bob@other.test", Password);
        await PutRuleAsync(orgId, "password", entra);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync("alice@acme.test")).StatusCode);

        // A rule that leaves password out does not reach an address outside its domain either.
        await PutRuleAsync(orgId, entra);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync("bob@other.test")).StatusCode);
    }

    // ===== c. an SSO domain under a rule still gets sso_required first ==========================================

    [Fact]
    public async Task PasswordLogin_OfADomainThatIsBothAnSsoDomainAndUnderARule_Is409SsoRequired_First()
    {
        var (orgId, entra, _) = await AcmeAsync();
        await _factory.SeedTestUserAsync("alice@acme.test", Password);
        await _factory.SsoDomainStore.UpsertAsync(new SsoDomain
        {
            Domain = "acme.test",
            ProviderType = "oidc",
            ConnectionId = "azure",
            Scheme = "oidc",
        });
        await PutRuleAsync(orgId, entra); // password not allowed

        var response = await LoginAsync("alice@acme.test");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal("sso_required", json.GetProperty("error").GetString());
        Assert.Equal("/oidc/azure/login", json.GetProperty("redirectUrl").GetString());
    }

    // ===== d. passwordless (passkey) complete ==================================================================

    private HttpClient CreateWebAuthnClient()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.BaseAddress = new Uri(Origin + "/");
        return client;
    }

    /// <summary>A user in acme.test with an enrolled passkey. Done before any rule exists, so the login it goes through is not refused.</summary>
    private async Task<(AuthUser User, VirtualAuthenticator Authenticator)> UserWithPasskeyAsync()
    {
        var user = await _factory.SeedTestUserAsync("alice@acme.test", Password);
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var totp = _factory.Services.GetRequiredService<TotpService>();
        var secret = totp.GenerateSecret();
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(secret), // PlaintextSecretProvider in tests
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var client = CreateWebAuthnClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = user.Email, password = Password });
        login.EnsureSuccessStatusCode();
        var challengeId = (await JsonAsync(login)).GetProperty("challengeId").GetString();
        (await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = totp.GenerateCode(secret) }))
            .EnsureSuccessStatusCode();

        var auth = new VirtualAuthenticator(RpId, Origin);
        var setup = await client.PostAsync("/api/auth/mfa/webauthn/setup", null);
        setup.EnsureSuccessStatusCode();
        var setupJson = await JsonAsync(setup);
        var options = CredentialCreateOptions.FromJson(setupJson.GetProperty("options").GetRawText());
        var confirm = await client.PostAsJsonAsync("/api/auth/mfa/webauthn/confirm", new
        {
            setupToken = setupJson.GetProperty("setupToken").GetString(),
            attestationResponse = JsonSerializer.Serialize(auth.Attestation(options.Challenge)),
        });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        return (user, auth);
    }

    private async Task<HttpResponseMessage> PasswordlessCompleteAsync(AuthUser user, VirtualAuthenticator auth)
    {
        var anonymous = CreateWebAuthnClient();
        var begin = await anonymous.PostAsync("/api/auth/mfa/passwordless/begin", null);
        begin.EnsureSuccessStatusCode();
        var json = await JsonAsync(begin);
        var challengeId = json.GetProperty("challengeId").GetString()!;
        var options = AssertionOptions.FromJson(json.GetProperty("options").GetRawText());

        var assertion = auth.Assertion(options.Challenge, signCount: 1, userHandle: Encoding.UTF8.GetBytes(user.Id));
        return await anonymous.PostAsJsonAsync("/api/auth/mfa/passwordless/complete", new
        {
            challengeId,
            assertion = JsonSerializer.Serialize(assertion),
        });
    }

    [Fact]
    public async Task PasswordlessComplete_UnderARuleWithoutPasskey_Is403()
    {
        var (user, auth) = await UserWithPasskeyAsync();
        var (orgId, entra, _) = await AcmeAsync();
        await PutRuleAsync(orgId, "password", entra);

        await AssertNotAllowedAsync(await PasswordlessCompleteAsync(user, auth), "password", entra);
    }

    [Fact]
    public async Task PasswordlessComplete_UnderARuleWithPasskey_SignsIn()
    {
        var (user, auth) = await UserWithPasskeyAsync();
        var (orgId, entra, _) = await AcmeAsync();
        await PutRuleAsync(orgId, "passkey", entra);

        var complete = await PasswordlessCompleteAsync(user, auth);

        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        Assert.Equal(user.Id, (await JsonAsync(complete)).GetProperty("userId").GetString());
    }

    // ===== e, f. registration under a rule =====================================================================

    [Fact]
    public async Task Register_UnderARuleWithOneOidcConnectionAndNoPassword_Is409SsoRequired_AndCreatesNoUser()
    {
        var (orgId, entra, _) = await AcmeAsync();
        await PutRuleAsync(orgId, entra);

        var response = await RegisterAsync("New.Person@Acme.Test");

        await AssertSsoRequiredAsync(response, LoginRoute("oidc", entra, "new.person@acme.test"));
        Assert.Null(await _factory.UserStore.FindByEmailAsync("New.Person@Acme.Test"));
        Assert.Null(await _factory.UserStore.FindByEmailAsync("new.person@acme.test"));
    }

    [Fact]
    public async Task Register_UnderARuleWithTwoConnectionsAndNoPassword_Is403_AndCreatesNoUser()
    {
        var (orgId, entra, okta) = await AcmeAsync();
        await PutRuleAsync(orgId, entra, okta);

        await AssertNotAllowedAsync(await RegisterAsync("new@acme.test"), entra, okta);
        Assert.Null(await _factory.UserStore.FindByEmailAsync("new@acme.test"));
    }

    [Fact]
    public async Task Register_UnderARuleAllowingPassword_Succeeds_AndCreatesTheUser()
    {
        var (orgId, entra, okta) = await AcmeAsync();
        await PutRuleAsync(orgId, "password", entra, okta);

        var response = await RegisterAsync("new@acme.test");

        Assert.True(response.IsSuccessStatusCode, $"registration answered {(int)response.StatusCode}");
        Assert.NotNull(await _factory.UserStore.FindByEmailAsync("new@acme.test"));
    }

    // ===== g, h. registration domains (D-9) ====================================================================

    [Fact]
    public async Task Register_ByATenantLevelOidcConnectionsRegistrationDomains_SendsTheDomainAndItsSubdomainsThere()
    {
        var uni = await CreateOidcAsync("Northfield", registrationDomains: ["northfield.edu", "northfield.edu.au"]);

        foreach (var address in new[] { "s@northfield.edu.au", "s@student.northfield.edu.au", "s@northfield.edu" })
        {
            var response = await RegisterAsync(address);
            var redirect = await AssertSsoRequiredAsync(response, LoginRoute("oidc", uni, address));
            Assert.StartsWith($"/oidc/{uni}/login?loginHint=", redirect);
            Assert.Null(await _factory.UserStore.FindByEmailAsync(address));
        }

        // An address no connection lists registers as it always did.
        var other = await RegisterAsync("s@other.edu");
        Assert.True(other.IsSuccessStatusCode, $"registration answered {(int)other.StatusCode}");
        Assert.NotNull(await _factory.UserStore.FindByEmailAsync("s@other.edu"));
    }

    [Fact]
    public async Task RegistrationDomains_NeverRefusePasswordLogin()
    {
        await CreateOidcAsync("Northfield", registrationDomains: ["northfield.edu", "northfield.edu.au"]);
        await _factory.SeedTestUserAsync("s0@northfield.edu.au", Password);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync("s0@northfield.edu.au")).StatusCode);
    }

    [Fact]
    public async Task ARuleAllowingPassword_DecidesBeforeRegistrationDomains_AndTheAddressRegisters()
    {
        await CreateOidcAsync("Northfield", registrationDomains: ["northfield.edu", "northfield.edu.au"]);
        var orgId = await CreateOrgAsync("northfield-org", "northfield.edu.au");
        await PutRuleAsync(orgId, "password");

        var response = await RegisterAsync("s2@northfield.edu.au");

        Assert.True(response.IsSuccessStatusCode, $"registration answered {(int)response.StatusCode}");
        Assert.NotNull(await _factory.UserStore.FindByEmailAsync("s2@northfield.edu.au"));
    }

    [Fact]
    public async Task Register_ByATenantLevelSamlConnectionsRegistrationDomains_SendsThemToItsSamlLogin()
    {
        // The SAML admin API takes registrationDomains at create (CreateSamlRequest.RegistrationDomains).
        var saml = await CreateSamlAsync("Campus", registrationDomains: ["campus.edu"]);

        foreach (var address in new[] { "s@campus.edu", "s@student.campus.edu" })
        {
            var response = await RegisterAsync(address);
            var redirect = await AssertSsoRequiredAsync(response, LoginRoute("saml", saml, address));
            Assert.StartsWith($"/saml/{saml}/login?loginHint=", redirect);
            Assert.Null(await _factory.UserStore.FindByEmailAsync(address));
        }
    }

    // ===== i. forgot password ==================================================================================

    [Fact]
    public async Task ForgotPassword_OnARestrictedAddress_Is403_AndSendsNoMail_ButOutsideTheDomainSendsOne()
    {
        var (orgId, entra, _) = await AcmeAsync();
        await _factory.SeedTestUserAsync("alice@acme.test", Password);
        await _factory.SeedTestUserAsync("bob@other.test", Password);
        await PutRuleAsync(orgId, entra);

        await AssertNotAllowedAsync(await ForgotAsync("alice@acme.test"), entra);
        Assert.Empty(_factory.EmailService.SentEmails);

        var outside = await ForgotAsync("bob@other.test");
        Assert.Equal(HttpStatusCode.OK, outside.StatusCode);
        Assert.Equal(1, ResetEmailsTo("bob@other.test"));
        Assert.Single(_factory.EmailService.SentEmails);
    }

    // ===== j. reset password ===================================================================================

    [Fact]
    public async Task ResetPassword_OfATokenMintedBeforeTheRule_Is403_AndLeavesTheTokenUnspent()
    {
        var (orgId, entra, _) = await AcmeAsync();
        var user = await _factory.SeedTestUserAsync("alice@acme.test", Password);
        var hashBefore = user.PasswordHash;

        // The link is minted while no rule exists.
        Assert.Equal(HttpStatusCode.OK, (await ForgotAsync("alice@acme.test")).StatusCode);
        var sent = _factory.EmailService.SentEmails.Last(e => e.Type == "password_reset" && e.Email == "alice@acme.test");
        var token = System.Web.HttpUtility.ParseQueryString(new Uri(sent.CallbackUrl).Query)["p"]!;

        await PutRuleAsync(orgId, entra);

        var refused = await _client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = NewPassword });
        await AssertNotAllowedAsync(refused, entra);
        Assert.Equal(hashBefore, (await _factory.UserStore.GetAsync(user.Id))!.PasswordHash);

        // The refusal did not spend the token: with the rule cleared, the same link works.
        await ClearRuleAsync(orgId);
        var redeemed = await _client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
        Assert.NotEqual(hashBefore, (await _factory.UserStore.GetAsync(user.Id))!.PasswordHash);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync("alice@acme.test", NewPassword)).StatusCode);
    }

    // ===== k. D-12: a verified domain with no rule changes nothing =============================================

    [Fact]
    public async Task AVerifiedDomainWithNoRule_ChangesNothing_ForLogin_Forgot_AndRegister()
    {
        await AcmeAsync(); // acme.test is verified, and no rule is put
        await _factory.SeedTestUserAsync("alice@acme.test", Password);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync("alice@acme.test")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await ForgotAsync("alice@acme.test")).StatusCode);
        Assert.Equal(1, ResetEmailsTo("alice@acme.test"));

        var register = await RegisterAsync("new@acme.test");
        Assert.True(register.IsSuccessStatusCode, $"registration answered {(int)register.StatusCode}");
        Assert.NotNull(await _factory.UserStore.FindByEmailAsync("new@acme.test"));
    }
}
