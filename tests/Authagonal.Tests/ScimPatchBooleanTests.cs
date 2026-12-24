using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// The boolean attributes a SCIM PATCH reads, <c>active</c> and <c>emails.primary</c>, are given as a JSON
/// boolean or as the string form some provisioning clients send.
/// </summary>
public sealed class ScimPatchBooleanTests : IAsyncDisposable
{
    private readonly AuthagonalTestFactory _factory = new();

    [Theory]
    [InlineData("""{"op":"replace","path":"active","value":0}""")]
    [InlineData("""{"op":"replace","path":"active","value":{"value":false}}""")]
    [InlineData("""{"op":"replace","path":"active","value":[false]}""")]
    [InlineData("""{"op":"replace","path":"active","value":"no"}""")]
    [InlineData("""{"op":"replace","value":{"active":0}}""")]
    [InlineData("""{"op":"replace","value":{"active":null}}""")]
    [InlineData("""{"op":"replace","value":{"active":{"value":false}}}""")]
    [InlineData("""{"op":"add","value":{"active":[false]}}""")]
    [InlineData("""{"op":"replace","value":{"active":"no"}}""")]
    public async Task Patch_ActiveGivenAsSomethingElse_IsRefused(string operation)
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);

        var response = await PatchAsync(client, id, operation);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} {body}");
        Assert.Equal("invalidValue", JsonDocument.Parse(body).RootElement.GetProperty("scimType").GetString());
        Assert.True((await GetUserAsync(client, id)).GetProperty("active").GetBoolean());
    }

    [Theory]
    [InlineData("true")]
    [InlineData("\"True\"")]
    [InlineData("\"true\"")]
    public async Task Patch_PrimaryEmail_BecomesTheUserName(string primary)
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);

        var response = await PatchAsync(client, id, $$"""
            {"op":"replace","path":"emails","value":[
              {"value":"alias@acme.example","primary":"False"},
              {"value":"real@acme.example","primary":{{primary}}}]}
            """);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("real@acme.example", (await GetUserAsync(client, id)).GetProperty("userName").GetString());
    }

    private async Task<HttpClient> ClientAsync()
    {
        await _factory.SeedTestDataAsync();
        var (_, raw) = await _factory.SeedScimClientAsync();
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raw);
        return client;
    }

    private static StringContent Scim(string json) => new(json, Encoding.UTF8, "application/scim+json");

    private static async Task<string> CreateUserAsync(HttpClient client)
    {
        var response = await client.PostAsync("/scim/v2/Users", Scim("""
            {"schemas":["urn:ietf:params:scim:schemas:core:2.0:User"],"userName":"alice@acme.example","active":true}
            """));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, string id, string operation) =>
        client.PatchAsync($"/scim/v2/Users/{id}", Scim($$"""
            {"schemas":["urn:ietf:params:scim:api:messages:2.0:PatchOp"],"Operations":[{{operation}}]}
            """));

    private static Task<JsonElement> GetUserAsync(HttpClient client, string id) =>
        client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
