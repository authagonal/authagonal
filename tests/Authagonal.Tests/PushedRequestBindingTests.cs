using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Services;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>Where a pushed request may be resumed, and what a pinned host holds it to.</summary>
public sealed class PushedRequestBindingTests : IAsyncDisposable
{
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";
    private const string PinnedHost = "eu.acme.com";
    private const string UnpinnedHost = "auth.acme.com";

    private readonly AuthagonalTestFactory _factory = new() { UseDefaultTenantContext = true };

    private static string Challenge => Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private HttpClient ClientFor(string host)
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        client.BaseAddress = new Uri($"https://{host}/");
        return client;
    }

    private static Dictionary<string, string> Fields(string? organization)
    {
        var fields = new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri,
            ["scope"] = "openid profile",
            ["state"] = "xyz",
            ["code_challenge"] = Challenge,
            ["code_challenge_method"] = "S256",
        };
        if (organization is not null) fields["organization"] = organization;
        return fields;
    }

    private static Task<string> PushAsync(HttpClient client, string? organization) => PushAsync(client, Fields(organization));

    private static async Task<string> PushAsync(HttpClient client, Dictionary<string, string> fields)
    {
        var pushed = await client.PostAsync("/connect/par", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Created, pushed.StatusCode);
        return (await pushed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("request_uri").GetString()!;
    }

    private static string Resume(string requestUri) =>
        $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&request_uri={Uri.EscapeDataString(requestUri)}";

    private async Task<HttpClient> SignedInOnPinnedHostAsync()
    {
        _factory.Configuration[$"{DefaultTenantContext.PinnedHostsSection}:{PinnedHost}"] = "org-a";
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        _factory.OrganizationStore.With("org-a", "acme", "Acme");
        _factory.OrganizationStore.With("org-b", "beta", "Beta");
        _factory.OrganizationMembershipStore.With("org-a", user.Id);
        _factory.OrganizationMembershipStore.With("org-b", user.Id);

        var browser = ClientFor(PinnedHost);
        var login = await browser.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return browser;
    }

    private static async Task<string> OrganizationOfAsync(HttpClient browser, HttpResponseMessage authorize)
    {
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"];
        Assert.False(string.IsNullOrEmpty(code), authorize.Headers.Location!.ToString());
        var token = await browser.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code!,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["code_verifier"] = Verifier,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var idToken = (await token.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id_token").GetString()!;
        return new JsonWebToken(idToken).Claims.FirstOrDefault(c => c.Type == "org_id")?.Value ?? "(none)";
    }

    [Fact]
    public async Task Control_DirectRequestForAnotherOrganizationOnAPinnedHost_IsRefused()
    {
        var browser = await SignedInOnPinnedHostAsync();

        var response = await browser.GetAsync(
            "/connect/authorize?" + await new FormUrlEncodedContent(Fields("beta")).ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ResumedRequestForAnotherOrganizationOnAPinnedHost_IsRefused()
    {
        var browser = await SignedInOnPinnedHostAsync();
        var requestUri = await PushAsync(ClientFor(UnpinnedHost), "beta");

        var response = await browser.GetAsync(Resume(requestUri));

        var organization = response.StatusCode == HttpStatusCode.Redirect
            ? await OrganizationOfAsync(browser, response)
            : null;
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
            $"status {(int)response.StatusCode}; token issued through {PinnedHost} (pinned org-a) carries org_id={organization}");
    }

    [Fact]
    public async Task ResumedRequestNamingNoOrganizationOnAPinnedHost_GetsThePinnedOne()
    {
        var browser = await SignedInOnPinnedHostAsync();
        var requestUri = await PushAsync(ClientFor(UnpinnedHost), organization: null);

        var response = await browser.GetAsync(Resume(requestUri));

        Assert.Equal("org-a", await OrganizationOfAsync(browser, response));
    }

    [Theory]
    [InlineData("organization")]
    [InlineData("Organization")]
    public async Task ARequestPushedOnAPinnedHost_CarriesThePinHoweverTheFieldNameIsCased(string field)
    {
        var browser = await SignedInOnPinnedHostAsync();
        var fields = Fields(null);
        fields[field] = "acme";

        var requestUri = await PushAsync(ClientFor(PinnedHost), fields);

        // Read back where there is no pin, so what is seen is what the push stored.
        var unpinned = ClientFor(UnpinnedHost);
        var login = await unpinned.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal("org-a", await OrganizationOfAsync(unpinned, await unpinned.GetAsync(Resume(requestUri))));
    }

    [Theory]
    [InlineData("Organization", "beta")]
    [InlineData("ORG_ID", "org-b")]
    [InlineData("org_slug", "beta")]
    public async Task AResumedRequestNamingAnotherOrganizationUnderAnyName_IsRefusedOnAPinnedHost(string field, string value)
    {
        var browser = await SignedInOnPinnedHostAsync();
        var fields = Fields(null);
        fields[field] = value;
        var requestUri = await PushAsync(ClientFor(UnpinnedHost), fields);

        var response = await browser.GetAsync(Resume(requestUri));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("access_denied", error.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("organization", "acme")]
    [InlineData("org_id", "org-a")]
    [InlineData("Organization", "acme")]
    public async Task AResumedRequestNamingThePinnedOrganization_IsServedForIt(string field, string value)
    {
        var browser = await SignedInOnPinnedHostAsync();
        var fields = Fields(null);
        fields[field] = value;
        var requestUri = await PushAsync(ClientFor(UnpinnedHost), fields);

        var response = await browser.GetAsync(Resume(requestUri));

        Assert.Equal("org-a", await OrganizationOfAsync(browser, response));
    }

    [Fact]
    public async Task ARequestStoredWithoutAnIssuer_IsStillResumed()
    {
        await _factory.SeedTestDataAsync();
        using var scope = _factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<ProtocolPushedAuthorizationService>().StoreAsync(
            AuthagonalTestFactory.TestClientId,
            Fields(null).ToDictionary(f => f.Key, f => new[] { f.Value }, StringComparer.Ordinal));

        var response = await ClientFor(UnpinnedHost).GetAsync(Resume(stored.RequestUri));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/login", response.Headers.Location!.OriginalString);
    }

    private sealed class IssuerPerHost(IHttpContextAccessor accessor) : ITenantContext
    {
        public string TenantId => "test";
        public string Issuer => "https://" + accessor.HttpContext!.Request.Host.Host;
    }

    [Theory]
    [InlineData("one.example", "one.example", true)]
    [InlineData("one.example", "two.example", false)]
    public async Task ARequestIsResumedOnlyUnderTheIssuerItWasPushedTo(string pushHost, string resumeHost, bool accepted)
    {
        _factory.ConfigureServices = services => services.AddSingleton<ITenantContext>(
            sp => new IssuerPerHost(sp.GetRequiredService<IHttpContextAccessor>()));
        await _factory.SeedTestDataAsync();
        var requestUri = await PushAsync(ClientFor(pushHost), organization: null);

        var response = await ClientFor(resumeHost).GetAsync(Resume(requestUri));

        Assert.Equal(accepted ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest, response.StatusCode);
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
