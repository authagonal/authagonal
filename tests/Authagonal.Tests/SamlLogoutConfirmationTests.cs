using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.Server.Services.Saml;
using Authagonal.Server.Sessions;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A SAML logout ends a session only on proof: the user's confirmation for one the browser starts, a match by
/// connection and NameID for one the identity provider starts.
/// </summary>
[Collection("Azurite")]
public sealed class SamlLogoutConfirmationTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private TableClient _sessions = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        _sessions = service.GetTableClient($"sess{Guid.NewGuid():N}");
        var byUser = service.GetTableClient($"sessu{Guid.NewGuid():N}");
        await _sessions.CreateIfNotExistsAsync();
        await byUser.CreateIfNotExistsAsync();

        _factory.AzuriteConnectionString = azurite.ConnectionString;
        _factory.ConfigureServicesBeforeCore = services =>
        {
            services.AddHttpContextAccessor();
            services.AddSingleton(sp => new TableTicketStore(_sessions, byUser, EnvPartitioner.Live,
                sp.GetRequiredService<IHttpContextAccessor>(), sp));
            services.AddSingleton<ITicketStore>(sp => sp.GetRequiredService<TableTicketStore>());
        };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<string> CreateConnectionAsync(string slug)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/saml/connections")
        {
            Content = JsonContent.Create(new
            {
                connectionName = slug,
                entityId = $"https://sp.test/{slug}",
                metadataXml = SamlTestHelper.BuildIdpMetadata(sloUrl: "https://idp.test/slo"),
                allowedDomains = new[] { "example.com" },
                jitProvisioningEnabled = true,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;
    }

    private async Task<string> SamlSessionAsync(string slug)
    {
        var connectionId = await CreateConnectionAsync(slug);
        var login = await _client.GetAsync($"/saml/{connectionId}/login");
        var query = System.Web.HttpUtility.ParseQueryString(login.Headers.Location!.Query);
        var requested = new XmlDocument();
        requested.LoadXml(SamlRedirectBinding.Inflate(query["SAMLRequest"]!));
        var saml = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs", $"https://sp.test/{slug}", "who@example.com",
            inResponseTo: requested.DocumentElement!.GetAttribute("ID"), email: "who@example.com");
        var acs = await _client.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = saml }));
        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        return connectionId;
    }

    private async Task<bool> SignedInAsync() =>
        (await _client.GetAsync("/api/auth/session")).StatusCode == HttpStatusCode.OK;

    private static Dictionary<string, string> HiddenFields(string html) =>
        Regex.Matches(html, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">")
            .ToDictionary(m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value));

    /// <summary>A browser-started logout the user confirms: the page, then its post.</summary>
    internal static async Task<HttpResponseMessage> ConfirmedLogoutAsync(
        HttpClient client, string connectionId, string query = "")
    {
        var page = await client.GetAsync($"/saml/{connectionId}/logout{query}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var fields = HiddenFields(await page.Content.ReadAsStringAsync());
        Assert.Contains("logout_confirm", fields.Keys);
        return await client.PostAsync($"/saml/{connectionId}/logout", new FormUrlEncodedContent(fields));
    }

    /// <summary>Where the page after a confirmation post moves the browser on to.</summary>
    internal static async Task<string> MovesOnToAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var refresh = Regex.Match(await response.Content.ReadAsStringAsync(), "content=\"0;url=([^\"]+)\"");
        Assert.True(refresh.Success, "the page does not move on");
        return WebUtility.HtmlDecode(refresh.Groups[1].Value);
    }

    [Fact]
    public async Task ABrowserStartedLogout_WithNoProof_AsksBeforeEndingTheSession()
    {
        var connectionId = await SamlSessionAsync("confirm");

        var page = await _client.GetAsync($"/saml/{connectionId}/logout?returnUrl=/goodbye");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains($"action=\"/saml/{connectionId}/logout\"", html);
        Assert.True(await SignedInAsync());

        var confirmed = await _client.PostAsync($"/saml/{connectionId}/logout", new FormUrlEncodedContent(HiddenFields(html)));

        // A page that moves the browser on: the page policy's form-action does not allow a redirect to the IdP.
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Contains("url=https://idp.test/slo?SAMLRequest=", await confirmed.Content.ReadAsStringAsync());
        Assert.False(await SignedInAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("logout_confirm=made-up")]
    public async Task APostWithoutThisPagesToken_DoesNotEndTheSession(string body)
    {
        var connectionId = await SamlSessionAsync("forged" + body.Length);

        var response = await _client.PostAsync($"/saml/{connectionId}/logout",
            new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await SignedInAsync());
    }

    [Fact]
    public async Task ABrowserStartedLogout_WithNoSession_ReturnsAsBefore()
    {
        var connectionId = await CreateConnectionAsync("nobody");

        var response = await _client.GetAsync($"/saml/{connectionId}/logout?returnUrl=/goodbye");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/goodbye", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task APostThatCarriesNoSessionCookie_DoesNotExpireIt()
    {
        var connectionId = await CreateConnectionAsync("cookieless");
        var elsewhere = _factory.CreateClient(new() { AllowAutoRedirect = false });

        var response = await elsewhere.PostAsync($"/saml/{connectionId}/logout", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["returnUrl"] = "/goodbye" }));

        Assert.Equal("/goodbye", await MovesOnToAsync(response));
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    private async Task CorruptSessionAsync()
    {
        await _factory.SeedTestUserAsync();
        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        await foreach (var row in _sessions.QueryAsync<SessionEntity>())
        {
            row.Data = "AQIDBAU=";
            await _sessions.UpdateEntityAsync(row, ETag.All, TableUpdateMode.Replace);
        }
    }

    [Fact]
    public async Task ABrowserStartedLogout_OfASessionThatCannotBeDecoded_AsksFirst()
    {
        var connectionId = await CreateConnectionAsync("undecodable-sp");
        await CorruptSessionAsync();

        var page = await _client.GetAsync($"/saml/{connectionId}/logout");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(1, await _sessions.QueryAsync<SessionEntity>().CountAsync());

        var done = await ConfirmedLogoutAsync(_client, connectionId);

        Assert.Equal("/", await MovesOnToAsync(done));
        Assert.Contains(done.Headers.GetValues("Set-Cookie"),
            v => v.StartsWith(".AspNetCore.Cookies=;", StringComparison.Ordinal));
        Assert.Empty(await _sessions.QueryAsync<SessionEntity>().ToListAsync());
    }

    [Fact]
    public async Task AnIdpStartedLogout_DoesNotEndASessionThatCannotBeDecoded()
    {
        var connectionId = await CreateConnectionAsync("undecodable");
        await CorruptSessionAsync();

        var response = await _client.GetAsync(SamlSpKeySloEndpointTests.SignedSloPath(
            connectionId, SamlSpKeySloEndpointTests.LogoutRequestXml(connectionId, "who@example.com")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1, await _sessions.QueryAsync<SessionEntity>().CountAsync());
    }
}
