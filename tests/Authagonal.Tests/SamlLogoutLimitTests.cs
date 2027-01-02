using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>The logout route has a budget per connection and source address, which both bindings share.</summary>
[Collection("Azurite")]
public sealed class SamlLogoutLimitTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory.AzuriteConnectionString = azurite.ConnectionString;
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task TheSixtyFirstLogoutMessageInAMinuteIsRefused()
    {
        var limited = await ConnectionAsync("budget");
        var other = await ConnectionAsync("beside");

        // Sixty messages of both bindings, each read and answered.
        for (var i = 0; i < 30; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(limited)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(limited)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(limited)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(limited)).StatusCode);
        // Refused before the body is read: one that is not a form gets the same answer.
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await _client.PostAsync($"/saml/{limited}/slo", new StringContent("not a form"))).StatusCode);

        // The budget is this connection's, and this route's.
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(other)).StatusCode);
        var acs = await _client.PostAsync($"/saml/{limited}/acs", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["SAMLResponse"] = "AAAA" }));
        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
    }

    private Task<HttpResponseMessage> PostAsync(string connectionId) =>
        _client.PostAsync($"/saml/{connectionId}/slo", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["SAMLRequest"] = "AAAA" }));

    private Task<HttpResponseMessage> GetAsync(string connectionId) =>
        _client.GetAsync($"/saml/{connectionId}/slo?SAMLRequest=AAAA");

    private async Task<string> ConnectionAsync(string name)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/saml/connections")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                connectionName = name,
                entityId = $"https://sp.test/{name}",
                metadataXml = SamlTestHelper.BuildIdpMetadata(sloUrl: "https://idp.test/slo"),
                allowedDomains = Array.Empty<string>(),
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
        var created = await _client.SendAsync(request);
        created.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("connectionId").GetString()!;
    }
}
