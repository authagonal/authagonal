using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>The admin API over the real Azure organisation store, given more than a table row holds.</summary>
[Collection("Azurite")]
public sealed class OrganizationSizeAdminEndpointTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task An_oversized_organization_is_a_400_and_the_slug_stays_usable()
    {
        var prefix = $"size{Guid.NewGuid():N}"[..20];
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton<IOrganizationStore>(new TableOrganizationStore(
                AzureStores.Table(azurite.ConnectionString, prefix + "Organizations"),
                AzureStores.Table(azurite.ConnectionString, prefix + "OrganizationSlugs"),
                EnvPartitioner.Live)),
        };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));
        var oversized = "{\"x\":\"" + new string('y', 70_000) + "\"}";
        Task<HttpResponseMessage> Create(string branding) => client.PostAsJsonAsync(
            "/api/v1/organizations", new { slug = "acme", name = "Acme", brandingJson = branding });

        var refused = await Create(oversized);
        await AssertTooLargeAsync(refused);

        var created = await Create("{\"x\":\"y\"}");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        await AssertTooLargeAsync(await client.PutAsJsonAsync($"/api/v1/organizations/{id}", new { brandingJson = oversized }));

        var read = await client.GetFromJsonAsync<JsonElement>("/api/v1/organizations/acme");
        Assert.Equal(id, read.GetProperty("id").GetString());
        Assert.Equal("{\"x\":\"y\"}", read.GetProperty("brandingJson").GetString());
    }

    [Fact]
    public async Task Every_route_that_writes_the_organization_answers_400()
    {
        var store = new RefusingStore();
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton<IOrganizationStore>(store),
        };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));

        var created = await client.PostAsJsonAsync("/api/v1/organizations", new { slug = "acme", name = "Acme" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var domains = $"/api/v1/organizations/{id}/domains";
        var added = await client.PostAsJsonAsync(domains, new { domain = "acme.example" });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var claim = await added.Content.ReadFromJsonAsync<JsonElement>();
        factory.TxtResolver.Publish(
            claim.GetProperty("recordName").GetString()!, claim.GetProperty("recordValue").GetString()!);

        store.Refuse = true;

        await AssertTooLargeAsync(await client.PostAsJsonAsync("/api/v1/organizations", new { slug = "other", name = "Other" }));
        await AssertTooLargeAsync(await client.PutAsJsonAsync($"/api/v1/organizations/{id}", new { name = "Changed" }));
        await AssertTooLargeAsync(await client.PostAsJsonAsync(domains, new { domain = "other.example" }));
        await AssertTooLargeAsync(await client.PostAsync($"{domains}/acme.example/verify", null));
        await AssertTooLargeAsync(await client.DeleteAsync($"{domains}/acme.example"));
    }

    [Fact]
    public async Task A_token_that_no_longer_fits_when_verify_adds_it_is_a_400()
    {
        var store = new RefusingStore();
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton<IOrganizationStore>(store),
        };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));
        await store.UpsertAsync(new Organization
        {
            Id = "o-acme",
            Slug = "acme",
            DisplayName = "Acme",
            Domains = [new OrganizationDomain { Domain = "acme.example", VerificationToken = "" }],
        });

        store.Refuse = true;

        await AssertTooLargeAsync(await client.PostAsync("/api/v1/organizations/o-acme/domains/acme.example/verify", null));
    }

    /// <summary>Refuses writes for size once told to. Reads hand out copies, as a durable store does, so a
    /// refused write leaves nothing behind.</summary>
    private sealed class RefusingStore : IOrganizationStore
    {
        private readonly WritableOrganizationStore _inner = new();

        public bool Refuse { get; set; }

        private static Organization? Copy(Organization? organization)
            => organization is null ? null : JsonSerializer.Deserialize<Organization>(JsonSerializer.Serialize(organization));

        public async Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default)
            => Copy(await _inner.GetAsync(organizationId, ct));

        public async Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default)
            => Copy(await _inner.GetBySlugAsync(slug, ct));

        public async Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default)
            => [.. (await _inner.ListAsync(ct)).Select(o => Copy(o)!)];

        public Task UpsertAsync(Organization organization, CancellationToken ct = default)
            => Refuse
                ? throw new StoreItemTooLargeException("refused for its size")
                : _inner.UpsertAsync(Copy(organization)!, ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default)
            => _inner.DeleteAsync(organizationId, ct);
    }

    private static async Task AssertTooLargeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("organization_too_large", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain("yyyy", body);
    }
}
