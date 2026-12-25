using System.Net;
using System.Net.Http.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The user lookup ignores case by folding up, so an address can be typed with letters that only fold
/// together that way. The domain's SSO row has to be found for every such spelling.
/// </summary>
public sealed class EmailDomainFoldingTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private Task SeedSsoDomainAsync(string domain) => _factory.SsoDomainStore.UpsertAsync(new SsoDomain
    {
        Domain = domain,
        ProviderType = "oidc",
        ConnectionId = "azure",
        Scheme = "oidc",
    });

    [Theory]
    [InlineData("sales-corp.com", "sales-corp.com")]
    [InlineData("sales-corp.com", "SALES-CORP.COM")]
    [InlineData("sales-corp.com", "ſales-corp.com")] // long s
    [InlineData("kilo.example", "Kilo.example")] // Kelvin sign
    [InlineData("istanbul.example", "İstanbul.example")] // dotted capital I
    [InlineData("istanbul.example", "ıstanbul.example")] // dotless small i
    [InlineData("bücher.example", "BÜCHER.example")] // IDN
    [InlineData("βσ.example", "βς.example")] // Greek sigma, typed in its final form
    [InlineData("βς.example", "βς.example")]
    public async Task PasswordLogin_OnADomainWithSso_IsSentToTheProvider(string registered, string typed)
    {
        await SeedSsoDomainAsync(registered);
        await _factory.SeedTestUserAsync(email: $"user@{registered}", password: "Test1234!");

        var response = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = $"user@{typed}", password = "Test1234!" });
        var found = await _factory.UserStore.FindByEmailAsync($"user@{typed}") is not null;

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        if (found) Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Authorize_WithAHintOnADomainWithSso_GoesToTheProvider()
    {
        await _factory.SeedTestDataAsync();
        await SeedSsoDomainAsync("sales-corp.com");

        var response = await _client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code"
            + "&redirect_uri=https%3A%2F%2Fapp.test%2Fcallback&scope=openid&state=xyz"
            + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256"
            + $"&login_hint={Uri.EscapeDataString("user@ſales-corp.com")}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/oidc/azure/login", response.Headers.Location!.ToString());
    }
}

/// <summary>
/// Each provider's SSO domain rows, including one still under the key an earlier version gave it (only
/// lower-cased, which differs for a few letters such as the final form of the Greek sigma).
/// </summary>
internal static class SsoDomainRowScenario
{
    private const string Domain = "b\u03B1\u03C2.example";

    private static SsoDomain Mapping(string domain)
        => new() { Domain = domain, ProviderType = "oidc", ConnectionId = "azure", Scheme = "oidc" };

    public static async Task RunAsync(ISsoDomainStore store, Func<string, string, Task> moveRow)
    {
        await store.UpsertAsync(Mapping("Sales-Corp.com"));
        Assert.NotNull(await store.GetAsync("\u017Fales-corp.com"));
        Assert.NotNull(await store.GetAsync("SALES-CORP.COM"));
        await store.DeleteAsync("\u017Fales-corp.com");
        Assert.Null(await store.GetAsync("sales-corp.com"));

        // Put the row where an earlier version would have written it.
        await store.UpsertAsync(Mapping(Domain));
        await moveRow(EmailDomain.Normalize(Domain), Domain);
        Assert.NotNull(await store.GetAsync(Domain));

        // Saving it again leaves one row, under the key every spelling reaches.
        await store.UpsertAsync(Mapping(Domain));
        Assert.Single(await store.GetAllAsync());
        Assert.NotNull(await store.GetAsync("b\u03B1\u03C3.example"));

        await moveRow(EmailDomain.Normalize(Domain), Domain);
        await store.DeleteAsync(Domain);
        Assert.Empty(await store.GetAllAsync());
    }
}

[Collection("Azurite")]
public class TableSsoDomainKeyTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task SsoDomainRows_AreFoundForEverySpelling()
    {
        var table = new TableServiceClient(azurite.ConnectionString).GetTableClient($"sd{Guid.NewGuid():N}");
        await table.CreateAsync();

        await SsoDomainRowScenario.RunAsync(new TableSsoDomainStore(table, EnvPartitioner.Live), async (from, to) =>
        {
            var row = (await table.GetEntityAsync<TableEntity>(from, "mapping")).Value;
            row.PartitionKey = to;
            await table.AddEntityAsync(row);
            await table.DeleteEntityAsync(from, "mapping");
        });
    }
}

public class SqlSsoDomainKeyTests
{
    [Fact]
    public async Task SsoDomainRows_AreFoundForEverySpelling()
    {
        await using var source = SqlTestSource.Sqlite();
        await source.EnsureTableAsync("SsoDomains");
        var table = new SqlTable(source, "SsoDomains");

        await SsoDomainRowScenario.RunAsync(new SqlSsoDomainStore(table, EnvPartitioner.Live), async (from, to) =>
        {
            var row = (await table.GetAsync(from, "mapping"))!;
            await table.PutAsync(new SqlRow(to, "mapping") { Data = row.Data }, default);
            await table.DeleteAsync(from, "mapping", default);
        });
    }
}

[Collection("Dynamo")]
public class DynamoSsoDomainKeyTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task SsoDomainRows_AreFoundForEverySpelling()
    {
        var db = dynamo.CreateClient();
        var name = $"sd{Guid.NewGuid():N}";
        await DynamoTableProvisioner.EnsureTableAsync(db, name);
        var table = new DynamoTable(db, name);

        await SsoDomainRowScenario.RunAsync(new DynamoSsoDomainStore(table, EnvPartitioner.Live), async (from, to) =>
        {
            var item = (await table.GetAsync(from, "mapping", default))!;
            item["pk"] = new AttributeValue { S = to };
            await table.PutAsync(item, default);
            await table.DeleteAsync(from, "mapping", default);
        });
    }
}

public class InMemorySsoDomainKeyTests
{
    [Fact]
    public async Task SsoDomainRows_AreFoundForEverySpelling()
    {
        ISsoDomainStore store = new InMemorySsoDomainStore();
        await store.UpsertAsync(new SsoDomain { Domain = "Sales-Corp.com", ProviderType = "oidc", ConnectionId = "azure", Scheme = "oidc" });

        Assert.NotNull(await store.GetAsync("\u017Fales-corp.com"));
    }
}
