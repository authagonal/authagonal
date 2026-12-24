using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Migration;
using Microsoft.Data.SqlClient;

namespace Authagonal.Tests;

/// <summary>Who ends up with an address that moves, or that more than one row claims.</summary>
public partial class DuendeMigrationArchetypeTests
{
    private static async Task<string?> EmailOf(DuendeMigrationStores stores, string id) =>
        (await stores.Users.GetAsync(id))?.Email;

    [Fact]
    public async Task An_upsert_gives_a_released_address_to_its_new_user_whichever_is_written_first()
    {
        var pairs = Enumerable.Range(1, 50).Select(i => $"{i:00}").ToList();
        var source = await SeedAsync("Handover", async conn =>
        {
            foreach (var i in pairs)
            {
                // The new user's id sorts first, so it is written while the address is still held.
                await AddUser(conn, $"hand-a-new-{i}", $"hand-{i}@move.test", null, twoFactor: true);
                await AddKeyedRows(conn, $"hand-a-new-{i}", Authagonal.Server.Services.TotpService.Base32Encode(TotpSecret));
                await AddUser(conn, $"hand-b-old-{i}", $"hand-{i}-moved@move.test", null, twoFactor: false);
            }
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        foreach (var i in pairs)
            await CreateTargetUser(stores, $"hand-b-old-{i}", $"hand-{i}@move.test");

        var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings.Where(w => w.Contains("skipped")));
        Assert.Equal((50, 50, 0), (report.UsersCreated, report.UsersUpdated, report.UsersSkipped));
        Assert.Equal((50, 150), (report.LoginsCreated, report.MfaCredentialsCreated));
        foreach (var i in pairs)
        {
            Assert.Equal($"hand-a-new-{i}", (await stores.Users.FindByEmailAsync($"hand-{i}@move.test"))?.Id);
            Assert.Equal(AllFactors, await FactorIds(stores.Mfa, $"hand-a-new-{i}"));
        }

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task An_upsert_follows_a_chain_of_moved_addresses_to_its_end()
    {
        var source = await SeedAsync("Chain", async conn =>
        {
            await AddUser(conn, "chain-1", "x@chain.test", null, twoFactor: false);
            await AddUser(conn, "chain-2", "y@chain.test", null, twoFactor: false);
            await AddUser(conn, "chain-3", "z@chain.test", null, twoFactor: false);
            await AddUser(conn, "chain-4", "w@chain.test", null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, "chain-2", "x@chain.test");
        await CreateTargetUser(stores, "chain-3", "y@chain.test");
        await CreateTargetUser(stores, "chain-4", "z@chain.test");

        var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Empty(report.Errors);
        Assert.Equal((1, 3, 0), (report.UsersCreated, report.UsersUpdated, report.UsersSkipped));
        Assert.Equal(("x@chain.test", "y@chain.test", "z@chain.test", "w@chain.test"),
            (await EmailOf(stores, "chain-1"), await EmailOf(stores, "chain-2"), await EmailOf(stores, "chain-3"), await EmailOf(stores, "chain-4")));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task Two_users_that_exchange_addresses_are_both_reported_and_left_as_they_were()
    {
        var source = await SeedAsync("Swap", async conn =>
        {
            await AddUser(conn, "swap-1", "b@swap.test", null, twoFactor: false);
            await AddUser(conn, "swap-2", "a@swap.test", null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, "swap-1", "a@swap.test");
        await CreateTargetUser(stores, "swap-2", "b@swap.test");

        var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Empty(report.Errors);
        Assert.Equal((0, 0, 2), (report.UsersCreated, report.UsersUpdated, report.UsersSkipped));
        Assert.Contains(report.Warnings, w => w.StartsWith("User swap-1 skipped: its email address belongs to user swap-2."));
        Assert.Contains(report.Warnings, w => w.StartsWith("User swap-2 skipped: its email address belongs to user swap-1."));
        Assert.Equal(("a@swap.test", "b@swap.test"), (await EmailOf(stores, "swap-1"), await EmailOf(stores, "swap-2")));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task A_released_address_claimed_by_two_new_users_goes_to_one_of_them()
    {
        var source = await SeedAsync("TwoClaims", async conn =>
        {
            await AddUser(conn, "claim-1", "x@claim.test", null, twoFactor: false);
            await AddUser(conn, "claim-2", "x@claim.test", null, twoFactor: false);
            await AddUser(conn, "claim-old", "y@claim.test", null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, "claim-old", "x@claim.test");

        var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Empty(report.Errors);
        Assert.Equal((1, 1, 1), (report.UsersCreated, report.UsersUpdated, report.UsersSkipped));
        Assert.Equal("claim-1", (await stores.Users.FindByEmailAsync("x@claim.test"))?.Id);
        Assert.Contains("User claim-2 skipped: its email address belongs to user claim-1.", report.Warnings);

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task A_holder_gone_by_the_time_it_is_looked_up_does_not_fail_the_pass()
    {
        var source = await SeedAsync("Vanished", conn => AddUser(conn, "vanished-1", "vanished-1@vanish.test", null, twoFactor: false));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var refusals = 0;

        var report = await NewEngine(stores with
        {
            Users = Intercept.Wrap(stores.Users, (method, _) =>
            {
                if (method == nameof(IUserStore.CreateAsync) && refusals++ == 0)
                    throw new InvalidOperationException("already registered to a different user");
            }),
        }).RunAsync(RunOptions(source));

        Assert.Empty(report.Errors);
        Assert.Equal((1, 0), (report.UsersCreated, report.UsersSkipped));

        GC.KeepAlive(tableClients);
    }
}
