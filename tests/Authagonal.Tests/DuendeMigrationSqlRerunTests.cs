using Authagonal.Core.Stores;
using Authagonal.Migration;
using Authagonal.SqlProvider;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>The SQL stores refuse an existing id with a different exception from the Azure ones.</summary>
public partial class DuendeMigrationArchetypeTests
{
    private static ServiceProvider SqlStores(out DuendeMigrationStores stores)
    {
        var services = new ServiceCollection().AddLogging().AddSqlStorage(SqlTestSource.Sqlite()).BuildServiceProvider();
        stores = new DuendeMigrationStores
        {
            Users = services.GetRequiredService<IUserStore>(),
            Roles = services.GetRequiredService<IRoleStore>(),
            Scopes = services.GetRequiredService<IScopeStore>(),
            Clients = services.GetRequiredService<IClientStore>(),
            Mfa = services.GetRequiredService<IMfaStore>(),
            SamlProviders = services.GetRequiredService<ISamlProviderStore>(),
            OidcProviders = services.GetRequiredService<IOidcProviderStore>(),
            SsoDomains = services.GetRequiredService<ISsoDomainStore>(),
            Grants = services.GetRequiredService<IGrantStore>(),
        };
        return services;
    }

    [Theory]
    [InlineData(UsersMode.CreateOnly)]
    [InlineData(UsersMode.Upsert)]
    public async Task A_rerun_against_the_sql_stores_finds_the_users_already_there(UsersMode mode)
    {
        var id = $"sql-{mode}".ToLowerInvariant();
        var source = await SeedAsync($"SqlRerun{mode}", conn => AddFactorUser(conn, id));
        using var services = SqlStores(out var stores);
        var first = await NewEngine(stores).RunAsync(RunOptions(source, mode));
        Assert.Empty(first.Errors);

        var rerun = await NewEngine(stores).RunAsync(RunOptions(source, mode));

        Assert.Empty(rerun.Errors);
        Assert.Equal(mode == UsersMode.Upsert ? (0, 1, 0) : (0, 0, 1),
            (rerun.UsersCreated, rerun.UsersUpdated, rerun.UsersSkipped));
        Assert.Equal(AllFactors, await FactorIds(stores.Mfa, id));
    }

    [Theory]
    [InlineData(UsersMode.CreateOnly)]
    [InlineData(UsersMode.Upsert)]
    public async Task On_the_sql_stores_a_row_already_there_that_lost_its_address_is_reported_as_one(UsersMode mode)
    {
        var p = $"sqlheld-{mode}".ToLowerInvariant();
        var source = await SeedAsync($"SqlHeld{mode}", conn => AddUser(conn, $"{p}-row", $"held@{p}.test", null, twoFactor: false));
        using var services = SqlStores(out var stores);
        await CreateTargetUser(stores, $"{p}-row", $"old@{p}.test");
        await CreateTargetUser(stores, $"{p}-holder", $"held@{p}.test");

        var report = await NewEngine(stores).RunAsync(RunOptions(source, mode));

        Assert.Empty(report.Errors);
        // CreateOnly leaves the row alone and never claims the address.
        if (mode == UsersMode.Upsert)
            Assert.Contains(report.Warnings, w => w.StartsWith($"User {p}-row skipped", StringComparison.Ordinal)
                && w.Contains("already has a row", StringComparison.Ordinal));
        else
            Assert.Empty(report.Warnings);
        Assert.Equal(1, report.UsersSkipped);
    }
}
