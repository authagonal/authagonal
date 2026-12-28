using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>A conditional update refused for its size says so as every other write does.</summary>
internal static class OrganizationTooLargeTryUpdate
{
    public static async Task AssertAsync(IOrganizationStore store, int characters)
    {
        var id = "org_" + Guid.NewGuid().ToString("N");
        await store.UpsertAsync(new Organization
        {
            Id = id, Slug = "s" + id[^20..], DisplayName = "Acme", CreatedAt = DateTimeOffset.UtcNow,
        });

        await Assert.ThrowsAsync<StoreItemTooLargeException>(() => store.TryUpdateAsync(id, organization =>
        {
            organization.BrandingJson = new string('b', characters);
            return true;
        }));

        Assert.Null((await store.GetAsync(id))!.BrandingJson);
    }
}

[Collection("Azurite")]
public sealed class AzureOrganizationTooLargeTryUpdateTests(AzuriteFixture azurite)
{
    [Fact]
    public Task ATryUpdateRefusedForItsSize_IsStoreItemTooLarge()
    {
        var prefix = $"tl{Guid.NewGuid():N}"[..16];
        return OrganizationTooLargeTryUpdate.AssertAsync(new TableOrganizationStore(
            AzureStores.Table(azurite.ConnectionString, prefix + "Orgs"),
            AzureStores.Table(azurite.ConnectionString, prefix + "Slugs"),
            EnvPartitioner.Live), 70_000);
    }
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationTooLargeTryUpdateTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task ATryUpdateRefusedForItsSize_IsStoreItemTooLarge()
    {
        IAmazonDynamoDB db = dynamo.CreateClient();
        var prefix = $"tl{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        await OrganizationTooLargeTryUpdate.AssertAsync(
            new DynamoOrganizationStore(await T("Orgs"), await T("Slugs"), EnvPartitioner.Live), 500_000);
    }
}
