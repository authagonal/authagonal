using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// What deleting an organisation does to what SCIM made for it: its groups go with it, and the tokens confined
/// to it are revoked.
/// </summary>
public sealed class OrganizationScimDeletionTests : IAsyncDisposable
{
    private const string Acme = "org_acme";
    private const string Labs = "org_labs";

    private readonly AuthagonalTestFactory _factory = new();
    private readonly MockScimIssuer _issuer = new();
    private FailingGroupStore? _groups;

    public OrganizationScimDeletionTests()
    {
        MockScimIssuer.Configure(_factory, _issuer);
        _factory.AfterAuthagonalCore = services =>
            services.AddSingleton<IScimGroupStore>(_groups = new FailingGroupStore(_factory.ScimGroupStore));
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    // ----- helpers -----

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<HttpClient> AdminAsync()
    {
        await _factory.SeedTestDataAsync();
        return Bearer(await _factory.GetAdminTokenAsync(_factory.CreateClient()));
    }

    private Task SeedOrganizationAsync(string id, string tenantId) => _factory.OrganizationStore.UpsertAsync(new Organization
    {
        Id = id,
        Slug = id.Replace('_', '-'),
        DisplayName = id,
        CreatedAt = DateTimeOffset.UtcNow,
        Scim = new() { ExternalTenants = [new() { Issuer = "entra", TenantId = tenantId }] },
    });

    /// <summary>A token of <paramref name="client"/>, confined to the organisation or only tagging it.</summary>
    private async Task<string> TokenAsync(string client, string organizationId, bool scoped = true) =>
        (await _factory.SeedScimClientAsync(client, organizationId, organizationScoped: scoped)).RawToken;

    private Task SeedGroupAsync(string id, string owner) => _factory.ScimGroupStore.CreateAsync(new ScimGroup
    {
        Id = id,
        DisplayName = id,
        OrganizationId = owner,
        CreatedAt = DateTimeOffset.UtcNow,
    });

    private async Task<bool> ExistsAsync(string groupId) => await _factory.ScimGroupStore.GetAsync(groupId) is not null;

    private async Task<bool> RevokedAsync(string client) =>
        Assert.Single(await _factory.ScimTokenStore.GetByClientAsync(client)).IsRevoked;

    private string?[] RevocationRows() =>
        [.. _factory.AuditLog.EntryRows.Where(e => e.Action == "scim_token.revoked").Select(e => e.OrganizationId)];

    private Task<HttpResponseMessage> ListUsersAsync(string token) => Bearer(token).GetAsync("/scim/v2/Users");

    // ----- tests -----

    [Fact]
    public async Task DeletingAnOrganisation_TakesItsGroupsAndItsOwnTokens_AndNobodyElses()
    {
        var admin = await AdminAsync();
        await SeedOrganizationAsync(Acme, "t1");
        await SeedOrganizationAsync(Labs, "t2");
        var ours = await TokenAsync("directory", Acme);
        var second = await TokenAsync("second-directory", Acme);
        var tagging = await TokenAsync("hr", Acme, scoped: false);
        var theirs = await TokenAsync("labs-directory", Labs);
        var external = _issuer.Token(tenantId: "t1");
        // More than one page of them.
        var owned = Enumerable.Range(0, 205).Select(i => $"crew-{i:000}").ToArray();
        foreach (var id in owned)
            await SeedGroupAsync(id, $"organization:{Acme}");
        await SeedGroupAsync("fleet", $"organization:{Labs}");
        await SeedGroupAsync("legacy", "hr");
        Assert.Equal(HttpStatusCode.OK, (await ListUsersAsync(external)).StatusCode);

        var response = await admin.DeleteAsync($"/api/v1/organizations/{Acme}");

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        foreach (var id in owned)
            Assert.False(await ExistsAsync(id), id);
        Assert.True(await ExistsAsync("fleet"));
        Assert.True(await ExistsAsync("legacy"));
        Assert.True(await RevokedAsync("directory"));
        Assert.True(await RevokedAsync("second-directory"));
        Assert.False(await RevokedAsync("hr"));
        Assert.False(await RevokedAsync("labs-directory"));
        Assert.Equal([Acme, Acme], RevocationRows());
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListUsersAsync(ours)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListUsersAsync(second)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListUsersAsync(external)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListUsersAsync(theirs)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListUsersAsync(tagging)).StatusCode);
    }

    [Fact]
    public async Task ADeletionThatFailedHalfWay_SentAgain_Finishes()
    {
        var admin = await AdminAsync();
        await SeedOrganizationAsync(Acme, "t1");
        await TokenAsync("directory", Acme);
        _factory.OrganizationMembershipStore.With(Acme, "ada", MembershipStatus.Active, "Member");
        await SeedGroupAsync("crew", $"organization:{Acme}");
        await SeedGroupAsync("deck", $"organization:{Acme}");
        _groups!.FailOn = "deck";

        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OrganizationOperations>();
            await Assert.ThrowsAsync<IOException>(() => operations.DeleteAsync(Acme, "admin", CancellationToken.None));
        }

        // The organisation is what a repeated deletion is allowed by, so it is still there.
        Assert.NotNull(await _factory.OrganizationStore.GetAsync(Acme));
        Assert.True(await ExistsAsync("deck"));

        _groups.FailOn = null;
        var response = await admin.DeleteAsync($"/api/v1/organizations/{Acme}");

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Null(await _factory.OrganizationStore.GetAsync(Acme));
        Assert.Empty(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.False(await ExistsAsync("crew"));
        Assert.False(await ExistsAsync("deck"));
        Assert.True(await RevokedAsync("directory"));
        Assert.Equal([Acme], RevocationRows());
    }

    /// <summary>The factory's own group store, which can be made to fail deleting one group.</summary>
    private sealed class FailingGroupStore(IScimGroupStore inner) : IScimGroupStore
    {
        public string? FailOn { get; set; }

        public Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default) => inner.GetAsync(groupId, ct);
        public Task<ScimGroup?> FindByExternalIdAsync(string organizationId, string externalId, CancellationToken ct = default) =>
            inner.FindByExternalIdAsync(organizationId, externalId, ct);
        public Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(string? organizationId, int startIndex, int count, CancellationToken ct = default) =>
            inner.ListAsync(organizationId, startIndex, count, ct);
        public Task<IReadOnlyList<ScimGroup>> GetGroupsByUserIdAsync(string userId, CancellationToken ct = default) =>
            inner.GetGroupsByUserIdAsync(userId, ct);
        public Task CreateAsync(ScimGroup group, CancellationToken ct = default) => inner.CreateAsync(group, ct);
        public Task UpdateAsync(ScimGroup group, CancellationToken ct = default) => inner.UpdateAsync(group, ct);
        public Task DeleteAsync(string groupId, CancellationToken ct = default) =>
            groupId == FailOn ? throw new IOException("the store is down") : inner.DeleteAsync(groupId, ct);
    }
}
