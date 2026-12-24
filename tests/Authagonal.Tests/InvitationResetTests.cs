using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Web;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// An invitation sent to an account whose address was never confirmed leaves nothing set up before it that could
/// sign in to the account, and an account that had already accepted one keeps what it has.
/// </summary>
public abstract class InvitationResetScenarios : IAsyncLifetime
{
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private HttpClient _admin = null!;

    private IUserStore Users => _factory.Services.GetRequiredService<IUserStore>();
    private IMfaStore Mfa => _factory.Services.GetRequiredService<IMfaStore>();
    private IGrantStore Grants => _factory.Services.GetRequiredService<IGrantStore>();

    /// <summary>Puts the stores under test into the host, before it starts.</summary>
    protected virtual Task UseStoresAsync(AuthagonalTestFactory factory) => Task.CompletedTask;

    public virtual async Task InitializeAsync()
    {
        await UseStoresAsync(_factory);
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
    }

    public virtual async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task AnInvitationToAnUnconfirmedAccount_RemovesWhatWasSetUpBeforeIt()
    {
        var user = await SeedAsync(confirmed: false);
        await SetUpAsync(user.Id);
        var before = (await Users.GetAsync(user.Id))!;
        var (hash, stamp) = (before.PasswordHash, before.SecurityStamp);

        var token = await ResendAsync(user.Id);

        var after = (await Users.GetAsync(user.Id))!;
        Assert.NotEqual(hash, after.PasswordHash);
        Assert.NotEqual(stamp, after.SecurityStamp);
        Assert.False(after.MfaEnabled);
        Assert.Empty(await Mfa.GetCredentialsAsync(user.Id));
        Assert.Empty(await Users.GetLoginsAsync(user.Id));
        Assert.DoesNotContain(await Grants.GetBySubjectAsync(user.Id), g => g.Type == PersistedGrantTypes.RefreshToken);

        // The invitation that was just sent still works.
        var redeemed = await _client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "Another1234!" });
        Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAccountThatHadAcceptedAnInvitation_KeepsWhatItHas(bool intoAnOrganization)
    {
        _factory.OrganizationStore.With("org-a", "acme", "Acme");
        var email = $"{Guid.NewGuid():N}@invite.test";
        var response = await _admin.PostAsJsonAsync("/api/v1/profile/invite",
            new { email, organizationId = intoAnOrganization ? "org-a" : null });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var userId = (await Users.FindByEmailAsync(email))!.Id;
        var accepted = await _client.PostAsJsonAsync(
            "/api/auth/reset-password", new { token = LastToken(), newPassword = Password });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await SetUpAsync(userId);
        var user = (await Users.GetAsync(userId))!;
        user.EmailConfirmed = false;
        await Users.UpdateAsync(user);
        var (hash, stamp) = (user.PasswordHash, user.SecurityStamp);

        await ResendAsync(userId);

        await AssertKeptAsync(userId, hash, stamp);
    }

    // Releases up to 0.32.0 stored any attribute name of up to 64 characters that a registration sent, so a row
    // one of them wrote can carry the name a link record had before it was made longer than that.
    [Fact]
    public async Task ARowCarryingAShortNameARegistrationCouldWrite_IsStillResetByAnInvitation()
    {
        var user = await SeedAsync(confirmed: false);
        await SetUpAsync(user.Id);
        var stored = (await Users.GetAsync(user.Id))!;
        stored.CustomAttributes["authagonal:address_confirmed_by_link"] = "set";
        await Users.UpdateAsync(stored);

        await ResendAsync(user.Id);

        var after = (await Users.GetAsync(user.Id))!;
        Assert.False(after.MfaEnabled);
        Assert.Empty(await Mfa.GetCredentialsAsync(user.Id));
        Assert.Empty(await Users.GetLoginsAsync(user.Id));
        Assert.DoesNotContain(await Grants.GetBySubjectAsync(user.Id), g => g.Type == PersistedGrantTypes.RefreshToken);
    }

    [Fact]
    public async Task AConfirmedAccount_IsNotInvitedAgain_AndKeepsWhatItHas()
    {
        var user = await SeedAsync(confirmed: true);
        await SetUpAsync(user.Id);
        var before = (await Users.GetAsync(user.Id))!;
        var (hash, stamp) = (before.PasswordHash, before.SecurityStamp);

        var response = await _admin.PostAsync($"/api/v1/profile/{user.Id}/resend-invite", null);

        Assert.False(response.IsSuccessStatusCode);
        await AssertKeptAsync(user.Id, hash, stamp);
    }

    // ----- helpers -----

    /// <summary>A second factor, an external sign-in method and a refresh grant.</summary>
    private async Task SetUpAsync(string userId)
    {
        await Mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = "factor-" + userId, UserId = userId, Type = MfaCredentialType.Totp, CreatedAt = DateTimeOffset.UtcNow,
        });
        await Users.AddLoginAsync(new ExternalLoginInfo
        {
            UserId = userId, Provider = "idp", ProviderKey = "subject-" + userId,
        });
        await Grants.StoreAsync(new PersistedGrant
        {
            Key = "refresh-" + userId, Type = PersistedGrantTypes.RefreshToken, SubjectId = userId,
            ClientId = AuthagonalTestFactory.TestClientId, Data = "{}",
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        var user = (await Users.GetAsync(userId))!;
        user.MfaEnabled = true;
        await Users.UpdateAsync(user);
    }

    private async Task<AuthUser> SeedAsync(bool confirmed)
    {
        var email = $"{Guid.NewGuid():N}@invite.test";
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"), Email = email, NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = _factory.Services.GetRequiredService<PasswordHasher>().HashPassword(Password),
            EmailConfirmed = confirmed, FirstName = "Test", LastName = "User", LockoutEnabled = true,
            SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), CreatedAt = DateTimeOffset.UtcNow,
        };
        await Users.CreateAsync(user);
        return user;
    }

    private async Task AssertKeptAsync(string userId, string? hash, string? stamp)
    {
        var user = (await Users.GetAsync(userId))!;
        Assert.Equal(hash, user.PasswordHash);
        Assert.Equal(stamp, user.SecurityStamp);
        Assert.True(user.MfaEnabled);
        Assert.Single(await Mfa.GetCredentialsAsync(userId));
        Assert.Single(await Users.GetLoginsAsync(userId));
        Assert.Contains(await Grants.GetBySubjectAsync(userId), g => g.Type == PersistedGrantTypes.RefreshToken);
    }

    private string LastToken() =>
        HttpUtility.ParseQueryString(new Uri(_factory.EmailService.SentEmails.Last().CallbackUrl).Query)["p"]!;

    private async Task<string> ResendAsync(string userId)
    {
        var sent = _factory.EmailService.SentEmails.Count;
        var response = await _admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(sent + 1, _factory.EmailService.SentEmails.Count);
        return LastToken();
    }
}

public sealed class InvitationResetTests : InvitationResetScenarios;

public abstract class SqlInvitationResetScenarios : InvitationResetScenarios
{
    private SqlDataSource _source = null!;

    protected abstract SqlDataSource Source();

    protected override async Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        _source = Source();
        var prefix = $"Ir{Guid.NewGuid():N}"[..12];
        var tables = await _source.EnsureTablesAsync([.. new[]
        {
            "Users", "Emails", "Logins", "ExtIds", "FirstNames", "LastNames",
            "Factors", "Challenges", "WebAuthn", "Grants", "BySubject", "ByExpiry",
        }.Select(name => prefix + name)]);
        SqlTable T(string name) => tables[prefix + name];
        factory.UserStoreOverride = new SqlUserStore(T("Users"), T("Emails"), T("Logins"), T("ExtIds"),
            T("FirstNames"), T("LastNames"), EnvPartitioner.Live);
        factory.OverrideStores = services => services
            .AddSingleton<IMfaStore>(new SqlMfaStore(T("Factors"), T("Challenges"), T("WebAuthn"), EnvPartitioner.Live))
            .AddSingleton<IGrantStore>(new SqlGrantStore(T("Grants"), T("BySubject"), T("ByExpiry"),
                EnvPartitioner.Live, NullLogger<SqlGrantStore>.Instance));
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
    }
}

public sealed class SqliteInvitationResetTests : SqlInvitationResetScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresInvitationResetTests(PostgresFixture postgres) : SqlInvitationResetScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoInvitationResetTests(DynamoFixture dynamo) : InvitationResetScenarios
{
    protected override async Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        var db = dynamo.CreateClient();
        var prefix = $"ir{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        factory.UserStoreOverride = new DynamoUserStore(await T("Users"), await T("Emails"), await T("Logins"),
            await T("ExtIds"), null, null, EnvPartitioner.Live);
        var mfa = new DynamoMfaStore(await T("Factors"), await T("Challenges"), await T("WebAuthn"), EnvPartitioner.Live);
        var grants = new DynamoGrantStore(await T("Grants"), await T("BySubject"), await T("ByExpiry"),
            EnvPartitioner.Live, NullLogger<DynamoGrantStore>.Instance);
        factory.OverrideStores = services => services.AddSingleton<IMfaStore>(mfa).AddSingleton<IGrantStore>(grants);
    }
}

[Collection("Azurite")]
public sealed class AzureInvitationResetTests(AzuriteFixture azurite) : InvitationResetScenarios
{
    protected override Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        var cs = azurite.ConnectionString;
        var prefix = $"ir{Guid.NewGuid():N}"[..16];
        factory.UserStoreOverride = AzureStores.UserStore(cs, prefix);
        var mfa = new TableMfaStore(AzureStores.Table(cs, prefix + "Factors"), AzureStores.Table(cs, prefix + "Challenges"),
            AzureStores.Table(cs, prefix + "WebAuthn"), EnvPartitioner.Live);
        var grants = new TableGrantStore(AzureStores.Table(cs, prefix + "Grants"), AzureStores.Table(cs, prefix + "BySubject"),
            AzureStores.Table(cs, prefix + "ByExpiry"), EnvPartitioner.Live, NullLogger<TableGrantStore>.Instance);
        factory.OverrideStores = services => services.AddSingleton<IMfaStore>(mfa).AddSingleton<IGrantStore>(grants);
        return Task.CompletedTask;
    }
}
