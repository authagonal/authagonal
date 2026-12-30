using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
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

    private readonly OidcMockHandler _oidcMock = new() { Subject = "upstream-person" };
    protected readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private HttpClient _admin = null!;

    protected IUserStore Users => _factory.Services.GetRequiredService<IUserStore>();
    private IMfaStore Mfa => _factory.Services.GetRequiredService<IMfaStore>();
    private IGrantStore Grants => _factory.Services.GetRequiredService<IGrantStore>();

    /// <param name="states">Where the federation sign-in states are kept, whichever stores are under test.</param>
    protected InvitationResetScenarios(AzuriteFixture states) => _factory = new AuthagonalTestFactory
    {
        OidcHttpHandler = _oidcMock,
        AzuriteConnectionString = states.ConnectionString,
    };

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

    [Fact]
    public async Task AnAccountAnAdministratorConfirmed_KeepsWhatItHas()
    {
        var user = await SeedAsync(confirmed: false);
        await SetUpAsync(user.Id);
        var stamp = (await Users.GetAsync(user.Id))!.SecurityStamp;
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{stamp}||{user.Email}||{expires}"));
        var confirmed = await _admin.PostAsync($"/api/v1/profile/confirm-email?token={Uri.EscapeDataString(token)}", null);
        Assert.True(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());

        await UnconfirmAndAssertAResendKeepsAsync(user.Id);
    }

    // The same, confirmed by an administrator's edit of the account.
    [Fact]
    public async Task AnAddressAnAdministratorSaidWasConfirmed_IsRecorded()
    {
        var user = await SeedAsync(confirmed: false);
        await SetUpAsync(user.Id);
        var said = await _admin.PutAsJsonAsync("/api/v1/profile/", new { userId = user.Id, emailConfirmed = true });
        Assert.True(said.IsSuccessStatusCode, await said.Content.ReadAsStringAsync());

        await UnconfirmAndAssertAResendKeepsAsync(user.Id);
    }

    // A directory's rename leaves the account marked confirmed, at an address nobody confirmed. What was confirmed is
    // the address it left.
    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task ADirectoryRename_LeavesOnRecordTheAddressThatWasConfirmed(string verb)
    {
        var (_, token) = await _factory.SeedScimClientAsync("directory-of-the-tenant", null);
        var directory = _factory.CreateClient();
        directory.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var (email, moved) = ($"{Guid.NewGuid():N}@rename.test", $"{Guid.NewGuid():N}@renamed.test");
        var created = await directory.PostAsJsonAsync("/scim/v2/Users", new { userName = email });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var userId = (await Users.FindByEmailAsync(email))!.Id;

        var renamed = verb == "PUT"
            ? await directory.PutAsJsonAsync($"/scim/v2/Users/{userId}", new { userName = moved })
            : await directory.PatchAsJsonAsync($"/scim/v2/Users/{userId}",
                new { Operations = new[] { new { op = "Replace", path = "userName", value = moved } } });
        Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync());

        var stored = (await Users.GetAsync(userId))!;
        Assert.Equal(moved, stored.Email);
        Assert.Equal(
            PasswordResetTokens.AddressHash(email),
            stored.CustomAttributes.GetValueOrDefault(UserInviteOperations.ConfirmedByLinkAttribute));
        Assert.False(UserInviteOperations.HasAccepted(stored));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnInvitationAcceptedThroughATrustedProvider_KeepsWhatItHas(string protocol)
    {
        var email = $"{Guid.NewGuid():N}@invite.test";
        var invited = await _admin.PostAsJsonAsync("/api/v1/profile/invite", new { email });
        Assert.Equal(HttpStatusCode.OK, invited.StatusCode);
        var userId = (await Users.FindByEmailAsync(email))!.Id;

        await SignInThroughAsync(protocol, email);
        await SetUpAsync(userId);

        await UnconfirmAndAssertAResendKeepsAsync(userId, logins: 2);
    }

    // A mailed link proves control of the address it was sent to, and of no address the account moves to afterwards.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APasswordLink_CountsOnlyForTheAddressItWasSentTo(bool invitation)
    {
        var user = await SeedAsync(confirmed: !invitation);
        var token = invitation ? await ResendAsync(user.Id) : await ForgotAsync(user.Email);
        var hash = (await Users.GetAsync(user.Id))!.PasswordHash;
        await MoveAsync(user.Id);

        var response = await _client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "NewPass1234!" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_token", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var after = (await Users.GetAsync(user.Id))!;
        Assert.False(after.EmailConfirmed);
        Assert.Equal(hash, after.PasswordHash);
    }

    // A link sent before the upgrade does not say where it went.
    [Fact]
    public async Task APasswordLinkThatDoesNotSayWhereItWent_IsGoodAsBefore()
    {
        var user = await SeedAsync(confirmed: true);
        var token = Guid.NewGuid().ToString("N");
        await Grants.StoreAsync(new PersistedGrant
        {
            Key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant(),
            Type = "password_reset", SubjectId = user.Id, ClientId = "auth", Data = user.Id,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        await MoveAsync(user.Id);

        var response = await _client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "NewPass1234!" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // A link mailed to an address shows who holds that address, and nothing of one the account moves to afterwards.
    [Fact]
    public async Task AnAcceptance_DoesNotCountForAnAddressTheAccountMovedTo()
    {
        var userId = await InviteAndAcceptAsync();
        await SetUpAsync(userId);
        await MoveAsync(userId);
        var before = (await Users.GetAsync(userId))!;

        await ResendAsync(userId);

        await AssertRemovedAsync(userId, before);
    }

    [Fact]
    public async Task AnAddressChangedAndChangedBack_CountsAgain()
    {
        var userId = await InviteAndAcceptAsync();
        await SetUpAsync(userId);
        var (email, normalized) = ((await Users.GetAsync(userId))!.Email, (await Users.GetAsync(userId))!.NormalizedEmail);
        await MoveAsync(userId);
        var user = (await Users.GetAsync(userId))!;
        (user.Email, user.NormalizedEmail) = (email, normalized);
        await Users.UpdateAsync(user);

        await UnconfirmAndAssertAResendKeepsAsync(userId);
    }

    // What releases of this mark before it named an address wrote: the time.
    [Fact]
    public async Task ARecordThatNamesNoAddress_IsNoAcceptance()
    {
        var user = await SeedAsync(confirmed: false);
        await SetUpAsync(user.Id);
        var stored = (await Users.GetAsync(user.Id))!;
        stored.CustomAttributes["authagonal:server_record_no_registration_can_write:address_confirmed_by_link"] =
            DateTimeOffset.UtcNow.ToString("O");
        await Users.UpdateAsync(stored);
        var before = (await Users.GetAsync(user.Id))!;

        await ResendAsync(user.Id);

        await AssertRemovedAsync(user.Id, before);
    }

    // An administrator vouches for a membership, not for whoever set the password or linked a sign-in.
    [Fact]
    public async Task AnAccountAnAdministratorMadeAnActiveMember_IsStillResetByAnInvitation()
    {
        _factory.OrganizationStore.With("org-a", "acme", "Acme");
        var user = await SeedAsync(confirmed: false);
        await SetUpAsync(user.Id);
        var added = await _admin.PostAsJsonAsync("/api/v1/organizations/org-a/members", new { userId = user.Id });
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
        foreach (var status in new[] { "invited", "active" })
        {
            var set = await _admin.PutAsJsonAsync($"/api/v1/organizations/org-a/members/{user.Id}", new { status });
            Assert.True(set.IsSuccessStatusCode, await set.Content.ReadAsStringAsync());
        }
        var before = (await Users.GetAsync(user.Id))!;

        await ResendAsync(user.Id);

        await AssertRemovedAsync(user.Id, before);
    }

    // ----- helpers -----

    private async Task UnconfirmAndAssertAResendKeepsAsync(string userId, int logins = 1)
    {
        var user = (await Users.GetAsync(userId))!;
        user.EmailConfirmed = false;
        await Users.UpdateAsync(user);
        user = (await Users.GetAsync(userId))!;

        await ResendAsync(userId);

        await AssertKeptAsync(userId, user.PasswordHash, user.SecurityStamp, logins);
    }

    private async Task<string> InviteAndAcceptAsync()
    {
        var email = $"{Guid.NewGuid():N}@invite.test";
        var response = await _admin.PostAsJsonAsync("/api/v1/profile/invite", new { email });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var accepted = await _client.PostAsJsonAsync(
            "/api/auth/reset-password", new { token = LastToken(), newPassword = Password });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        return (await Users.FindByEmailAsync(email))!.Id;
    }

    /// <summary>Nothing of what <see cref="SetUpAsync"/> and <paramref name="before"/> held signs in any more.</summary>
    private async Task AssertRemovedAsync(string userId, AuthUser before)
    {
        var after = (await Users.GetAsync(userId))!;
        Assert.NotEqual(before.PasswordHash, after.PasswordHash);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.False(after.MfaEnabled);
        Assert.Empty(await Mfa.GetCredentialsAsync(userId));
        Assert.Empty(await Users.GetLoginsAsync(userId));
        Assert.DoesNotContain(await Grants.GetBySubjectAsync(userId), g => g.Type == PersistedGrantTypes.RefreshToken);
    }

    /// <summary>A first sign-in through a connection of no organisation that is trusted for the address.</summary>
    protected async Task SignInThroughAsync(string protocol, string email)
    {
        var browser = _factory.CreateClient(new() { AllowAutoRedirect = false });
        HttpResponseMessage callback;
        if (protocol == "oidc")
        {
            _oidcMock.Email = email;
            var connection = await CreateConnectionAsync("/api/v1/oidc/connections", new
            {
                connectionName = "c",
                metadataLocation = $"{_oidcMock.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                allowedDomains = new[] { "invite.test" },
            });
            var config = (await _factory.OidcProviderStore.GetAsync(connection))!;
            config.AutoLinkExistingByEmail = true;
            await _factory.OidcProviderStore.UpsertAsync(config);

            var login = await browser.GetAsync($"/oidc/{connection}/login?returnUrl=/");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            _oidcMock.Nonce = qs["nonce"]!;
            callback = await browser.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}");
        }
        else
        {
            var connection = await CreateConnectionAsync("/api/v1/saml/connections", new
            {
                connectionName = "s",
                entityId = "https://sp.test/invite",
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                allowedDomains = new[] { "invite.test" },
            });
            var start = await browser.GetAsync($"/saml/{connection}/login");
            var query = HttpUtility.ParseQueryString(new Uri(start.Headers.Location!.ToString()).Query);
            using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(deflate, Encoding.UTF8);
            var doc = new XmlDocument();
            doc.LoadXml(await reader.ReadToEndAsync());
            var response = SamlTestHelper.BuildSignedResponse(
                $"{AuthagonalTestFactory.TestIssuer}/saml/{connection}/acs", "https://sp.test/invite", email,
                inResponseTo: doc.DocumentElement!.GetAttribute("ID"), email: email);
            callback = await browser.PostAsync($"/saml/{connection}/acs",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
        }

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location!.ToString());
    }

    private async Task<string> CreateConnectionAsync(string url, object body)
    {
        var response = await _admin.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }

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

    protected async Task<AuthUser> SeedAsync(bool confirmed)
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

    private async Task AssertKeptAsync(string userId, string? hash, string? stamp, int logins = 1)
    {
        var user = (await Users.GetAsync(userId))!;
        Assert.Equal(hash, user.PasswordHash);
        Assert.Equal(stamp, user.SecurityStamp);
        Assert.True(user.MfaEnabled);
        Assert.Single(await Mfa.GetCredentialsAsync(userId));
        Assert.Equal(logins, (await Users.GetLoginsAsync(userId)).Count);
        Assert.Contains(await Grants.GetBySubjectAsync(userId), g => g.Type == PersistedGrantTypes.RefreshToken);
    }

    private string LastToken() =>
        HttpUtility.ParseQueryString(new Uri(_factory.EmailService.SentEmails.Last().CallbackUrl).Query)["p"]!;

    private async Task<string> ForgotAsync(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return LastToken();
    }

    // As a directory moves an account: to an address nobody has proved.
    private async Task MoveAsync(string userId)
    {
        var user = (await Users.GetAsync(userId))!;
        user.Email = $"{Guid.NewGuid():N}@elsewhere.test";
        user.NormalizedEmail = user.Email.ToUpperInvariant();
        user.EmailConfirmed = false;
        await Users.UpdateAsync(user);
    }

    private async Task<string> ResendAsync(string userId)
    {
        var sent = _factory.EmailService.SentEmails.Count;
        var response = await _admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(sent + 1, _factory.EmailService.SentEmails.Count);
        return LastToken();
    }
}

public sealed class InvitationResetTests(AzuriteFixture azurite)
    : InvitationResetScenarios(azurite), IClassFixture<AzuriteFixture>;

public abstract class SqlInvitationResetScenarios(AzuriteFixture states) : InvitationResetScenarios(states)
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

    // On a store that refuses a stale write, so what the resend writes is judged again on what the sign-in left.
    [Theory]
    [InlineData("oidc", 1)]
    [InlineData("saml", 1)]
    [InlineData("oidc", 3)]
    [InlineData("saml", 3)]
    public async Task ASignInThroughATrustedConnectionThatCompletesDuringAResend_IsAccepted(string protocol, int overWrite)
    {
        var user = await SeedAsync(confirmed: false);
        var writes = 0;
        var users = Intercept<IUserStore>.Around(Users, (method, args, call) =>
        {
            // The first write clears the password; the third, the last, gives the account one nobody knows.
            if (method.Name != nameof(IUserStore.UpdateAsync) || ++writes != overWrite)
                return call();
            return SignInFirst();

            async Task SignInFirst()
            {
                await SignInThroughAsync(protocol, user.Email);
                await (Task)call()!;
            }
        });
        var invites = _factory.EmailService.SentEmails.Count;

        await using var scope = _factory.Services.CreateAsyncScope();
        var result = await ActivatorUtilities.CreateInstance<UserInviteOperations>(scope.ServiceProvider, users)
            .ResendInviteAsync(user.Id, null, "admin", CancellationToken.None);

        Assert.True(writes >= overWrite);
        Assert.Equal("already_accepted", result.Error);
        Assert.Equal(invites, _factory.EmailService.SentEmails.Count);
        var login = Assert.Single(await Users.GetLoginsAsync(user.Id));
        Assert.StartsWith(protocol + ":", login.Provider);
        var after = (await Users.GetAsync(user.Id))!;
        Assert.Null(after.PasswordHash);
        Assert.False(after.EmailConfirmed);
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
    }
}

public sealed class SqliteInvitationResetTests(AzuriteFixture azurite)
    : SqlInvitationResetScenarios(azurite), IClassFixture<AzuriteFixture>
{
    protected override SqlDataSource Source() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresInvitationResetTests(PostgresFixture postgres, AzuriteFixture azurite)
    : SqlInvitationResetScenarios(azurite), IClassFixture<AzuriteFixture>
{
    protected override SqlDataSource Source() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoInvitationResetTests(DynamoFixture dynamo, AzuriteFixture azurite)
    : InvitationResetScenarios(azurite), IClassFixture<AzuriteFixture>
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
public sealed class AzureInvitationResetTests(AzuriteFixture azurite) : InvitationResetScenarios(azurite)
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
