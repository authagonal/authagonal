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
/// U-1 on the three stores (D-1, D-9): an organisation's sign-in rule and a tenant-level connection's
/// registration domains survive a write and a read on Azure Table Storage (Azurite), SQL (SQLite) and
/// DynamoDB (DynamoDB Local), and a row or document written before the fields existed reads as no rule
/// and no registration domains.
/// </summary>
internal static class SignInRuleSamples
{
    public static OrganizationSignInRules Rule() => new()
    {
        Methods = ["password", "c1"],
        TenantPins = new() { ["c1"] = ["t1", "t2"] },
        HostedDomainPins = ["c1"],
    };

    public static Organization Org() => new()
    {
        Id = "o1",
        Slug = "acme",
        DisplayName = "Acme",
        CreatedAt = DateTimeOffset.UtcNow,
        SignInRules = Rule(),
    };

    public static void AssertRule(OrganizationSignInRules? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(["password", "c1"], actual!.Methods);
        Assert.Equal(["t1", "t2"], actual.TenantPins["c1"]);
        Assert.Equal(["c1"], actual.HostedDomainPins);
    }

    public static async Task OrgRoundTrips(IOrganizationStore store)
    {
        await store.UpsertAsync(Org());
        AssertRule((await store.GetAsync("o1"))!.SignInRules);
        AssertRule((await store.GetBySlugAsync("acme"))!.SignInRules);
        AssertRule((await store.ListAsync()).Single(o => o.Id == "o1").SignInRules);

        var read = (await store.GetAsync("o1"))!;
        read.SignInRules = null;
        await store.UpsertAsync(read);
        Assert.Null((await store.GetAsync("o1"))!.SignInRules);
    }

    public static async Task ProvidersRoundTrip(IOidcProviderStore oidc, ISamlProviderStore saml)
    {
        await oidc.UpsertAsync(new OidcProviderConfig
        {
            ConnectionId = "c-oidc", ConnectionName = "Uni", ClientId = "x", ClientSecret = "y",
            MetadataLocation = "https://idp.test/.well-known/openid-configuration", RedirectUrl = "https://x.test/cb",
            RegistrationDomains = ["northfield.edu", "northfield.edu.au"], CreatedAt = DateTimeOffset.UtcNow,
        });
        await saml.UpsertAsync(new SamlProviderConfig
        {
            ConnectionId = "c-saml", ConnectionName = "Okta", EntityId = "https://idp.test", MetadataLocation = "https://idp.test/m",
            RegistrationDomains = ["okta.edu"], CreatedAt = DateTimeOffset.UtcNow,
        });
        await oidc.UpsertAsync(new OidcProviderConfig
        {
            ConnectionId = "c-plain", ConnectionName = "Plain", ClientId = "x", ClientSecret = "y",
            MetadataLocation = "https://idp.test/.well-known/openid-configuration", RedirectUrl = "https://x.test/cb",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        Assert.Equal(["northfield.edu", "northfield.edu.au"], (await oidc.GetAsync("c-oidc"))!.RegistrationDomains);
        Assert.Equal(["okta.edu"], (await saml.GetAsync("c-saml"))!.RegistrationDomains);
        Assert.Empty((await oidc.GetAsync("c-plain"))!.RegistrationDomains);
        Assert.Equal(["northfield.edu", "northfield.edu.au"], (await oidc.GetAllAsync()).Single(c => c.ConnectionId == "c-oidc").RegistrationDomains);
    }
}

[Collection("Azurite")]
public sealed class OrganizationSignInRulesAzureStoreTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient T(string prefix, string name)
    {
        var c = _svc.GetTableClient($"{prefix}{name}");
        c.CreateIfNotExists();
        return c;
    }

    private static string Prefix() => $"sir{Guid.NewGuid():N}"[..20];

    [Fact]
    public async Task OrganisationRule_RoundTrips_AndSitsInASignInRulesJsonColumn()
    {
        var p = Prefix();
        var orgs = T(p, "Organizations");
        var store = new TableOrganizationStore(orgs, T(p, "OrganizationSlugs"), EnvPartitioner.Live, null);
        await SignInRuleSamples.OrgRoundTrips(store);

        await store.UpsertAsync(SignInRuleSamples.Org());
        TableEntity? row = null;
        await foreach (var e in orgs.QueryAsync<TableEntity>())
            if (e.ContainsKey("SignInRulesJson")) row = e;
        Assert.NotNull(row);
        using var doc = JsonDocument.Parse(row!.GetString("SignInRulesJson"));
        Assert.Equal(2, doc.RootElement.GetProperty("methods").GetArrayLength());
        Assert.Equal(2, doc.RootElement.GetProperty("tenantPins").GetProperty("c1").GetArrayLength());
    }

    [Fact]
    public async Task ARowFromBeforeTheColumn_ReadsAsNoRule()
    {
        var p = Prefix();
        var orgs = T(p, "Organizations");
        var store = new TableOrganizationStore(orgs, T(p, "OrganizationSlugs"), EnvPartitioner.Live, null);
        await store.UpsertAsync(SignInRuleSamples.Org());

        TableEntity? row = null;
        await foreach (var e in orgs.QueryAsync<TableEntity>())
            if (e.ContainsKey("SignInRulesJson")) row = e;
        var legacy = new TableEntity(row!.PartitionKey, row.RowKey);
        foreach (var kv in row)
            if (kv.Key is not ("SignInRulesJson" or "PartitionKey" or "RowKey" or "Timestamp" or "odata.etag"))
                legacy[kv.Key] = kv.Value;
        await orgs.UpsertEntityAsync(legacy, TableUpdateMode.Replace);

        Assert.Null((await store.GetAsync("o1"))!.SignInRules);
    }

    [Fact]
    public async Task RegistrationDomains_RoundTrip_OnBothProviderStores_AndSitInTheirOwnColumn()
    {
        var p = Prefix();
        var oidcT = T(p, "OidcProviders");
        var samlT = T(p, "SamlProviders");
        await SignInRuleSamples.ProvidersRoundTrip(
            new TableOidcProviderStore(oidcT, EnvPartitioner.Live), new TableSamlProviderStore(samlT, EnvPartitioner.Live));

        foreach (var table in new[] { oidcT, samlT })
        {
            var columns = new HashSet<string>();
            await foreach (var e in table.QueryAsync<TableEntity>())
                foreach (var k in e.Keys) columns.Add(k);
            Assert.Contains("RegistrationDomainsJson", columns);
        }
    }

    [Fact]
    public async Task AProviderRowFromBeforeTheColumn_ReadsAsNoRegistrationDomains()
    {
        var p = Prefix();
        var oidcT = T(p, "OidcProviders");
        var store = new TableOidcProviderStore(oidcT, EnvPartitioner.Live);
        await store.UpsertAsync(new OidcProviderConfig
        {
            ConnectionId = "c-old", ConnectionName = "Old", ClientId = "x", ClientSecret = "y",
            MetadataLocation = "https://idp.test/.well-known/openid-configuration", RedirectUrl = "https://x.test/cb",
            RegistrationDomains = ["a.edu"], CreatedAt = DateTimeOffset.UtcNow,
        });

        TableEntity? row = null;
        await foreach (var e in oidcT.QueryAsync<TableEntity>()) row = e;
        var legacy = new TableEntity(row!.PartitionKey, row.RowKey);
        foreach (var kv in row)
            if (kv.Key is not ("RegistrationDomainsJson" or "PartitionKey" or "RowKey" or "Timestamp" or "odata.etag"))
                legacy[kv.Key] = kv.Value;
        await oidcT.UpsertEntityAsync(legacy, TableUpdateMode.Replace);

        Assert.Empty((await store.GetAsync("c-old"))!.RegistrationDomains);
    }
}

public sealed class OrganizationSignInRulesSqlStoreTests
{
    private static async Task<SqlTable> T(SqlDataSource s, string name)
    {
        await s.EnsureTableAsync(name);
        return new SqlTable(s, name);
    }

    [Fact]
    public async Task OrganisationRule_RoundTrips()
    {
        await using var s = SqlTestSource.Sqlite();
        await SignInRuleSamples.OrgRoundTrips(new SqlOrganizationStore(
            await T(s, "Organizations"), await T(s, "OrganizationSlugs"), EnvPartitioner.Live, null));
    }

    [Fact]
    public async Task RegistrationDomains_RoundTrip()
    {
        await using var s = SqlTestSource.Sqlite();
        await SignInRuleSamples.ProvidersRoundTrip(
            new SqlOidcProviderStore(await T(s, "OidcProviders"), EnvPartitioner.Live),
            new SqlSamlProviderStore(await T(s, "SamlProviders"), EnvPartitioner.Live));
    }

    [Fact]
    public void ADocumentFromBeforeTheFields_ReadsAsNoRuleAndNoRegistrationDomains()
    {
        var org = JsonSerializer.Deserialize(
            """{"id":"o1","slug":"acme","displayName":"Acme","createdAt":"2026-01-01T00:00:00+00:00"}""",
            SqlJsonContext.Default.Organization);
        Assert.Null(org!.SignInRules);

        var oidc = JsonSerializer.Deserialize(
            """{"connectionId":"c","connectionName":"n","createdAt":"2026-01-01T00:00:00+00:00"}""",
            SqlJsonContext.Default.OidcProviderConfig);
        Assert.Empty(oidc!.RegistrationDomains);

        var saml = JsonSerializer.Deserialize(
            """{"connectionId":"c","connectionName":"n","createdAt":"2026-01-01T00:00:00+00:00"}""",
            SqlJsonContext.Default.SamlProviderConfig);
        Assert.Empty(saml!.RegistrationDomains);
    }

    [Fact]
    public void TheRuleJson_HasTheDocumentedShape()
    {
        var json = JsonSerializer.Serialize(SignInRuleSamples.Rule(), SqlJsonContext.Default.OrganizationSignInRules);
        Assert.Equal("""{"methods":["password","c1"],"tenantPins":{"c1":["t1","t2"]},"hostedDomainPins":["c1"]}""", json);
    }
}

[Collection("Dynamo")]
public sealed class OrganizationSignInRulesDynamoStoreTests(DynamoFixture dynamo)
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();

    private async Task<DynamoTable> T(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, name);
        return new DynamoTable(_db, name);
    }

    private static string Prefix() => $"sir{Guid.NewGuid():N}"[..16];

    [Fact]
    public async Task OrganisationRule_RoundTrips()
    {
        var p = Prefix();
        await SignInRuleSamples.OrgRoundTrips(new DynamoOrganizationStore(
            await T($"{p}Orgs"), await T($"{p}OrgSlugs"), EnvPartitioner.Live, null));
    }

    [Fact]
    public async Task RegistrationDomains_RoundTrip()
    {
        var p = Prefix();
        await SignInRuleSamples.ProvidersRoundTrip(
            new DynamoOidcProviderStore(await T($"{p}Oidc"), EnvPartitioner.Live),
            new DynamoSamlProviderStore(await T($"{p}Saml"), EnvPartitioner.Live));
    }
}
