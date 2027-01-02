using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Fido2NetLib;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// A host whose directory has made the account of <see cref="Ada"/>, and what a test of its move to another address
/// signs in with: a password, an authenticator app, a passkey, company logins over OIDC and SAML, and tokens.
/// </summary>
internal sealed class MovedAddressHost : IAsyncDisposable
{
    public const string Ada = "ada@acme.test";
    public const string Grace = "grace@acme.test";
    public const string Heidi = "heidi@acme.test";
    public const string GraceElsewhere = "grace@elsewhere.test";
    public const string Acme = "org-acme";
    public const string AdasPassword = "OldPerson1234!";
    public const string GracesPassword = "NewPerson1234!";
    public const string AdasSubject = "old-person";
    public const string GracesSubject = "new-person";

    private const string Origin = "https://test.authagonal.local";
    private const string RpId = "test.authagonal.local";
    private const string SpEntityId = "https://sp.test/moved";

    private readonly SqlDataSource _state;

    private MovedAddressHost(SqlDataSource state, AuthagonalTestFactory factory, IUserStore users)
    {
        _state = state;
        Factory = factory;
        Users = users;
    }

    public AuthagonalTestFactory Factory { get; }

    /// <summary>The user store itself, past the calls a test watches.</summary>
    public IUserStore Users { get; }

    public OidcMockHandler Oidc { get; private init; } = null!;
    public HttpClient Admin { get; private set; } = null!;
    public HttpClient Directory { get; private set; } = null!;

    /// <summary>What goes on just before a call the server makes on a store, by the method's name.</summary>
    public Func<string, object?[], Task>? OnUserCall { get; set; }

    public Func<string, object?[], Task>? OnMfaCall { get; set; }
    public Func<string, object?[], Task>? OnGrantCall { get; set; }

    public IMfaStore Mfa => Factory.MfaStore;
    public IGrantStore Grants => Factory.GrantStore;
    public TotpService Totp => Factory.Services.GetRequiredService<TotpService>();

    public static async Task<MovedAddressHost> StartAsync(
        IUserStore? users = null, Action<AuthOptions>? options = null, Action<IServiceCollection>? services = null)
    {
        var state = SqlTestSource.Sqlite();
        var tables = await state.EnsureTablesAsync(["OidcState", "SamlReplay"]);
        var oidc = new OidcMockHandler { Email = Ada, Subject = AdasSubject };
        var factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = oidc,
            ConfigureAuthOptions = o =>
            {
                o.WebAuthnAllowedHosts = [RpId];
                // Every cookie request is checked against the stored security stamp.
                o.SecurityStampRevalidationMinutes = 0;
                options?.Invoke(o);
            },
            ConfigureServices = collection =>
            {
                collection.AddSingleton<IOidcStateStore>(new SqlOidcStateStore(tables["OidcState"], TimeSpan.FromMinutes(10)));
                collection.AddSingleton<ISamlReplayCache>(new SqlSamlReplayCache(tables["SamlReplay"], TimeSpan.FromMinutes(10)));
                services?.Invoke(collection);
            },
        };
        var host = new MovedAddressHost(state, factory, users ?? factory.UserStore) { Oidc = oidc };
        factory.UserStoreOverride = Intercept<IUserStore>.Around(host.Users, (method, args, call) =>
        {
            host.OnUserCall?.Invoke(method.Name, args).GetAwaiter().GetResult();
            return call();
        });
        factory.MfaStoreDecorator = inner => Intercept<IMfaStore>.Around(inner, (method, args, call) =>
        {
            host.OnMfaCall?.Invoke(method.Name, args).GetAwaiter().GetResult();
            return call();
        });
        factory.GrantStoreDecorator = inner => Intercept<IGrantStore>.Around(inner, (method, args, call) =>
        {
            host.OnGrantCall?.Invoke(method.Name, args).GetAwaiter().GetResult();
            return call();
        });
        factory.CreateClient().Dispose();
        await factory.SeedTestDataAsync();
        host.Admin = host.Bearer(await factory.GetAdminTokenAsync(host.Browser()));
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _state.DisposeAsync();
    }

    public HttpClient Browser()
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.BaseAddress = new Uri(Origin + "/");
        return client;
    }

    public HttpClient Bearer(string token)
    {
        var client = Browser();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>"403 address_changed": the status and the error code of an answer, or just the status of a good one.</summary>
    public static async Task<string> AnswerAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        var code = !response.IsSuccessStatusCode && body.StartsWith('{')
            && JsonDocument.Parse(body).RootElement.TryGetProperty("error", out var error) ? $" {error.GetString()}" : "";
        return $"{(int)response.StatusCode}{code}";
    }

    // ── the directory ───────────────────────────────────────────────────────────

    /// <summary>"tenant", or "org" with "org-outside" for the organization's own directory.</summary>
    public static bool IsOrganization(string scim) => scim != "tenant";

    public async Task<string> CreateAsync(string scim)
    {
        await ConnectDirectoryAsync(scim);
        var created = await OkAsync(Directory.PostAsJsonAsync("/scim/v2/Users", new { userName = Ada, externalId = "emp-1" }));
        return created.GetProperty("id").GetString()!;
    }

    public async Task ConnectDirectoryAsync(string scim)
    {
        if (IsOrganization(scim) && await Factory.OrganizationStore.GetAsync(Acme) is null)
            await OrganizationAsync(verified: true);
        var (_, token) = await Factory.SeedScimClientAsync(
            "directory-acme", IsOrganization(scim) ? Acme : null, organizationScoped: IsOrganization(scim));
        Directory = Bearer(token);
    }

    public Task OrganizationAsync(bool verified, bool lapsed = false, string id = Acme, string domain = "acme.test") =>
        Factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = id,
            Slug = id,
            DisplayName = id,
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            Domains = !verified ? [] :
            [
                new OrganizationDomain
                {
                    Domain = domain,
                    VerifiedAt = DateTimeOffset.UtcNow,
                    LapsedAt = lapsed ? DateTimeOffset.UtcNow : null,
                },
            ],
        });

    public async Task MoveAsync(string verb, string userId, string address, bool active = true)
    {
        var response = await RequestMoveAsync(verb, userId, address, active);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        Assert.Equal(address, (await AccountAsync(userId)).Email, ignoreCase: true);
    }

    public Task<HttpResponseMessage> RequestMoveAsync(string verb, string userId, string address, bool active = true) =>
        verb == "put"
            ? Directory.PutAsJsonAsync($"/scim/v2/Users/{userId}", new
            {
                schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
                userName = address,
                externalId = "emp-1",
                emails = new[] { new { value = address, primary = true, type = "work" } },
                active,
            })
            : Directory.PatchAsJsonAsync($"/scim/v2/Users/{userId}", new
            {
                Operations = active
                    ? new object[] { new { op = "replace", path = "userName", value = address } }
                    : [new { op = "replace", path = "userName", value = address }, new { op = "replace", path = "active", value = false }],
            });

    // ── the account ─────────────────────────────────────────────────────────────

    public async Task<AuthUser> AccountAsync(string userId) => (await Users.GetAsync(userId))!;

    public async Task<bool> WaitsForProofAsync(string userId) => MovedAddress.IsMarked(await AccountAsync(userId));

    public async Task ChangeAsync(string userId, Action<AuthUser> change)
    {
        var account = await AccountAsync(userId);
        change(account);
        await Users.UpdateAsync(account);
    }

    public async Task<string[]> LoginsAsync(string userId) =>
        [.. (await Users.GetLoginsAsync(userId)).Select(l => l.ProviderKey).Order(StringComparer.Ordinal)];

    public Task SetPasswordAsync(string userId, string password = AdasPassword) =>
        OkAsync(Admin.PostAsJsonAsync($"/api/v1/profile/{userId}/set-password", new { password }));

    // ── password, authenticator app, passkey ────────────────────────────────────

    public Task<HttpResponseMessage> RequestLoginAsync(HttpClient browser, string email, string password) =>
        browser.PostAsJsonAsync("/api/auth/login", new { email, password });

    public Task<string> LoginAsync(string email, string password) => AnswerAsync(RequestLoginAsync(Browser(), email, password));

    public static async Task<bool> HasSessionAsync(HttpClient browser) =>
        (await browser.GetAsync("/api/auth/session")).StatusCode == HttpStatusCode.OK;

    public async Task<byte[]> EnrolTotpAsync(string userId)
    {
        var secret = Totp.GenerateSecret();
        await ChangeAsync(userId, a => a.MfaEnabled = true);
        await Mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = userId,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(secret),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        return secret;
    }

    public Task<HttpResponseMessage> VerifyTotpAsync(HttpClient browser, string challengeId, string code) =>
        browser.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code });

    /// <summary>A code is good once in its time step, so a second sign-in takes the next step's.</summary>
    public string NextCode(byte[] secret) =>
        Totp.GenerateCode(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + 1);

    public async Task<VirtualAuthenticator> EnrolPasskeyAsync(HttpClient browser)
    {
        var (passkey, confirm) = await BeginPasskeyAsync(browser);
        await OkAsync(confirm());
        return passkey;
    }

    /// <summary>Begins an authenticator-app enrolment and returns the request that completes it.</summary>
    public async Task<Func<Task<HttpResponseMessage>>> BeginTotpAsync(HttpClient browser, string userId)
    {
        var setup = await OkAsync(browser.PostAsync("/api/auth/mfa/totp/setup", null));
        var setupToken = setup.GetProperty("setupToken").GetString()!;
        var secret = Convert.FromBase64String((await Mfa.GetCredentialAsync(userId, setupToken))!.SecretProtected!);
        return () => browser.PostAsJsonAsync("/api/auth/mfa/totp/confirm",
            new { setupToken, code = Totp.GenerateCode(secret) });
    }

    /// <summary>The same for a passkey.</summary>
    public async Task<(VirtualAuthenticator Passkey, Func<Task<HttpResponseMessage>> Confirm)> BeginPasskeyAsync(
        HttpClient browser)
    {
        var passkey = new VirtualAuthenticator(RpId, Origin);
        var setup = await OkAsync(browser.PostAsync("/api/auth/mfa/webauthn/setup", null));
        var options = CredentialCreateOptions.FromJson(setup.GetProperty("options").GetRawText());
        var attestationResponse = JsonSerializer.Serialize(passkey.Attestation(options.Challenge));
        var setupToken = setup.GetProperty("setupToken").GetString();
        return (passkey, () => browser.PostAsJsonAsync("/api/auth/mfa/webauthn/confirm",
            new { setupToken, attestationResponse }));
    }

    public async Task<HttpResponseMessage> PasskeyAsync(HttpClient browser, VirtualAuthenticator passkey, string userId, uint count)
    {
        var begin = await OkAsync(browser.PostAsync("/api/auth/mfa/passwordless/begin", null));
        var options = AssertionOptions.FromJson(begin.GetProperty("options").GetRawText());
        return await browser.PostAsJsonAsync("/api/auth/mfa/passwordless/complete", new
        {
            challengeId = begin.GetProperty("challengeId").GetString(),
            assertion = JsonSerializer.Serialize(
                passkey.Assertion(options.Challenge, signCount: count, userHandle: Encoding.UTF8.GetBytes(userId))),
        });
    }

    // ── mail ────────────────────────────────────────────────────────────────────

    public int MailsTo(string address) => Factory.EmailService.SentEmails.Count(m => m.Email == address);

    public string LinkToken(string type, string address)
    {
        var url = Factory.EmailService.SentEmails.Last(m => m.Type == type && m.Email == address).CallbackUrl;
        return HttpUtility.ParseQueryString(new Uri(url).Query)[type == "verification" ? "token" : "p"]!;
    }

    /// <summary>Asks for a reset at the address and returns the mailed link's token.</summary>
    public async Task<string> ResetLinkAsync(string address)
    {
        var before = MailsTo(address);
        await OkAsync(Browser().PostAsJsonAsync("/api/auth/forgot-password", new { email = address }));
        Assert.Equal(before + 1, MailsTo(address));
        return LinkToken("password_reset", address);
    }

    public Task<string> ResetAsync(string token, string password = GracesPassword) =>
        AnswerAsync(Browser().PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = password }));

    // ── tokens ──────────────────────────────────────────────────────────────────

    public async Task<string> CodeAsync(HttpClient browser, string verifier, string scope = "openid email offline_access")
    {
        var challenge = Url64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authorize = await browser.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}"
            + $"&response_type=code&scope={Uri.EscapeDataString(scope)}&state=s&code_challenge={challenge}&code_challenge_method=S256");
        var location = authorize.Headers.Location?.ToString() ?? "";
        Assert.True(location.Contains("code=", StringComparison.Ordinal), $"authorize -> {(int)authorize.StatusCode} {location}");
        return HttpUtility.ParseQueryString(new Uri(location).Query)["code"]!;
    }

    public Task<HttpResponseMessage> RedeemAsync(string code, string verifier) => TokenAsync(new()
    {
        ["grant_type"] = "authorization_code",
        ["code"] = code,
        ["redirect_uri"] = "https://app.test/callback",
        ["code_verifier"] = verifier,
    });

    public async Task<(string Access, string Refresh)> TokensAsync(HttpClient browser)
    {
        var verifier = Url64(RandomNumberGenerator.GetBytes(32));
        var tokens = await OkAsync(RedeemAsync(await CodeAsync(browser, verifier), verifier));
        return (tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("refresh_token").GetString()!);
    }

    public Task<string> RefreshAsync(string refreshToken) =>
        AnswerAsync(TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken }));

    public Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> form)
    {
        form["client_id"] = AuthagonalTestFactory.TestClientId;
        return Browser().PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    public async Task<int> UserinfoAsync(string accessToken) =>
        (int)(await Bearer(accessToken).GetAsync("/connect/userinfo")).StatusCode;

    // ── company logins ──────────────────────────────────────────────────────────

    /// <param name="kind">"oidc", "saml", or "saml-email" for a provider whose NameID is the person's address.</param>
    public async Task<string> ConnectionAsync(string kind, string? organizationId, params string[] allowedDomains)
    {
        var body = new Dictionary<string, object?>
        {
            ["connectionName"] = "c",
            ["organizationId"] = organizationId,
            ["allowedDomains"] = allowedDomains,
            ["jitProvisioningEnabled"] = true,
        };
        var protocol = kind.Split('-')[0];
        if (protocol == "saml")
        {
            body["entityId"] = SpEntityId;
            body["metadataXml"] = SamlTestHelper.BuildIdpMetadata();
        }
        else
        {
            body["metadataLocation"] = $"{Oidc.Issuer}/.well-known/openid-configuration";
            body["clientId"] = "test-oidc-client";
            body["clientSecret"] = "test-oidc-secret";
            body["redirectUrl"] = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback";
        }

        var made = await OkAsync(Admin.PostAsJsonAsync($"/api/v1/{protocol}/connections", body));
        return made.GetProperty("connectionId").GetString()!;
    }

    /// <summary>
    /// Leaves the domain with no route: a tenant's connection takes the whole domain it lists, and a password or a
    /// passkey there is then sent to the company sign-in.
    /// </summary>
    public Task LeaveThePasswordAsync() => Factory.SsoDomainStore.DeleteAsync("acme.test");

    /// <summary>Signs in at the provider as <paramref name="subject"/> with <paramref name="email"/>; returns where it lands.</summary>
    public async Task<string> FederateAsync(HttpClient browser, string kind, string connectionId, string subject, string email, string returnUrl = "/")
    {
        if (kind == "saml-email")
            subject = email;
        (Oidc.Subject, Oidc.Email) = (subject, email);
        if (kind == "oidc")
        {
            var login = await browser.GetAsync($"/oidc/{connectionId}/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
            var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            Oidc.Nonce = qs["nonce"]!;
            return await LandingAsync(await browser.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}"));
        }

        var start = await browser.GetAsync($"/saml/{connectionId}/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
        var query = HttpUtility.ParseQueryString(new Uri(start.Headers.Location!.ToString()).Query);
        using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        var request = new XmlDocument();
        request.LoadXml(await reader.ReadToEndAsync());
        var response = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs", SpEntityId, subject,
            inResponseTo: request.DocumentElement!.GetAttribute("ID"), email: email);
        return await LandingAsync(await browser.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["SAMLResponse"] = response,
                ["RelayState"] = query["RelayState"] ?? "",
            })));
    }

    private static async Task<string> LandingAsync(HttpResponseMessage response) =>
        response.Headers.Location?.ToString() ?? $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";

    private static string Url64(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
