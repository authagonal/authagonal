using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// A configured domain bound and a token domain bound that share no domain permit no address at all, and
/// a token is not minted with such a pair.
/// </summary>
public sealed class ScimDisjointDomainBoundsTests : IAsyncDisposable
{
    private readonly AuthagonalTestFactory _factory = new()
    {
        Configuration = { ["Scim:Clients:scim-client:AllowedEmailDomains:0"] = "a.example" },
    };

    private async Task<HttpClient> ClientAsync(params string[] tokenDomains)
    {
        await _factory.SeedTestDataAsync();
        var (_, raw) = await _factory.SeedScimClientAsync(allowedEmailDomains: tokenDomains);
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raw);
        return c;
    }

    private static Task<HttpResponseMessage> CreateAsync(HttpClient c, string userName) =>
        c.PostAsJsonAsync("/scim/v2/Users", new
        {
            schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
            userName,
            active = true,
        });

    /// <summary>
    /// A user at the configured domain, created through a sibling token of the same client that carries no
    /// bound of its own, so that the disjoint token has something to rename.
    /// </summary>
    private async Task<string> SeedUserAsync()
    {
        var unbounded = await ClientAsync();
        var created = await CreateAsync(unbounded, "alice@a.example");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Control_OverlappingLists_RefuseOtherDomain()
    {
        var c = await ClientAsync("a.example");
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(c, "ok@a.example")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(c, "ceo@c.example")).StatusCode);
    }

    [Theory]
    [InlineData("ceo@c.example")]
    [InlineData("ceo@a.example")]
    [InlineData("ceo@b.example")]
    public async Task DisjointLists_Create_RefusesEveryDomain(string userName)
    {
        var c = await ClientAsync("b.example");
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(c, userName)).StatusCode);
    }

    [Fact]
    public async Task DisjointLists_PutRename_RefusesUnrelatedDomain()
    {
        var id = await SeedUserAsync();
        var c = await ClientAsync("b.example");
        var put = await c.PutAsJsonAsync($"/scim/v2/Users/{id}", new
        {
            schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
            userName = "ceo@c.example",
            active = true,
        });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    [Fact]
    public async Task DisjointLists_PatchRename_RefusesUnrelatedDomain()
    {
        var id = await SeedUserAsync();
        var c = await ClientAsync("b.example");
        var patch = await c.PatchAsync($"/scim/v2/Users/{id}", JsonContent.Create(new
        {
            schemas = new[] { "urn:ietf:params:scim:PatchOp" },
            Operations = new[] { new { op = "replace", path = "userName", value = "ceo@c.example" } },
        }));
        Assert.Equal(HttpStatusCode.BadRequest, patch.StatusCode);
    }

    private async Task<HttpResponseMessage> MintAsync(params string[] domains)
    {
        await _factory.SeedTestDataAsync();
        var client = _factory.CreateClient();
        var adminToken = await _factory.GetAdminTokenAsync(client);
        await _factory.ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = "scim-client", ClientName = "HR", RequireClientSecret = false,
        });

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/scim/tokens")
        {
            Content = JsonContent.Create(new { clientId = "scim-client", allowedEmailDomains = domains }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Minting_ABoundOutsideTheConfiguredOne_IsRefusedAndSaysWhy()
    {
        var response = await MintAsync("b.example");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(
            "Scim:Clients:scim-client:AllowedEmailDomains",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        Assert.Empty(await _factory.ScimTokenStore.GetByClientAsync("scim-client"));
    }

    [Theory]
    [InlineData("A.Example")]
    [InlineData("b.example", "a.example")]
    public async Task Minting_ABoundThatOverlaps_IsAccepted(params string[] domains)
    {
        Assert.Equal(HttpStatusCode.OK, (await MintAsync(domains)).StatusCode);
    }

    [Fact]
    public async Task Minting_WithNoBound_IsAccepted()
    {
        Assert.Equal(HttpStatusCode.OK, (await MintAsync()).StatusCode);
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
