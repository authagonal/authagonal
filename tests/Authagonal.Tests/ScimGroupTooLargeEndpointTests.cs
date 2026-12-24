using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>The SCIM Groups endpoints over the real Azure store: large groups, and groups it cannot hold.</summary>
[Collection("Azurite")]
public sealed class ScimGroupTooLargeEndpointTests(AzuriteFixture azurite)
{
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";
    private const string PatchSchema = "urn:ietf:params:scim:api:messages:2.0:PatchOp";

    private AuthagonalTestFactory Factory()
    {
        var prefix = $"sge{Guid.NewGuid():N}"[..20];
        return new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton<IScimGroupStore>(new TableScimGroupStore(
                AzureStores.Table(azurite.ConnectionString, prefix + "Groups"),
                AzureStores.Table(azurite.ConnectionString, prefix + "ExternalIds"),
                EnvPartitioner.Live)),
        };
    }

    private static async Task<HttpClient> ScimClientAsync(AuthagonalTestFactory factory)
    {
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var (_, token) = await factory.SeedScimClientAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(
        HttpClient client, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/scim+json");
        using var response = await client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }

    [Fact]
    public async Task A_group_of_over_a_thousand_members_is_created_replaced_patched_and_read()
    {
        await using var factory = Factory();
        var client = await ScimClientAsync(factory);
        var ids = new List<string>();
        for (var i = 0; i < 1_101; i++)
        {
            var id = Guid.NewGuid().ToString("N");
            await factory.UserStore.CreateAsync(new AuthUser
            {
                Id = id,
                Email = $"{id}@example.com",
                NormalizedEmail = $"{id}@EXAMPLE.COM".ToUpperInvariant(),
                ScimProvisionedByClientId = "scim-client",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            ids.Add(id);
        }
        object Group(int count) => new
        {
            schemas = new[] { GroupSchema },
            displayName = "All staff",
            members = ids.Take(count).Select(id => new { value = id }).ToArray(),
        };

        var (createStatus, created) = await SendAsync(client, HttpMethod.Post, "/scim/v2/Groups", Group(1_000));
        Assert.Equal(HttpStatusCode.Created, createStatus);
        var url = $"/scim/v2/Groups/{created.GetProperty("id").GetString()}";

        var (replaceStatus, _) = await SendAsync(client, HttpMethod.Put, url, Group(1_100));
        Assert.Equal(HttpStatusCode.OK, replaceStatus);

        var (patchStatus, _) = await SendAsync(client, HttpMethod.Patch, url, new
        {
            schemas = new[] { PatchSchema },
            Operations = new[] { new { op = "add", path = "members", value = new[] { new { value = ids[^1] } } } },
        });
        Assert.Equal(HttpStatusCode.OK, patchStatus);

        var (readStatus, read) = await SendAsync(client, HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, readStatus);
        Assert.Equal(ids, read.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("value").GetString()!));
    }

    [Fact]
    public async Task A_group_the_store_cannot_hold_is_a_scim_error_on_post_put_and_patch()
    {
        await using var factory = Factory();
        var client = await ScimClientAsync(factory);
        // The display name is the one value that overruns a property without ten thousand seeded users.
        var tooLong = new string('d', 40_000);
        object Group(string displayName) => new { schemas = new[] { GroupSchema }, displayName };

        var (createStatus, create) = await SendAsync(client, HttpMethod.Post, "/scim/v2/Groups", Group(tooLong));
        AssertTooLarge(createStatus, create);

        var (createdStatus, created) = await SendAsync(client, HttpMethod.Post, "/scim/v2/Groups", Group("staff"));
        Assert.Equal(HttpStatusCode.Created, createdStatus);
        var url = $"/scim/v2/Groups/{created.GetProperty("id").GetString()}";

        var (replaceStatus, replace) = await SendAsync(client, HttpMethod.Put, url, Group(tooLong));
        AssertTooLarge(replaceStatus, replace);

        var (patchStatus, patch) = await SendAsync(client, HttpMethod.Patch, url, new
        {
            schemas = new[] { PatchSchema },
            Operations = new[] { new { op = "replace", path = "displayName", value = tooLong } },
        });
        AssertTooLarge(patchStatus, patch);

        var (_, read) = await SendAsync(client, HttpMethod.Get, url);
        Assert.Equal("staff", read.GetProperty("displayName").GetString());
    }

    private static void AssertTooLarge(HttpStatusCode status, JsonElement body)
    {
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalidValue", body.GetProperty("scimType").GetString());
        var detail = body.GetProperty("detail").GetString()!;
        Assert.Contains("too large to store", detail);
        Assert.Contains("64 KiB", detail);
        Assert.DoesNotContain("dddd", detail);
    }
}
