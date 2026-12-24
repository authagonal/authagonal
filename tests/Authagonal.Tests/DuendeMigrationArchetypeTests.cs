using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Migration;
using Authagonal.Server.Services; // PasswordHasher, TotpService, RecoveryCodeService, PlaintextSecretProvider
using Authagonal.Tests.Infrastructure;
using Authagonal.Protocol.Services; // IClientSecretVerifier
using Azure.Data.Tables;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.Azurite;
using Testcontainers.MsSql;

namespace Authagonal.Tests;

/// <summary>
/// End-to-end proof that migrated users can actually authenticate: seeds a Duende-shaped SQL DB with
/// the prod archetypes (bcrypt / ASP.NET-Identity-v3 / null-hash SSO / pipe-id / 64-hex legacy-id /
/// TOTP+recovery / Google login / api_auth SHA512 secret), runs the REAL migration into Table storage,
/// then asserts the login-critical invariants hold against the Authagonal stores.
/// </summary>
public sealed class DuendeMigrationArchetypeFixture : IAsyncLifetime
{
    public MsSqlContainer Sql { get; } = new MsSqlBuilder().Build();
    public AzuriteContainer Azurite { get; } =
        new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest").Build();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(Sql.StartAsync(), Azurite.StartAsync());
    }

    public async Task DisposeAsync()
    {
        await Sql.DisposeAsync().AsTask();
        await Azurite.DisposeAsync().AsTask();
    }
}

public partial class DuendeMigrationArchetypeTests(DuendeMigrationArchetypeFixture fixture)
    : IClassFixture<DuendeMigrationArchetypeFixture>
{
    // Known plaintext credentials for the seeded archetypes.
    private const string BcryptPassword = "Pw-bcrypt-9!";
    private const string V3Password = "Pw-v3-9!";
    private const string ApiAuthSecret = "api-auth-secret-value";

    private const string PipeId = "samlp|acme|joe@acme.com";
    private const string HexId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"; // 64 chars

    private static readonly byte[] TotpSecret = RandomNumberGenerator.GetBytes(20);

    [Fact]
    public async Task Migrates_prod_archetypes_and_login_invariants_hold()
    {
        await SeedDuendeAsync(fixture.Sql.GetConnectionString());

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        // A recording provider, so the test can tell "protected" from "written through".
        var secrets = new RecordingSecretProvider();
        var engine = new DuendeMigrationEngine(
            stores, secrets, CheapHasher.RecoveryCodes(),
            NullLogger<DuendeMigrationEngine>.Instance);

        var report = await engine.RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            // Requested but not assertable, so the pass must refuse rather than write rows that look
            // migrated and are permanently unredeemable.
            MigrateRefreshTokens = true,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = fixture.Sql.GetConnectionString() },
        });

        Assert.Empty(report.Errors);
        Assert.Equal(6, report.UsersCreated);
        Assert.Empty(report.InvalidUserIds);
        // A vanilla Duende schema has none of the optional user-state columns; nothing to report, no warning.
        Assert.Empty(report.UserStateColumns);

        var hasher = CheapHasher.Password();

        // 1. bcrypt archetype — hash migrated verbatim, verifies (and would rehash on login).
        var bcryptUser = await stores.Users.GetAsync("u-bcrypt");
        Assert.NotNull(bcryptUser);
        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, hasher.VerifyPassword(BcryptPassword, bcryptUser!.PasswordHash!));
        // claim folding
        Assert.Equal("Ada", bcryptUser.FirstName);
        Assert.Equal("Lovelace", bcryptUser.LastName);
        Assert.Equal("Analytical Engines", bcryptUser.CompanyName);
        Assert.Equal("org-42", bcryptUser.OrganizationId);
        Assert.DoesNotContain("email", bcryptUser.CustomAttributes.Keys);
        Assert.Contains("admin", bcryptUser.Roles);

        // 2. ASP.NET Identity v3 archetype.
        var v3User = await stores.Users.GetAsync("u-v3");
        Assert.NotNull(v3User);
        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, hasher.VerifyPassword(V3Password, v3User!.PasswordHash!));

        // 3. null-hash external-SSO-only archetype + its Google login.
        var ssoUser = await stores.Users.GetAsync("u-sso");
        Assert.NotNull(ssoUser);
        Assert.Null(ssoUser!.PasswordHash);
        var logins = await stores.Users.GetLoginsAsync("u-sso");
        Assert.Contains(logins, l => l.Provider == "Google");

        // 4. + 5. opaque legacy ids preserved verbatim.
        Assert.NotNull(await stores.Users.GetAsync(PipeId));
        Assert.NotNull(await stores.Users.GetAsync(HexId));

        // 6. TOTP + recovery codes migrated; the TOTP secret round-trips so codes still validate.
        var creds = await stores.Mfa.GetCredentialsAsync("u-totp");
        var totp = Assert.Single(creds, c => c.Type == MfaCredentialType.Totp);
        Assert.Equal("duende-totp", totp.Id);
        Assert.Equal(2, creds.Count(c => c.Type == MfaCredentialType.RecoveryCode));
        // The seed goes through the secret provider, so it is a reference rather than the value —
        // resolving it recovers the raw key. Asserting on the stored string directly (as this did
        // when the provider was a passthrough) could not have caught a seed written unprotected.
        Assert.StartsWith(RecordingSecretProvider.Prefix, totp.SecretProtected!, StringComparison.Ordinal);
        var recovered = Convert.FromBase64String(await secrets.ResolveAsync(totp.SecretProtected!));
        Assert.Equal(TotpSecret, recovered);
        var totpService = new TotpService();
        var code = totpService.GenerateCode(recovered);
        Assert.True(totpService.VerifyCode(recovered, code));

        // 7. api_auth client secret (SHA512, tagged on migration) authenticates.
        var apiClient = await stores.Clients.GetAsync("api_auth");
        Assert.NotNull(apiClient);
        Assert.All(apiClient!.ClientSecretHashes, h => Assert.StartsWith("SHA512$", h));
        var verifier = new PasswordHasherClientSecretVerifier(hasher);
        Assert.True(await verifier.VerifyAsync(apiClient, ApiAuthSecret));
        Assert.False(await verifier.VerifyAsync(apiClient, "wrong-secret"));

        // 8. F160 — the upstream OIDC provider's client secret goes through the secret provider.
        //
        // It was assigned straight from the source column, so it landed in the store as cleartext
        // even where the deployment is configured with Key Vault — and invisibly, because an
        // unprefixed value is treated as "legacy plaintext" and returned unchanged, so federation
        // kept working and nothing said this one provider's secret was not in the vault. It also
        // defeats the mitigation the backup docs offer for exactly this exposure.
        var provider = await stores.OidcProviders.GetAsync("oidc-7");
        Assert.NotNull(provider);
        Assert.NotEqual("upstream-secret-value", provider!.ClientSecret);
        Assert.StartsWith(RecordingSecretProvider.Prefix, provider.ClientSecret, StringComparison.Ordinal);
        Assert.Equal("upstream-secret-value", await secrets.ResolveAsync(provider.ClientSecret));

        // 9. F98 — the refresh-token pass refuses rather than writing unredeemable rows.
        //
        // Duende stores base64(SHA-256(handle + ":" + grantType)), never the handle. Copying that
        // column as though it were the handle produced rows under a key nothing could ever look up:
        // every "migrated" token was dead, the report counted them as created, and the operator found
        // out at the first refresh after cutover.
        Assert.Equal(0, report.RefreshTokensCreated);
        Assert.Contains(report.Warnings, w => w.Contains("refresh-token", StringComparison.OrdinalIgnoreCase));
        Assert.Null(await stores.Grants.GetAsync("hashed-key-not-a-handle"));

        // idempotent re-run writes nothing new.
        var second = await engine.RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = fixture.Sql.GetConnectionString() },
        });
        Assert.Equal(0, second.UsersCreated);
        Assert.Equal(6, second.UsersSkipped);

        GC.KeepAlive(tableClients);
    }

    /// <summary>
    /// A Duende/IdentityExpress-style AspNetUsers that carries extra user-state columns (the shape of
    /// the Drawboard identity server's database): DateCreated, FirstName, LastName, IsBlocked, IsDeleted.
    /// The migration used to ignore all five, so blocked and deleted users signed in, names came back
    /// empty, and CreatedAt was the migration time. Runs in its own database in the same container so
    /// the vanilla archetype test above (which proves a DB WITHOUT these columns still migrates) is
    /// untouched.
    /// </summary>
    [Fact]
    public async Task Migrates_user_state_columns_when_present()
    {
        const string v2Password = "Pw-v2-9!";
        const string v3Password = "Pw-v3-default-9!";
        var sourceCreated = new DateTimeOffset(2019, 3, 4, 5, 6, 7, TimeSpan.FromHours(10));

        var csb = new SqlConnectionStringBuilder(fixture.Sql.GetConnectionString()) { InitialCatalog = "PdfShaped" };
        await using (var admin = new SqlConnection(fixture.Sql.GetConnectionString()))
        {
            await admin.OpenAsync();
            await Exec(admin, "IF DB_ID(N'PdfShaped') IS NULL CREATE DATABASE PdfShaped;");
        }

        var msV2 = new PasswordHasher<object>(Options.Create(
            new PasswordHasherOptions { CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2 }));
        var v2Hash = msV2.HashPassword(new object(), v2Password);
        var v3Hash = new PasswordHasher<object>().HashPassword(new object(), v3Password); // default options

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, """
                CREATE TABLE AspNetUsers (
                    Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
                    NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
                    SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
                    LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int,
                    DateCreated datetimeoffset NULL,
                    FirstName nvarchar(max) NULL,
                    LastName nvarchar(max) NULL,
                    IsBlocked bit NOT NULL DEFAULT 0,
                    IsDeleted bit NOT NULL DEFAULT 0);
                CREATE TABLE AspNetUserClaims (Id int IDENTITY PRIMARY KEY, UserId nvarchar(256), ClaimType nvarchar(256), ClaimValue nvarchar(max));
                """);

            await AddUser(conn, "pdf-blocked", "pdf-blocked@test.com", null, twoFactor: false);
            await AddUser(conn, "pdf-deleted", "pdf-deleted@test.com", null, twoFactor: false);
            await AddUser(conn, "pdf-named", "pdf-named@test.com", null, twoFactor: false);
            await AddUser(conn, "pdf-nodate", "pdf-nodate@test.com", null, twoFactor: false);
            await AddUser(conn, "pdf-v2", "pdf-v2@test.com", v2Hash, twoFactor: false);
            await AddUser(conn, "pdf-v3", "pdf-v3@test.com", v3Hash, twoFactor: false);

            await Exec(conn, "UPDATE AspNetUsers SET IsBlocked = 1 WHERE Id = 'pdf-blocked'; UPDATE AspNetUsers SET IsDeleted = 1 WHERE Id = 'pdf-deleted';");

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE AspNetUsers SET FirstName = 'Grace', LastName = 'Hopper', DateCreated = @created WHERE Id = 'pdf-named';";
                cmd.Parameters.AddWithValue("@created", sourceCreated);
                await cmd.ExecuteNonQueryAsync();
            }

            // pdf-named: claims conflict with the columns (the columns win). pdf-nodate: NULL name
            // columns, so the claim-derived name is kept; DateCreated stays NULL.
            await Exec(conn, """
                INSERT INTO AspNetUserClaims (UserId, ClaimType, ClaimValue) VALUES
                  ('pdf-named','given_name','ClaimFirst'),
                  ('pdf-named','family_name','ClaimLast'),
                  ('pdf-nodate','given_name','Claimy'),
                  ('pdf-nodate','family_name','McClaim');
                """);
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var engine = new DuendeMigrationEngine(
            stores, new RecordingSecretProvider(), CheapHasher.RecoveryCodes(),
            NullLogger<DuendeMigrationEngine>.Instance);

        async Task<DuendeMigrationReport> RunAsync(UsersMode mode)
        {
            var report = await engine.RunAsync(new DuendeMigrationOptions
            {
                Enabled = true,
                DryRun = false,
                UsersMode = mode,
                Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
            });
            Assert.Empty(report.Errors);
            // The probe found all five optional columns, in the database's own spelling.
            Assert.Equal(new[] { "FirstName", "LastName", "IsBlocked", "IsDeleted", "DateCreated" }, report.UserStateColumns);
            return report;
        }

        async Task AssertStateAsync(DateTimeOffset notBefore)
        {
            var hasher = CheapHasher.Password();

            var blocked = await stores.Users.GetAsync("pdf-blocked");
            var deleted = await stores.Users.GetAsync("pdf-deleted");
            var named = await stores.Users.GetAsync("pdf-named");
            var nodate = await stores.Users.GetAsync("pdf-nodate");
            var v2 = await stores.Users.GetAsync("pdf-v2");
            var v3 = await stores.Users.GetAsync("pdf-v3");
            Assert.NotNull(blocked); Assert.NotNull(deleted); Assert.NotNull(named);
            Assert.NotNull(nodate); Assert.NotNull(v2); Assert.NotNull(v3);

            Assert.False(blocked!.IsActive);
            Assert.False(deleted!.IsActive);
            Assert.True(named!.IsActive);
            Assert.True(nodate!.IsActive);
            Assert.True(v2!.IsActive);
            Assert.True(v3!.IsActive);

            // Columns win over the conflicting name claims; NULL columns keep the claim-derived value.
            Assert.Equal("Grace", named.FirstName);
            Assert.Equal("Hopper", named.LastName);
            Assert.Equal("Claimy", nodate.FirstName);
            Assert.Equal("McClaim", nodate.LastName);

            // DateCreated -> CreatedAt (same instant); NULL falls back to about the run time.
            Assert.Equal(sourceCreated, named.CreatedAt);
            Assert.InRange(nodate.CreatedAt, notBefore, DateTimeOffset.UtcNow.AddMinutes(1));

            // Microsoft's own V2 and default-V3 hashes verify, and upgrade on next login.
            Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, hasher.VerifyPassword(v2Password, v2.PasswordHash!));
            Assert.Equal(PasswordVerifyResult.Failed, hasher.VerifyPassword("wrong", v2.PasswordHash!));
            Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, hasher.VerifyPassword(v3Password, v3.PasswordHash!));
            Assert.Equal(PasswordVerifyResult.Failed, hasher.VerifyPassword("wrong", v3.PasswordHash!));
        }

        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var created = await RunAsync(UsersMode.CreateOnly);
        Assert.Equal(6, created.UsersCreated);
        await AssertStateAsync(before);

        // Upsert rewrites the freshly mapped user, so it must carry the same state. Without checking the
        // counts, an Upsert that silently skipped every user would pass on the state left by the first run.
        var upserted = await RunAsync(UsersMode.Upsert);
        Assert.Equal(6, upserted.UsersUpdated);
        Assert.Equal(0, upserted.UsersCreated);
        Assert.Equal(0, upserted.UsersSkipped);
        await AssertStateAsync(before);

        GC.KeepAlive(tableClients);
    }

    /// <summary>
    /// The optional-column probe must look at the table the users SELECT will read: the unqualified
    /// <c>FROM AspNetUsers</c> resolves against the connection's default schema, so an AspNetUsers in
    /// ANOTHER schema that has the optional columns must not make the migration select columns dbo's
    /// table lacks.
    /// </summary>
    [Fact]
    public async Task Optional_column_probe_ignores_a_same_named_table_in_another_schema()
    {
        var csb = new SqlConnectionStringBuilder(fixture.Sql.GetConnectionString()) { InitialCatalog = "SchemaShadow" };
        await using (var admin = new SqlConnection(fixture.Sql.GetConnectionString()))
        {
            await admin.OpenAsync();
            await Exec(admin, "IF DB_ID(N'SchemaShadow') IS NULL CREATE DATABASE SchemaShadow;");
        }

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, "CREATE SCHEMA other;");
            await Exec(conn, """
                CREATE TABLE dbo.AspNetUsers (
                    Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
                    NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
                    SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
                    LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int);
                CREATE TABLE other.AspNetUsers (
                    Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
                    NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
                    SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
                    LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int,
                    DateCreated datetimeoffset NULL, FirstName nvarchar(max) NULL, LastName nvarchar(max) NULL,
                    IsBlocked bit NOT NULL DEFAULT 1, IsDeleted bit NOT NULL DEFAULT 1);
                """);
            await AddUser(conn, "shadow-user", "shadow@test.com", null, twoFactor: false);
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var engine = new DuendeMigrationEngine(
            stores, new RecordingSecretProvider(), CheapHasher.RecoveryCodes(),
            NullLogger<DuendeMigrationEngine>.Instance);

        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var report = await engine.RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        var user = await stores.Users.GetAsync("shadow-user");
        Assert.NotNull(user);
        Assert.True(user!.IsActive); // other.AspNetUsers' IsBlocked/IsDeleted columns were not consulted
        Assert.InRange(user.CreatedAt, before, DateTimeOffset.UtcNow.AddMinutes(1));

        GC.KeepAlive(tableClients);
    }

    /// <summary>One email collision must not abort the whole Users pass, nor every re-run.</summary>
    [Fact]
    public async Task One_email_collision_does_not_abort_the_users_pass_or_its_reruns()
    {
        var csb = await CreateDatabaseAsync("EmailCollision");
        var clean = Enumerable.Range(1, 20).Select(i => $"clean-{i:00}").ToList();

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            await Exec(conn, "CREATE TABLE dbo.AspNetUserLogins (LoginProvider nvarchar(128), ProviderKey nvarchar(256), ProviderDisplayName nvarchar(256), UserId nvarchar(256));");
            foreach (var id in clean)
                await AddUser(conn, id, $"{id}@test.com", null, twoFactor: false);
            // Same address up to case, different ids: the store normalises the email to upper case.
            await AddUser(conn, "dup-1", "A@x.com", null, twoFactor: false);
            await AddUser(conn, "dup-2", "a@x.com", null, twoFactor: false);
            await Exec(conn, "INSERT INTO dbo.AspNetUserLogins VALUES ('Google', 'gk-clean-01', 'Google', 'clean-01');");
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var options = new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        };

        async Task<string> Describe(string label, DuendeMigrationReport r)
        {
            var existing = new List<string>();
            foreach (var id in clean.Concat(new[] { "dup-1", "dup-2" }))
                if (await stores.Users.GetAsync(id) is not null) existing.Add(id);
            return $"[{label}] Errors=[{string.Join(" | ", r.Errors)}] UsersCreated={r.UsersCreated} UsersSkipped={r.UsersSkipped} "
                 + $"LoginsCreated={r.LoginsCreated} usersExisting={existing.Count}/22 ({string.Join(",", existing.Where(i => i.StartsWith("dup")))}) "
                 + $"loginForClean01={(await stores.Users.GetLoginsAsync("clean-01")).Count}";
        }

        var first = await NewEngine(stores).RunAsync(options);
        var d1 = await Describe("run1", first);
        var second = await NewEngine(stores).RunAsync(options);
        var d2 = await Describe("run2", second);
        var diag = d1 + "\n" + d2;

        // The Users pass reports no error from the collision (the colliding row is skipped/reported, not thrown).
        Assert.True(!first.Errors.Any(e => e.StartsWith("Users: ", StringComparison.Ordinal)), "Users pass errored on run 1\n" + diag);
        Assert.True(!second.Errors.Any(e => e.StartsWith("Users: ", StringComparison.Ordinal)), "Users pass errored on run 2\n" + diag);
        // Every clean user exists.
        foreach (var id in clean)
            Assert.True(await stores.Users.GetAsync(id) is not null, $"clean user {id} missing\n{diag}");
        // UsersCreated matches what is actually in the store (21 = 20 clean + the one collision winner).
        Assert.True(first.UsersCreated == 21, $"UsersCreated != 21 on run 1\n{diag}");
        Assert.True(first.LoginsCreated == 1, $"ExternalLogins did not run on run 1\n{diag}");

        GC.KeepAlive(tableClients);
    }

    /// <summary>
    /// Which user gets a shared address does not depend on which write lands first: one already in the target,
    /// then not deleted, then not blocked, then the lowest id in ordinal order.
    /// </summary>
    [Fact]
    public async Task A_shared_email_goes_to_the_target_holder_then_by_state_then_by_id()
    {
        var csb = await CreateDatabaseAsync("EmailWinners");
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            foreach (var (id, email) in new[]
            {
                ("win-a-deleted", "alive@win.test"), ("win-b-alive", "Alive@win.test"),
                ("win-c-blocked", "free@win.test"), ("win-d-free", "free@WIN.test"),
                ("win-e-deleted", "both@win.test"), ("win-f-blocked", "both@win.test"),
                ("win-a", "ordinal@win.test"), ("win-B", "ORDINAL@win.test"),
                ("win-h-1", "held@win.test"), ("win-h-2", "held@win.test"),
                ("win-a-k", "kept@win.test"), ("win-k-deleted", "kept@win.test"),
                ("win-lone", "lone@win.test"),
            })
                await AddUser(conn, id, email, null, twoFactor: false);
            await Exec(conn, "UPDATE AspNetUsers SET IsDeleted = 1 WHERE Id IN ('win-a-deleted', 'win-e-deleted', 'win-k-deleted');");
            await Exec(conn, "UPDATE AspNetUsers SET IsBlocked = 1 WHERE Id IN ('win-c-blocked', 'win-f-blocked');");
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        foreach (var (id, email) in new[]
        {
            ("win-h-holder", "held@win.test"), ("win-k-deleted", "kept@win.test"), ("win-lone-holder", "lone@win.test"),
        })
            await stores.Users.CreateAsync(new AuthUser { Id = id, Email = email, NormalizedEmail = email.ToUpperInvariant() });

        var options = new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = true,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        };

        var dry = await NewEngine(stores).RunAsync(options);
        Assert.Empty(dry.Errors);
        Assert.Equal(9, dry.UsersSkipped);
        Assert.Null(await stores.Users.GetAsync("win-b-alive"));

        options.DryRun = false;
        var report = await NewEngine(stores).RunAsync(options);

        Assert.Empty(report.Errors);
        Assert.Equal(4, report.UsersCreated);
        Assert.Equal(9, report.UsersSkipped);
        foreach (var id in new[] { "win-b-alive", "win-d-free", "win-f-blocked", "win-B" })
            Assert.NotNull(await stores.Users.GetAsync(id));
        foreach (var (skipped, holder) in new[]
        {
            ("win-a-deleted", "win-b-alive"), ("win-c-blocked", "win-d-free"), ("win-e-deleted", "win-f-blocked"),
            ("win-a", "win-B"), ("win-h-1", "win-h-holder"), ("win-h-2", "win-h-holder"),
            ("win-a-k", "win-k-deleted"), ("win-lone", "win-lone-holder"),
        })
        {
            Assert.Null(await stores.Users.GetAsync(skipped));
            Assert.Contains($"User {skipped} skipped: its email address belongs to user {holder}.", report.Warnings);
        }

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task Nothing_is_written_for_a_user_who_lost_their_email_and_a_rerun_agrees()
    {
        var csb = await CreateDatabaseAsync("EmailLosers");
        var authenticatorKey = TotpService.Base32Encode(RandomNumberGenerator.GetBytes(20));
        // lose-2 loses to another source row, lose-3 to a user that is only in the target.
        var ids = new[] { "lose-1", "lose-2", "lose-3" };
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            await Exec(conn, KeyedByUserIdDdl);
            await AddUser(conn, "lose-1", "shared@lose.test", null, twoFactor: true);
            await AddUser(conn, "lose-2", "Shared@lose.test", null, twoFactor: true);
            await AddUser(conn, "lose-3", "target@lose.test", null, twoFactor: true);
            foreach (var id in ids)
                await AddKeyedRows(conn, id, authenticatorKey);
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await stores.Users.CreateAsync(new AuthUser
        {
            Id = "lose-holder", Email = "target@lose.test", NormalizedEmail = "TARGET@LOSE.TEST",
        });
        var options = new DuendeMigrationOptions
        {
            Enabled = true,
            UsersMode = UsersMode.CreateOnly,
            MigrateRefreshTokens = true,
            SourceGrantKeysAreUnhashed = true,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        };

        async Task AssertOnlyTheWinnerHasData()
        {
            Assert.Single(await stores.Users.GetLoginsAsync("lose-1"));
            Assert.Equal(3, (await stores.Mfa.GetCredentialsAsync("lose-1")).Count);
            Assert.NotNull(await stores.Grants.GetAsync("grant-lose-1"));
            foreach (var loser in new[] { "lose-2", "lose-3" })
            {
                Assert.Null(await stores.Users.GetAsync(loser));
                Assert.Empty(await stores.Users.GetLoginsAsync(loser));
                Assert.Empty(await stores.Mfa.GetCredentialsAsync(loser));
                Assert.Null(await stores.Grants.GetAsync($"grant-{loser}"));
            }
        }

        var first = await NewEngine(stores).RunAsync(options);
        Assert.Empty(first.Errors);
        Assert.Equal((1, 2), (first.UsersCreated, first.UsersSkipped));
        Assert.Equal((1, 2), (first.LoginsCreated, first.LoginsSkipped));
        Assert.Equal((3, 2), (first.MfaCredentialsCreated, first.MfaUsersSkipped));
        Assert.Equal((1, 2), (first.RefreshTokensCreated, first.RefreshTokensSkipped));
        await AssertOnlyTheWinnerHasData();

        var second = await NewEngine(stores).RunAsync(options);
        Assert.Empty(second.Errors);
        Assert.Equal((0, 3), (second.UsersCreated, second.UsersSkipped));
        Assert.Equal(3, second.MfaUsersSkipped);
        await AssertOnlyTheWinnerHasData();

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task An_upsert_that_would_take_anothers_email_skips_that_row_and_keeps_the_users_logins()
    {
        var csb = await CreateDatabaseAsync("EmailUpsert");
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        foreach (var (id, email) in new[]
        {
            ("up-1", "one@up.test"), ("up-2", "two@up.test"), ("up-3", "three@up.test"), ("up-holder", "held@up.test"),
        })
            await stores.Users.CreateAsync(new AuthUser { Id = id, Email = email, NormalizedEmail = email.ToUpperInvariant() });

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            await Exec(conn, KeyedByUserIdDdl);
            // Since the last run up-1 took up-2's address in the source, and up-3 one only the target knows about.
            await AddUser(conn, "up-1", "two@up.test", null, twoFactor: false);
            await AddUser(conn, "up-2", "two@up.test", null, twoFactor: false);
            await AddUser(conn, "up-3", "held@up.test", null, twoFactor: false);
            await AddKeyedRows(conn, "up-1", authenticatorKey: null);
            await AddKeyedRows(conn, "up-3", authenticatorKey: null);
        }

        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            UsersMode = UsersMode.Upsert,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.Equal((0, 1, 2), (report.UsersCreated, report.UsersUpdated, report.UsersSkipped));
        Assert.Contains("User up-1 skipped: its email address belongs to user up-2."
            + " It already has a row in the target, which was not changed: nothing else the source says about that row, deactivation included, was applied.", report.Warnings);
        Assert.Contains("User up-3 skipped: its email address belongs to user up-holder."
            + " It already has a row in the target, which was not changed: nothing else the source says about that row, deactivation included, was applied.", report.Warnings);
        Assert.Equal("one@up.test", (await stores.Users.GetAsync("up-1"))!.Email);
        Assert.Equal("three@up.test", (await stores.Users.GetAsync("up-3"))!.Email);
        Assert.Single(await stores.Users.GetLoginsAsync("up-1"));
        Assert.Single(await stores.Users.GetLoginsAsync("up-3"));

        GC.KeepAlive(tableClients);
    }

    [Fact]
    public async Task A_users_pass_that_fails_partway_reports_what_it_wrote()
    {
        var csb = await CreateDatabaseAsync("PartialUsers");
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            foreach (var id in new[] { "part-1", "part-2", "part-3" })
                await AddUser(conn, id, $"{id}@part.test", null, twoFactor: false);
        }

        // An InvalidOperationException that is not an email collision still fails the pass.
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients,
            wrapUsers: users => FailingUserStore.Wrap(users, failCreateFor: "part-3"));
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            UsersMode = UsersMode.CreateOnly,
            MaxDegreeOfParallelism = 1,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Contains("Users: the store is unavailable", report.Errors);
        Assert.Equal(2, report.UsersCreated);

        GC.KeepAlive(tableClients);
    }

    /// <summary>An <see cref="IUserStore"/> that passes everything through except creating one user.</summary>
    public class FailingUserStore : DispatchProxy
    {
        private IUserStore _inner = null!;
        private string _failCreateFor = null!;

        public static IUserStore Wrap(IUserStore inner, string failCreateFor)
        {
            var proxy = Create<IUserStore, FailingUserStore>();
            ((FailingUserStore)(object)proxy)._inner = inner;
            ((FailingUserStore)(object)proxy)._failCreateFor = failCreateFor;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name == nameof(IUserStore.CreateAsync) && ((AuthUser)args![0]!).Id == _failCreateFor
                ? Task.FromException(new InvalidOperationException("the store is unavailable"))
                : targetMethod.Invoke(_inner, args);
    }

    [Fact]
    public async Task A_dry_run_against_a_target_with_no_tables_reports_the_plan_and_creates_none()
    {
        await using var azurite = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest").Build();
        await azurite.StartAsync();
        var csb = await CreateDatabaseAsync("DryRunNoTables");
        await SeedDuendeAsync(csb.ConnectionString);
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            // Reaches every pass that reads from the target: scopes, clients, roles, API resources, MFA and providers.
            await AddUser(conn, "u-nokey", "nokey@test.com", null, twoFactor: true);
            await Exec(conn, """
                CREATE TABLE ApiResources (Id int, Name nvarchar(200), Enabled bit);
                CREATE TABLE ApiResourceClaims (ApiResourceId int, Type nvarchar(200));
                CREATE TABLE ApiResourceScopes (ApiResourceId int, Scope nvarchar(200));
                INSERT INTO ApiResources VALUES (1, 'orders-api', 1);
                CREATE TABLE ApiScopes (Id int, Name nvarchar(200), DisplayName nvarchar(200), Description nvarchar(1000),
                    Required bit, Emphasize bit, ShowInDiscoveryDocument bit, Enabled bit);
                INSERT INTO ApiScopes VALUES (1, 'orders', NULL, NULL, 0, 0, 1, 1);
                CREATE TABLE IdentityResources (Id int, Name nvarchar(200), DisplayName nvarchar(200), Description nvarchar(1000),
                    Required bit, Emphasize bit, ShowInDiscoveryDocument bit, Enabled bit);
                INSERT INTO IdentityResources VALUES (1, 'profile', NULL, NULL, 0, 0, 1, 1);
                CREATE TABLE SamlProviderConfigurations (Id int, EntityId nvarchar(400), MetadataLocation nvarchar(400),
                    AllowedDomains nvarchar(400), ConnectionName nvarchar(200));
                INSERT INTO SamlProviderConfigurations VALUES (1, 'urn:idp', 'https://idp.test/metadata', 'saml.test', 'idp');
                """);
        }

        var stores = BuildStores(azurite.GetConnectionString(), out _, createTables: false);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = true,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.True(report.ScopesCreated > 0);
        Assert.True(report.UsersCreated > 0);
        Assert.True(report.RolesCreated > 0);
        Assert.True(report.MfaCredentialsCreated > 0);
        Assert.Contains(report.Warnings, w => w.Contains("no MFA credential") && w.Contains("u-nokey"));

        var tables = new List<string>();
        await foreach (var table in new TableServiceClient(azurite.GetConnectionString()).QueryAsync())
            tables.Add(table.Name);
        Assert.Empty(tables);
    }

    private const string KeyedByUserIdDdl = """
        CREATE TABLE dbo.AspNetUserLogins (LoginProvider nvarchar(128), ProviderKey nvarchar(256), ProviderDisplayName nvarchar(256), UserId nvarchar(256));
        CREATE TABLE dbo.AspNetUserTokens (UserId nvarchar(256), LoginProvider nvarchar(128), Name nvarchar(128), Value nvarchar(max));
        CREATE TABLE dbo.PersistedGrants (
            [Key] nvarchar(200) PRIMARY KEY, [Type] nvarchar(50), SubjectId nvarchar(200),
            ClientId nvarchar(200), [Data] nvarchar(max), CreationTime datetime2,
            Expiration datetime2 NULL, ConsumedTime datetime2 NULL);
        """;

    /// <summary>A login, a refresh token and, given a key, an authenticator with two recovery codes for one user.</summary>
    private static async Task AddKeyedRows(SqlConnection conn, string id, string? authenticatorKey)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO dbo.AspNetUserLogins (LoginProvider, ProviderKey, ProviderDisplayName, UserId)
                VALUES ('Google', @pk, 'Google', @id);
            INSERT INTO dbo.PersistedGrants ([Key], [Type], SubjectId, ClientId, [Data], CreationTime, Expiration)
                VALUES (@grant, 'refresh_token', @id, 'some-client', '{}', GETUTCDATE(), DATEADD(day, 30, GETUTCDATE()));
            INSERT INTO dbo.AspNetUserTokens (UserId, LoginProvider, Name, Value)
                SELECT @id, '[AspNetUserStore]', n, v
                FROM (VALUES ('AuthenticatorKey', @key), ('RecoveryCodes', 'AAAA-1111;BBBB-2222')) AS t(n, v)
                WHERE @key IS NOT NULL;
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@pk", $"google-key-{id}");
        cmd.Parameters.AddWithValue("@grant", $"grant-{id}");
        cmd.Parameters.Add("@key", System.Data.SqlDbType.NVarChar, 128).Value = (object?)authenticatorKey ?? DBNull.Value;
        await cmd.ExecuteNonQueryAsync();
    }

    private const string PdfShapedUsersDdl = """
        CREATE TABLE dbo.AspNetUsers (
            Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
            NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
            SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
            LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int,
            DateCreated datetimeoffset NULL,
            FirstName nvarchar(max) NULL,
            LastName nvarchar(max) NULL,
            IsBlocked bit NOT NULL DEFAULT 0,
            IsDeleted bit NOT NULL DEFAULT 0);
        """;

    private async Task<SqlConnectionStringBuilder> CreateDatabaseAsync(string name)
    {
        await using var admin = new SqlConnection(fixture.Sql.GetConnectionString());
        await admin.OpenAsync();
        await Exec(admin, $"IF DB_ID(N'{name}') IS NULL CREATE DATABASE [{name}];");
        return new SqlConnectionStringBuilder(fixture.Sql.GetConnectionString()) { InitialCatalog = name };
    }

    private DuendeMigrationEngine NewEngine(DuendeMigrationStores stores) => new(
        stores, new RecordingSecretProvider(), CheapHasher.RecoveryCodes(),
        NullLogger<DuendeMigrationEngine>.Instance);

    /// <summary>
    /// An unqualified <c>FROM AspNetUsers</c> resolves against the caller's default schema and then dbo.
    /// A source login whose DEFAULT_SCHEMA is not dbo (and which has no AspNetUsers of its own) therefore
    /// reads dbo.AspNetUsers, so the optional-column probe has to resolve the name the same way — a probe
    /// pinned to the default schema found no columns and silently migrated everyone active, nameless and
    /// created-now.
    /// </summary>
    [Fact]
    public async Task Optional_columns_are_read_when_the_login_default_schema_is_not_dbo()
    {
        var sa = await CreateDatabaseAsync("DefaultSchemaApp");
        var sourceCreated = new DateTimeOffset(2018, 7, 8, 9, 10, 11, TimeSpan.Zero);

        await using (var conn = new SqlConnection(sa.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            await Exec(conn, "CREATE SCHEMA app;"); // empty: no app.AspNetUsers
            await Exec(conn, """
                IF SUSER_ID(N'r983_app_login') IS NULL CREATE LOGIN r983_app_login WITH PASSWORD = N'Pw-App-9!xYz-1234', CHECK_POLICY = OFF;
                CREATE USER r983_app_user FOR LOGIN r983_app_login WITH DEFAULT_SCHEMA = app;
                GRANT SELECT ON SCHEMA::dbo TO r983_app_user;
                """);
            await AddUser(conn, "app-blocked", "app-blocked@test.com", null, twoFactor: false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE dbo.AspNetUsers SET IsBlocked = 1, FirstName = 'Alan', LastName = 'Turing', DateCreated = @created WHERE Id = 'app-blocked';";
            cmd.Parameters.AddWithValue("@created", sourceCreated);
            await cmd.ExecuteNonQueryAsync();
        }

        var asApp = new SqlConnectionStringBuilder(sa.ConnectionString)
        {
            UserID = "r983_app_login",
            Password = "Pw-App-9!xYz-1234",
        };

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = asApp.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.Equal(new[] { "FirstName", "LastName", "IsBlocked", "IsDeleted", "DateCreated" }, report.UserStateColumns);
        var user = await stores.Users.GetAsync("app-blocked");
        Assert.NotNull(user);
        Assert.False(user!.IsActive);
        Assert.Equal("Alan", user.FirstName);
        Assert.Equal("Turing", user.LastName);
        Assert.Equal(sourceCreated, user.CreatedAt);

        GC.KeepAlive(tableClients);
    }

    /// <summary>
    /// Azure Table Storage's DateTime range begins 1601-01-01 UTC (Microsoft Learn, "Understanding the
    /// Table service data model", Edm.DateTime), so an earlier DateCreated cannot be stored as CreatedAt.
    /// The user must still migrate: the run time is kept and a warning names the user.
    /// </summary>
    [Fact]
    public async Task DateCreated_before_the_table_storage_minimum_keeps_the_run_time_and_warns()
    {
        var csb = await CreateDatabaseAsync("AncientDates");
        var ancient = new DateTimeOffset(1500, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            await AddUser(conn, "pdf-ancient", "pdf-ancient@test.com", null, twoFactor: false);
            await AddUser(conn, "pdf-modern", "pdf-modern@test.com", null, twoFactor: false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE dbo.AspNetUsers SET DateCreated = @d WHERE Id = 'pdf-ancient'; UPDATE dbo.AspNetUsers SET DateCreated = '2020-02-03T04:05:06+00:00' WHERE Id = 'pdf-modern';";
            cmd.Parameters.AddWithValue("@d", ancient);
            await cmd.ExecuteNonQueryAsync();
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.Equal(2, report.UsersCreated);
        var user = await stores.Users.GetAsync("pdf-ancient");
        Assert.NotNull(user);
        Assert.InRange(user!.CreatedAt, before, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Contains(report.Warnings, w => w.Contains("pdf-ancient", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Warnings, w => w.Contains("pdf-modern", StringComparison.Ordinal));
        var modern = await stores.Users.GetAsync("pdf-modern");
        Assert.Equal(new DateTimeOffset(2020, 2, 3, 4, 5, 6, TimeSpan.Zero), modern!.CreatedAt);

        GC.KeepAlive(tableClients);
    }

    private static string UsersDdlWithFlagTypes(string blockedType, string deletedType) => $"""
        CREATE TABLE dbo.AspNetUsers (
            Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
            NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
            SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
            LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int,
            DateCreated datetimeoffset NULL,
            FirstName nvarchar(max) NULL,
            LastName nvarchar(max) NULL,
            IsBlocked {blockedType} NOT NULL DEFAULT 0,
            IsDeleted {deletedType} NOT NULL DEFAULT 0);
        """;

    /// <summary>
    /// The flag columns are not always <c>bit</c>: an <c>int</c> or <c>tinyint</c> IsBlocked/IsDeleted must
    /// be read as non-zero = set. Reading them with GetBoolean threw InvalidCastException out of the read
    /// loop, which failed the whole users pass and wrote nothing.
    /// </summary>
    [Fact]
    public async Task Integer_typed_flag_columns_are_read_as_nonzero()
    {
        var csb = await CreateDatabaseAsync("IntFlags");
        var sourceCreated = new DateTimeOffset(2017, 5, 6, 7, 8, 9, TimeSpan.Zero);

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, UsersDdlWithFlagTypes("int", "tinyint"));
            await AddUser(conn, "int-blocked", "int-blocked@test.com", null, twoFactor: false);
            await AddUser(conn, "int-deleted", "int-deleted@test.com", null, twoFactor: false);
            await AddUser(conn, "int-active", "int-active@test.com", null, twoFactor: false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE dbo.AspNetUsers SET IsBlocked = 1 WHERE Id = 'int-blocked';
                UPDATE dbo.AspNetUsers SET IsDeleted = 1 WHERE Id = 'int-deleted';
                UPDATE dbo.AspNetUsers SET FirstName = 'Flag', LastName = 'Reader', DateCreated = @created;
                """;
            cmd.Parameters.AddWithValue("@created", sourceCreated);
            await cmd.ExecuteNonQueryAsync();
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.Equal(3, report.UsersCreated);

        var blocked = await stores.Users.GetAsync("int-blocked");
        var deleted = await stores.Users.GetAsync("int-deleted");
        var active = await stores.Users.GetAsync("int-active");
        Assert.NotNull(blocked); Assert.NotNull(deleted); Assert.NotNull(active);
        Assert.False(blocked!.IsActive);
        Assert.False(deleted!.IsActive);
        Assert.True(active!.IsActive);
        foreach (var u in new[] { blocked, deleted, active })
        {
            Assert.Equal("Flag", u.FirstName);
            Assert.Equal("Reader", u.LastName);
            Assert.Equal(sourceCreated, u.CreatedAt);
        }

        GC.KeepAlive(tableClients);
    }

    /// <summary>
    /// A flag column of a type that cannot be read as a flag must fail the pass loudly, naming the column,
    /// and write nothing — never let a user whose blocked state is unreadable come across active.
    /// </summary>
    [Fact]
    public async Task Unreadable_flag_column_type_fails_the_users_pass_and_writes_no_user()
    {
        var csb = await CreateDatabaseAsync("TextFlags");

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, UsersDdlWithFlagTypes("varchar(10)", "bit"));
            await AddUser(conn, "text-flag", "text-flag@test.com", null, twoFactor: false);
            await Exec(conn, "UPDATE dbo.AspNetUsers SET IsBlocked = 'yes' WHERE Id = 'text-flag';");
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Contains(report.Errors, e => e.Contains("IsBlocked", StringComparison.Ordinal));
        Assert.Equal(0, report.UsersCreated);
        Assert.Null(await stores.Users.GetAsync("text-flag"));

        GC.KeepAlive(tableClients);
    }

    /// <summary>
    /// ExternalLogins, Mfa and RefreshTokens are keyed on user id and never check that the user exists, so
    /// when the Users pass fails they must not run: they would write logins, TOTP seeds, recovery codes and
    /// grants for users this run never created. Each skipped pass says so in Errors, so the run still reads
    /// as failed and is retried.
    /// </summary>
    [Fact]
    public async Task A_failed_users_pass_skips_the_passes_keyed_on_user_id()
    {
        var csb = await CreateDatabaseAsync("UsersFailSkip");
        var authenticatorKey = TotpService.Base32Encode(RandomNumberGenerator.GetBytes(20));
        var ids = new[] { "skip-1", "skip-2" };

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            // IsBlocked is nvarchar: ValidateOptionalColumnTypes refuses it, so the Users pass throws.
            await Exec(conn, UsersDdlWithFlagTypes("nvarchar(5)", "bit"));
            await Exec(conn, """
                CREATE TABLE dbo.AspNetUserLogins (LoginProvider nvarchar(128), ProviderKey nvarchar(256), ProviderDisplayName nvarchar(256), UserId nvarchar(256));
                CREATE TABLE dbo.AspNetUserTokens (UserId nvarchar(256), LoginProvider nvarchar(128), Name nvarchar(128), Value nvarchar(max));
                CREATE TABLE dbo.PersistedGrants (
                    [Key] nvarchar(200) PRIMARY KEY, [Type] nvarchar(50), SubjectId nvarchar(200),
                    ClientId nvarchar(200), [Data] nvarchar(max), CreationTime datetime2,
                    Expiration datetime2 NULL, ConsumedTime datetime2 NULL);
                """);
            foreach (var id in ids)
            {
                await AddUser(conn, id, $"{id}@test.com", null, twoFactor: true);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO dbo.AspNetUserLogins (LoginProvider, ProviderKey, ProviderDisplayName, UserId)
                        VALUES ('Google', @pk, 'Google', @id);
                    INSERT INTO dbo.AspNetUserTokens (UserId, LoginProvider, Name, Value) VALUES
                        (@id, '[AspNetUserStore]', 'AuthenticatorKey', @key),
                        (@id, '[AspNetUserStore]', 'RecoveryCodes', 'AAAA-1111;BBBB-2222');
                    INSERT INTO dbo.PersistedGrants ([Key], [Type], SubjectId, ClientId, [Data], CreationTime, Expiration)
                        VALUES (@grant, 'refresh_token', @id, 'some-client', '{}', GETUTCDATE(), DATEADD(day, 30, GETUTCDATE()));
                    """;
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@pk", $"google-key-{id}");
                cmd.Parameters.AddWithValue("@grant", $"grant-{id}");
                cmd.Parameters.AddWithValue("@key", authenticatorKey);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            // Asked for, and the source asserts handles are stored verbatim, so this pass would write grants.
            MigrateRefreshTokens = true,
            SourceGrantKeysAreUnhashed = true,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        // The Users failure, then one error per pass that was not run.
        Assert.Contains(report.Errors, e => e.StartsWith("Users: ", StringComparison.Ordinal) && e.Contains("IsBlocked", StringComparison.Ordinal));
        foreach (var pass in new[] { "ExternalLogins", "Mfa", "RefreshTokens" })
            Assert.Contains(
                $"{pass}: skipped because the Users pass failed, so nothing was written for it; fix the Users error and rerun.",
                report.Errors);
        Assert.Equal(4, report.Errors.Count);

        Assert.Equal(0, report.UsersCreated);
        Assert.Equal(0, report.LoginsCreated);
        Assert.Equal(0, report.MfaCredentialsCreated);
        Assert.Equal(0, report.RefreshTokensCreated);

        // And the destination agrees with the report, read through the stores and as raw rows.
        var tables = (List<TableClient>)tableClients;
        foreach (var id in ids)
        {
            Assert.Null(await stores.Users.GetAsync(id));
            Assert.Empty(await stores.Users.GetLoginsAsync(id));
            Assert.Empty(await stores.Mfa.GetCredentialsAsync(id));
            Assert.Null(await stores.Grants.GetAsync($"grant-{id}"));

            Assert.Empty(tables.Single(t => t.Name == "UserLogins").Query<TableEntity>($"UserId eq '{id}'"));
            Assert.Empty(tables.Single(t => t.Name == "MfaCredentials").Query<TableEntity>($"PartitionKey eq '{id}'"));
        }
    }

    [Fact]
    public async Task A_user_deleted_during_an_upsert_is_skipped_and_nothing_keyed_on_them_is_written()
    {
        var csb = await CreateDatabaseAsync("UpsertDeleted");
        var authenticatorKey = TotpService.Base32Encode(RandomNumberGenerator.GetBytes(20));
        const string gone = "gone-1", kept = "kept-1";

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, UsersDdlWithFlagTypes("bit", "bit"));
            await Exec(conn, """
                CREATE TABLE dbo.AspNetUserLogins (LoginProvider nvarchar(128), ProviderKey nvarchar(256), ProviderDisplayName nvarchar(256), UserId nvarchar(256));
                CREATE TABLE dbo.AspNetUserTokens (UserId nvarchar(256), LoginProvider nvarchar(128), Name nvarchar(128), Value nvarchar(max));
                CREATE TABLE dbo.PersistedGrants (
                    [Key] nvarchar(200) PRIMARY KEY, [Type] nvarchar(50), SubjectId nvarchar(200),
                    ClientId nvarchar(200), [Data] nvarchar(max), CreationTime datetime2,
                    Expiration datetime2 NULL, ConsumedTime datetime2 NULL);
                """);
            foreach (var id in new[] { gone, kept })
            {
                await AddUser(conn, id, $"{id}@upsert.test", null, twoFactor: true);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO dbo.AspNetUserLogins (LoginProvider, ProviderKey, ProviderDisplayName, UserId)
                        VALUES ('Google', @pk, 'Google', @id);
                    INSERT INTO dbo.AspNetUserTokens (UserId, LoginProvider, Name, Value) VALUES
                        (@id, '[AspNetUserStore]', 'AuthenticatorKey', @key),
                        (@id, '[AspNetUserStore]', 'RecoveryCodes', 'AAAA-1111;BBBB-2222');
                    INSERT INTO dbo.PersistedGrants ([Key], [Type], SubjectId, ClientId, [Data], CreationTime, Expiration)
                        VALUES (@grant, 'refresh_token', @id, 'some-client', '{}', GETUTCDATE(), DATEADD(day, 30, GETUTCDATE()));
                    """;
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@pk", $"google-key-{id}");
                cmd.Parameters.AddWithValue("@grant", $"grant-{id}");
                cmd.Parameters.AddWithValue("@key", authenticatorKey);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        // Both already exist in the destination, so the upsert updates them.
        foreach (var id in new[] { gone, kept })
            await stores.Users.CreateAsync(new AuthUser
            {
                Id = id,
                Email = $"{id}@upsert.test",
                NormalizedEmail = $"{id}@upsert.test".ToUpperInvariant(),
                CreatedAt = DateTimeOffset.UtcNow,
            });
        var racing = new DuendeMigrationStores
        {
            Users = DeletedBeforeUpdate.Wrap(stores.Users, gone),
            Roles = stores.Roles,
            Scopes = stores.Scopes,
            Clients = stores.Clients,
            Mfa = stores.Mfa,
            SamlProviders = stores.SamlProviders,
            OidcProviders = stores.OidcProviders,
            SsoDomains = stores.SsoDomains,
            Grants = stores.Grants,
        };

        var report = await NewEngine(racing).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.Upsert,
            MigrateRefreshTokens = true,
            SourceGrantKeysAreUnhashed = true,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.Equal(1, report.UsersSkipped);
        Assert.Equal(1, report.UsersUpdated);
        Assert.Single(report.Warnings, w => w.Contains($"User '{gone}': deleted while", StringComparison.Ordinal));
        Assert.Equal(1, report.LoginsCreated);
        Assert.Equal(3, report.MfaCredentialsCreated);
        Assert.Equal(1, report.RefreshTokensCreated);

        var tables = (List<TableClient>)tableClients;
        Assert.Null(await stores.Users.GetAsync(gone));
        Assert.Empty(tables.Single(t => t.Name == "UserLogins").Query<TableEntity>($"UserId eq '{gone}'"));
        Assert.Empty(tables.Single(t => t.Name == "MfaCredentials").Query<TableEntity>($"PartitionKey eq '{gone}'"));
        Assert.Null(await stores.Grants.GetAsync($"grant-{gone}"));
        Assert.Contains(await stores.Users.GetLoginsAsync(kept), l => l.Provider == "Google");
        Assert.Equal(3, (await stores.Mfa.GetCredentialsAsync(kept)).Count);
        Assert.NotNull(await stores.Grants.GetAsync($"grant-{kept}"));
    }

    /// <summary>A DateCreated that is not a date type is ignored with ONE warning for the run, not one per user.</summary>
    [Fact]
    public async Task Non_date_DateCreated_column_is_ignored_with_a_single_warning()
    {
        var csb = await CreateDatabaseAsync("IntDateCreated");

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, UsersDdlWithFlagTypes("bit", "bit").Replace("DateCreated datetimeoffset NULL", "DateCreated int NULL", StringComparison.Ordinal));
            await AddUser(conn, "nd-1", "nd-1@test.com", null, twoFactor: false);
            await AddUser(conn, "nd-2", "nd-2@test.com", null, twoFactor: false);
            await Exec(conn, "UPDATE dbo.AspNetUsers SET DateCreated = 20200101, FirstName = 'Still', LastName = 'Read';");
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.Equal(2, report.UsersCreated);
        Assert.Single(report.Warnings, w => w.Contains("DateCreated", StringComparison.Ordinal));
        foreach (var id in new[] { "nd-1", "nd-2" })
        {
            var user = await stores.Users.GetAsync(id);
            Assert.InRange(user!.CreatedAt, before, DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.Equal("Still", user.FirstName);
        }

        GC.KeepAlive(tableClients);
    }

    // ---------------------------------------------------------------------------
    // Source shapes: DateCreated column type, and a case-sensitive collation.
    // ---------------------------------------------------------------------------
    private static string UsersDdlWithDateType(string dateType) => $"""
        CREATE TABLE dbo.AspNetUsers (
            Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
            NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
            SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
            LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int,
            DateCreated {dateType} NULL,
            FirstName nvarchar(max) NULL,
            LastName nvarchar(max) NULL,
            IsBlocked bit NOT NULL DEFAULT 0,
            IsDeleted bit NOT NULL DEFAULT 0);
        """;

    /// <summary>
    /// Seeds four users (blocked, deleted, named, active) into the AspNetUsers table <paramref name="conn"/>
    /// points at, each with its own creation date, first name and last name, and returns the dates by id.
    /// </summary>
    private static async Task<Dictionary<string, DateTime>> SeedStateUsersAsync(SqlConnection conn, string prefix)
    {
        var dates = new Dictionary<string, DateTime>
        {
            [$"{prefix}-blocked"] = new(2015, 1, 2, 3, 4, 5, DateTimeKind.Unspecified),
            [$"{prefix}-deleted"] = new(2016, 2, 3, 4, 5, 6, DateTimeKind.Unspecified),
            [$"{prefix}-named"] = new(2017, 3, 4, 5, 6, 7, DateTimeKind.Unspecified),
            [$"{prefix}-active"] = new(2018, 4, 5, 6, 7, 8, DateTimeKind.Unspecified),
        };
        foreach (var (id, created) in dates)
        {
            await AddUser(conn, id, $"{id}@test.com", null, twoFactor: false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE dbo.AspNetUsers SET DateCreated = @created, FirstName = @first, LastName = @last WHERE Id = @id;";
            cmd.Parameters.AddWithValue("@created", created);
            cmd.Parameters.AddWithValue("@first", $"First-{id}");
            cmd.Parameters.AddWithValue("@last", $"Last-{id}");
            cmd.Parameters.AddWithValue("@id", id);
            await cmd.ExecuteNonQueryAsync();
        }
        await Exec(conn, $"UPDATE dbo.AspNetUsers SET IsBlocked = 1 WHERE Id = '{prefix}-blocked'; UPDATE dbo.AspNetUsers SET IsDeleted = 1 WHERE Id = '{prefix}-deleted';");
        return dates;
    }

    private static async Task AssertStateUsersArrivedAsync(
        DuendeMigrationStores stores, DuendeMigrationReport report, string prefix, Dictionary<string, DateTime> dates)
    {
        Assert.Empty(report.Errors);
        Assert.Equal(4, report.UsersCreated);
        Assert.DoesNotContain(report.Warnings, w => w.Contains("DateCreated", StringComparison.Ordinal));
        Assert.Equal(new[] { "FirstName", "LastName", "IsBlocked", "IsDeleted", "DateCreated" }, report.UserStateColumns);

        foreach (var (id, created) in dates)
        {
            var user = await stores.Users.GetAsync(id);
            Assert.NotNull(user);
            Assert.Equal($"First-{id}", user!.FirstName);
            Assert.Equal($"Last-{id}", user.LastName);
            // datetime and datetime2 carry no offset: read as UTC.
            Assert.Equal(new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc)), user.CreatedAt);
            Assert.Equal(id != $"{prefix}-blocked" && id != $"{prefix}-deleted", user.IsActive);
        }
    }

    private async Task AssertDateCreatedTypeMigratesAsync(string dateType, string database, string prefix)
    {
        var csb = await CreateDatabaseAsync(database);
        Dictionary<string, DateTime> dates;
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, UsersDdlWithDateType(dateType));
            dates = await SeedStateUsersAsync(conn, prefix);
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        await AssertStateUsersArrivedAsync(stores, report, prefix, dates);
        GC.KeepAlive(tableClients);
    }

    /// <summary>A source whose DateCreated is <c>datetime</c> (no offset) arrives with every user's creation date.</summary>
    [Fact]
    public async Task Migrates_a_source_whose_DateCreated_is_datetime()
        => await AssertDateCreatedTypeMigratesAsync("datetime", "DateCreatedDatetime", "dt");

    /// <summary>A source whose DateCreated is <c>datetime2</c> (no offset) arrives with every user's creation date.</summary>
    [Fact]
    public async Task Migrates_a_source_whose_DateCreated_is_datetime2()
        => await AssertDateCreatedTypeMigratesAsync("datetime2", "DateCreatedDatetime2", "dt2");

    /// <summary>
    /// A database created <c>COLLATE Latin1_General_100_CS_AS</c> compares identifiers and strings case
    /// sensitively. The whole Duende schema is seeded into one and migrated by the engine as it is: every
    /// user arrives with its state columns, names, creation date, claims, roles and external login.
    /// </summary>
    [Fact]
    public async Task Migrates_a_database_with_a_case_sensitive_collation()
    {
        await using (var admin = new SqlConnection(fixture.Sql.GetConnectionString()))
        {
            await admin.OpenAsync();
            await Exec(admin, "IF DB_ID(N'CaseSensitiveSource') IS NULL CREATE DATABASE [CaseSensitiveSource] COLLATE Latin1_General_100_CS_AS;");
        }
        var csb = new SqlConnectionStringBuilder(fixture.Sql.GetConnectionString()) { InitialCatalog = "CaseSensitiveSource" };

        await SeedDuendeAsync(csb.ConnectionString);
        var createdOf = new Dictionary<string, DateTimeOffset>
        {
            ["u-bcrypt"] = new(2014, 5, 6, 7, 8, 9, TimeSpan.FromHours(2)),
            ["u-v3"] = new(2015, 6, 7, 8, 9, 10, TimeSpan.Zero),
        };
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, """
                ALTER TABLE AspNetUsers ADD DateCreated datetimeoffset NULL, FirstName nvarchar(max) NULL,
                    LastName nvarchar(max) NULL, IsBlocked bit NOT NULL DEFAULT 0, IsDeleted bit NOT NULL DEFAULT 0;
                """);
            await Exec(conn, "UPDATE AspNetUsers SET IsBlocked = 1 WHERE Id = 'u-v3'; UPDATE AspNetUsers SET IsDeleted = 1 WHERE Id = 'u-sso';");
            foreach (var (id, created) in createdOf)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE AspNetUsers SET DateCreated = @created, FirstName = @first, LastName = @last WHERE Id = @id;";
                cmd.Parameters.AddWithValue("@created", created);
                cmd.Parameters.AddWithValue("@first", $"First-{id}");
                cmd.Parameters.AddWithValue("@last", $"Last-{id}");
                cmd.Parameters.AddWithValue("@id", id);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        // Its own destination tables: SeedDuendeAsync's user ids are the ones the archetype test above migrates
        // into the default tables, and a CreateOnly run would skip every one of them there.
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients, tablePrefix: "cs");
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.Equal(6, report.UsersCreated);
        Assert.Empty(report.InvalidUserIds);
        Assert.Equal(new[] { "FirstName", "LastName", "IsBlocked", "IsDeleted", "DateCreated" }, report.UserStateColumns);

        foreach (var (id, created) in createdOf)
        {
            var user = await stores.Users.GetAsync(id);
            Assert.NotNull(user);
            Assert.Equal($"First-{id}", user!.FirstName);
            Assert.Equal($"Last-{id}", user.LastName);
            Assert.Equal(created, user.CreatedAt);
        }
        Assert.False((await stores.Users.GetAsync("u-v3"))!.IsActive);
        Assert.False((await stores.Users.GetAsync("u-sso"))!.IsActive);
        Assert.True((await stores.Users.GetAsync("u-bcrypt"))!.IsActive);
        foreach (var id in new[] { "u-totp", PipeId, HexId })
            Assert.True((await stores.Users.GetAsync(id))!.IsActive);

        // The other passes read the same database: claims, roles, external logins, MFA and clients.
        var bcrypt = await stores.Users.GetAsync("u-bcrypt");
        Assert.Equal("Analytical Engines", bcrypt!.CompanyName);
        Assert.Equal("org-42", bcrypt.OrganizationId);
        Assert.Contains("admin", bcrypt.Roles);
        Assert.Contains(await stores.Users.GetLoginsAsync("u-sso"), l => l.Provider == "Google");
        Assert.Single(await stores.Mfa.GetCredentialsAsync("u-totp"), c => c.Type == MfaCredentialType.Totp);
        Assert.NotNull(await stores.Clients.GetAsync("api_auth"));

        GC.KeepAlive(tableClients);
    }

    // ---------------------------------------------------------------------------
    // ChangePassword / PhoneNumberConfirmed, and claims whatever their case.
    // ---------------------------------------------------------------------------
    private static string UsersDdlWithChangePasswordTypes(string changePasswordType, string phoneConfirmedType) => $"""
        CREATE TABLE dbo.AspNetUsers (
            Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
            NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
            SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
            LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int,
            DateCreated datetimeoffset NULL,
            FirstName nvarchar(max) NULL,
            LastName nvarchar(max) NULL,
            IsBlocked bit NOT NULL DEFAULT 0,
            IsDeleted bit NOT NULL DEFAULT 0,
            ChangePassword {changePasswordType} NOT NULL DEFAULT 0,
            PhoneNumberConfirmed {phoneConfirmedType} NOT NULL DEFAULT 0);
        """;

    private async Task AssertChangePasswordAndPhoneConfirmedMigrateAsync(string database, string changePasswordType, string phoneConfirmedType, string prefix)
    {
        var csb = await CreateDatabaseAsync(database);
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, UsersDdlWithChangePasswordTypes(changePasswordType, phoneConfirmedType));
            foreach (var kind in new[] { "change", "phone", "both", "neither" })
                await AddUser(conn, $"{prefix}-{kind}", $"{prefix}-{kind}@test.com", null, twoFactor: false);
            await Exec(conn, $"""
                UPDATE dbo.AspNetUsers SET ChangePassword = 1 WHERE Id IN ('{prefix}-change', '{prefix}-both');
                UPDATE dbo.AspNetUsers SET PhoneNumberConfirmed = 1 WHERE Id IN ('{prefix}-phone', '{prefix}-both');
                """);
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Empty(report.Errors);
        Assert.Equal(4, report.UsersCreated);
        Assert.Equal(
            new[] { "FirstName", "LastName", "IsBlocked", "IsDeleted", "DateCreated" },
            report.UserStateColumns);

        async Task AssertFlags(string kind, bool change, bool phone)
        {
            var user = await stores.Users.GetAsync($"{prefix}-{kind}");
            Assert.NotNull(user);
            Assert.Equal(change, user!.PasswordChangeRequired);
            Assert.Equal(phone, user.PhoneNumberConfirmed);
            Assert.True(user.IsActive);
        }
        await AssertFlags("change", change: true, phone: false);
        await AssertFlags("phone", change: false, phone: true);
        await AssertFlags("both", change: true, phone: true);
        await AssertFlags("neither", change: false, phone: false);

        // Upsert rewrites the same users with the same flags.
        var upserted = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.Upsert,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });
        Assert.Empty(upserted.Errors);
        Assert.Equal(4, upserted.UsersUpdated);
        await AssertFlags("change", change: true, phone: false);
        await AssertFlags("both", change: true, phone: true);
        await AssertFlags("neither", change: false, phone: false);

        GC.KeepAlive(tableClients);
    }

    /// <summary>
    /// A source with bit ChangePassword and PhoneNumberConfirmed columns (as IdentityExpress-style schemas carry them) brings each user's two
    /// flags across; a user with neither set has both false.
    /// </summary>
    [Fact]
    public async Task Migrates_ChangePassword_and_PhoneNumberConfirmed_when_present()
        => await AssertChangePasswordAndPhoneConfirmedMigrateAsync("ChangePasswordBit", "bit", "bit", "cpb");

    /// <summary>Integer-typed flag columns are read as non-zero = set, as IsBlocked and IsDeleted are.</summary>
    [Fact]
    public async Task Integer_typed_ChangePassword_and_PhoneNumberConfirmed_columns_are_read_as_nonzero()
        => await AssertChangePasswordAndPhoneConfirmedMigrateAsync("ChangePasswordInt", "int", "tinyint", "cpi");

    /// <summary>Stock ASP.NET Identity always has PhoneNumberConfirmed; it is no user-state column.</summary>
    [Fact]
    public async Task A_stock_identity_schema_reports_no_user_state_columns()
    {
        var csb = await CreateDatabaseAsync("StockIdentity");
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, """
                CREATE TABLE AspNetUsers (
                    Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
                    NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
                    SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), PhoneNumberConfirmed bit, TwoFactorEnabled bit,
                    LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int);
                CREATE TABLE AspNetUserClaims (Id int IDENTITY PRIMARY KEY, UserId nvarchar(256), ClaimType nvarchar(256), ClaimValue nvarchar(max));
                """);
        }

        var report = await NewEngine(BuildStores(fixture.Azurite.GetConnectionString(), out _)).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });

        Assert.Contains("AspNetUsers", report.TablesFound);
        Assert.Empty(report.UserStateColumns);
    }

    /// <summary>
    /// Claim types that differ only in case are one claim: they fold onto the same user field, and the
    /// LAST row by claim Id is the one that stays, spelling and value. Rows for different users are
    /// interleaved, so the Ids of one user's rows are not adjacent, and a claim type no other row shares
    /// keeps its own entry.
    /// </summary>
    [Fact]
    public async Task Claims_are_folded_whatever_their_case_and_the_last_row_by_id_wins()
    {
        var csb = await CreateDatabaseAsync("ClaimCase");
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, UsersDdlWithFlagTypes("bit", "bit"));
            await Exec(conn, "CREATE TABLE dbo.AspNetUserClaims (Id int IDENTITY PRIMARY KEY, UserId nvarchar(256), ClaimType nvarchar(256), ClaimValue nvarchar(max));");
            foreach (var id in new[] { "cc-title", "cc-lower", "cc-upper", "cc-dups", "cc-other" })
                await AddUser(conn, id, $"{id}@test.com", null, twoFactor: false);

            // Interleave users so the rows' Ids are not grouped per user.
            await Exec(conn, """
                INSERT INTO dbo.AspNetUserClaims (UserId, ClaimType, ClaimValue) VALUES
                  ('cc-title',   'Company',  'Acme Co'),
                  ('cc-lower', 'company',  'Lower Co'),
                  ('cc-upper', 'COMPANY',  'Upper Co'),
                  ('cc-title',   'Industry', 'Software'),
                  ('cc-lower', 'industry', 'Mining'),
                  ('cc-upper', 'INDUSTRY', 'Farming'),
                  ('cc-dups',  'Company',  'First Co'),
                  ('cc-dups',  'Industry', 'First Industry'),
                  ('cc-other', 'Department', 'Engineering'),
                  ('cc-dups',  'company',  'Middle Co'),
                  ('cc-dups',  'industry', 'Middle Industry'),
                  ('cc-dups',  'COMPANY',  'Last Co'),
                  ('cc-dups',  'INDUSTRY', 'Last Industry');
                """);
        }

        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        var report = await NewEngine(stores).RunAsync(new DuendeMigrationOptions
        {
            Enabled = true,
            DryRun = false,
            UsersMode = UsersMode.CreateOnly,
            Source = new DuendeMigrationOptions.SourceOptions { ConnectionString = csb.ConnectionString },
        });
        Assert.Empty(report.Errors);
        Assert.Equal(5, report.UsersCreated);

        async Task<AuthUser> Get(string id) => (await stores.Users.GetAsync(id))!;

        var title = await Get("cc-title");
        Assert.Equal("Acme Co", title.CompanyName);
        Assert.Equal(new Dictionary<string, string> { ["Industry"] = "Software" }, title.CustomAttributes);

        var lower = await Get("cc-lower");
        Assert.Equal("Lower Co", lower.CompanyName);
        Assert.Equal(new Dictionary<string, string> { ["industry"] = "Mining" }, lower.CustomAttributes);

        var upper = await Get("cc-upper");
        Assert.Equal("Upper Co", upper.CompanyName);
        Assert.Equal(new Dictionary<string, string> { ["INDUSTRY"] = "Farming" }, upper.CustomAttributes);

        // Three rows of each type in three spellings: one claim, the last row's spelling and value.
        var dups = await Get("cc-dups");
        Assert.Equal("Last Co", dups.CompanyName);
        var industry = Assert.Single(dups.CustomAttributes);
        Assert.Equal("INDUSTRY", industry.Key);
        Assert.Equal("Last Industry", industry.Value);

        Assert.Equal(new Dictionary<string, string> { ["Department"] = "Engineering" }, (await Get("cc-other")).CustomAttributes);

        GC.KeepAlive(tableClients);
    }

    // ---------------------------------------------------------------------------
    // Store wiring (mirrors the CLI StoreFactory / AzureProvider table names).
    // ---------------------------------------------------------------------------
    private static DuendeMigrationStores BuildStores(
        string connectionString, out object tableClients, string tablePrefix = "", Func<IUserStore, IUserStore>? wrapUsers = null,
        bool createTables = true)
    {
        var serviceClient = new TableServiceClient(connectionString);
        var partitioner = EnvPartitioner.Live;
        var created = new List<TableClient>();

        TableClient T(string name)
        {
            var c = serviceClient.GetTableClient(tablePrefix + name);
            if (createTables) c.CreateIfNotExists();
            created.Add(c);
            return c;
        }

        IUserStore users = new TableUserStore(T("Users"), T("UserEmails"), T("UserLogins"), T("UserExternalIds"),
            T("UserFirstNames"), T("UserLastNames"), partitioner);
        var stores = new DuendeMigrationStores
        {
            Users = wrapUsers?.Invoke(users) ?? users,
            Roles = new TableRoleStore(T("Roles"), partitioner),
            Scopes = new TableScopeStore(T("Scopes"), partitioner),
            Clients = new TableClientStore(T("Clients"), partitioner),
            Mfa = new TableMfaStore(T("MfaCredentials"), T("MfaChallenges"), T("MfaWebAuthnIndex"), partitioner),
            SamlProviders = new TableSamlProviderStore(T("SamlProviders"), partitioner),
            OidcProviders = new TableOidcProviderStore(T("OidcProviders"), partitioner),
            SsoDomains = new TableSsoDomainStore(T("SsoDomains"), partitioner),
            Grants = new TableGrantStore(T("Grants"), T("GrantsBySubject"), T("GrantsByExpiry"),
                partitioner, NullLogger<TableGrantStore>.Instance),
        };
        tableClients = created;
        return stores;
    }

    // ---------------------------------------------------------------------------
    // Seed a minimal Duende-shaped schema + the archetype rows.
    // ---------------------------------------------------------------------------
    /// <summary>
    /// An ISecretProvider that can be told apart from a passthrough one: it prefixes what it
    /// protects, so a value written straight through is visibly distinguishable from a protected
    /// reference. PlaintextSecretProvider returns its input, which is exactly why the original defect
    /// was invisible to a test using it.
    /// </summary>
    private sealed class RecordingSecretProvider : ISecretProvider
    {
        public const string Prefix = "test-vault:";

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

        public Task<string> ProtectAsync(string name, string plaintext, CancellationToken ct = default)
        {
            _values[name] = plaintext;
            return Task.FromResult(Prefix + name);
        }

        public Task<string> ResolveAsync(string secretReference, CancellationToken ct = default) =>
            Task.FromResult(secretReference.StartsWith(Prefix, StringComparison.Ordinal)
                && _values.TryGetValue(secretReference[Prefix.Length..], out var value)
                    ? value
                    : secretReference);
    }

    private static async Task SeedDuendeAsync(string connectionString)
    {
        var bcryptHash = BCrypt.Net.BCrypt.HashPassword(BcryptPassword);
        var v3Hash = BuildIdentityV3Hash(V3Password);
        var authenticatorKey = TotpService.Base32Encode(TotpSecret);
        var apiAuthSecretHash = Convert.ToBase64String(SHA512.HashData(Encoding.UTF8.GetBytes(ApiAuthSecret)));

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();

        await Exec(conn, """
            CREATE TABLE AspNetUsers (
                Id nvarchar(256) PRIMARY KEY, UserName nvarchar(256), Email nvarchar(256),
                NormalizedEmail nvarchar(256), EmailConfirmed bit, PasswordHash nvarchar(max),
                SecurityStamp nvarchar(max), PhoneNumber nvarchar(64), TwoFactorEnabled bit,
                LockoutEnd datetimeoffset NULL, LockoutEnabled bit, AccessFailedCount int);
            CREATE TABLE AspNetUserClaims (Id int IDENTITY PRIMARY KEY, UserId nvarchar(256), ClaimType nvarchar(256), ClaimValue nvarchar(max));
            CREATE TABLE AspNetUserLogins (LoginProvider nvarchar(128), ProviderKey nvarchar(256), ProviderDisplayName nvarchar(256), UserId nvarchar(256));
            CREATE TABLE AspNetRoles (Id nvarchar(256) PRIMARY KEY, Name nvarchar(256));
            CREATE TABLE AspNetUserRoles (UserId nvarchar(256), RoleId nvarchar(256));
            CREATE TABLE AspNetUserTokens (UserId nvarchar(256), LoginProvider nvarchar(128), Name nvarchar(128), Value nvarchar(max));
            CREATE TABLE Clients (
                Id int IDENTITY PRIMARY KEY, ClientId nvarchar(256), ClientName nvarchar(256), Description nvarchar(max),
                ClientUri nvarchar(max), LogoUri nvarchar(max), Enabled bit, RequirePkce bit, RequireClientSecret bit,
                AllowOfflineAccess bit, AlwaysIncludeUserClaimsInIdToken bit, RequireConsent bit,
                AccessTokenLifetime int, IdentityTokenLifetime int, AuthorizationCodeLifetime int,
                AbsoluteRefreshTokenLifetime int, SlidingRefreshTokenLifetime int, RefreshTokenUsage int,
                RefreshTokenExpiration int, FrontChannelLogoutUri nvarchar(max), FrontChannelLogoutSessionRequired bit,
                BackChannelLogoutUri nvarchar(max), BackChannelLogoutSessionRequired bit, DeviceCodeLifetime int);
            CREATE TABLE ClientSecrets (Id int IDENTITY PRIMARY KEY, ClientId int, Value nvarchar(max), Expiration datetime2 NULL);
            CREATE TABLE ClientGrantTypes (Id int IDENTITY PRIMARY KEY, ClientId int, GrantType nvarchar(256));
            CREATE TABLE OidcProviderConfigurations (
                Id int PRIMARY KEY, MetadataLocation nvarchar(max), ConnectionName nvarchar(256),
                RedirectUrl nvarchar(max), AllowedDomains nvarchar(max), ClientId nvarchar(256),
                ClientSecret nvarchar(max));
            CREATE TABLE PersistedGrants (
                [Key] nvarchar(200) PRIMARY KEY, [Type] nvarchar(50), SubjectId nvarchar(200),
                ClientId nvarchar(200), [Data] nvarchar(max), CreationTime datetime2,
                Expiration datetime2 NULL, ConsumedTime datetime2 NULL);
            """);

        // An upstream OIDC provider whose client secret must not land in the store as cleartext.
        await Exec(conn, """
            INSERT INTO OidcProviderConfigurations
              (Id, MetadataLocation, ConnectionName, RedirectUrl, AllowedDomains, ClientId, ClientSecret)
            VALUES
              (7, 'https://idp.test/.well-known/openid-configuration', 'Upstream', 'https://app.test/cb',
               'acme.test', 'upstream-client', 'upstream-secret-value');
            """);

        // A Duende refresh grant. Its Key is the HASH of the handle, which is the whole problem.
        await Exec(conn, """
            INSERT INTO PersistedGrants ([Key], [Type], SubjectId, ClientId, [Data], CreationTime, Expiration)
            VALUES ('hashed-key-not-a-handle', 'refresh_token', 'u-bcrypt', 'api_auth', '{}',
                    GETUTCDATE(), DATEADD(day, 30, GETUTCDATE()));
            """);

        // Users
        await AddUser(conn, "u-bcrypt", "bcrypt@test.com", bcryptHash, twoFactor: false);
        await AddUser(conn, "u-v3", "v3@test.com", v3Hash, twoFactor: false);
        await AddUser(conn, "u-sso", "sso@test.com", null, twoFactor: false);
        await AddUser(conn, PipeId, "pipe@acme.com", bcryptHash, twoFactor: false);
        await AddUser(conn, HexId, "hex@test.com", bcryptHash, twoFactor: false);
        await AddUser(conn, "u-totp", "totp@test.com", bcryptHash, twoFactor: true);

        // Claims for the bcrypt user (folded + one email claim that must be dropped).
        await Exec(conn, """
            INSERT INTO AspNetUserClaims (UserId, ClaimType, ClaimValue) VALUES
              ('u-bcrypt','given_name','Ada'),
              ('u-bcrypt','family_name','Lovelace'),
              ('u-bcrypt','company','Analytical Engines'),
              ('u-bcrypt','org_id','org-42'),
              ('u-bcrypt','email','bcrypt@test.com');
            """);

        // Google external login for the SSO user.
        await Exec(conn, "INSERT INTO AspNetUserLogins (LoginProvider, ProviderKey, ProviderDisplayName, UserId) VALUES ('Google','google-123','Google','u-sso');");

        // Role + membership.
        await Exec(conn, "INSERT INTO AspNetRoles (Id, Name) VALUES ('r1','admin'); INSERT INTO AspNetUserRoles (UserId, RoleId) VALUES ('u-bcrypt','r1');");

        // MFA tokens for the TOTP user.
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO AspNetUserTokens (UserId, LoginProvider, Name, Value) VALUES
                  ('u-totp','[AspNetUserStore]','AuthenticatorKey', @key),
                  ('u-totp','[AspNetUserStore]','RecoveryCodes', 'ABCD-2345;WXYZ-6789');
                """;
            cmd.Parameters.AddWithValue("@key", authenticatorKey);
            await cmd.ExecuteNonQueryAsync();
        }

        // api_auth client with a SHA512 secret + a grant type.
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO Clients (ClientId, ClientName, Enabled, RequirePkce, RequireClientSecret, AllowOfflineAccess,
                    AlwaysIncludeUserClaimsInIdToken, RequireConsent, AccessTokenLifetime, IdentityTokenLifetime,
                    AuthorizationCodeLifetime, AbsoluteRefreshTokenLifetime, SlidingRefreshTokenLifetime,
                    RefreshTokenUsage, RefreshTokenExpiration, FrontChannelLogoutSessionRequired,
                    BackChannelLogoutSessionRequired, DeviceCodeLifetime)
                VALUES ('api_auth','API Auth',1,0,1,0,0,0,3600,300,300,2592000,1296000,1,1,1,1,300);
                INSERT INTO ClientSecrets (ClientId, Value, Expiration)
                    VALUES ((SELECT Id FROM Clients WHERE ClientId='api_auth'), @secret, NULL);
                INSERT INTO ClientGrantTypes (ClientId, GrantType)
                    VALUES ((SELECT Id FROM Clients WHERE ClientId='api_auth'), 'client_credentials');
                """;
            cmd.Parameters.AddWithValue("@secret", apiAuthSecretHash);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task AddUser(SqlConnection conn, string id, string email, string? passwordHash, bool twoFactor)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AspNetUsers (Id, UserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp,
                PhoneNumber, TwoFactorEnabled, LockoutEnd, LockoutEnabled, AccessFailedCount)
            VALUES (@id, @email, @email, @nemail, 1, @hash, @stamp, NULL, @tf, NULL, 1, 0);
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@email", email);
        cmd.Parameters.AddWithValue("@nemail", email.ToUpperInvariant());
        cmd.Parameters.AddWithValue("@hash", (object?)passwordHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@stamp", Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("@tf", twoFactor);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task Exec(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Builds an ASP.NET Identity v3 password hash (marker 0x01, PRF=SHA256) for a known password.</summary>
    private static string BuildIdentityV3Hash(string password, int iterations = 100_000)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var subkey = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
        var output = new byte[13 + salt.Length + subkey.Length];
        output[0] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(1), 1); // PRF = HMAC-SHA256
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(5), (uint)iterations);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(9), (uint)salt.Length);
        salt.CopyTo(output.AsSpan(13));
        subkey.CopyTo(output.AsSpan(13 + salt.Length));
        return Convert.ToBase64String(output);
    }
}
