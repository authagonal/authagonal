using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Migration;
using Authagonal.Server.Services;
using Microsoft.Data.SqlClient;

namespace Authagonal.Tests;

/// <summary>Runs into a target that is in use, or that an earlier release or a failed write left behind.</summary>
public partial class DuendeMigrationArchetypeTests
{
    private static Task AddOwnFactor(DuendeMigrationStores stores, string userId) =>
        stores.Mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = "own", UserId = userId, Type = MfaCredentialType.Totp, Name = "Authenticator app",
            SecretProtected = "x", CreatedAt = DateTimeOffset.UtcNow,
        });

    [Theory]
    [InlineData(UsersMode.CreateOnly, true)]
    [InlineData(UsersMode.Upsert, false)]
    public async Task A_source_factor_passed_over_for_the_targets_own_is_reported(UsersMode mode, bool mfaOn)
    {
        var id = $"passed-over-{mode}";
        var source = await SeedAsync($"PassedOver{mode}", conn => AddFactorUser(conn, id));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, id, $"{id}@factor.test", mfaOn);
        await AddOwnFactor(stores, id);

        var report = await NewEngine(stores).RunAsync(RunOptions(source, mode));

        Assert.Empty(report.Errors);
        Assert.Equal(["own"], await FactorIds(stores.Mfa, id));
        Assert.Contains(report.Warnings, w => w.StartsWith($"User {id}: ", StringComparison.Ordinal) && w.Contains("not copied"));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task A_rerun_over_the_migrated_factor_is_quiet()
    {
        var source = await SeedAsync("QuietRerun", conn => AddFactorUser(conn, "quiet-1"));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await NewEngine(stores).RunAsync(RunOptions(source));
        // A factor added beside the migrated one is no reason to speak either.
        await AddOwnFactor(stores, "quiet-1");

        var second = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Empty(second.Errors);
        Assert.Empty(second.Warnings);

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task A_factor_turned_on_between_the_two_reads_of_the_tokens_is_copied()
    {
        const string id = "turned-on-1";
        var source = await SeedAsync("TurnedOnDuringRun",
            conn => AddUser(conn, id, $"{id}@factor.test", null, twoFactor: true));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);

        var report = await NewEngine(stores with
        {
            // The tokens have been read by the time the row is written.
            Users = Intercept.Wrap(stores.Users, (method, _) =>
            {
                if (method != nameof(IUserStore.CreateAsync)) return;
                using var conn = new SqlConnection(source);
                conn.Open();
                AddKeyedRows(conn, id, TotpService.Base32Encode(TotpSecret)).GetAwaiter().GetResult();
            }),
        }).RunAsync(RunOptions(source));

        Assert.Empty(report.Errors);
        // The check before the run saw no key yet; the warning after it must not name the user.
        Assert.DoesNotContain(report.Warnings, w => w.Contains("no MFA credential"));
        Assert.Equal(AllFactors, await FactorIds(stores.Mfa, id));
        Assert.Equal((3, 0), (report.MfaCredentialsCreated, report.MfaUsersSkipped));

        GC.KeepAlive(tableClients);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_row_an_earlier_release_stored_in_lower_case_is_reported_under_create_only(bool shared)
    {
        var p = $"lower-{shared}".ToLowerInvariant();
        var source = await SeedAsync($"LowerRow{shared}", async conn =>
        {
            await AddUser(conn, $"{p}-1", $"{p}@factor.test", null, twoFactor: false);
            if (shared) await AddUser(conn, $"{p}-2", $"{p}@factor.test", null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await stores.Users.CreateAsync(new AuthUser
        {
            Id = $"{p}-1", Email = $"{p}@factor.test", NormalizedEmail = $"{p}@factor.test",
        });
        Task<DuendeMigrationReport> Run(bool dry = false, UsersMode mode = UsersMode.CreateOnly)
        {
            var options = RunOptions(source, mode);
            options.DryRun = dry;
            return NewEngine(stores).RunAsync(options);
        }
        void Warned(DuendeMigrationReport report)
        {
            var warning = Assert.Single(report.Warnings, w => w.StartsWith($"User {p}-1: cannot be found by email", StringComparison.Ordinal));
            Assert.Equal(
                $"User {p}-1: cannot be found by email, because their row in the target stores the address in lower case."
                + (shared ? $" That address belongs to user {p}-2, so first give one of them another address in the source." : "")
                + " Before cutover, run with UsersMode Upsert, which rewrites other users too; after cutover, correct the row by hand.",
                warning);
        }

        Warned(await Run(dry: true));
        Warned(await Run());
        Warned(await Run());

        if (!shared)
        {
            var repaired = await Run(mode: UsersMode.Upsert);
            Assert.Empty(repaired.Warnings);
            Assert.Equal($"{p}-1", (await stores.Users.FindByEmailAsync($"{p}@factor.test"))?.Id);
            Assert.Empty((await Run()).Warnings);
        }
        else
        {
            await using (var conn = new SqlConnection(source))
            {
                await conn.OpenAsync();
                await Exec(conn, $"UPDATE AspNetUsers SET Email = '{p}-new@factor.test', NormalizedEmail = '{p.ToUpperInvariant()}-NEW@FACTOR.TEST' WHERE Id = '{p}-2'");
            }

            await Run(mode: UsersMode.Upsert);
            Assert.Equal($"{p}-1", (await stores.Users.FindByEmailAsync($"{p}@factor.test"))?.Id);
            Assert.Equal($"{p}-2", (await stores.Users.FindByEmailAsync($"{p}-new@factor.test"))?.Id);
            Assert.DoesNotContain((await Run()).Warnings, w => w.Contains("lower case", StringComparison.Ordinal));
        }

        GC.KeepAlive(tableClients);
    }

    // The source has given the user another address since the row was stored, or someone else holds the row's.
    [Theory]
    [InlineData("shared-with-new", true)]
    [InlineData("shared-with-existing", true)]
    [InlineData("new-one-held-only-in-target", true)]
    [InlineData("old-one-reissued", true)]
    [InlineData("old-one-held-only-in-target", false)]
    public async Task A_lower_case_warning_names_only_a_holder_of_the_rows_address(string kind, bool moved)
    {
        var p = $"row-{kind}";
        var rowAddress = $"{p}-row@factor.test";
        var sourceAddress = moved ? $"{p}-new@factor.test" : rowAddress;
        var reissued = kind == "old-one-reissued";
        var source = await SeedAsync($"LowerHolder_{kind}".Replace('-', '_'), async conn =>
        {
            await AddUser(conn, $"{p}-1", sourceAddress, null, twoFactor: false);
            if (kind.StartsWith("shared-", StringComparison.Ordinal))
                await AddUser(conn, $"{p}-2", sourceAddress, null, twoFactor: false);
            if (reissued) await AddUser(conn, $"{p}-2", rowAddress, null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await stores.Users.CreateAsync(new AuthUser { Id = $"{p}-1", Email = rowAddress, NormalizedEmail = rowAddress });
        if (kind is "shared-with-existing" or "new-one-held-only-in-target") await CreateTargetUser(stores, $"{p}-2", sourceAddress);
        if (kind == "old-one-held-only-in-target") await CreateTargetUser(stores, $"{p}-2", rowAddress);
        Task<DuendeMigrationReport> Run(bool dry = false, UsersMode mode = UsersMode.CreateOnly)
        {
            var options = RunOptions(source, mode);
            options.DryRun = dry;
            return NewEngine(stores).RunAsync(options);
        }
        var detail = reissued ? $" That address belongs to user {p}-2."
            : moved ? " The address the source gives them is another user's, so first change it there."
            : $" That address belongs to user {p}-2, so first give one of them another address in the source.";
        foreach (var dry in new[] { true, false, false, true })
        {
            var warning = Assert.Single((await Run(dry)).Warnings, w => w.StartsWith($"User {p}-1: cannot be found by email", StringComparison.Ordinal));
            Assert.Equal(
                $"User {p}-1: cannot be found by email, because their row in the target stores the address in lower case."
                + detail
                + " Before cutover, run with UsersMode Upsert, which rewrites other users too; after cutover, correct the row by hand.",
                warning);
        }

        // Doing what the warning says makes the user findable.
        if (!reissued)
        {
            sourceAddress = $"{p}-own@factor.test";
            await using var conn = new SqlConnection(source);
            await conn.OpenAsync();
            await Exec(conn, $"UPDATE AspNetUsers SET Email = '{sourceAddress}', NormalizedEmail = '{sourceAddress.ToUpperInvariant()}' WHERE Id = '{p}-1'");
        }

        await Run(mode: UsersMode.Upsert);
        Assert.Equal($"{p}-1", (await stores.Users.FindByEmailAsync(sourceAddress))?.Id);
        Assert.Equal(reissued || !moved ? $"{p}-2" : null, (await stores.Users.FindByEmailAsync(rowAddress))?.Id);
        Assert.DoesNotContain((await Run()).Warnings, w => w.Contains("lower case", StringComparison.Ordinal));

        GC.KeepAlive(tableClients);
    }

    [Theory]
    [InlineData("error", false)]
    [InlineData("cancelled", false)]
    [InlineData("error", true)]
    public async Task A_create_that_fails_takes_back_factors_only_from_a_user_with_no_row(string failure, bool landed)
    {
        var id = $"failed-{failure}-{landed}".ToLowerInvariant();
        var source = await SeedAsync($"FailedCreate_{failure}_{landed}", conn => AddFactorUser(conn, id));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        using var cts = new CancellationTokenSource();
        var writes = 0;

        var failing = NewEngine(stores with
        {
            Mfa = Intercept.Wrap(stores.Mfa, (method, args) =>
            {
                if (method == nameof(IMfaStore.CreateCredentialAsync)) writes++;
                // As a real store does with a cancelled token.
                if (method == nameof(IMfaStore.DeleteCredentialAsync)) ((CancellationToken)args[^1]!).ThrowIfCancellationRequested();
            }),
            Users = Intercept.Wrap(stores.Users, (method, args) =>
            {
                if (method != nameof(IUserStore.CreateAsync)) return;
                if (landed) stores.Users.CreateAsync((AuthUser)args[0]!).GetAwaiter().GetResult();
                if (failure != "cancelled") throw new Stopped();
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }),
        });
        var report = await failing.RunAsync(RunOptions(source), cts.Token);

        Assert.Equal(3, writes);
        Assert.Contains(report.Errors, e => e.StartsWith("Users: ", StringComparison.Ordinal)
            && e.Contains(failure == "cancelled" ? "canceled" : "stopped here"));
        Assert.Equal(landed ? AllFactors : [], await FactorIds(stores.Mfa, id));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task Factors_stay_when_it_cannot_be_told_whether_the_row_was_written()
    {
        var source = await SeedAsync("UnknownCreate", conn => AddFactorUser(conn, "unknown-1"));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var tried = false;

        var report = await NewEngine(stores with
        {
            Users = Intercept.Wrap(stores.Users, (method, _) =>
            {
                if (method == nameof(IUserStore.GetAsync) && tried) throw new InvalidOperationException("the read failed too");
                if (method != nameof(IUserStore.CreateAsync)) return;
                tried = true;
                throw new Stopped();
            }),
        }).RunAsync(RunOptions(source));

        Assert.Contains("Users: stopped here", report.Errors);
        Assert.Equal(AllFactors, await FactorIds(stores.Mfa, "unknown-1"));

        GC.KeepAlive(tableClients);
    }

    // An upsert writes the source's row over the target's. Where that leaves unconfirmed an address the target had
    // confirmed, the record that its holder had the use of the account is written, and a later rerun keeps it, so
    // that an invitation sent afterwards removes no sign-in method.
    [Fact]
    public async Task An_upsert_that_unconfirms_an_address_records_that_it_had_been_confirmed()
    {
        var source = await SeedAsync("Unconfirms", async conn =>
        {
            await AddUser(conn, "was-confirmed", "was-confirmed@rerun.test", null, twoFactor: false);
            await AddUser(conn, "never-confirmed", "never-confirmed@rerun.test", null, twoFactor: false);
            await Exec(conn, "UPDATE AspNetUsers SET EmailConfirmed = 0 WHERE Id = 'never-confirmed';");
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await NewEngine(stores).RunAsync(RunOptions(source));
        await using (var conn = new SqlConnection(source))
        {
            await conn.OpenAsync();
            await Exec(conn, "UPDATE AspNetUsers SET EmailConfirmed = 0;");
        }

        foreach (var rerun in new[] { 1, 2 })
        {
            var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));
            Assert.Empty(report.Errors);

            var was = (await stores.Users.GetAsync("was-confirmed"))!;
            Assert.False(was.EmailConfirmed, $"rerun {rerun}");
            Assert.Contains(UserInviteOperations.ConfirmedByLinkAttribute, was.CustomAttributes.Keys);
            var never = (await stores.Users.GetAsync("never-confirmed"))!;
            Assert.DoesNotContain(UserInviteOperations.ConfirmedByLinkAttribute, never.CustomAttributes.Keys);
        }

        GC.KeepAlive(tableClients);
    }

    // The same write can take the address away too. What is recorded is the address the target had confirmed, which
    // is not the one the account is left with.
    [Fact]
    public async Task An_upsert_that_changes_a_confirmed_address_records_the_one_that_was_confirmed()
    {
        var source = await SeedAsync("Renames", async conn =>
        {
            await AddUser(conn, "renamed", "renamed@rerun.test", null, twoFactor: false);
            await AddUser(conn, "renamed-unconfirmed", "renamed-unconfirmed@rerun.test", null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await NewEngine(stores).RunAsync(RunOptions(source));
        await using (var conn = new SqlConnection(source))
        {
            await conn.OpenAsync();
            await Exec(conn, "UPDATE AspNetUsers SET Email = 'moved-' + Email, NormalizedEmail = 'MOVED-' + NormalizedEmail;");
            await Exec(conn, "UPDATE AspNetUsers SET EmailConfirmed = 0 WHERE Id = 'renamed-unconfirmed';");
        }

        foreach (var rerun in new[] { 1, 2 })
        {
            var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));
            Assert.Empty(report.Errors);

            foreach (var id in new[] { "renamed", "renamed-unconfirmed" })
            {
                var user = (await stores.Users.GetAsync(id))!;
                Assert.Equal($"moved-{id}@rerun.test", user.Email);
                Assert.Equal(
                    PasswordResetTokens.AddressHash($"{id}@rerun.test"),
                    user.CustomAttributes.GetValueOrDefault(UserInviteOperations.ConfirmedByLinkAttribute));
                Assert.False(UserInviteOperations.HasAccepted(user), $"{id}, rerun {rerun}");
            }
        }

        GC.KeepAlive(tableClients);
    }

    // A directory moved the account here, and nobody has proven the address since. The source knows nothing of that.
    [Theory]
    [InlineData("grace@held.test", true)]
    [InlineData("ada@held.test", false)]
    public async Task An_upsert_leaves_a_directorys_change_of_address_waiting_for_proof_unless_it_undoes_it(string inSource, bool waits)
    {
        var id = waits ? "held-moved" : "held-back";
        var source = await SeedAsync(id.Replace("-", ""), conn => AddUser(conn, id, $"{id}-{inSource}", null, twoFactor: false));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var held = new AuthUser
        {
            Id = id, Email = $"{id}-grace@held.test", NormalizedEmail = $"{id}-grace@held.test".ToUpperInvariant(), EmailConfirmed = true,
        };
        held.CustomAttributes[MovedAddress.Attribute] = PasswordResetTokens.AddressHash($"{id}-ada@held.test") + "|1";
        // Proven once before, ahead of this move.
        held.CustomAttributes[MovedAddress.ProvenAttribute] = "1000";
        await stores.Users.CreateAsync(held);

        var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Empty(report.Errors);
        var after = (await stores.Users.GetAsync(id))!;
        Assert.Equal($"{id}-{inSource}", after.Email);
        Assert.Equal(waits, MovedAddress.IsMarked(after));
        // The record of the last proof stays with the account, and is written anew where this write is the proof.
        Assert.Equal(waits, MovedAddress.ProvenAt(after) == 1000);
        Assert.True(MovedAddress.ProvenAt(after) >= 1000);

        GC.KeepAlive(tableClients);
    }

    // A record of the address the account ends up with is not written over by one of the address it leaves.
    [Fact]
    public async Task An_upsert_keeps_the_record_of_the_address_the_account_ends_up_with()
    {
        var source = await SeedAsync("KeepsRecord", async conn =>
        {
            await AddUser(conn, "kept", "kept@rerun.test", null, twoFactor: false);
            await AddUser(conn, "kept-unconfirmed", "kept-unconfirmed@rerun.test", null, twoFactor: false);
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await NewEngine(stores).RunAsync(RunOptions(source));
        var ids = new[] { "kept", "kept-unconfirmed" };
        foreach (var id in ids)
        {
            var user = (await stores.Users.GetAsync(id))!;
            user.CustomAttributes[UserInviteOperations.ConfirmedByLinkAttribute] =
                PasswordResetTokens.AddressHash($"moved-{id}@rerun.test");
            await stores.Users.UpdateAsync(user);
        }
        await using (var conn = new SqlConnection(source))
        {
            await conn.OpenAsync();
            await Exec(conn, "UPDATE AspNetUsers SET Email = 'moved-' + Email, NormalizedEmail = 'MOVED-' + NormalizedEmail;");
            await Exec(conn, "UPDATE AspNetUsers SET EmailConfirmed = 0 WHERE Id = 'kept-unconfirmed';");
        }

        foreach (var rerun in new[] { 1, 2 })
        {
            var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));
            Assert.Empty(report.Errors);

            foreach (var id in ids)
                Assert.True(UserInviteOperations.HasAccepted((await stores.Users.GetAsync(id))!), $"{id}, rerun {rerun}");
        }

        GC.KeepAlive(tableClients);
    }
}
