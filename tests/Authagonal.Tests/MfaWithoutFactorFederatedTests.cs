using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A federated sign-in that would challenge an MfaEnabled account enrols a factor instead when the account has
/// none on file. An account with any factor on file is still challenged.
/// </summary>
[Collection("Azurite")]
public sealed class MfaWithoutFactorFederatedTests : IAsyncLifetime
{
    private const string OidcEmail = "oidcuser@oidctest.com";
    private const string SamlEmail = "samluser@samltest.com";

    private readonly OidcMockHandler _oidcMock = new();
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public MfaWithoutFactorFederatedTests(AzuriteFixture azurite)
    {
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidcMock,
            AzuriteConnectionString = azurite.ConnectionString,
        };
    }

    public async Task InitializeAsync()
    {
        _oidcMock.Email = OidcEmail;
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<AuthUser> SeedUserAsync(string email, bool mfaEnabled = true)
    {
        var user = await _factory.SeedTestUserAsync(email: email);
        user.MfaEnabled = mfaEnabled;
        await _factory.UserStore.UpdateAsync(user);
        return user;
    }

    private Task AddCredentialAsync(string userId, MfaCredentialType type, string name, bool consumed = false)
        => _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = userId,
            Type = type,
            Name = name,
            SecretProtected = "%%% unreadable",
            IsConsumed = consumed,
            CreatedAt = DateTimeOffset.UtcNow,
        });

    [Fact]
    public async Task Oidc_with_no_factor_goes_to_setup_and_enrolling_signs_in()
    {
        var user = await SeedUserAsync(OidcEmail);

        var callback = await OidcSignInAsync(await CreateOidcConnectionAsync());

        AssertRedirectsTo("/mfa-setup", callback);
        Assert.NotEqual(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);

        var setup = await PostAsync("/api/auth/mfa/totp/setup", null);
        setup.EnsureSuccessStatusCode();
        var token = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var credential = await _factory.MfaStore.GetCredentialAsync(user.Id, token);
        var code = _factory.Services.GetRequiredService<TotpService>()
            .GenerateCode(Convert.FromBase64String(credential!.SecretProtected!));
        (await PostAsync("/api/auth/mfa/totp/confirm", new { setupToken = token, code })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
    }

    [Fact]
    public async Task Saml_with_no_factor_goes_to_setup()
    {
        await SeedUserAsync(SamlEmail);

        var acs = await SamlSignInAsync(await CreateSamlConnectionAsync());

        AssertRedirectsTo("/mfa-setup", acs);
        Assert.NotEqual(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
    }

    [Fact]
    public async Task A_half_finished_enrolment_is_not_a_factor()
    {
        var user = await SeedUserAsync(OidcEmail);
        await AddCredentialAsync(user.Id, MfaCredentialType.Totp, "TOTP (pending)");

        var callback = await OidcSignInAsync(await CreateOidcConnectionAsync());

        AssertRedirectsTo("/mfa-setup", callback);
    }

    [Theory]
    [InlineData(MfaCredentialType.Totp, "Authenticator app", false)]
    [InlineData(MfaCredentialType.WebAuthn, "Passkey", false)]
    [InlineData(MfaCredentialType.RecoveryCode, "Recovery code 1", true)]
    public async Task A_factor_that_cannot_be_used_is_still_challenged(MfaCredentialType type, string name, bool consumed)
    {
        var user = await SeedUserAsync(OidcEmail);
        await AddCredentialAsync(user.Id, type, name, consumed);

        var callback = await OidcSignInAsync(await CreateOidcConnectionAsync());

        AssertRedirectsTo("/mfa-challenge", callback);
    }

    [Fact]
    public async Task A_failed_credential_read_does_not_reach_setup()
    {
        await SeedUserAsync(OidcEmail);
        var connectionId = await CreateOidcConnectionAsync();
        _factory.MfaStore.FailCredentialReads = true;

        var callback = await OidcSignInAsync(connectionId);

        Assert.DoesNotContain("mfa-setup", callback.Headers.Location?.ToString() ?? "");
        Assert.False(callback.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.Any(c => c.StartsWith("mfa_setup=", StringComparison.Ordinal)));
        Assert.NotEqual(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
    }

    [Theory]
    [InlineData(true, false)]   // connection leaves MFA to the identity provider
    [InlineData(false, true)]   // connection challenges, but nothing requires MFA of this account
    public async Task A_sign_in_that_skips_MFA_today_still_does(bool mfaEnabled, bool challengeAfterLogin)
    {
        await SeedUserAsync(OidcEmail, mfaEnabled);

        var callback = await OidcSignInAsync(await CreateOidcConnectionAsync(challengeAfterLogin));

        Assert.DoesNotContain("/mfa-", callback.Headers.Location?.ToString() ?? "");
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
    }

    private static void AssertRedirectsTo(string page, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(page, response.Headers.Location!.ToString());
    }

    private async Task<HttpResponseMessage> PostAsync(string url, object? body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("Origin", AuthagonalTestFactory.TestIssuer);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request);
    }

    private async Task<string> CreateConnectionAsync(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;
    }

    private Task<string> CreateOidcConnectionAsync(bool challengeAfterLogin = true)
        => CreateConnectionAsync("/api/v1/oidc/connections", new
        {
            connectionName = "Test OIDC IdP",
            metadataLocation = $"{_oidcMock.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
            allowedDomains = new[] { "oidctest.com" },
            jitProvisioningEnabled = true,
            challengeMfaAfterLogin = challengeAfterLogin,
        });

    private async Task<HttpResponseMessage> OidcSignInAsync(string connectionId)
    {
        var login = await _client.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
        var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        _oidcMock.Nonce = query["nonce"]!;
        return await _client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(query["state"]!)}");
    }

    private Task<string> CreateSamlConnectionAsync()
        => CreateConnectionAsync("/api/v1/saml/connections", new
        {
            connectionName = "Test SAML IdP",
            entityId = "https://sp.test/mfa",
            metadataXml = SamlTestHelper.BuildIdpMetadata(),
            allowedDomains = new[] { "samltest.com" },
            jitProvisioningEnabled = true,
        });

    private async Task<HttpResponseMessage> SamlSignInAsync(string connectionId)
    {
        var login = await _client.GetAsync($"/saml/{connectionId}/login");
        var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        using var deflate = new DeflateStream(
            new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!)), CompressionMode.Decompress);
        var request = new XmlDocument();
        request.Load(deflate);

        var response = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs",
            "https://sp.test/mfa",
            SamlEmail,
            inResponseTo: request.DocumentElement!.Attributes["ID"]!.Value,
            email: SamlEmail);
        return await _client.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
    }
}
