using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// D-8's lookup over HTTP: <c>GET /api/auth/sign-in-methods?email=</c> answers <c>{restricted, methods}</c>
/// anonymously, from the address's domain alone, beside <c>/api/auth/sso-check</c> and under its policies,
/// and sees this process's own rule and domain writes at once.
/// </summary>
public sealed class SignInMethodsEndpointTests : IAsyncLifetime
{
    private const string SecretTenant = "secret-tenant-id";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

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

    private Task<HttpResponseMessage> LookupAsync(string? email) =>
        _client.GetAsync(email is null ? "/api/auth/sign-in-methods" : $"/api/auth/sign-in-methods?email={Uri.EscapeDataString(email)}");

    private async Task<JsonElement> LookupJsonAsync(string? email)
    {
        var response = await LookupAsync(email);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return await JsonAsync(response);
    }

    /// <summary>Acme with a verified acme.test, a tenant-level OIDC connection and an organisation-owned SAML one.</summary>
    private async Task<(string OrgId, string Entra, string Okta)> AcmeAsync()
    {
        var orgId = await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/organizations", new { slug = "acme", name = "Acme" }), "id", HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Created,
            (await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = "acme.test", verified = true })).StatusCode);

        var entra = await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = "Acme Entra",
            metadataLocation = "https://idp.test/.well-known/openid-configuration",
            clientId = "client-entra",
            clientSecret = "secret",
            redirectUrl = "https://test.authagonal.local/oidc/callback",
        }), "connectionId", HttpStatusCode.Created);

        var okta = await IdOfAsync(await AdminAsync(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = "Acme Okta",
            entityId = "https://okta.test/saml",
            metadataLocation = "https://okta.test/metadata",
            organizationId = orgId,
        }), "connectionId", HttpStatusCode.Created);

        return (orgId, entra, okta);
    }

    private Task<HttpResponseMessage> PutRuleAsync(string orgId, object rule) =>
        AdminAsync(HttpMethod.Put, $"/api/v1/organizations/{orgId}/sign-in-rules", rule);

    private static List<(string? Id, string? Type, string? Name)> Methods(JsonElement body) =>
        [.. body.GetProperty("methods").EnumerateArray()
            .Select(m => (m.GetProperty("id").GetString(), m.GetProperty("type").GetString(), m.GetProperty("name").GetString()))];

    [Fact]
    public async Task ARestrictedAddress_AnswersItsMethods_ByIdTypeAndName_Anonymously()
    {
        var (orgId, entra, okta) = await AcmeAsync();
        Assert.Equal(HttpStatusCode.OK, (await PutRuleAsync(orgId, new
        {
            methods = new[] { "password", entra, okta, "passkey" },
            tenantPins = new Dictionary<string, string[]> { [entra] = [SecretTenant] },
            hostedDomainPins = new[] { entra },
        })).StatusCode);

        var response = await LookupAsync("person@eng.acme.test");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;

        Assert.True(body.GetProperty("restricted").GetBoolean());
        Assert.Equal(
            [(entra, "oidc", "Acme Entra"), (okta, "saml", "Acme Okta"), ("passkey", "passkey", "Passkey"), ("password", "password", "Email and password")],
            Methods(body));

        // Nothing of the rule beyond the methods: no tenant, no pin, no organisation.
        Assert.DoesNotContain(SecretTenant, raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(orgId, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("pin", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["restricted", "methods"], body.EnumerateObject().Select(p => p.Name));
        Assert.All(body.GetProperty("methods").EnumerateArray(),
            m => Assert.Equal(["id", "type", "name"], m.EnumerateObject().Select(p => p.Name)));
    }

    [Theory]
    [InlineData("p@other.test")]
    [InlineData("not-an-email")]
    [InlineData("@")]
    [InlineData("p@")]
    [InlineData("")]
    [InlineData(null)]
    public async Task AnUnrestrictedMalformedOrMissingAddress_AnswersUnrestricted_WithNoMethods(string? email)
    {
        var (orgId, entra, _) = await AcmeAsync();
        Assert.Equal(HttpStatusCode.OK, (await PutRuleAsync(orgId, new { methods = new[] { entra } })).StatusCode);

        var body = await LookupJsonAsync(email);

        Assert.False(body.GetProperty("restricted").GetBoolean());
        Assert.Equal(JsonValueKind.Array, body.GetProperty("methods").ValueKind);
        Assert.Empty(Methods(body));
    }

    [Fact]
    public async Task WithNoRuleAnywhere_TheAnswerIsUnrestricted()
    {
        await AcmeAsync();
        var response = await LookupAsync("p@acme.test");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"restricted\":false,\"methods\":[]}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnExistingAccount_AndNoAccount_AnswerAlike()
    {
        var (orgId, entra, _) = await AcmeAsync();
        Assert.Equal(HttpStatusCode.OK, (await PutRuleAsync(orgId, new { methods = new[] { entra, "password" } })).StatusCode);
        await _factory.SeedTestUserAsync("someone@acme.test");

        var existing = await (await LookupAsync("someone@acme.test")).Content.ReadAsStringAsync();
        var missing = await (await LookupAsync("nobody@acme.test")).Content.ReadAsStringAsync();

        Assert.Equal(existing, missing);
    }

    [Fact]
    public async Task ThisProcesssRuleAndDomainWrites_AreSeenAtOnce()
    {
        var (orgId, entra, _) = await AcmeAsync();
        Assert.False((await LookupJsonAsync("p@acme.test")).GetProperty("restricted").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, (await PutRuleAsync(orgId, new { methods = new[] { entra } })).StatusCode);
        Assert.Equal([(entra, "oidc", "Acme Entra")], Methods(await LookupJsonAsync("p@acme.test")));

        Assert.Equal(HttpStatusCode.OK, (await PutRuleAsync(orgId, new { methods = new[] { "password" } })).StatusCode);
        Assert.Equal([("password", "password", "Email and password")], Methods(await LookupJsonAsync("p@acme.test")));

        var removed = await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{orgId}/domains/acme.test");
        Assert.True(removed.IsSuccessStatusCode, $"domain delete answered {(int)removed.StatusCode}");
        Assert.False((await LookupJsonAsync("p@acme.test")).GetProperty("restricted").GetBoolean());

        Assert.Equal(HttpStatusCode.Created,
            (await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = "acme.test", verified = true })).StatusCode);
        Assert.True((await LookupJsonAsync("p@acme.test")).GetProperty("restricted").GetBoolean());

        var cleared = await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{orgId}/sign-in-rules");
        Assert.True(cleared.IsSuccessStatusCode, $"rule delete answered {(int)cleared.StatusCode}");
        Assert.False((await LookupJsonAsync("p@acme.test")).GetProperty("restricted").GetBoolean());
    }

    [Fact]
    public void TheRoute_HasSsoChecksPolicies()
    {
        var endpoints = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        RouteEndpoint Get(string pattern) => Assert.Single(endpoints, e =>
            e.RoutePattern.RawText == pattern
            && (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains("GET") ?? false));

        var lookup = Get("/api/auth/sign-in-methods");
        var ssoCheck = Get("/api/auth/sso-check");

        static string[] Policies(RouteEndpoint e) =>
        [
            .. e.Metadata
                .Where(m => m is IAllowAnonymous or IAuthorizeData or IEnableCorsAttribute or IDisableCorsAttribute
                    || m.GetType().Namespace?.StartsWith("Microsoft.AspNetCore.RateLimiting", StringComparison.Ordinal) == true
                    || m.GetType().Namespace?.StartsWith("Microsoft.AspNetCore.Antiforgery", StringComparison.Ordinal) == true)
                .Select(m => m.GetType().FullName!)
                .Order(StringComparer.Ordinal),
        ];

        Assert.Contains(lookup.Metadata, m => m is IAllowAnonymous);
        Assert.Equal(Policies(ssoCheck), Policies(lookup));
    }
}
