using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Services;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// An organisation's whole path, over HTTP: its role map, its verified domain and its sign-in rule pinned to its
/// Entra tenant; a person its directory provisions over SCIM, with the directory's own token, once the host's app
/// has approved a seat for them; and that person signing in at another host name the server answers to, where
/// the token is that host's and says what they are in the organisation.
/// </summary>
[Collection("Azurite")]
public sealed class OrganizationScimEndToEndTests(AzuriteFixture azurite)
{
    private const string AliasHost = "https://signin.partner.test";
    private const string TenantId = "5b8a2c1e-9d47-4f0a-8c36-2f1e7a90b4d2";
    private const string Domain = "harbour.test";
    private const string Email = "ada@" + Domain;
    private const string DirectoryRole = "Site.Lead";
    private const string OrganizationRole = "warden";
    private const string RedirectUri = "https://app.test/callback";

    [Fact]
    public async Task SomebodyTheirDirectoryProvisions_SignsInAtAnAliasHost_WithTheirOrganisationRole()
    {
        var directory = new MockScimIssuer();
        var signIn = new OidcMockHandler { Email = Email };
        var app = new SeatApp();

        await using var factory = new AuthagonalTestFactory
        {
            AzuriteConnectionString = azurite.ConnectionString,
            // The issuer a request gets then depends on the host it was sent to, as in a deployment.
            UseDefaultTenantContext = true,
            OidcHttpHandler = new IdentityProviders(directory, signIn),
        };
        factory.Configuration["IssuerAliases:0"] = AliasHost;
        factory.Configuration["Scim:ExternalIssuers:0:Name"] = "entra";
        factory.Configuration["Scim:ExternalIssuers:0:MetadataAddress"] = MockScimIssuer.MetadataAddress;
        factory.Configuration["Scim:ExternalIssuers:0:Issuer"] = "https://sts.idp.test/{tenantid}/";
        factory.Configuration["Scim:ExternalIssuers:0:Audiences:0"] = MockScimIssuer.Audience;
        factory.AfterAuthagonalCore = services =>
        {
            // The factory stands in for the orchestrator; this path is about the real one asking an app.
            services.RemoveAll<IProvisioningOrchestrator>();
            services.AddScoped<IProvisioningOrchestrator, TccProvisioningOrchestrator>();
            services.RemoveAll<IProvisioningAppProvider>();
            services.AddSingleton<IProvisioningAppProvider>(app);
            services.AddHttpClient("Provisioning").ConfigurePrimaryHttpMessageHandler(() => app);
        };

        var server = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var relyingParty = (await factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        relyingParty.AllowedScopes = [.. relyingParty.AllowedScopes, "roles"];
        await factory.ClientStore.UpsertAsync(relyingParty);

        var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(server));

        // The organisation, what its directory's roles make of somebody, and the proof that the domain is its own.
        var organization = await Ok(await admin.PostAsJsonAsync("/api/v1/organizations",
            new { slug = "harbour", name = "Harbour Trust" }));
        var organizationId = organization.GetProperty("id").GetString()!;
        var organizationUrl = $"/api/v1/organizations/{organizationId}";

        await Ok(await admin.PutAsJsonAsync($"{organizationUrl}/scim", new
        {
            externalTenants = new[] { new { issuer = "entra", tenantId = TenantId } },
            roleMap = new Dictionary<string, string[]> { [DirectoryRole] = [OrganizationRole] },
        }));

        var claim = await Ok(await admin.PostAsJsonAsync($"{organizationUrl}/domains", new { domain = Domain }));
        factory.TxtResolver.Publish(claim.GetProperty("recordName").GetString()!, claim.GetProperty("recordValue").GetString()!);
        var verified = await Ok(await admin.PostAsync($"{organizationUrl}/domains/{Domain}/verify", null));
        Assert.True(verified.GetProperty("verified").GetBoolean());

        // Its people sign in through its own connection, and only from its own tenant.
        var connection = (await Ok(await admin.PostAsJsonAsync("/api/v1/oidc/connections", new
        {
            connectionName = "Harbour Entra",
            metadataLocation = $"{signIn.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            organizationId,
            allowedDomains = new[] { Domain },
            jitProvisioningEnabled = true,
        }))).GetProperty("connectionId").GetString()!;
        await Ok(await admin.PutAsJsonAsync($"{organizationUrl}/sign-in-rules", new
        {
            methods = new[] { connection },
            tenantPins = new Dictionary<string, string[]> { [connection] = [TenantId] },
        }));

        // The directory provisions her with its Entra tenant's own token. No seat, no member.
        var scim = factory.CreateClient();
        scim.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", directory.Token(tenantId: TenantId));
        var person = new
        {
            schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
            userName = Email,
            externalId = "ada.marsh",
            active = true,
            name = new { givenName = "Ada", familyName = "Marsh" },
            roles = new[] { new { value = DirectoryRole, primary = true } },
        };
        async Task<int> MembersAsync() =>
            (await Ok(await admin.GetAsync($"{organizationUrl}/members"))).GetProperty("items").GetArrayLength();
        app.Members = MembersAsync;

        app.HasSeat = false;
        var refused = await scim.PostAsJsonAsync("/scim/v2/Users", person);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("No seat left", await refused.Content.ReadAsStringAsync());
        Assert.Equal(0, await MembersAsync());

        app.HasSeat = true;
        app.Calls.Clear();
        var userId = (await Ok(await scim.PostAsJsonAsync("/scim/v2/Users", person))).GetProperty("id").GetString()!;
        Assert.Equal(["/try", "/confirm"], app.Calls.Select(c => c.Path));
        Assert.Equal(organizationId, app.Calls[0].Body.GetProperty("organizationId").GetString());
        // The seat was asked for while she was still nobody to the organisation.
        Assert.Equal(0, app.MembersWhenAsked);
        Assert.Equal(1, await MembersAsync());

        // She signs in at the alias host: not as an account of another tenant, then as her own.
        var fromElsewhere = await SignInAsync(factory, signIn, connection, tenantId: "0e4d9a77-1111-4222-8333-944455566677");
        Assert.Equal("sign_in_account_not_managed", Query(fromElsewhere.Callback)["error"]);

        var browser = await SignInAsync(factory, signIn, connection, TenantId);
        Assert.Null(Query(browser.Callback)["error"]);

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var authorize = await browser.Client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&response_type=code&scope={Uri.EscapeDataString("openid profile roles")}&state=s1&code_challenge_method=S256" +
            $"&code_challenge={Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))}&organization=harbour");
        var code = Query(authorize)["code"];
        Assert.NotNull(code);

        var tokens = await Ok(await browser.Client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        })));

        foreach (var name in new[] { "id_token", "access_token" })
        {
            var token = new JsonWebToken(tokens.GetProperty(name).GetString());
            Assert.Equal(AliasHost, token.Issuer);
            Assert.Equal(userId, token.Subject);
            Assert.Equal([OrganizationRole], token.Claims.Where(c => c.Type == "roles").Select(c => c.Value));
            Assert.Equal(organizationId, token.GetClaim("org_id").Value);
        }
    }

    /// <summary>A browser's federated sign-in at the alias host, from an account of <paramref name="tenantId"/>.</summary>
    private static async Task<(HttpClient Client, HttpResponseMessage Callback)> SignInAsync(
        AuthagonalTestFactory factory, OidcMockHandler signIn, string connection, string tenantId)
    {
        var browser = factory.CreateClient(new() { AllowAutoRedirect = false });
        browser.BaseAddress = new Uri(AliasHost);
        var login = await browser.GetAsync($"/oidc/{connection}/login?returnUrl=/");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        signIn.Nonce = Query(login)["nonce"];
        signIn.ExtraIdTokenClaims["tid"] = tenantId;
        var callback = await browser.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(Query(login)["state"]!)}");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        return (browser, callback);
    }

    private static System.Collections.Specialized.NameValueCollection Query(HttpResponseMessage redirect)
    {
        var location = redirect.Headers.Location!.OriginalString;
        var start = location.IndexOf('?');
        return HttpUtility.ParseQueryString(start < 0 ? "" : location[start..]);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri} answered {(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The one outbound client both identity providers are read through, sent on by host.</summary>
    private sealed class IdentityProviders(HttpMessageHandler directory, HttpMessageHandler signIn) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _directory = new(directory);
        private readonly HttpMessageInvoker _signIn = new(signIn);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (request.RequestUri!.Host == new Uri(MockScimIssuer.MetadataAddress).Host ? _directory : _signIn).SendAsync(request, ct);
    }

    /// <summary>The host's app, which approves a try only while it has a seat, and is the only app there is.</summary>
    private sealed class SeatApp : HttpMessageHandler, IProvisioningAppProvider
    {
        public bool HasSeat { get; set; }

        public List<(string Path, JsonElement Body)> Calls { get; } = [];

        public Func<Task<int>>? Members { get; set; }

        public int MembersWhenAsked { get; private set; } = -1;

        public Task<IReadOnlyList<ProvisioningApp>> GetAppsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ProvisioningApp>>([new ProvisioningApp("berths", "https://berths.host.test/hooks", "key-of-the-app")]);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath["/hooks".Length..];
            using var sent = JsonDocument.Parse(request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct));
            Calls.Add((path, sent.RootElement.Clone()));
            if (path != "/try")
                return new HttpResponseMessage(HttpStatusCode.OK);

            MembersWhenAsked = await Members!();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { approved = HasSeat, reason = HasSeat ? null : "No seat left" }),
            };
        }
    }
}
