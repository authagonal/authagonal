using System.Net;
using System.Reflection;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Migration;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>A migrated user's factors are in the target before the row that asks for them.</summary>
public partial class DuendeMigrationArchetypeTests
{
    private static readonly string[] AllFactors = ["duende-rc-0", "duende-rc-1", "duende-totp"];

    private async Task<string> SeedAsync(string database, Func<SqlConnection, Task> seed)
    {
        var csb = await CreateDatabaseAsync(database);
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync();
        await Exec(conn, PdfShapedUsersDdl);
        await Exec(conn, KeyedByUserIdDdl);
        await seed(conn);
        return csb.ConnectionString;
    }

    private static DuendeMigrationOptions RunOptions(string source, UsersMode mode = UsersMode.CreateOnly) => new()
    {
        Enabled = true,
        UsersMode = mode,
        MaxDegreeOfParallelism = 1,
        Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = source },
    };

    private static Task AddFactorUser(SqlConnection conn, string id, string? email = null) =>
        AddFactorUser(conn, id, email ?? $"{id}@factor.test", TotpService.Base32Encode(TotpSecret));

    private static async Task AddFactorUser(SqlConnection conn, string id, string email, string authenticatorKey)
    {
        await AddUser(conn, id, email, null, twoFactor: true);
        await AddKeyedRows(conn, id, authenticatorKey);
    }

    private static async Task<string[]> FactorIds(IMfaStore mfa, string userId) =>
        (await mfa.GetCredentialsAsync(userId)).Select(c => c.Id).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Runs <paramref name="before"/> ahead of every call on a store.</summary>
    public class Intercept : DispatchProxy
    {
        private object _inner = null!;
        private Action<string, object?[]> _before = null!;

        public static T Wrap<T>(T inner, Action<string, object?[]> before) where T : class
        {
            var proxy = Create<T, Intercept>();
            ((Intercept)(object)proxy)._inner = inner;
            ((Intercept)(object)proxy)._before = before;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _before(targetMethod!.Name, args!);
            return targetMethod.Invoke(_inner, args);
        }
    }

    private sealed class Stopped() : Exception("stopped here");

    private sealed class FailingSecretProvider : ISecretProvider
    {
        public Task<string> ProtectAsync(string name, string plaintext, CancellationToken ct = default) =>
            throw new InvalidOperationException("the vault is unavailable");

        public Task<string> ResolveAsync(string secretReference, CancellationToken ct = default) =>
            Task.FromResult(secretReference);
    }

    private static DuendeMigrationEngine FailingProtect(DuendeMigrationStores stores) => new(
        stores, new FailingSecretProvider(), CheapHasher.RecoveryCodes(), NullLogger<DuendeMigrationEngine>.Instance);

    [Theory]
    [InlineData("protect")]
    [InlineData("write")]
    public async Task A_user_whose_factor_cannot_be_stored_is_not_written_and_a_rerun_completes_them(string fails)
    {
        var id = $"order-{fails}";
        var source = await SeedAsync($"FactorFails_{fails}", conn => AddFactorUser(conn, id));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);

        var failing = fails == "protect"
            ? FailingProtect(stores)
            : NewEngine(stores with
            {
                Mfa = Intercept.Wrap(stores.Mfa, (method, _) =>
                {
                    if (method == nameof(IMfaStore.CreateCredentialAsync)) throw new Stopped();
                }),
            });
        var first = await failing.RunAsync(RunOptions(source));

        Assert.Null(await stores.Users.GetAsync(id));
        Assert.Contains(first.Errors, e => e.StartsWith("Users: ", StringComparison.Ordinal));

        var second = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Empty(second.Errors);
        Assert.True((await stores.Users.GetAsync(id))!.MfaEnabled);
        Assert.Equal(AllFactors, await FactorIds(stores.Mfa, id));
        Assert.Equal((1, 3), (second.UsersCreated, second.MfaCredentialsCreated));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task A_password_cannot_enrol_a_new_factor_while_the_source_one_is_still_to_be_copied()
    {
        const string password = "Pw-factor-9!";
        var csb = await CreateDatabaseAsync("FactorLogin");
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            await Exec(conn, KeyedByUserIdDdl);
            await AddUser(conn, "factor-login", "factor-login@test.com", BCrypt.Net.BCrypt.HashPassword(password), twoFactor: true);
            await AddKeyedRows(conn, "factor-login", TotpService.Base32Encode(TotpSecret));
        }

        await using var factory = new AuthagonalTestFactory();
        await factory.SeedTestDataAsync();
        var stores = new DuendeMigrationStores
        {
            Users = factory.UserStore, Roles = factory.RoleStore, Scopes = factory.ScopeStore,
            Clients = factory.ClientStore, Mfa = factory.MfaStore, SamlProviders = factory.SamlProviderStore,
            OidcProviders = factory.OidcProviderStore, SsoDomains = factory.SsoDomainStore, Grants = factory.GrantStore,
        };
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        Task<HttpResponseMessage> SignIn() =>
            client.PostAsJsonAsync("/api/auth/login", new { email = "factor-login@test.com", password });

        await FailingProtect(stores).RunAsync(RunOptions(csb.ConnectionString));
        var during = await SignIn();
        var duringBody = await during.Content.ReadAsStringAsync();
        Assert.True(during.StatusCode == HttpStatusCode.Unauthorized, $"{(int)during.StatusCode} {duringBody}");

        var rerun = await NewEngine(stores).RunAsync(RunOptions(csb.ConnectionString));
        Assert.Empty(rerun.Errors);
        var after = await (await SignIn()).Content.ReadAsStringAsync();
        Assert.Contains("\"mfaRequired\":true", after);
        Assert.Contains("totp", after);
    }

    [Fact]
    public async Task Every_new_row_is_written_after_its_factors()
    {
        var source = await SeedAsync("FactorOrder", async conn =>
        {
            foreach (var i in Enumerable.Range(1, 5))
                await AddFactorUser(conn, $"order-{i}");
        });
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var heldAtCreate = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var options = RunOptions(source);
        options.MaxDegreeOfParallelism = 8;

        var report = await NewEngine(stores with
        {
            Users = Intercept.Wrap(stores.Users, (method, args) =>
            {
                if (method == nameof(IUserStore.CreateAsync) && args[0] is AuthUser user)
                    heldAtCreate[user.Id] = stores.Mfa.GetCredentialsAsync(user.Id).GetAwaiter().GetResult().Count;
            }),
        }).RunAsync(options);

        Assert.Empty(report.Errors);
        Assert.Equal(5, heldAtCreate.Count);
        Assert.All(heldAtCreate, held => Assert.Equal(3, held.Value));
        Assert.Equal((5, 15, 0), (report.UsersCreated, report.MfaCredentialsCreated, report.MfaUsersSkipped));

        GC.KeepAlive(tableClients);
    }

    [Theory]
    [InlineData("before-first-credential")]
    [InlineData("between-credentials")]
    [InlineData("between-credential-and-row")]
    [InlineData("after-row")]
    public async Task A_run_stopped_partway_through_a_user_is_finished_by_the_next(string point)
    {
        var id = $"stop-{point}";
        var source = await SeedAsync($"Stop_{point.Replace('-', '_')}", conn => AddFactorUser(conn, id));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var writes = 0;

        var first = await NewEngine(stores with
        {
            Mfa = Intercept.Wrap(stores.Mfa, (method, _) =>
            {
                // A stopped run takes nothing back.
                if (method == nameof(IMfaStore.DeleteCredentialAsync)) throw new Stopped();
                if (method != nameof(IMfaStore.CreateCredentialAsync)) return;
                writes++;
                if ((point == "before-first-credential" && writes == 1) || (point == "between-credentials" && writes == 2))
                    throw new Stopped();
            }),
            Users = Intercept.Wrap(stores.Users, (method, args) =>
            {
                if (method != nameof(IUserStore.CreateAsync)) return;
                if (point == "after-row")
                    stores.Users.CreateAsync((AuthUser)args[0]!).GetAwaiter().GetResult();
                if (point is "between-credential-and-row" or "after-row")
                    throw new Stopped();
            }),
        }).RunAsync(RunOptions(source));

        Assert.Contains("Users: stopped here", first.Errors);
        // Whatever is visible has every factor.
        if (await stores.Users.GetAsync(id) is not null)
            Assert.Equal(AllFactors, await FactorIds(stores.Mfa, id));

        var second = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Empty(second.Errors);
        Assert.True((await stores.Users.GetAsync(id))!.MfaEnabled);
        Assert.Equal(AllFactors, await FactorIds(stores.Mfa, id));
        Assert.Single(await stores.Mfa.GetCredentialsAsync(id), c => c.Type == MfaCredentialType.Totp);

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task A_rerun_drops_what_a_stopped_run_copied_and_the_source_no_longer_holds()
    {
        var source = await SeedAsync("StaleFactor", conn => AddFactorUser(conn, "stale-1"));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await NewEngine(stores with
        {
            Mfa = Intercept.Wrap(stores.Mfa, (method, _) =>
            {
                // A stopped run takes nothing back.
                if (method == nameof(IMfaStore.DeleteCredentialAsync)) throw new Stopped();
            }),
            Users = Intercept.Wrap(stores.Users, (method, _) =>
            {
                if (method == nameof(IUserStore.CreateAsync)) throw new Stopped();
            }),
        }).RunAsync(RunOptions(source));
        Assert.Equal(AllFactors, await FactorIds(stores.Mfa, "stale-1"));
        await using (var conn = new SqlConnection(source))
        {
            await conn.OpenAsync();
            await Exec(conn, "DELETE FROM AspNetUserTokens WHERE Name = 'AuthenticatorKey';");
            await Exec(conn, "UPDATE AspNetUserTokens SET Value = 'CCCC-3333' WHERE Name = 'RecoveryCodes';");
        }

        var second = await NewEngine(stores).RunAsync(RunOptions(source));

        Assert.Empty(second.Errors);
        Assert.Equal(["duende-rc-0"], await FactorIds(stores.Mfa, "stale-1"));

        GC.KeepAlive(tableClients);
    }

    [Theory]
    [InlineData(UsersMode.CreateOnly)]
    [InlineData(UsersMode.Upsert)]
    public async Task A_refused_row_takes_the_factors_it_wrote_with_it_and_no_others(UsersMode mode)
    {
        var id = $"refused-{mode}";
        var email = $"refused-{mode}@factor.test";
        var source = await SeedAsync($"RefusedFactor{mode}", conn => AddFactorUser(conn, id, email));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await stores.Users.CreateAsync(new AuthUser { Id = $"holder-{mode}", Email = email, NormalizedEmail = email.ToUpperInvariant() });
        await stores.Mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = "their-own", UserId = id, Type = MfaCredentialType.Totp, Name = "kept", SecretProtected = "x", CreatedAt = DateTimeOffset.UtcNow,
        });
        var writes = 0;

        var report = await NewEngine(stores with
        {
            Mfa = Intercept.Wrap(stores.Mfa, (method, _) =>
            {
                if (method == nameof(IMfaStore.CreateCredentialAsync)) writes++;
            }),
        }).RunAsync(RunOptions(source, mode));

        Assert.Empty(report.Errors);
        Assert.Null(await stores.Users.GetAsync(id));
        Assert.True(writes > 0, "the factors go in ahead of the row");
        Assert.Equal(["their-own"], await FactorIds(stores.Mfa, id));
        Assert.Equal(0, report.MfaCredentialsCreated);

        GC.KeepAlive(tableClients);
    }

    private static Task CreateTargetUser(DuendeMigrationStores stores, string id, string email, bool mfa = false) =>
        stores.Users.CreateAsync(new AuthUser { Id = id, Email = email, NormalizedEmail = email.ToUpperInvariant(), MfaEnabled = mfa });

    [Fact]
    public async Task An_upsert_that_turns_mfa_on_writes_the_factors_first()
    {
        var source = await SeedAsync("UpsertOn", conn => AddFactorUser(conn, "on-1"));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, "on-1", "on-1@factor.test");

        var first = await FailingProtect(stores).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Contains(first.Errors, e => e.StartsWith("Users: ", StringComparison.Ordinal));
        Assert.False((await stores.Users.GetAsync("on-1"))!.MfaEnabled);

        var heldAtUpdate = -1;
        var second = await NewEngine(stores with
        {
            Users = Intercept.Wrap(stores.Users, (method, _) =>
            {
                if (method == nameof(IUserStore.UpdateAsync))
                    heldAtUpdate = stores.Mfa.GetCredentialsAsync("on-1").GetAwaiter().GetResult().Count;
            }),
        }).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Empty(second.Errors);
        Assert.Equal(3, heldAtUpdate);
        Assert.True((await stores.Users.GetAsync("on-1"))!.MfaEnabled);
        Assert.Equal((1, 3, 0), (second.UsersUpdated, second.MfaCredentialsCreated, second.MfaUsersSkipped));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task An_upsert_stopped_between_two_factors_is_finished_before_mfa_is_turned_on()
    {
        var source = await SeedAsync("UpsertStopped", conn => AddFactorUser(conn, "on-2"));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, "on-2", "on-2@factor.test");
        var writes = 0;
        await NewEngine(stores with
        {
            Mfa = Intercept.Wrap(stores.Mfa, (method, _) =>
            {
                if (method == nameof(IMfaStore.CreateCredentialAsync) && ++writes == 2) throw new Stopped();
            }),
        }).RunAsync(RunOptions(source, UsersMode.Upsert));
        Assert.False((await stores.Users.GetAsync("on-2"))!.MfaEnabled);

        var second = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Empty(second.Errors);
        Assert.True((await stores.Users.GetAsync("on-2"))!.MfaEnabled);
        Assert.Equal(AllFactors, await FactorIds(stores.Mfa, "on-2"));

        GC.KeepAlive(tableClients);
    }
}
