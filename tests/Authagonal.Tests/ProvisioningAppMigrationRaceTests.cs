using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The at-rest migration of provisioning app API keys runs while the admin API is live: it must not
/// re-create an app deleted, or revert one edited, between its read and its write.
/// </summary>
[Collection("Azurite")]
public sealed class ProvisioningAppMigrationRaceTests(AzuriteFixture azurite)
{
    private readonly string _table = $"prov{Guid.NewGuid():N}";

    private TableProvisioningAppStore Store(IFieldCipher? cipher)
    {
        var table = new TableServiceClient(azurite.ConnectionString).GetTableClient(_table);
        table.CreateIfNotExists();
        return new TableProvisioningAppStore(table, EnvPartitioner.Live, null, cipher);
    }

    private static ProvisioningAppConfig App(string callbackUrl) =>
        new() { AppId = "app1", Name = "App 1", CallbackUrl = callbackUrl, ApiKey = "plain-key" };

    private async Task<(Task<int> Migration, GatedCipher Cipher)> ParkedMigrationAsync()
    {
        await Store(cipher: null).UpsertAsync(App("https://old.test"));
        var cipher = new GatedCipher();
        cipher.Gate.Arm();
        var migration = Task.Run(() => Store(cipher).MigrateProvisioningAppsAsync(dryRun: false));
        await cipher.Gate.WaitUntilReachedAsync();
        return (migration, cipher);
    }

    [Fact]
    public async Task AnAppDeletedDuringTheMigration_StaysDeleted()
    {
        var (migration, cipher) = await ParkedMigrationAsync();

        await Store(new GatedCipher()).DeleteAsync("app1");
        cipher.Gate.Release();

        var migrated = await migration.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await Store(new GatedCipher()).GetAsync("app1"));
        Assert.Equal(0, migrated);
    }

    [Fact]
    public async Task AnAppEditedDuringTheMigration_KeepsTheEdit()
    {
        var (migration, cipher) = await ParkedMigrationAsync();

        await Store(new GatedCipher()).UpsertAsync(App("https://new.test"));
        cipher.Gate.Release();

        var migrated = await migration.WaitAsync(TimeSpan.FromSeconds(30));

        var app = await Store(new GatedCipher()).GetAsync("app1");
        Assert.Equal("https://new.test", app!.CallbackUrl);
        Assert.Equal("plain-key", app.ApiKey);
        Assert.Equal(0, migrated);
    }
}
