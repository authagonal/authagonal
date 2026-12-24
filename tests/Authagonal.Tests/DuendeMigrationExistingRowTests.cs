using Authagonal.Migration;
using Authagonal.Core.Models;
using Microsoft.Data.SqlClient;

namespace Authagonal.Tests;

/// <summary>Rows the target already holds, and what a run says about them.</summary>
public partial class DuendeMigrationArchetypeTests
{
    [Fact]
    public async Task In_create_only_a_row_already_in_the_target_cannot_win_an_address_it_does_not_hold()
    {
        var source = await SeedAsync("MovedRow", async conn =>
        {
            await AddUser(conn, "moved-1", "x@moved.test", null, twoFactor: false);
            await AddUser(conn, "moved-2", "x@moved.test", null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        // Migrated earlier, then given another address in the target.
        await CreateTargetUser(stores, "moved-1", "w@moved.test");

        var report = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Empty(report.Errors);
        Assert.Equal("moved-2", (await stores.Users.FindByEmailAsync("x@moved.test"))?.Id);
        Assert.Equal((1, 1), (report.UsersCreated, report.UsersSkipped));

        GC.KeepAlive(tableClients);
    }

    [Theory]
    [InlineData(UsersMode.CreateOnly)]
    [InlineData(UsersMode.Upsert)]
    public async Task A_dry_run_gives_the_counts_and_warnings_of_the_real_run(UsersMode mode)
    {
        var p = $"dry{mode}".ToLowerInvariant();
        var source = await SeedAsync($"DryParity{mode}", async conn =>
        {
            await AddFactorUser(conn, $"{p}-target-only", $"held@{p}.test", Authagonal.Server.Services.TotpService.Base32Encode(TotpSecret));
            await AddFactorUser(conn, $"{p}-new");
            await AddUser(conn, $"{p}-existing", $"existing@{p}.test", null, twoFactor: false);
            await AddUser(conn, $"{p}-a-takes", $"freed@{p}.test", null, twoFactor: false);
            await AddUser(conn, $"{p}-b-leaves", $"elsewhere@{p}.test", null, twoFactor: false);
            await AddUser(conn, $"{p}-nokey", $"nokey@{p}.test", null, twoFactor: true);
            await AddUser(conn, $"{p}-turns-on", $"turns-on@{p}.test", null, twoFactor: true);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, $"{p}-holder", $"held@{p}.test");
        await CreateTargetUser(stores, $"{p}-existing", $"existing@{p}.test");
        await CreateTargetUser(stores, $"{p}-b-leaves", $"freed@{p}.test");
        await CreateTargetUser(stores, $"{p}-turns-on", $"turns-on@{p}.test");
        var options = RunOptions(source, mode);

        options.DryRun = true;
        var dry = await NewEngine(stores).RunAsync(options);
        options.DryRun = false;
        var real = await NewEngine(stores).RunAsync(options);

        Assert.Empty(dry.Errors);
        Assert.Empty(real.Errors);
        Assert.Contains($"User {p}-target-only skipped: its email address belongs to user {p}-holder.", real.Warnings);
        Assert.Equal(real.Warnings, dry.Warnings);
        Assert.Equal(
            (real.UsersCreated, real.UsersUpdated, real.UsersSkipped, real.LoginsCreated, real.LoginsSkipped, real.MfaCredentialsCreated, real.MfaUsersSkipped),
            (dry.UsersCreated, dry.UsersUpdated, dry.UsersSkipped, dry.LoginsCreated, dry.LoginsSkipped, dry.MfaCredentialsCreated, dry.MfaUsersSkipped));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task An_abandoned_setup_does_not_take_a_user_off_the_no_factor_warning()
    {
        var source = await SeedAsync("Pending", conn => AddUser(conn, "pending-1", "pending-1@warn.test", null, twoFactor: true));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await NewEngine(stores).RunAsync(RunOptions(source));
        await stores.Mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = "abandoned", UserId = "pending-1", Type = MfaCredentialType.Totp, Name = "TOTP (pending)",
            SecretProtected = "x", CreatedAt = DateTimeOffset.UtcNow,
        });

        var rerun = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Contains(rerun.Warnings, w => w.Contains("no MFA credential") && w.Contains("pending-1"));

        GC.KeepAlive(tableClients);
    }

    [Theory]
    [InlineData(UsersMode.CreateOnly)]
    [InlineData(UsersMode.Upsert)]
    public async Task A_skipped_user_with_a_row_is_told_that_the_row_was_not_changed(UsersMode mode)
    {
        var p = $"kept{mode}".ToLowerInvariant();
        var source = await SeedAsync($"SkippedRow{mode}", async conn =>
        {
            await AddUser(conn, $"{p}-1", $"x@{p}.test", null, twoFactor: false);
            await AddUser(conn, $"{p}-2", $"x@{p}.test", null, twoFactor: false);
            await AddKeyedRows(conn, $"{p}-2", authenticatorKey: null);
            await Exec(conn, $"UPDATE AspNetUsers SET IsDeleted = 1 WHERE Id = '{p}-2';");
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, $"{p}-2", $"w@{p}.test");
        // Holds the address in the target, so the row above cannot.
        await CreateTargetUser(stores, $"{p}-1", $"x@{p}.test");

        var report = await NewEngine(stores).RunAsync(RunOptions(source, mode));

        Assert.Contains(
            $"User {p}-2 skipped: its email address belongs to user {p}-1. It already has a row in the target, which was "
            + "not changed: nothing else the source says about that row, deactivation included, was applied.",
            report.Warnings);
        Assert.True((await stores.Users.GetAsync($"{p}-2"))!.IsActive);
        Assert.Single(await stores.Users.GetLoginsAsync($"{p}-2"));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task A_lower_case_NormalizedEmail_is_compared_and_stored_as_the_engine_writes_it()
    {
        Task AddLower(SqlConnection conn, string id) => Exec(conn, $"""
            INSERT INTO AspNetUsers (Id, UserName, Email, NormalizedEmail, EmailConfirmed, SecurityStamp, TwoFactorEnabled, LockoutEnabled, AccessFailedCount)
            VALUES ('{id}', 'same@lower.test', 'same@lower.test', 'same@lower.test', 1, 'stamp', 0, 1, 0);
            """);
        var source = await SeedAsync("LowerNormalized", conn => AddLower(conn, "lower-1"));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);

        var first = await NewEngine(stores).RunAsync(RunOptions(source));
        Assert.Empty(first.Errors);

        // The source gives the address to another user; the target's still holds it.
        await using (var conn = new SqlConnection(source))
        {
            await conn.OpenAsync();
            await Exec(conn, "DELETE FROM AspNetUsers WHERE Id = 'lower-1';");
            await AddLower(conn, "lower-2");
        }
        var second = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Empty(second.Errors);
        Assert.Contains("User lower-2 skipped: its email address belongs to user lower-1.", second.Warnings);
        Assert.Equal("lower-1", (await stores.Users.FindByEmailAsync("same@lower.test"))?.Id);

        GC.KeepAlive(tableClients);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rerun_keeps_a_login_the_target_has_since_linked_to_another_user(bool dryRun)
    {
        var p = $"link{(dryRun ? "dry" : "real")}";
        var source = await SeedAsync($"Relinked_{p}", async conn =>
        {
            await AddUser(conn, $"{p}-1", $"{p}-1@link.test", null, twoFactor: false);
            await AddKeyedRows(conn, $"{p}-1", authenticatorKey: null);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await NewEngine(stores).RunAsync(RunOptions(source));
        await stores.Users.AddLoginAsync(new ExternalLoginInfo { Provider = "Google", ProviderKey = $"google-key-{p}-1", UserId = $"{p}-2" });
        var options = RunOptions(source);
        options.DryRun = dryRun;

        var report = await NewEngine(stores).RunAsync(options);

        Assert.Empty(report.Errors);
        Assert.Equal($"{p}-2", (await stores.Users.FindLoginAsync("Google", $"google-key-{p}-1"))!.UserId);
        Assert.Equal((0, 1), (report.LoginsCreated, report.LoginsSkipped));
        Assert.Contains($"Login of user {p}-1 with provider 'Google' skipped: it belongs to user {p}-2.", report.Warnings);
        Assert.DoesNotContain(report.Warnings, w => w.Contains("google-key"));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task One_login_claimed_by_two_source_users_goes_to_the_one_that_is_not_deleted()
    {
        var source = await SeedAsync("SharedLogin", async conn =>
        {
            await AddUser(conn, "pair-1", "pair-1@link.test", null, twoFactor: false);
            await AddUser(conn, "pair-2", "pair-2@link.test", null, twoFactor: false);
            await AddUser(conn, "pair-3", "pair-3@link.test", null, twoFactor: false);
            await Exec(conn, "UPDATE AspNetUsers SET IsDeleted = 1 WHERE Id = 'pair-1';");
            await Exec(conn, "INSERT INTO AspNetUserLogins VALUES ('Google', 'pair-key', 'Google', 'pair-3'), ('Google', 'pair-key', 'Google', 'pair-1'), ('Google', 'pair-key', 'Google', 'pair-2');");
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);

        var report = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Empty(report.Errors);
        Assert.Equal("pair-2", (await stores.Users.FindLoginAsync("Google", "pair-key"))!.UserId);
        Assert.Equal((1, 2), (report.LoginsCreated, report.LoginsSkipped));
        Assert.Contains("Login of user pair-1 with provider 'Google' skipped: it belongs to user pair-2.", report.Warnings);
        Assert.Contains("Login of user pair-3 with provider 'Google' skipped: it belongs to user pair-2.", report.Warnings);

        GC.KeepAlive(tableClients);
    }
}
