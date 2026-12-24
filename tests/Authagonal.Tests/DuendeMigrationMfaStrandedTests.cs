using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Migration;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// The migration keeps TwoFactorEnabled as MfaEnabled even when no credential can be carried over; such a
/// user enrols a factor at the next sign-in.
/// </summary>
public class DuendeMigrationMfaStrandedTests(DuendeMigrationArchetypeFixture fixture, ITestOutputHelper output)
    : IClassFixture<DuendeMigrationArchetypeFixture>
{
    private const string Password = "Test1234!";

    private const string UsersDdl = """
        CREATE TABLE dbo.AspNetUsers (
            Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
            NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
            SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
            LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int);
        """;

    private const string TokensDdl =
        "CREATE TABLE dbo.AspNetUserTokens (UserId nvarchar(256), LoginProvider nvarchar(128), Name nvarchar(128), Value nvarchar(max));";

    [Theory]
    [InlineData("no-token-row")]        // AspNetUserTokens exists, no AuthenticatorKey row for the user
    [InlineData("undecodable-key")]     // AuthenticatorKey = '!!!', no RecoveryCodes row
    [InlineData("no-tokens-table")]     // source has no AspNetUserTokens table at all
    public async Task A_migrated_two_factor_user_without_credentials_keeps_MfaEnabled_and_enrols_at_login(string scenario)
    {
        var dbName = "MfaStranded_" + scenario.Replace('-', '_');
        await using (var admin = new SqlConnection(fixture.Sql.GetConnectionString()))
        {
            await admin.OpenAsync();
            await Exec(admin, $"IF DB_ID(N'{dbName}') IS NULL CREATE DATABASE [{dbName}];");
        }
        var csb = new SqlConnectionStringBuilder(fixture.Sql.GetConnectionString()) { InitialCatalog = dbName };

        await using var factory = new AuthagonalTestFactory();
        await factory.SeedTestDataAsync();
        var bcryptHash = BCrypt.Net.BCrypt.HashPassword(Password);

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, UsersDdl);
            if (scenario != "no-tokens-table") await Exec(conn, TokensDdl);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO dbo.AspNetUsers (Id, UserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp,
                    PhoneNumber, TwoFactorEnabled, LockoutEnd, LockoutEnabled, AccessFailedCount)
                VALUES ('mig-2fa', 'mig2fa@test.com', 'mig2fa@test.com', 'MIG2FA@TEST.COM', 1, @hash, 'stamp', NULL, 1, NULL, 1, 0);
                """;
            cmd.Parameters.AddWithValue("@hash", bcryptHash);
            await cmd.ExecuteNonQueryAsync();
            if (scenario == "undecodable-key")
            {
                await Exec(conn, "INSERT INTO dbo.AspNetUserTokens (UserId, LoginProvider, Name, Value) VALUES ('mig-2fa','[AspNetUserStore]','AuthenticatorKey','!!!');");
            }
        }

        // Real engine, writing into the same in-memory stores the test host serves login from.
        var stores = new DuendeMigrationStores
        {
            Users = factory.UserStore,
            Roles = factory.RoleStore,
            Scopes = factory.ScopeStore,
            Clients = factory.ClientStore,
            Mfa = factory.MfaStore,
            SamlProviders = factory.SamlProviderStore,
            OidcProviders = factory.OidcProviderStore,
            SsoDomains = factory.SsoDomainStore,
            Grants = factory.GrantStore,
        };
        var engine = new DuendeMigrationEngine(stores, new PlaintextSecretProvider(), CheapHasher.RecoveryCodes(),
            NullLogger<DuendeMigrationEngine>.Instance);
        var report = await engine.RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        output.WriteLine($"[{scenario}] Errors=[{string.Join(" | ", report.Errors)}]");
        output.WriteLine($"[{scenario}] Warnings=[{string.Join(" | ", report.Warnings)}]");
        output.WriteLine($"[{scenario}] UsersCreated={report.UsersCreated} MfaCredentialsCreated={report.MfaCredentialsCreated}");
        Assert.Empty(report.Errors);
        Assert.Equal(1, report.UsersCreated);

        var user = await factory.UserStore.GetAsync("mig-2fa");
        Assert.NotNull(user);
        var creds = await factory.MfaStore.GetCredentialsAsync("mig-2fa");
        output.WriteLine($"[{scenario}] MfaEnabled={user!.MfaEnabled} credentials={creds.Count}");

        // Invariant 2: password login must not return mfaRequired with an empty methods list.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = "mig2fa@test.com", password = Password });
        var body = await response.Content.ReadAsStringAsync();
        output.WriteLine($"[{scenario}] login -> {(int)response.StatusCode} {body}");
        response.EnsureSuccessStatusCode();
        var json = JsonDocument.Parse(body).RootElement;
        if (json.TryGetProperty("mfaRequired", out var req) && req.GetBoolean())
        {
            Assert.True(json.GetProperty("methods").GetArrayLength() > 0,
                $"[{scenario}] login returned mfaRequired with an empty methods list: {body}");
        }

        // MfaEnabled stays as migrated; with no credential, the sign-in asks the user to enrol one.
        Assert.True(user.MfaEnabled);
        Assert.Empty(creds);
        Assert.True(json.TryGetProperty("mfaSetupRequired", out var setup) && setup.GetBoolean(),
            $"[{scenario}] login did not start MFA setup: {body}");

        // The operator is told which accounts came across without a factor.
        Assert.Contains(report.Warnings, w => w.Contains("mig-2fa") && w.Contains("no MFA credential"));
    }

    private static async Task Exec(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
