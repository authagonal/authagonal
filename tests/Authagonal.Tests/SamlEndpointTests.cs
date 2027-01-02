using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

[Collection("Azurite")]
public sealed class SamlEndpointTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private string _connectionId = null!;
    private string _adminToken = null!;

    public SamlEndpointTests(AzuriteFixture azurite)
    {
        // SAML request/replay state is kept in table storage, which the full ACS round trip needs.
        _factory = new AuthagonalTestFactory { AzuriteConnectionString = azurite.ConnectionString };
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);

        // Create SAML connection via admin API
        var response = await _client.SendAsync(AdminRequest(HttpMethod.Post, "/api/v1/saml/connections",
            new
            {
                connectionName = "Test IdP",
                entityId = "https://idp.test",
                metadataLocation = "https://idp.test/metadata",
                allowedDomains = new[] { "example.com" }
            }));
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        _connectionId = json.GetProperty("connectionId").GetString()!;
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private HttpRequestMessage AdminRequest(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>Each anonymous hit on the login route stores a request row, so the route has a budget.</summary>
    [Fact]
    public async Task SamlLogin_PastItsBudget_IsRefused_AndStoresNoMore()
    {
        async Task<string> ConnectionAsync(string name)
        {
            var created = await _client.SendAsync(AdminRequest(HttpMethod.Post, "/api/v1/saml/connections", new
            {
                connectionName = name,
                entityId = $"https://sp.test/{name}",
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                allowedDomains = new[] { $"{name}.test" },
            }));
            created.EnsureSuccessStatusCode();
            return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;
        }

        var limited = await ConnectionAsync("budget");
        var other = await ConnectionAsync("beside");
        var rows = _factory.Services.GetRequiredKeyedService<TableClient>("SamlReplayCache");
        async Task<int> StoredAsync() =>
            await rows.QueryAsync<TableEntity>($"ConnectionId eq '{limited}'").CountAsync();

        // As many as the ACS route takes of one connection from one peer in a minute.
        for (var i = 0; i < 60; i++)
            Assert.Equal(HttpStatusCode.Redirect, (await _client.GetAsync($"/saml/{limited}/login")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await _client.GetAsync($"/saml/{limited}/login")).StatusCode);
        Assert.Equal(60, await StoredAsync());

        Assert.Equal(HttpStatusCode.Redirect, (await _client.GetAsync($"/saml/{other}/login")).StatusCode);
    }

    [Fact]
    public async Task SamlLogin_InvalidConnection_Returns404()
    {
        var response = await _client.GetAsync("/saml/nonexistent/login");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SamlAcs_MissingSamlResponse_Returns400()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>());
        var response = await _client.PostAsync($"/saml/{_connectionId}/acs", form);
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity,
            $"Expected 400 or 422, got {response.StatusCode}");
    }

    [Fact]
    public async Task SamlMetadata_ReturnsValidXml()
    {
        var response = await _client.GetAsync($"/saml/{_connectionId}/metadata");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("EntityDescriptor", content);
        Assert.Contains("AssertionConsumerService", content);
    }

    [Fact]
    public async Task SamlMetadata_InvalidConnection_Returns404()
    {
        var response = await _client.GetAsync("/saml/nonexistent/metadata");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SsoCheck_KnownDomain_ReturnsSsoRequired()
    {
        var response = await _client.GetAsync("/api/auth/sso-check?email=user@example.com");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("ssoRequired").GetBoolean());
    }

    [Fact]
    public async Task SsoCheck_UnknownDomain_ReturnsNotRequired()
    {
        var response = await _client.GetAsync("/api/auth/sso-check?email=user@unknown.com");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json.GetProperty("ssoRequired").GetBoolean());
    }

    [Fact]
    public async Task SamlAcs_InvalidXml_ReturnsError()
    {
        var badResponse = Convert.ToBase64String(Encoding.UTF8.GetBytes("<not-saml>broken</not-saml>"));
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["SAMLResponse"] = badResponse,
        });

        var response = await _client.PostAsync($"/saml/{_connectionId}/acs", form);
        Assert.True((int)response.StatusCode >= 400, $"Expected error, got {response.StatusCode}");
    }

    /// <summary>
    /// A SAML sign-in is not a password sign-in: a user flagged PasswordChangeRequired still gets a session
    /// from it. Only the password sign-in is gated.
    /// </summary>
    [Fact]
    public async Task SamlAcs_FlaggedUser_IsNotGated()
    {
        const string email = "flagged-saml@gate.test";
        var user = await _factory.SeedTestUserAsync(email: email);
        user.PasswordChangeRequired = true;
        await _factory.UserStore.UpdateAsync(user);

        var create = AdminRequest(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = "Gate IdP",
            entityId = "https://sp.test/csrf",
            metadataXml = SamlTestHelper.BuildIdpMetadata(),
            allowedDomains = new[] { "gate.test" },
            jitProvisioningEnabled = true,
        });
        var created = await _client.SendAsync(create);
        Assert.True(created.IsSuccessStatusCode, $"create failed: {created.StatusCode}");
        var connectionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;

        // SP-initiated: the AuthnRequest's id is what the IdP's response answers.
        var login = await _client.GetAsync($"/saml/{connectionId}/login");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        var requestDoc = new XmlDocument();
        requestDoc.LoadXml(reader.ReadToEnd());
        var requestId = requestDoc.DocumentElement!.Attributes["ID"]!.Value;

        var samlResponse = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs",
            "https://sp.test/csrf", email, inResponseTo: requestId, email: email);
        var acs = await _client.PostAsync($"/saml/{connectionId}/acs", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["SAMLResponse"] = samlResponse }));

        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        var location = acs.Headers.Location!.ToString();
        Assert.DoesNotContain("error=", location, StringComparison.Ordinal);
        Assert.DoesNotContain("password_change_required", location, StringComparison.Ordinal);
        Assert.True(acs.Headers.Contains("Set-Cookie"), "the SAML sign-in issues a session");

        var session = await _client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        Assert.Equal(user.Id, (await session.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetString());
        Assert.True((await _factory.UserStore.GetAsync(user.Id))!.PasswordChangeRequired, "federation does not clear it");
    }

    /// <summary>
    /// Provisioning refuses a user the SAML ACS has just created: 400 provisioning_rejected, the user is rolled
    /// back out of every store, and the same sign-in made again (a fresh AuthnRequest and response, since a
    /// response is single-use), once provisioning succeeds, creates the user.
    /// </summary>
    [Fact]
    public async Task SamlAcs_NewUser_ProvisioningFailure_LeavesUserInNoPlace_Answers400_AndRetrySucceeds()
    {
        const string email = "rolled-back-saml@jit.test";
        var created = await _client.SendAsync(AdminRequest(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = "Rollback IdP",
            entityId = "https://sp.test/rollback",
            metadataXml = SamlTestHelper.BuildIdpMetadata(),
            allowedDomains = new[] { "jit.test" },
            jitProvisioningEnabled = true,
        }));
        Assert.True(created.IsSuccessStatusCode, $"create failed: {created.StatusCode}");
        var connectionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;

        async Task<HttpResponseMessage> SignInAsync()
        {
            var login = await _client.GetAsync($"/saml/{connectionId}/login");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var query = System.Web.HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(deflate, Encoding.UTF8);
            var requestDoc = new XmlDocument();
            requestDoc.LoadXml(reader.ReadToEnd());
            var requestId = requestDoc.DocumentElement!.Attributes["ID"]!.Value;

            var samlResponse = SamlTestHelper.BuildSignedResponse(
                $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs",
                "https://sp.test/rollback", email, inResponseTo: requestId, email: email);
            return await _client.PostAsync($"/saml/{connectionId}/acs", new FormUrlEncodedContent(
                new Dictionary<string, string> { ["SAMLResponse"] = samlResponse }));
        }

        _factory.RefuseAfterARecord();

        var refused = await SignInAsync();

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("provisioning_rejected", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        await _factory.AssertUserInNoPlaceAsync(_factory.Provisioning.Provisioned.Single(), email);

        _factory.ProvisionSuccessfully();
        var retry = await SignInAsync();

        Assert.Equal(HttpStatusCode.Redirect, retry.StatusCode);
        Assert.DoesNotContain("error=", retry.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.NotNull(await _factory.UserStore.FindByEmailAsync(email));
    }
}
