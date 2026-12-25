using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Migration;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// What the source's two-factor flag decides: whether its authenticator key and recovery codes are factors
/// here, and what a rerun may do to somebody who has since enrolled one here.
/// </summary>
public class DuendeMigrationTwoFactorTests(DuendeMigrationArchetypeFixture fixture)
    : IClassFixture<DuendeMigrationArchetypeFixture>
{
    private const string Id = "mig-user";
    private const string Email = "mig@test.com";
    private const string Password = "Test1234!";

    [Theory]
    [InlineData("new", UsersMode.CreateOnly)]
    [InlineData("new", UsersMode.Upsert)]
    [InlineData("already-there", UsersMode.CreateOnly)]
    [InlineData("already-there", UsersMode.Upsert)]
    public async Task With_two_factor_off_in_the_source_the_key_and_recovery_codes_are_not_factors(
        string user, UsersMode mode)
    {
        await using var factory = await HostAsync();
        var source = await SourceAsync($"TwoFactorOff_{user.Replace('-', '_')}_{mode}", twoFactor: false);
        // Somebody the target already holds, under the id the source knows them by.
        if (user == "already-there")
            await factory.UserStore.CreateAsync(new AuthUser { Id = Id, Email = Email, NormalizedEmail = Email.ToUpperInvariant() });

        var report = await MigrateAsync(factory, source, mode);

        Assert.Empty(report.Errors);
        Assert.Equal(0, report.MfaCredentialsCreated);
        Assert.Empty(await factory.MfaStore.GetCredentialsAsync(Id));
        Assert.False((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
    }

    [Fact]
    public async Task With_two_factor_on_in_the_source_the_key_and_recovery_codes_are_copied()
    {
        await using var factory = await HostAsync();
        var source = await SourceAsync("TwoFactorOn", twoFactor: true);

        var report = await MigrateAsync(factory, source, UsersMode.CreateOnly);

        Assert.Empty(report.Errors);
        Assert.Equal(3, report.MfaCredentialsCreated);
        Assert.True((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
    }

    [Fact]
    public async Task An_upsert_rerun_leaves_mfa_on_for_somebody_who_enrolled_a_factor_here()
    {
        await using var factory = await HostAsync();
        var source = await SourceAsync("EnrolledHere", twoFactor: false, keyed: false);
        await MigrateAsync(factory, source, UsersMode.CreateOnly);
        await EnrolAuthenticatorAsync(factory);
        Assert.True((await factory.UserStore.GetAsync(Id))!.MfaEnabled);

        var report = await MigrateAsync(factory, source, UsersMode.Upsert);

        Assert.Empty(report.Errors);
        Assert.Equal(1, report.UsersUpdated);
        Assert.True((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
        // So a password alone is still asked for the factor, and is given nothing to enrol another with.
        var login = await LoginAsync(factory.CreateClient());
        Assert.True(login.TryGetProperty("mfaRequired", out var required) && required.GetBoolean(), login.GetRawText());
    }

    [Fact]
    public async Task An_upsert_rerun_leaves_mfa_on_when_two_factor_was_turned_off_in_the_source_since()
    {
        await using var factory = await HostAsync();
        var source = await SourceAsync("TurnedOffSince", twoFactor: true);
        await MigrateAsync(factory, source, UsersMode.CreateOnly);
        await using (var conn = new SqlConnection(source))
        {
            await conn.OpenAsync();
            await ExecAsync(conn, "UPDATE dbo.AspNetUsers SET TwoFactorEnabled = 0;");
        }

        var report = await MigrateAsync(factory, source, UsersMode.Upsert);

        Assert.Empty(report.Errors);
        Assert.True((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
    }

    [Fact]
    public async Task A_key_an_earlier_run_wrote_ahead_of_a_row_it_never_made_is_taken_away_with_two_factor_off()
    {
        await using var factory = await HostAsync();
        var source = await SourceAsync("LeftAheadOfTheRow", twoFactor: false);
        await factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = "duende-totp",
            UserId = Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = "secret",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var report = await MigrateAsync(factory, source, UsersMode.CreateOnly);

        Assert.Empty(report.Errors);
        Assert.Empty(await factory.MfaStore.GetCredentialsAsync(Id));
        Assert.False((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("unfinished-setup")]
    [InlineData("off-already")]
    public async Task An_upsert_rerun_turns_nothing_on(string held)
    {
        await using var factory = await HostAsync();
        var source = await SourceAsync($"NothingTurnedOn_{held.Replace('-', '_')}", twoFactor: false);
        await MigrateAsync(factory, source, UsersMode.CreateOnly);
        if (held != "nothing")
            await factory.MfaStore.CreateCredentialAsync(new MfaCredential
            {
                Id = "here",
                UserId = Id,
                Type = MfaCredentialType.Totp,
                // The name an enrolment carries until it is confirmed.
                Name = held == "unfinished-setup" ? "TOTP (pending)" : "Authenticator app",
                SecretProtected = "secret",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        // "off-already" is an account an earlier rerun left this way: it stays so, for an admin to reset.
        var user = (await factory.UserStore.GetAsync(Id))!;
        user.MfaEnabled = held != "off-already";
        await factory.UserStore.UpdateAsync(user);

        var report = await MigrateAsync(factory, source, UsersMode.Upsert);

        Assert.Empty(report.Errors);
        Assert.False((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
    }

    /// <summary>What "What an Upsert rerun overwrites" in docs/migration.md says of an MFA reset.</summary>
    [Fact]
    public async Task An_upsert_rerun_brings_back_the_factors_that_were_reset_here()
    {
        await using var factory = await HostAsync();
        var source = await SourceAsync("ResetThenUpsert", twoFactor: true);
        await MigrateAsync(factory, source, UsersMode.CreateOnly);
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.OK, await UseRecoveryCodeAsync(client, "AAAA-1111"));
        Assert.Equal(HttpStatusCode.Unauthorized, await UseRecoveryCodeAsync(client, "AAAA-1111"));
        await ResetMfaAsync(factory);

        var report = await MigrateAsync(factory, source, UsersMode.Upsert);

        Assert.Empty(report.Errors);
        Assert.True((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
        Assert.Equal(["duende-rc-0", "duende-rc-1", "duende-totp"],
            (await factory.MfaStore.GetCredentialsAsync(Id)).Select(c => c.Id).Order(StringComparer.Ordinal));
        // The code used before the reset is good again.
        Assert.Equal(HttpStatusCode.OK,
            await UseRecoveryCodeAsync(factory.CreateClient(new() { AllowAutoRedirect = false }), "AAAA-1111"));
    }

    [Fact]
    public async Task A_create_only_rerun_after_a_reset_writes_the_factors_with_mfa_off()
    {
        await using var factory = await HostAsync();
        var source = await SourceAsync("ResetThenCreateOnly", twoFactor: true);
        await MigrateAsync(factory, source, UsersMode.CreateOnly);
        await ResetMfaAsync(factory);

        var report = await MigrateAsync(factory, source, UsersMode.CreateOnly);

        Assert.Empty(report.Errors);
        Assert.False((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
        Assert.Equal(3, (await factory.MfaStore.GetCredentialsAsync(Id)).Count);
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-MFA-Setup-Token", (await LoginAsync(client)).GetProperty("setupToken").GetString());
        var setup = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        Assert.Equal(HttpStatusCode.Conflict, setup.StatusCode);
        Assert.Contains("totp_already_enrolled", await setup.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // A second reset removes them again.
        await ResetMfaAsync(factory);
        Assert.Empty(await factory.MfaStore.GetCredentialsAsync(Id));
    }

    // ----- helpers -----

    private static async Task<HttpStatusCode> UseRecoveryCodeAsync(HttpClient client, string code)
    {
        var challengeId = (await LoginAsync(client)).GetProperty("challengeId").GetString();
        return (await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "recovery", code }))
            .StatusCode;
    }

    /// <summary>An administrator's reset of the user's MFA.</summary>
    private static async Task ResetMfaAsync(AuthagonalTestFactory factory)
    {
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/profile/{Id}/mfa/");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
        Assert.False((await factory.UserStore.GetAsync(Id))!.MfaEnabled);
        Assert.Empty(await factory.MfaStore.GetCredentialsAsync(Id));
    }

    private static async Task<AuthagonalTestFactory> HostAsync()
    {
        var factory = new AuthagonalTestFactory();
        await factory.SeedTestDataAsync();
        var client = (await factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.MfaPolicy = MfaPolicy.Required;
        await factory.ClientStore.UpsertAsync(client);
        return factory;
    }

    /// <summary>A source with one user, with an authenticator key and two recovery codes unless not keyed.</summary>
    private async Task<string> SourceAsync(string database, bool twoFactor, bool keyed = true)
    {
        await using (var admin = new SqlConnection(fixture.Sql.GetConnectionString()))
        {
            await admin.OpenAsync();
            await ExecAsync(admin, $"IF DB_ID(N'{database}') IS NULL CREATE DATABASE [{database}];");
        }
        var connectionString = new SqlConnectionStringBuilder(fixture.Sql.GetConnectionString())
            { InitialCatalog = database }.ConnectionString;

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await ExecAsync(conn, """
            CREATE TABLE dbo.AspNetUsers (
                Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
                NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
                SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
                LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int);
            CREATE TABLE dbo.AspNetUserTokens (
                UserId nvarchar(256), LoginProvider nvarchar(128), Name nvarchar(128), Value nvarchar(max));
            """);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO dbo.AspNetUsers VALUES
                (@id, @email, @email, UPPER(@email), 1, @hash, 'source-stamp', NULL, @twoFactor, NULL, 1, 0);
            INSERT INTO dbo.AspNetUserTokens
                SELECT @id, '[AspNetUserStore]', n, v
                FROM (VALUES ('AuthenticatorKey', 'JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP'),
                             ('RecoveryCodes', 'AAAA-1111;BBBB-2222')) AS t(n, v)
                WHERE @keyed = 1;
            """;
        cmd.Parameters.AddWithValue("@keyed", keyed);
        cmd.Parameters.AddWithValue("@id", Id);
        cmd.Parameters.AddWithValue("@email", Email);
        cmd.Parameters.AddWithValue("@hash", BCrypt.Net.BCrypt.HashPassword(Password));
        cmd.Parameters.AddWithValue("@twoFactor", twoFactor);
        await cmd.ExecuteNonQueryAsync();
        return connectionString;
    }

    private static async Task ExecAsync(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The real engine, writing into the stores the host signs people in from. The in-memory user store writes
    /// over an existing id where the real stores refuse it, which is what a rerun meets, so this one refuses too.
    /// </summary>
    private static Task<DuendeMigrationReport> MigrateAsync(
        AuthagonalTestFactory factory, string source, UsersMode mode) =>
        new DuendeMigrationEngine(
                new DuendeMigrationStores
                {
                    Users = DuendeMigrationArchetypeTests.Intercept.Wrap<IUserStore>(factory.UserStore, (method, args) =>
                    {
                        if (method == nameof(IUserStore.CreateAsync)
                            && factory.UserStore.GetAsync(((AuthUser)args[0]!).Id).GetAwaiter().GetResult() is not null)
                            throw new InvalidOperationException("a user with this id exists");
                    }),
                    Roles = factory.RoleStore,
                    Scopes = factory.ScopeStore,
                    Clients = factory.ClientStore,
                    Mfa = factory.MfaStore,
                    SamlProviders = factory.SamlProviderStore,
                    OidcProviders = factory.OidcProviderStore,
                    SsoDomains = factory.SsoDomainStore,
                    Grants = factory.GrantStore,
                },
                new PlaintextSecretProvider(), CheapHasher.RecoveryCodes(), NullLogger<DuendeMigrationEngine>.Instance)
            .RunAsync(new DuendeMigrationOptions
            {
                Enabled = true,
                UsersMode = mode,
                Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = source },
            });

    private static async Task<JsonElement> LoginAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = Email, password = Password });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>The user enrols an authenticator app at sign-in, as the Required policy has them do.</summary>
    private static async Task EnrolAuthenticatorAsync(AuthagonalTestFactory factory)
    {
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-MFA-Setup-Token", (await LoginAsync(client)).GetProperty("setupToken").GetString());
        var setup = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        setup.EnsureSuccessStatusCode();
        var setupToken = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var credential = (await factory.MfaStore.GetCredentialAsync(Id, setupToken))!;
        var secret = Convert.FromBase64String(credential.SecretProtected!);
        var code = factory.Services.GetRequiredService<TotpService>().GenerateCode(secret);
        (await client.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new { setupToken, code })).EnsureSuccessStatusCode();
    }
}
