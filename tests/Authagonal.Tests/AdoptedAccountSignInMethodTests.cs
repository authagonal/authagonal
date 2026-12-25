using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// What an account keeps when a federated sign-in adopts it by email: everything if its address was
/// confirmed, and no earlier way of signing in if it never was.
/// </summary>
[Collection("Azurite")]
public sealed class AdoptedAccountSignInMethodTests : IAsyncLifetime
{
    private const string Email = "person@acme.test";
    private const string Password = "Test1234!";
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";

    private readonly OidcMockHandler _oidcMock = new() { Email = Email, Subject = "upstream-person" };
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _earlier = null!;
    private HttpClient _client = null!;
    private string _adminToken = null!;
    private bool _failRevocation;

    public AdoptedAccountSignInMethodTests(AzuriteFixture azurite)
    {
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidcMock,
            AzuriteConnectionString = azurite.ConnectionString,
            ConfigureAuthOptions = options => options.SecurityStampRevalidationMinutes = 0,
            GrantStoreDecorator = inner => new FailingRevocation(inner, () => _failRevocation),
        };
    }

    public async Task InitializeAsync()
    {
        _earlier = _factory.CreateClient(new() { AllowAutoRedirect = false });
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
        _factory.OrganizationStore.With("org-acme", "acme", "Acme Corporation");
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData("oidc-organization")]
    [InlineData("oidc-link-by-email")]
    [InlineData("saml-organization")]
    public async Task AdoptingAnUnconfirmedAccount_RemovesItsEarlierSignInMethods(string kind)
    {
        var account = await ArrangeAccountAsync(emailConfirmed: false);
        var connection = await CreateConnectionAsync(kind);

        var location = await FederateAsync(kind, connection);

        var user = (await _factory.UserStore.GetAsync(account.UserId))!;
        var providers = string.Join(",", (await _factory.UserStore.GetLoginsAsync(user.Id)).Select(l => l.Provider).Order());
        var credentials = (await _factory.MfaStore.GetCredentialsAsync(user.Id)).Count;
        Assert.True(location == "/" && user.PasswordHash is null && credentials == 0,
            $"callback -> {location.Split('?')[0]}; password {(user.PasswordHash is null ? "removed" : "kept")}, " +
            $"factors {credentials}, logins [{providers}], stamp {(user.SecurityStamp == account.SecurityStamp ? "unchanged" : "rotated")}");
        Assert.Null(user.PasswordHash);
        Assert.Null(user.PendingPasswordHash);
        Assert.Null(user.PendingClaimJson);
        Assert.False(user.MfaEnabled);
        Assert.NotEqual(account.SecurityStamp, user.SecurityStamp);
        Assert.Equal(Provider(kind, connection), Assert.Single(await _factory.UserStore.GetLoginsAsync(user.Id)).Provider);

        Assert.False((await RefreshAsync(account.RefreshToken)).IsSuccessStatusCode);
        Assert.DoesNotContain("code=", (await AuthorizeAsync(_earlier)).Headers.Location!.ToString());

        user.EmailConfirmed = true;
        await _factory.UserStore.UpdateAsync(user);
        var login = await _factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    [Theory]
    [InlineData("oidc-organization")]
    [InlineData("oidc-link-by-email")]
    [InlineData("saml-organization")]
    public async Task OnDefaultOptions_APasswordSessionFromBeforeTheAdoptionGetsNoCode(string kind)
    {
        UseDefaultStampRevalidation();
        var account = await ArrangeAccountAsync(emailConfirmed: false);
        var connection = await CreateConnectionAsync(kind);

        Assert.Equal("/", await FederateAsync(kind, connection));

        AssertSentToSignIn(await AuthorizeAsync(_earlier));
    }

    [Theory]
    [InlineData("oidc-organization")]
    [InlineData("saml-organization")]
    public async Task OnDefaultOptions_AFederatedSessionFromBeforeTheAdoptionGetsNoCode(string kind)
    {
        UseDefaultStampRevalidation();
        var account = await ArrangeAccountAsync(emailConfirmed: true);
        var arranged = (await _factory.UserStore.GetAsync(account.UserId))!;
        arranged.MfaEnabled = false; // the federated sign-in below is not to stop for a factor
        await _factory.UserStore.UpdateAsync(arranged);

        // The earlier client signs in again, this time through a provider already linked to the account.
        var earlier = await CreateConnectionAsync("oidc-link-by-email");
        await _factory.UserStore.AddLoginAsync(new ExternalLoginInfo
        {
            UserId = account.UserId,
            Provider = $"oidc:{earlier}",
            ProviderKey = _oidcMock.Subject,
            DisplayName = "Earlier",
        });
        Assert.Equal("/", await FederateAsync("oidc-link-by-email", earlier, _earlier));
        Assert.Contains("code=", (await AuthorizeAsync(_earlier)).Headers.Location!.ToString());

        var user = (await _factory.UserStore.GetAsync(account.UserId))!;
        user.EmailConfirmed = false;
        await _factory.UserStore.UpdateAsync(user);
        var connection = await CreateConnectionAsync(kind);

        Assert.Equal("/", await FederateAsync(kind, connection));

        AssertSentToSignIn(await AuthorizeAsync(_earlier));
    }

    [Theory]
    [InlineData("oidc-organization")]
    [InlineData("saml-organization")]
    public async Task AdoptingAConfirmedAccount_KeepsItsSignInMethods(string kind)
    {
        var account = await ArrangeAccountAsync(emailConfirmed: true);
        var connection = await CreateConnectionAsync(kind);

        await FederateAsync(kind, connection);

        var user = (await _factory.UserStore.GetAsync(account.UserId))!;
        Assert.NotNull(user.PasswordHash);
        Assert.True(user.MfaEnabled);
        Assert.Equal(account.SecurityStamp, user.SecurityStamp);
        Assert.Equal(2, (await _factory.MfaStore.GetCredentialsAsync(user.Id)).Count);
        Assert.Equal(
            new[] { "google", Provider(kind, connection) }.Order(),
            (await _factory.UserStore.GetLoginsAsync(user.Id)).Select(l => l.Provider).Order());
        Assert.True((await RefreshAsync(account.RefreshToken)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task WhenTheRemovalFails_TheAccountIsNotAdopted()
    {
        var account = await ArrangeAccountAsync(emailConfirmed: false);
        var connection = await CreateConnectionAsync("oidc-organization");

        _failRevocation = true;
        await Record.ExceptionAsync(() => FederateAsync("oidc-organization", connection));

        Assert.DoesNotContain(await _factory.UserStore.GetLoginsAsync(account.UserId),
            l => l.Provider == Provider("oidc-organization", connection));

        _failRevocation = false;
        Assert.Equal("/", await FederateAsync("oidc-organization", connection));
        Assert.Single(await _factory.UserStore.GetLoginsAsync(account.UserId));
        Assert.False((await RefreshAsync(account.RefreshToken)).IsSuccessStatusCode);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private sealed record Account(string UserId, string SecurityStamp, string RefreshToken);

    /// <summary>A local account with a live session, a password, two factors and another external login.</summary>
    private async Task<Account> ArrangeAccountAsync(bool emailConfirmed)
    {
        var seeded = await _factory.SeedTestUserAsync(Email, Password);

        var login = await _earlier.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var authorize = await AuthorizeAsync(_earlier);
        var code = HttpUtility.ParseQueryString(new Uri(authorize.Headers.Location!.ToString()).Query)["code"];
        var token = await _earlier.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code!,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["code_verifier"] = Verifier,
        }));
        var refreshToken = (await token.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;

        var user = (await _factory.UserStore.GetAsync(seeded.Id))!;
        user.EmailConfirmed = emailConfirmed;
        user.MfaEnabled = true;
        user.PendingPasswordHash = "staged";
        user.PendingClaimJson = "{}";
        await _factory.UserStore.UpdateAsync(user);
        foreach (var type in new[] { MfaCredentialType.Totp, MfaCredentialType.RecoveryCode })
            await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
            {
                Id = type.ToString(),
                UserId = user.Id,
                Type = type,
                SecretProtected = "secret",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        await _factory.UserStore.AddLoginAsync(new ExternalLoginInfo
        {
            UserId = user.Id,
            Provider = "google",
            ProviderKey = "google-person",
            DisplayName = "Google",
        });

        return new Account(user.Id, user.SecurityStamp!, refreshToken);
    }

    /// <summary>The class turns revalidation off the clock; this puts the shipped interval back.</summary>
    private void UseDefaultStampRevalidation() =>
        _factory.Services.GetRequiredService<IOptions<AuthOptions>>().Value.SecurityStampRevalidationMinutes =
            new AuthOptions().SecurityStampRevalidationMinutes;

    private static void AssertSentToSignIn(HttpResponseMessage response)
    {
        var location = response.Headers.Location!.ToString();
        Assert.DoesNotContain("code=", location);
        Assert.StartsWith("/login?returnUrl=", location, StringComparison.Ordinal);
    }

    private Task<HttpResponseMessage> AuthorizeAsync(HttpClient client)
    {
        var challenge = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope={Uri.EscapeDataString("openid offline_access")}&state=xyz" +
            $"&code_challenge={challenge}&code_challenge_method=S256");
    }

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        _earlier.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));

    private static string Provider(string kind, string connectionId) =>
        $"{(kind.StartsWith("saml", StringComparison.Ordinal) ? "saml" : "oidc")}:{connectionId}";

    private async Task<string> CreateConnectionAsync(string kind)
    {
        if (kind == "saml-organization")
            return await CreateAsync("/api/v1/saml/connections", new
            {
                connectionName = "s",
                entityId = "https://sp.test/adopt",
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                organizationId = "org-acme",
                allowedDomains = new[] { "acme.test" },
            });

        var linkByEmail = kind == "oidc-link-by-email";
        var connectionId = await CreateAsync("/api/v1/oidc/connections", new
        {
            connectionName = "c",
            metadataLocation = $"{_oidcMock.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
            organizationId = linkByEmail ? null : "org-acme",
            allowedDomains = linkByEmail ? Array.Empty<string>() : ["acme.test"],
        });
        if (linkByEmail)
        {
            var config = (await _factory.OidcProviderStore.GetAsync(connectionId))!;
            config.AutoLinkExistingByEmail = true;
            await _factory.OidcProviderStore.UpsertAsync(config);
        }
        return connectionId;
    }

    /// <summary>Runs one federated sign-in and returns where the callback sent the browser.</summary>
    private async Task<string> FederateAsync(string kind, string connectionId, HttpClient? browser = null)
    {
        var client = browser ?? _factory.CreateClient(new() { AllowAutoRedirect = false });

        if (kind != "saml-organization")
        {
            var login = await client.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
            var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            _oidcMock.Nonce = qs["nonce"]!;
            var callback = await client.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}");
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            return callback.Headers.Location!.ToString();
        }

        var start = await client.GetAsync($"/saml/{connectionId}/login");
        var query = HttpUtility.ParseQueryString(new Uri(start.Headers.Location!.ToString()).Query);
        using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        var doc = new XmlDocument();
        doc.LoadXml(await reader.ReadToEndAsync());
        var response = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs", "https://sp.test/adopt", Email,
            inResponseTo: doc.DocumentElement!.GetAttribute("ID"), email: Email);
        var acs = await client.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        return acs.Headers.Location!.ToString();
    }

    private async Task<string> CreateAsync(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"create failed: {response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }

    private sealed class FailingRevocation(IGrantStore inner, Func<bool> fail) : IGrantStore
    {
        public Task RemoveAllBySubjectAsync(string subjectId, CancellationToken ct = default) => fail()
            ? Task.FromException(new IOException("grant store unavailable"))
            : inner.RemoveAllBySubjectAsync(subjectId, ct);

        public Task<bool> TryUpdateDataIfUnconsumedAsync(PersistedGrant grant, CancellationToken ct = default)
            => inner.TryUpdateDataIfUnconsumedAsync(grant, ct);
        public Task StoreAsync(PersistedGrant grant, CancellationToken ct = default) => inner.StoreAsync(grant, ct);
        public Task<PersistedGrant?> GetAsync(string key, CancellationToken ct = default) => inner.GetAsync(key, ct);
        public Task ConsumeAsync(string key, CancellationToken ct = default) => inner.ConsumeAsync(key, ct);
        public Task<bool> TryConsumeAsync(string key, CancellationToken ct = default) => inner.TryConsumeAsync(key, ct);
        public Task<bool> TryMarkConsumedAsync(PersistedGrant grant, CancellationToken ct = default)
            => inner.TryMarkConsumedAsync(grant, ct);
        public Task RemoveAsync(string key, CancellationToken ct = default) => inner.RemoveAsync(key, ct);
        public Task RemoveAllBySubjectAndClientAsync(string subjectId, string clientId, CancellationToken ct = default)
            => inner.RemoveAllBySubjectAndClientAsync(subjectId, clientId, ct);
        public Task RemoveBySubjectAsync(string subjectId, IReadOnlyCollection<string> types, string? clientId = null, CancellationToken ct = default)
            => inner.RemoveBySubjectAsync(subjectId, types, clientId, ct);
        public Task<int> RemoveBySessionAsync(string subjectId, IReadOnlyCollection<string> types, string sessionId, bool invert = false, CancellationToken ct = default)
            => inner.RemoveBySessionAsync(subjectId, types, sessionId, invert, ct);
        public Task<IReadOnlyList<PersistedGrant>> GetBySubjectAsync(string subjectId, CancellationToken ct = default)
            => inner.GetBySubjectAsync(subjectId, ct);
        public Task RemoveExpiredAsync(DateTimeOffset cutoff, CancellationToken ct = default)
            => inner.RemoveExpiredAsync(cutoff, ct);
    }
}
