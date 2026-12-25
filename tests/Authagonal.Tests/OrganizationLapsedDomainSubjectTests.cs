using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A member of two organisations whose identifier at the provider changes: the organisation's own connection takes
/// the new one over to their account while it has its domain, and refuses it while the domain is lapsed. OIDC's
/// subject and SAML's NameID alike.
/// </summary>
public sealed class OrganizationLapsedDomainSubjectTests : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Beta = "org-beta";
    private const string Person = "person@acme.test";
    private const string EntityId = "https://sp.test/lapsed";

    private readonly OidcMockHandler _upstream = new() { Email = Person };
    private readonly List<IAsyncDisposable> _owned = [];
    private AuthagonalTestFactory _factory = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        var state = SqlTestSource.Sqlite();
        _owned.Add(state);
        var tables = await state.EnsureTablesAsync(["OidcState", "SamlReplay"]);
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _upstream,
            ConfigureServices = services =>
            {
                services.AddSingleton<IOidcStateStore>(new SqlOidcStateStore(tables["OidcState"], TimeSpan.FromMinutes(10)));
                services.AddSingleton<ISamlReplayCache>(new SqlSamlReplayCache(tables["SamlReplay"], TimeSpan.FromMinutes(10)));
            },
        };
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(client));
        foreach (var (id, domain) in new[] { (Acme, "acme.test"), (Beta, "beta.test") })
        {
            await _factory.OrganizationStore.UpsertAsync(new Organization
            {
                Id = id, Slug = id, DisplayName = id, CreatedAt = DateTimeOffset.UtcNow,
                Domains = [new OrganizationDomain { Domain = domain, VerifiedAt = DateTimeOffset.UtcNow }],
            });
        }
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        foreach (var owned in _owned)
            await owned.DisposeAsync();
    }

    [Theory]
    [InlineData("oidc", false)]
    [InlineData("oidc", true)]
    [InlineData("saml", false)]
    [InlineData("saml", true)]
    public async Task AChangedIdentifier_IsTakenOverOnlyWhileTheDomainHolds(string kind, bool lapsed)
    {
        var connectionId = await ConnectionAsync(kind);
        _upstream.Subject = "first";
        var first = await FederatedSignIn.RunAsync(_factory, _upstream, kind, connectionId, EntityId, "first");
        Assert.False(first.Contains("error=", StringComparison.Ordinal), Uri.UnescapeDataString(first));
        var users = _factory.Services.GetRequiredService<IUserStore>();
        var userId = (await users.FindByEmailAsync(Person))!.Id;
        var added = await _admin.PostAsJsonAsync($"/api/v1/organizations/{Beta}/members", new { email = Person });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);

        if (lapsed)
        {
            var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
            organization.Domains[0].LapsedAt = DateTimeOffset.UtcNow;
            await _factory.OrganizationStore.UpsertAsync(organization);
        }

        _upstream.Subject = "second";
        var second = await FederatedSignIn.RunAsync(_factory, _upstream, kind, connectionId, EntityId, "second");

        Assert.Equal(lapsed, second.Contains("error=", StringComparison.Ordinal));
    }

    private async Task<string> ConnectionAsync(string kind)
    {
        object body = kind == "saml"
            ? new
            {
                connectionName = "lapsed",
                entityId = EntityId,
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                organizationId = Acme,
                allowedDomains = new[] { "acme.test" },
                jitProvisioningEnabled = true,
            }
            : new
            {
                connectionName = "lapsed",
                metadataLocation = $"{_upstream.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                organizationId = Acme,
                allowedDomains = new[] { "acme.test" },
                jitProvisioningEnabled = true,
            };
        var response = await _admin.PostAsJsonAsync($"/api/v1/{kind}/connections", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"create connection -> {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }
}
