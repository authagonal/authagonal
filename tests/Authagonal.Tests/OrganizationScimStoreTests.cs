using System.Collections.Concurrent;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// An organisation's SCIM settings, the one-organisation-per-tenant rule and the organisation-scoped token
/// flag on the stores: the same scenarios on Azure Table Storage (Azurite), SQL (SQLite and PostgreSQL)
/// and DynamoDB (DynamoDB Local).
/// </summary>
internal static class ScimStoreScenarios
{
    public static Organization Org(string id, params (string Issuer, string TenantId)[] tenants) => new()
    {
        Id = id,
        Slug = id,
        DisplayName = id,
        CreatedAt = DateTimeOffset.UtcNow,
        Scim = tenants.Length == 0 ? null : new() { ExternalTenants = Tenants(tenants) },
    };

    private static List<ScimExternalTenant> Tenants(params (string Issuer, string TenantId)[] tenants) =>
        [.. tenants.Select(t => new ScimExternalTenant { Issuer = t.Issuer, TenantId = t.TenantId })];

    private static async Task<string?> HolderAsync(IOrganizationStore store, string tenantId, string issuer = "entra") =>
        (await store.FindByScimTenantAsync(issuer, tenantId))?.Id;

    public static async Task SettingsAndTenants(IOrganizationStore store)
    {
        var a = Org("a", ("entra", "Tenant-1"));
        a.Scim!.RoleMap = new() { ["App.Admin"] = ["Admin", "Editor"] };
        a.Scim.DefaultRole = "Viewer";
        a.Scim.GroupRoles = new() { ["Leads"] = ["Lead"] };
        await store.UpsertAsync(a);

        foreach (var read in new[]
                 {
                     (await store.GetAsync("a"))!,
                     (await store.GetBySlugAsync("a"))!,
                     (await store.ListAsync()).Single(o => o.Id == "a"),
                 })
        {
            Assert.Equal("Tenant-1", Assert.Single(read.Scim!.ExternalTenants!).TenantId);
            Assert.Equal(["Admin", "Editor"], read.Scim.RoleMap!["App.Admin"]);
            Assert.Equal("Viewer", read.Scim.DefaultRole);
            Assert.Equal(["Lead"], read.Scim.GroupRoles!["Leads"]);
        }

        Assert.Equal("a", await HolderAsync(store, "TENANT-1", "ENTRA"));
        Assert.Null(await HolderAsync(store, "Tenant-1", "other"));
        Assert.Null(await HolderAsync(store, "Tenant-2"));

        // A second organisation asking for the same tenant in another case writes nothing at all.
        await Assert.ThrowsAsync<ScimTenantTakenException>(() => store.UpsertAsync(Org("b", ("entra", "tenant-1"))));
        Assert.Null(await store.GetAsync("b"));
        Assert.Null(await store.GetBySlugAsync("b"));

        // An unrelated change to the holder is not refused.
        a = (await store.GetAsync("a"))!;
        a.DisplayName = "Renamed";
        await store.UpsertAsync(a);
        Assert.Equal("a", await HolderAsync(store, "Tenant-1"));

        // Moving a tenant frees the old one for another organisation.
        a.Scim!.ExternalTenants = Tenants(("entra", "Tenant-2"));
        await store.UpsertAsync(a);
        Assert.Null(await HolderAsync(store, "Tenant-1"));
        Assert.Equal("a", await HolderAsync(store, "Tenant-2"));
        await store.UpsertAsync(Org("b", ("entra", "Tenant-1")));
        Assert.Equal("b", await HolderAsync(store, "Tenant-1"));

        // Deletion frees.
        await store.DeleteAsync("b");
        Assert.Null(await HolderAsync(store, "Tenant-1"));
        await store.UpsertAsync(Org("c", ("entra", "Tenant-1")));
        Assert.Equal("c", await HolderAsync(store, "Tenant-1"));

        // So does clearing the settings.
        a.Scim = null;
        await store.UpsertAsync(a);
        Assert.Null((await store.GetAsync("a"))!.Scim);
        Assert.Null(await HolderAsync(store, "Tenant-2"));
        await store.UpsertAsync(Org("d", ("entra", "Tenant-2")));
        Assert.Equal("d", await HolderAsync(store, "Tenant-2"));
    }

    /// <summary>A tenant id is the identity provider's text, so any of it has to make a usable row key.</summary>
    public static async Task AnyTextIsATenantId(IOrganizationStore store)
    {
        var tenantId = "a/b\\c#d?e%f|g h\nå" + new string('x', 2000);
        await store.UpsertAsync(Org("a", ("entra", tenantId)));
        Assert.Equal("a", await HolderAsync(store, tenantId));
    }

    public static async Task RacingForOneTenantLeavesOneWinner(IOrganizationStore store)
    {
        for (var round = 0; round < 5; round++)
        {
            var tenantId = $"race-{round}";
            var outcomes = await Task.WhenAll(new[] { "left", "right" }.Select(side => Task.Run(async () =>
            {
                var id = $"{side}-{round}";
                try
                {
                    await store.UpsertAsync(Org(id, ("entra", tenantId)));
                    return id;
                }
                catch (ScimTenantTakenException)
                {
                    return null;
                }
            })));

            var winner = Assert.Single(outcomes, id => id is not null);
            Assert.Equal(winner, await HolderAsync(store, tenantId));
        }
    }

    public static async Task TokenScopeRoundTrips(IScimTokenStore store)
    {
        foreach (var (id, scoped) in new[] { ("scoped", true), ("tagged", false) })
        {
            await store.StoreAsync(new ScimToken
            {
                TokenId = id,
                ClientId = "c",
                TokenHash = $"hash-{id}",
                CreatedAt = DateTimeOffset.UtcNow,
                OrganizationId = "o1",
                OrganizationScoped = scoped,
            });
        }

        Assert.True((await store.FindByHashAsync("hash-scoped"))!.OrganizationScoped);
        Assert.False((await store.FindByHashAsync("hash-tagged"))!.OrganizationScoped);
        var listed = await store.GetByClientAsync("c");
        Assert.True(listed.Single(t => t.TokenId == "scoped").OrganizationScoped);
        Assert.False(listed.Single(t => t.TokenId == "tagged").OrganizationScoped);
    }
}

[Collection("Azurite")]
public sealed class OrganizationScimAzureStoreTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _service = new(azurite.ConnectionString);

    private async Task<TableClient> T(string name)
    {
        var client = _service.GetTableClient(name);
        await client.CreateIfNotExistsAsync();
        return client;
    }

    private static string Prefix() => $"scim{Guid.NewGuid():N}"[..16];

    private async Task<TableOrganizationStore> StoreAsync()
    {
        var p = Prefix();
        return new TableOrganizationStore(await T($"{p}Orgs"), await T($"{p}OrgSlugs"), EnvPartitioner.Live, null);
    }

    [Fact]
    public async Task SettingsAndTenants() => await ScimStoreScenarios.SettingsAndTenants(await StoreAsync());

    [Fact]
    public async Task AnyTextIsATenantId() => await ScimStoreScenarios.AnyTextIsATenantId(await StoreAsync());

    [Fact]
    public async Task RacingForOneTenant() => await ScimStoreScenarios.RacingForOneTenantLeavesOneWinner(await StoreAsync());

    [Fact]
    public async Task TokenScope_RoundTrips() => await ScimStoreScenarios.TokenScopeRoundTrips(
        new TableScimTokenStore(await T($"{Prefix()}Tokens"), EnvPartitioner.Live));
}

public abstract class OrganizationScimSqlStoreTestsBase
{
    protected abstract SqlDataSource CreateSource();

    private static async Task<SqlTable> T(SqlDataSource source, string name)
    {
        await source.EnsureTableAsync(name);
        return new SqlTable(source, name);
    }

    private static async Task<SqlOrganizationStore> StoreAsync(SqlDataSource s) =>
        new(await T(s, "Organizations"), await T(s, "OrganizationSlugs"), EnvPartitioner.Live, null);

    [Fact]
    public async Task SettingsAndTenants()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.SettingsAndTenants(await StoreAsync(s));
    }

    [Fact]
    public async Task AnyTextIsATenantId()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.AnyTextIsATenantId(await StoreAsync(s));
    }

    [Fact]
    public async Task RacingForOneTenant()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.RacingForOneTenantLeavesOneWinner(await StoreAsync(s));
    }

    [Fact]
    public async Task TokenScope_RoundTrips()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.TokenScopeRoundTrips(
            new SqlScimTokenStore(await T(s, "ScimTokens"), EnvPartitioner.Live));
    }
}

[Collection("Postgres")]
public sealed class OrganizationScimPostgresStoreTests(PostgresFixture postgres) : OrganizationScimSqlStoreTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Postgres(postgres.ConnectionString);
}

public sealed class OrganizationScimSqlStoreTests : OrganizationScimSqlStoreTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Sqlite();

    [Fact]
    public void ADocumentFromBeforeTheFields_ReadsAsUnsetAndUnscoped()
    {
        var org = JsonSerializer.Deserialize(
            """{"id":"o1","slug":"acme","displayName":"Acme","createdAt":"2026-01-01T00:00:00+00:00"}""",
            SqlJsonContext.Default.Organization);
        Assert.Null(org!.Scim);

        var token = JsonSerializer.Deserialize(
            """{"tokenId":"t","clientId":"c","tokenHash":"h","createdAt":"2026-01-01T00:00:00+00:00","organizationId":"o1"}""",
            SqlJsonContext.Default.ScimToken);
        Assert.False(token!.OrganizationScoped);
    }
}

[Collection("Dynamo")]
public sealed class OrganizationScimDynamoStoreTests(DynamoFixture dynamo)
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();

    private async Task<DynamoTable> T(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, name);
        return new DynamoTable(_db, name);
    }

    private static string Prefix() => $"scim{Guid.NewGuid():N}"[..16];

    private async Task<DynamoOrganizationStore> StoreAsync()
    {
        var p = Prefix();
        return new DynamoOrganizationStore(await T($"{p}Orgs"), await T($"{p}OrgSlugs"), EnvPartitioner.Live, null);
    }

    [Fact]
    public async Task SettingsAndTenants() => await ScimStoreScenarios.SettingsAndTenants(await StoreAsync());

    [Fact]
    public async Task AnyTextIsATenantId() => await ScimStoreScenarios.AnyTextIsATenantId(await StoreAsync());

    [Fact]
    public async Task RacingForOneTenant() => await ScimStoreScenarios.RacingForOneTenantLeavesOneWinner(await StoreAsync());

    [Fact]
    public async Task TokenScope_RoundTrips() => await ScimStoreScenarios.TokenScopeRoundTrips(
        new DynamoScimTokenStore(await T($"{Prefix()}Tokens"), EnvPartitioner.Live));
}

/// <summary>The claim protocol the three stores share, at the points only an interrupted write reaches.</summary>
public sealed class ScimTenantClaimTests
{
    private sealed class Claims : IScimTenantClaimTable
    {
        public readonly ConcurrentDictionary<string, ScimTenantClaim> Rows = new(StringComparer.Ordinal);

        private static ScimTenantClaim Row(string organizationId, DateTimeOffset? pendingUntil) =>
            new(organizationId, pendingUntil, Guid.NewGuid().ToString("N"));

        public Task<ScimTenantClaim?> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult(Rows.GetValueOrDefault(key));

        public Task<bool> TryInsertAsync(string key, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct) =>
            Task.FromResult(Rows.TryAdd(key, Row(organizationId, pendingUntil)));

        public Task<bool> TryReplaceAsync(
            string key, ScimTenantClaim current, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct) =>
            Task.FromResult(Rows.TryUpdate(key, Row(organizationId, pendingUntil), current));

        public Task<bool> TryDeleteAsync(string key, ScimTenantClaim current, CancellationToken ct) =>
            Task.FromResult(Rows.TryRemove(KeyValuePair.Create(key, current)));
    }

    private readonly Claims _claims = new();
    private readonly Dictionary<string, Organization> _rows = [];
    private static readonly string Key = ScimTenantClaims.Key("entra", "t1");

    private Task<Organization?> ReadAsync(string id, CancellationToken ct) => Task.FromResult(_rows.GetValueOrDefault(id));

    private Task WriteAsync(Organization organization) => ScimTenantClaims.WriteAsync(
        _claims, organization, previous: null,
        () =>
        {
            _rows[organization.Id] = organization;
            return Task.CompletedTask;
        },
        ReadAsync, CancellationToken.None);

    private Task<Organization?> FindAsync() =>
        ScimTenantClaims.FindAsync(_claims, "entra", "t1", ReadAsync, CancellationToken.None);

    [Fact]
    public async Task APendingClaim_RefusesAnother_AndOneThatLapsedDoesNot()
    {
        // "a" has claimed and not yet written its row.
        await _claims.TryInsertAsync(Key, "a", DateTimeOffset.UtcNow.AddMinutes(1), default);
        await Assert.ThrowsAsync<ScimTenantTakenException>(() => WriteAsync(ScimStoreScenarios.Org("b", ("entra", "t1"))));
        Assert.Empty(_rows);

        _claims.Rows[Key] = new ScimTenantClaim("a", DateTimeOffset.UtcNow.AddSeconds(-1), "lapsed");
        await WriteAsync(ScimStoreScenarios.Org("b", ("entra", "t1")));
        Assert.Equal("b", (await FindAsync())!.Id);
    }

    [Fact]
    public async Task AFailedWrite_ReleasesItsClaim()
    {
        var organization = ScimStoreScenarios.Org("a", ("entra", "t1"));

        await Assert.ThrowsAsync<IOException>(() => ScimTenantClaims.WriteAsync(
            _claims, organization, previous: null, () => throw new IOException("down"), ReadAsync, CancellationToken.None));

        Assert.Empty(_claims.Rows);
    }

    [Fact]
    public async Task AClaimItsOrganisationNoLongerNames_AnswersNothing_AndIsTakenOver()
    {
        await _claims.TryInsertAsync(Key, "gone", pendingUntil: null, default);
        Assert.Null(await FindAsync());

        _rows["gone"] = ScimStoreScenarios.Org("gone");
        Assert.Null(await FindAsync());

        await WriteAsync(ScimStoreScenarios.Org("b", ("entra", "t1")));
        Assert.Equal("b", (await FindAsync())!.Id);
    }

    [Fact]
    public async Task AHolderThatClaimsAgainWhileBeingTakenOver_KeepsTheTenant()
    {
        await _claims.TryInsertAsync(Key, "a", pendingUntil: null, default);
        var organization = ScimStoreScenarios.Org("b", ("entra", "t1"));

        await Assert.ThrowsAsync<ScimTenantTakenException>(() => ScimTenantClaims.WriteAsync(
            _claims, organization, previous: null, () => Task.CompletedTask,
            (id, ct) =>
            {
                // Between the reads of the claim and of the holder's row, the holder claims afresh.
                _claims.Rows[Key] = new ScimTenantClaim("a", DateTimeOffset.UtcNow.AddMinutes(1), "afresh");
                return Task.FromResult<Organization?>(null);
            },
            CancellationToken.None));

        Assert.Equal("a", _claims.Rows[Key].OrganizationId);
    }
}
