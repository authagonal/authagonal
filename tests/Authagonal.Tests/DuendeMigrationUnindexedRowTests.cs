using Authagonal.Migration;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>A run stopped between a user's row and their email index leaves them unfindable until a rerun.</summary>
public partial class DuendeMigrationArchetypeTests
{
    private static async Task LoseEmailIndexAsync(object tableClients, string userId)
    {
        var emails = ((List<TableClient>)tableClients).Single(t => t.Name == "UserEmails");
        await foreach (var entry in emails.QueryAsync<TableEntity>($"UserId eq '{userId}'"))
            await emails.DeleteEntityAsync(entry.PartitionKey, entry.RowKey);
    }

    [Theory]
    [InlineData(UsersMode.CreateOnly)]
    [InlineData(UsersMode.Upsert)]
    public async Task A_rerun_indexes_a_row_nobody_can_find_by_email(UsersMode mode)
    {
        var id = $"unindexed-{mode}".ToLowerInvariant();
        var source = await SeedAsync($"Unindexed{mode}", conn => AddUser(conn, id, $"{id}@index.test", null, twoFactor: false));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await NewEngine(stores).RunAsync(RunOptions(source, mode));
        await LoseEmailIndexAsync(tableClients, id);
        Assert.Null(await stores.Users.FindByEmailAsync($"{id}@index.test"));

        var rerun = await NewEngine(stores).RunAsync(RunOptions(source, mode));

        Assert.Empty(rerun.Errors);
        Assert.Equal(id, (await stores.Users.FindByEmailAsync($"{id}@index.test"))?.Id);
    }

    [Fact]
    public async Task A_row_nobody_can_find_keeps_the_address_it_shares_with_another_source_user()
    {
        var source = await SeedAsync("UnindexedShared", async conn =>
        {
            await AddUser(conn, "unindexed-1", "shared@index.test", null, twoFactor: false);
            await AddUser(conn, "unindexed-2", "Shared@index.test", null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, "unindexed-2", "shared@index.test");
        await LoseEmailIndexAsync(tableClients, "unindexed-2");

        var report = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Empty(report.Errors);
        Assert.Equal("unindexed-2", (await stores.Users.FindByEmailAsync("shared@index.test"))?.Id);
        Assert.Null(await stores.Users.GetAsync("unindexed-1"));
    }

    [Fact]
    public async Task A_dry_run_indexes_nothing()
    {
        var source = await SeedAsync("UnindexedDry", conn => AddUser(conn, "dry-index", "dry@index.test", null, twoFactor: false));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, "dry-index", "dry@index.test");
        await LoseEmailIndexAsync(tableClients, "dry-index");
        var options = RunOptions(source);
        options.DryRun = true;

        await NewEngine(stores).RunAsync(options);

        Assert.Null(await stores.Users.FindByEmailAsync("dry@index.test"));
    }
}
