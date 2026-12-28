using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider;
using Authagonal.Core.Services;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>The listing a domain re-check walks asks the table for the rows as they are.</summary>
[Collection("Dynamo")]
public sealed class DynamoOrganizationListPageReadTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task EveryPage_AsksForAStronglyConsistentRead()
    {
        var db = dynamo.CreateClient();
        var prefix = $"lp{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        var store = new DynamoOrganizationStore(await T("Orgs"), await T("Slugs"), EnvPartitioner.Live);
        foreach (var id in new[] { "org-a", "org-b" })
            await store.UpsertAsync(new Organization { Id = id, Slug = id, DisplayName = id });
        var asked = new List<bool>();
        ((AmazonDynamoDBClient)db).BeforeRequestEvent += (_, e) =>
        {
            if (e is Amazon.Runtime.WebServiceRequestEventArgs { Request: QueryRequest query })
                asked.Add(query.ConsistentRead == true);
        };

        var first = await store.ListPageAsync(null, 1);
        await store.ListPageAsync(first.NextCursor, 1);

        Assert.Equal([true, true], asked);
    }
}

/// <summary>Azure Table takes no <c>/</c>, <c>\</c>, <c>#</c>, <c>?</c> or control character in a key.</summary>
[Collection("Azurite")]
public sealed class TableOrganizationListPageCursorTests(AzuriteFixture azurite)
{
    [Theory]
    [InlineData("/")]
    [InlineData("\\")]
    [InlineData("#")]
    [InlineData("?")]
    [InlineData("\0")]
    [InlineData("\n")]
    [InlineData("\u007f")]
    [InlineData("\u009f")]
    public async Task ACursorHoldingWhatAKeyCannot_IsRefusedAsMalformed(string character)
    {
        var prefix = $"lc{Guid.NewGuid():N}"[..16];
        var store = new TableOrganizationStore(
            AzureStores.Table(azurite.ConnectionString, prefix + "Orgs"),
            AzureStores.Table(azurite.ConnectionString, prefix + "Slugs"), EnvPartitioner.Live);

        var refused = await Assert.ThrowsAsync<ArgumentException>(
            () => store.ListPageAsync(KeysetCursor.Encode($"org{character}a"), 10));

        Assert.Equal("cursor", refused.ParamName);
        Assert.StartsWith(KeysetCursor.MalformedMessage, refused.Message);
    }
}
