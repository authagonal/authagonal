using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Every audit row about one organisation reaches <see cref="IAuditLogger"/> as an <see cref="AuditEntry"/> carrying
/// the organisation's id; a logger that implements only the six-parameter method still gets each row as before.
/// </summary>
public sealed class AuditEntryOrganizationTests
{
    private const string Actor = "admin@example.test";
    private static CancellationToken Ct => CancellationToken.None;

    private sealed class EntryLogger : IAuditLogger
    {
        public List<AuditEntry> Entries { get; } = [];
        public int SixParameterCalls { get; private set; }

        public Task LogAsync(string actor, string action, string entityType, string? entityId = null, string? detail = null, CancellationToken ct = default)
        {
            SixParameterCalls++;
            return Task.CompletedTask;
        }

        public Task LogAsync(AuditEntry entry, CancellationToken ct = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class SixParameterLogger : IAuditLogger
    {
        public List<(string Actor, string Action, string EntityType, string? EntityId, string? Detail)> Rows { get; } = [];

        public Task LogAsync(string actor, string action, string entityType, string? entityId = null, string? detail = null, CancellationToken ct = default)
        {
            Rows.Add((actor, action, entityType, entityId, detail));
            return Task.CompletedTask;
        }
    }

    private static async Task RunScenarioAsync(IAuditLogger audit)
    {
        var orgs = new WritableOrganizationStore();
        var members = new WritableOrganizationMembershipStore();
        var users = new InMemoryUserStore();
        var ops = new OrganizationOperations(orgs, members, users, audit, new FakeTxtResolver(), NullLogger<OrganizationOperations>.Instance);
        var user = new AuthUser
        {
            Id = "user-1",
            Email = "m@example.test",
            NormalizedEmail = "M@EXAMPLE.TEST",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await users.CreateAsync(user);

        var org = (await ops.CreateAsync("acme", "Acme", null, null, null, null, null, Actor, Ct)).Value!;
        await ops.UpdateAsync(org.Id, "Acme 2", null, null, null, null, null, null, Actor, Ct);
        await ops.AddMemberAsync(org.Id, user.Id, null, null, ["billing"], Actor, Ct);
        await ops.UpdateMemberAsync(org.Id, user.Id, null, ["admin"], Actor, Ct);
        await ops.RemoveMemberAsync(org.Id, user.Id, Actor, Ct);
        await ops.DeleteAsync(org.Id, Actor, Ct);
    }

    [Fact]
    public async Task ALoggerOverridingTheEntryMember_GetsTheOrganisationIdOnEveryOrganisationRow()
    {
        var audit = new EntryLogger();
        await RunScenarioAsync(audit);

        Assert.Equal(
            ["organization.created", "organization.updated", "organization.member.added",
             "organization.member.updated", "organization.member.removed", "organization.deleted"],
            audit.Entries.Select(e => e.Action));
        Assert.All(audit.Entries, e =>
        {
            Assert.Equal("organization", e.EntityType);
            Assert.False(string.IsNullOrEmpty(e.OrganizationId));
            Assert.Equal(e.EntityId, e.OrganizationId);
        });
        Assert.Single(audit.Entries.Select(e => e.OrganizationId).Distinct());
        Assert.Equal(0, audit.SixParameterCalls);
    }

    [Fact]
    public async Task ALoggerImplementingOnlyTheSixParameterMethod_GetsTheSameRowsAsBefore()
    {
        var legacy = new SixParameterLogger();
        var entry = new EntryLogger();
        await RunScenarioAsync(legacy);
        await RunScenarioAsync(entry);

        Assert.Equal(6, legacy.Rows.Count);
        // The org id is generated per run; compare the rows with it masked.
        static string Mask(string? s, string id) => (s ?? "").Replace(id, "<org>");
        var legacyOrg = legacy.Rows[0].EntityId!;
        var entryOrg = entry.Entries[0].EntityId!;
        Assert.Equal(
            entry.Entries.Select(e => $"{e.Actor}|{e.Action}|{e.EntityType}|{Mask(e.EntityId, entryOrg)}|{Mask(e.Detail, entryOrg)}"),
            legacy.Rows.Select(r => $"{r.Actor}|{r.Action}|{r.EntityType}|{Mask(r.EntityId, legacyOrg)}|{Mask(r.Detail, legacyOrg)}"));
        Assert.Equal(legacyOrg, legacy.Rows[^1].EntityId);
    }

    [Fact]
    public async Task TheDefaultEntryMember_ForwardsEveryFieldToTheSixParameterMethod()
    {
        var legacy = new SixParameterLogger();
        await ((IAuditLogger)legacy).LogAsync(new AuditEntry("a", "x.y", "organization", "org1", "d", "org1"), Ct);
        Assert.Equal(("a", "x.y", "organization", "org1", "d"), Assert.Single(legacy.Rows));
    }
}

/// <summary>
/// The SSO connection and SCIM token rows carry the organisation of an organisation-scoped connection or token,
/// and null otherwise.
/// </summary>
public sealed class AuditEntryOrganizationAdminRowsTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
        _factory.OrganizationStore.With("org-acme", "acme", "Acme Corporation").With("org-beta", "beta", "Beta");
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<System.Text.Json.JsonElement> SendAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
        var response = await _client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var text = await response.Content.ReadAsStringAsync();
        return text.Length == 0 ? default : System.Text.Json.JsonDocument.Parse(text).RootElement;
    }

    private Task<System.Text.Json.JsonElement> CreateSamlAsync(string? organizationId) =>
        SendAsync(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = "Conn",
            entityId = $"https://{Guid.NewGuid():N}.test",
            metadataLocation = $"https://{Guid.NewGuid():N}.test/meta",
            organizationId,
            allowedDomains = new[] { $"{Guid.NewGuid():N}.test" },
        });

    private AuditEntry Row(string action) => Assert.Single(_factory.AuditLog.EntryRows, e => e.Action == action);

    [Fact]
    public async Task OrganisationScopedSamlConnection_CreatedUpdatedDeletedRowsCarryTheOrganisation()
    {
        var id = (await CreateSamlAsync("org-acme")).GetProperty("connectionId").GetString()!;
        Assert.Equal("org-acme", Row("saml_connection.created").OrganizationId);
        Assert.Equal(id, Row("saml_connection.created").EntityId);

        await SendAsync(HttpMethod.Put, $"/api/v1/saml/connections/{id}", new { organizationId = "org-beta" });
        Assert.Equal("org-beta", Row("saml_connection.updated").OrganizationId);

        await SendAsync(HttpMethod.Delete, $"/api/v1/saml/connections/{id}");
        Assert.Equal("org-beta", Row("saml_connection.deleted").OrganizationId);
    }

    [Fact]
    public async Task UnscopedSamlConnection_RowCarriesNullOrganisation_AndTheSixParameterFieldsAreUnchanged()
    {
        var id = (await CreateSamlAsync(null)).GetProperty("connectionId").GetString()!;
        var row = Row("saml_connection.created");
        Assert.Null(row.OrganizationId);
        Assert.Equal("saml_connection", row.EntityType);
        Assert.Equal(id, row.EntityId);
        Assert.Contains(_factory.AuditLog.Entries, e => e.Action == "saml_connection.created" && e.EntityId == id && e.EntityType == "saml_connection");
    }

    [Fact]
    public async Task OrganisationScopedOidcConnection_UpdatedRowCarriesTheOrganisation()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = "O",
            metadataLocation = $"https://{Guid.NewGuid():N}.test/.well-known/openid-configuration",
            clientId = "cid",
            clientSecret = "csecret",
            redirectUrl = "https://test.authagonal.local/signin-oidc",
            organizationId = "org-acme",
            allowedDomains = new[] { $"{Guid.NewGuid():N}.test" },
        });

        await SendAsync(HttpMethod.Put, $"/api/v1/oidc/connections/{created.GetProperty("connectionId").GetString()}",
            new { allowUnstatedAuthTime = true });
        Assert.Equal("org-acme", Row("oidc_connection.updated").OrganizationId);
    }

    [Fact]
    public async Task OrganisationScopedOidcConnection_CreatedAndDeletedRowsCarryTheOrganisation()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = "O",
            metadataLocation = $"https://{Guid.NewGuid():N}.test/.well-known/openid-configuration",
            clientId = "cid",
            clientSecret = "csecret",
            organizationId = "org-acme",
            allowedDomains = new[] { $"{Guid.NewGuid():N}.test" },
        });
        Assert.Equal("org-acme", Row("oidc_connection.created").OrganizationId);
        await SendAsync(HttpMethod.Delete, $"/api/v1/oidc/connections/{created.GetProperty("connectionId").GetString()}");
        Assert.Equal("org-acme", Row("oidc_connection.deleted").OrganizationId);
    }

    [Fact]
    public async Task ScimTokenMintedWithAnOrganisation_CreatedRowCarriesIt_AndAnUnboundTokenCarriesNull()
    {
        await _factory.ClientStore.UpsertAsync(new OAuthClient { ClientId = "scim-aud", ClientName = "S" });
        await SendAsync(HttpMethod.Post, "/api/v1/scim/tokens", new { clientId = "scim-aud", organizationId = "org-acme" });
        await SendAsync(HttpMethod.Post, "/api/v1/scim/tokens", new { clientId = "scim-aud" });
        var rows = _factory.AuditLog.EntryRows.Where(e => e.Action == "scim_token.created").ToList();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, r => r.OrganizationId == "org-acme");
        Assert.Single(rows, r => r.OrganizationId is null);
        Assert.All(rows, r => { Assert.Equal("scim_token", r.EntityType); Assert.Equal("scim-aud", r.Detail); });
    }

    [Fact]
    public async Task ScimTokenRevoke_RowCarriesTheTokensOrganisation_AndAnUnboundTokenCarriesNull()
    {
        await _factory.ClientStore.UpsertAsync(new OAuthClient { ClientId = "scim-rev", ClientName = "S" });
        var bound = await SendAsync(HttpMethod.Post, "/api/v1/scim/tokens", new { clientId = "scim-rev", organizationId = "org-acme" });
        var unbound = await SendAsync(HttpMethod.Post, "/api/v1/scim/tokens", new { clientId = "scim-rev" });
        await SendAsync(HttpMethod.Delete, $"/api/v1/scim/tokens/{bound.GetProperty("tokenId").GetString()}?clientId=scim-rev");
        await SendAsync(HttpMethod.Delete, $"/api/v1/scim/tokens/{unbound.GetProperty("tokenId").GetString()}?clientId=scim-rev");
        var rows = _factory.AuditLog.EntryRows.Where(e => e.Action == "scim_token.revoked").ToList();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, r => r.OrganizationId == "org-acme");
        Assert.Single(rows, r => r.OrganizationId is null);
    }
}
