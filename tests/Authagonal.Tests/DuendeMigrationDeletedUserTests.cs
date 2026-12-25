using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Migration;

namespace Authagonal.Tests;

/// <summary>A user deleted while the run is going is not written back.</summary>
public partial class DuendeMigrationArchetypeTests
{
    // The Upsert moves the mover to an address another user holds, so the row is refused and tried again after the
    // others. The mover is deleted before that retry, or between the retry's read and its write.
    [Theory]
    [InlineData("before-retry", true, false)]
    [InlineData("before-retry", false, false)]
    [InlineData("before-retry", true, true)]
    [InlineData("before-retry", false, true)]
    [InlineData("during-retry", true, false)]
    [InlineData("during-retry", false, false)]
    public async Task A_user_deleted_before_a_refused_row_is_retried_is_not_written_back(
        string when, bool addressFreed, bool dryRun)
    {
        var tag = $"{when}-{addressFreed}-{dryRun}".ToLowerInvariant();
        var mover = $"a-mover-{tag}";
        var other = $"b-other-{tag}";
        var holder = $"z-holder-{tag}";
        var wanted = $"new-{tag}@retry.test";
        var source = await SeedAsync($"DeletedRetry_{tag}".Replace('-', '_'), async conn =>
        {
            await AddFactorUser(conn, mover, wanted);
            await AddFactorUser(conn, other);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, mover, $"old-{tag}@retry.test");
        await CreateTargetUser(stores, holder, wanted);
        var options = RunOptions(source, UsersMode.Upsert);
        options.DryRun = dryRun;
        options.MigrateRefreshTokens = true;
        options.SourceGrantKeysAreUnhashed = true;

        var writes = 0;
        int? writesAtDelete = null;
        var factorsWrittenAfter = 0;
        var report = await NewEngine(stores with
        {
            Users = Intercept.Wrap(stores.Users, (method, args) =>
            {
                var write = method is nameof(IUserStore.CreateAsync) or nameof(IUserStore.UpdateAsync)
                    && ((AuthUser)args[0]!).Id == mover;
                if (write) writes++;
                // The other user is read after the mover's first attempt and before any retry. The mover's third
                // write is the retry's own.
                var due = when == "before-retry"
                    ? method == nameof(IUserStore.GetAsync) && (string)args[0]! == other
                    : write && writes == 3;
                if (!due || writesAtDelete is not null) return;
                writesAtDelete = writes;
                stores.Users.DeleteAsync(mover).GetAwaiter().GetResult();
                if (addressFreed) stores.Users.DeleteAsync(holder).GetAwaiter().GetResult();
            }),
            Mfa = Intercept.Wrap(stores.Mfa, (method, args) =>
            {
                if (method == nameof(IMfaStore.CreateCredentialAsync) && writesAtDelete is not null
                    && ((MfaCredential)args[0]!).UserId == mover)
                    factorsWrittenAfter++;
            }),
        }).RunAsync(options);

        Assert.Equal(dryRun ? 0 : when == "before-retry" ? 2 : 3, writesAtDelete);
        Assert.Empty(report.Errors);
        Assert.Null(await stores.Users.GetAsync(mover));
        Assert.Equal(addressFreed ? null : holder, (await stores.Users.FindByEmailAsync(wanted))?.Id);
        var naming = Assert.Single(report.Warnings, w => w.Contains(mover, StringComparison.Ordinal));
        Assert.StartsWith($"User '{mover}': deleted while", naming);
        Assert.Equal((1, 0, 1), (report.UsersCreated, report.UsersUpdated, report.UsersSkipped));
        // Everything counted here is the other user's.
        Assert.Equal((1, 3, 1), (report.LoginsCreated, report.MfaCredentialsCreated, report.RefreshTokensCreated));
        Assert.Empty(await stores.Mfa.GetCredentialsAsync(mover));
        Assert.Null(await stores.Users.FindLoginAsync("Google", $"google-key-{mover}"));
        Assert.Null(await stores.Grants.GetAsync($"grant-{mover}"));
        // A retry that begins after the delete writes nothing for the mover, not even to take it back.
        if (when == "before-retry") Assert.Equal(0, factorsWrittenAfter);
        Assert.Equal(!dryRun, await stores.Users.GetAsync(other) is not null);

        GC.KeepAlive(tableClients);
    }
}
