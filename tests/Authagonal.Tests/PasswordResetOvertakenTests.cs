using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A password reset link writes its password only over the account it was made valid for. What an administrator or a
/// directory does to that account while the link is being redeemed stands, and the link does not outlive it. Run
/// against each shipped user and grant store, since it is their conditional writes that order the two.
/// </summary>
public abstract class PasswordResetOvertakenScenarios : IAsyncLifetime
{
    private const string Before = "Test1234!";
    private const string FromTheLink = "Changed-Passw0rd!";
    private const string FromTheAdministrator = "Administrators-Passw0rd!";

    private readonly AuthagonalTestFactory _factory = new();
    private IUserStore _users = null!;
    private IGrantStore _grants = null!;
    private HttpClient _admin = null!;
    private AuthUser _user = null!;
    private Func<string, Task>? _onUserCall;
    private Func<string, object?[], Task>? _onGrantCall;
    private Func<string, object?[], Task>? _afterGrantCall;

    protected abstract Task<(IUserStore Users, IGrantStore Grants)> CreateStoresAsync();

    public virtual async Task InitializeAsync()
    {
        (_users, _grants) = await CreateStoresAsync();
        var users = Intercept<IUserStore>.Around(_users, (method, _, call) =>
        {
            _onUserCall?.Invoke(method.Name).GetAwaiter().GetResult();
            return call();
        });
        var grants = Intercept<IGrantStore>.Around(_grants, (method, args, call) =>
        {
            _onGrantCall?.Invoke(method.Name, args).GetAwaiter().GetResult();
            var result = call();
            if (_afterGrantCall is { } after)
            {
                ((Task)result!).GetAwaiter().GetResult();
                after(method.Name, args).GetAwaiter().GetResult();
            }

            return result;
        });
        _factory.UserStoreOverride = users;
        _factory.OverrideStores = services => services.AddSingleton<IGrantStore>(grants);

        var client = _factory.CreateClient();
        await _factory.SeedTestDataAsync();
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(client));

        var email = $"{Guid.NewGuid():N}@reset.test";
        _user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = _factory.Services.GetRequiredService<PasswordHasher>().HashPassword(Before),
            EmailConfirmed = true,
            LockoutEnabled = true,
            IsActive = true,
            SecurityStamp = NewStamp(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _users.CreateAsync(_user);
    }

    public virtual async Task DisposeAsync() => await _factory.DisposeAsync();

    // ----- What an administrator does between the claim of the link and the write -----

    [Fact]
    public async Task APasswordAnAdministratorSetsMeanwhile_Stays()
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(() => SetPasswordAsync());

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(FromTheAdministrator);
        await AssertNoLongerGoodAsync(await ResetAsync(link));
        await AssertPasswordIsAsync(FromTheAdministrator);
    }

    [Fact]
    public async Task ADeactivationByAnAdministratorMeanwhile_Stays()
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(() => DeactivateAsync());

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(Before);
        Assert.False((await StoredAsync()).IsActive);
        await ChangeAsync(a => a.IsActive = true);
        await AssertNoLongerGoodAsync(await ResetAsync(link));
    }

    // A directory's deactivation writes the account without moving its security stamp.
    [Fact]
    public async Task ADeactivationThatLeavesTheStampAlone_Stays()
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(() => ChangeAsync(a => a.IsActive = false));

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(Before);
        await ChangeAsync(a => a.IsActive = true);
        await AssertNoLongerGoodAsync(await ResetAsync(link));
    }

    [Fact]
    public async Task AnAddressMovedMeanwhile_EndsTheLink()
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(() => ChangeAsync(a =>
        {
            a.Email = $"moved-{a.Email}";
            a.NormalizedEmail = a.Email.ToUpperInvariant();
        }));

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(Before);
        await AssertNoLongerGoodAsync(await ResetAsync(link));
    }

    [Fact]
    public async Task AnAccountDeactivatedBeforeTheLinkIsFollowed_KeepsItsPassword_AndTheLink()
    {
        var link = await LinkAsync();
        await ChangeAsync(a => a.IsActive = false);

        await AssertNoLongerGoodAsync(await ResetAsync(link));
        await AssertPasswordIsAsync(Before);

        await ChangeAsync(a => a.IsActive = true);
        var response = await ResetAsync(link);
        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        await AssertPasswordIsAsync(FromTheLink);
    }

    [Fact]
    public async Task AnAdministratorsDeactivation_EndsTheLinkByItself()
    {
        var link = await LinkAsync();
        await DeactivateAsync();
        await ChangeAsync(a => a.IsActive = true);

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(Before);
    }

    [Fact]
    public async Task AnAdministratorsResetOfSecondFactorsMeanwhile_Stands()
    {
        await ChangeAsync(a => a.MfaEnabled = true);
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(async () =>
            (await _admin.DeleteAsync($"/api/v1/profile/{_user.Id}/mfa")).EnsureSuccessStatusCode());

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(Before);
    }

    // ----- Overlaps that are nobody's change to the password -----

    [Fact]
    public async Task AProfileChangeMeanwhile_IsKept_AndThePasswordIsSet()
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(() => ChangeAsync(a => a.CompanyName = "Rival"));

        var response = await ResetAsync(link);

        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        await AssertPasswordIsAsync(FromTheLink);
        Assert.Equal("Rival", (await StoredAsync()).CompanyName);
    }

    [Fact]
    public async Task AFirstEnrolmentCompletedMeanwhile_DoesNotEndTheLink()
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(() => EnrolAsync(Before));

        var response = await ResetAsync(link);

        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        await AssertPasswordIsAsync(FromTheLink);
        Assert.True((await StoredAsync()).MfaEnabled);
    }

    // An enrolment moves the security stamp once before its factor is active and multi-factor is on. A reset writing
    // there cannot be told from one overtaken by another change of the stamp, so it writes nothing.
    [Fact]
    public async Task AResetWritingHalfWayThroughAFirstEnrolment_EndsTheLink()
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(async () =>
        {
            await AddUnfinishedSetUpAsync();
            await ChangeAsync(a => a.SecurityStamp = NewStamp());
        });

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(Before);
    }

    [Fact]
    public async Task AnUnfinishedSetUpOnFile_DoesNotMakeAnotherChangeOfTheStampAnEnrolment()
    {
        await ChangeAsync(a => a.EmailConfirmed = false);
        await AddUnfinishedSetUpAsync();
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(async () => (await _admin.PostAsync(
            $"/api/v1/profile/{_user.Id}/send-verification-email", null)).EnsureSuccessStatusCode());

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(Before);
    }

    [Theory]
    [InlineData("the enrolment first")]
    [InlineData("the password first")]
    public async Task APasswordAnAdministratorSetsBesideAnEnrolment_Stays(string order)
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(async () =>
        {
            if (order == "the enrolment first")
            {
                await EnrolAsync(Before);
                await SetPasswordAsync();
            }
            else
            {
                await SetPasswordAsync();
                await EnrolAsync(FromTheAdministrator);
            }
        });

        await AssertNoLongerGoodAsync(await ResetAsync(link));

        await AssertPasswordIsAsync(FromTheAdministrator);
        Assert.True((await StoredAsync()).MfaEnabled);
    }

    // ----- Putting the link back -----

    [Fact]
    public async Task AResetThatLosesEveryWrite_KeepsTheLink()
    {
        var link = await LinkAsync();
        LoseEveryAccountWrite();

        var response = await ResetAsync(link);
        _onUserCall = null;

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertPasswordIsAsync(Before);
        var again = await ResetAsync(link);
        Assert.True(again.IsSuccessStatusCode, await BodyAsync(again));
        await AssertPasswordIsAsync(FromTheLink);
    }

    [Fact]
    public async Task APasswordSetWhileAResetIsLosingItsWrites_DoesNotPutTheLinkBack()
    {
        var link = await LinkAsync();
        LoseEveryAccountWrite(third: () => SetPasswordAsync());

        var response = await ResetAsync(link);
        _onUserCall = null;

        await AssertNoLongerGoodAsync(response);
        await AssertNoLongerGoodAsync(await ResetAsync(link));
        await AssertPasswordIsAsync(FromTheAdministrator);
    }

    // The administrator's whole change falls after the check that allows the link to be put back.
    [Theory]
    [InlineData("before the link is stored")]
    [InlineData("after the link is stored")]
    public async Task APasswordSetWhileTheLinkIsBeingPutBack_LeavesNoLink(string moment)
    {
        var link = await LinkAsync();
        LoseEveryAccountWrite();
        Func<string, object?[], Task> act = async (method, _) =>
        {
            if (method != nameof(IGrantStore.StoreAsync)) return;
            _onUserCall = null;
            _onGrantCall = null;
            _afterGrantCall = null;
            await SetPasswordAsync();
        };
        if (moment == "before the link is stored") _onGrantCall = act;
        else _afterGrantCall = act;

        var response = await ResetAsync(link);
        _onUserCall = null;

        await AssertNoLongerGoodAsync(response);
        await AssertNoLongerGoodAsync(await ResetAsync(link));
        await AssertPasswordIsAsync(FromTheAdministrator);
    }

    [Fact]
    public async Task AWriteThatFailsAfterAPasswordWasSet_DoesNotPutTheLinkBack()
    {
        var link = await LinkAsync();
        BeforeTheNextAccountWrite(async () =>
        {
            await SetPasswordAsync();
            throw new IOException("The store stopped answering.");
        });

        await Record.ExceptionAsync(() => ResetAsync(link));

        await AssertNoLongerGoodAsync(await ResetAsync(link));
        await AssertPasswordIsAsync(FromTheAdministrator);
    }

    // ----- The order of an administrator's write and the end of the account's links -----

    [Fact]
    public async Task ALinkFollowedOnceTheAdministratorsPasswordIsWritten_IsRefused()
    {
        var link = await LinkAsync();
        HttpResponseMessage? followed = null;
        _onGrantCall = async (method, _) =>
        {
            // The revocation of everything the account holds, which follows the password write.
            if (method != nameof(IGrantStore.RemoveAllBySubjectAsync)) return;
            _onGrantCall = null;
            followed = await ResetAsync(link);
        };

        await SetPasswordAsync();

        await AssertNoLongerGoodAsync(followed!);
        await AssertPasswordIsAsync(FromTheAdministrator);
    }

    // A redemption that had claimed the link can put it back before the administrator's write is stored.
    [Theory]
    [InlineData("password")]
    [InlineData("deactivation")]
    public async Task ALinkPutBackWhileTheAdministratorsChangeIsBeingWritten_DoesNotOutliveIt(string change)
    {
        var link = await LinkAsync();
        var hash = Hash(link);
        var grant = (await _grants.GetAsync(hash))!;
        BeforeTheNextAccountWrite(async () =>
        {
            grant.Key = hash;
            await _grants.StoreAsync(grant);
        });

        if (change == "password") await SetPasswordAsync();
        else await DeactivateAsync();

        Assert.Null(await _grants.GetAsync(hash));
    }

    // ----- The account's open invitations, which a mailed link accepts with the password it writes -----

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("a password set by an administrator", false)]
    [InlineData("a deactivation", false)]
    [InlineData("every write lost", false)]
    public async Task OnlyAResetThatWrites_AcceptsTheOpenInvitations(string meanwhile, bool accepts)
    {
        var note = OpenInvitations.NoteAttribute + "org-b";
        await ChangeAsync(a => a.CustomAttributes[note] = "1");
        var memberships = _factory.OrganizationMembershipStore.With("org-a", _user.Id, MembershipStatus.Invited);
        var link = await LinkAsync();
        if (meanwhile == "a password set by an administrator") BeforeTheNextAccountWrite(() => SetPasswordAsync());
        if (meanwhile == "a deactivation") BeforeTheNextAccountWrite(() => DeactivateAsync());
        if (meanwhile == "every write lost") LoseEveryAccountWrite();

        var response = await ResetAsync(link);
        _onUserCall = null;

        Assert.Equal(accepts, response.IsSuccessStatusCode);
        var row = (await memberships.GetAsync("org-a", _user.Id))!;
        Assert.Equal(accepts ? MembershipStatus.Active : MembershipStatus.Invited, row.Status);
        Assert.Equal(accepts, row.JoinedAt is not null);
        Assert.Equal(!accepts, (await StoredAsync()).CustomAttributes.ContainsKey(note));
    }

    // ----- helpers -----

    private Task AddUnfinishedSetUpAsync() => _factory.Services.GetRequiredService<IMfaStore>().CreateCredentialAsync(
        new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"), UserId = _user.Id, Type = MfaCredentialType.Totp,
            Name = MfaSetupEndpoints.PendingTotpName, CreatedAt = DateTimeOffset.UtcNow,
        });

    /// <summary>The person signs in and turns on an authenticator app, through the endpoints.</summary>
    private async Task EnrolAsync(string password)
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        client.BaseAddress = new Uri("https://test.authagonal.local/");
        (await client.PostAsJsonAsync("/api/auth/login", new { email = _user.Email, password }))
            .EnsureSuccessStatusCode();
        var setup = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        setup.EnsureSuccessStatusCode();
        var setupToken = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var credential = await _factory.Services.GetRequiredService<IMfaStore>().GetCredentialAsync(_user.Id, setupToken);
        var code = _factory.Services.GetRequiredService<TotpService>()
            .GenerateCode(Convert.FromBase64String(credential!.SecretProtected!));
        (await client.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new { setupToken, code }))
            .EnsureSuccessStatusCode();
    }

    private static string NewStamp() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private Task<string> LinkAsync() =>
        PasswordResetTokens.MintAsync(_grants, _user, null, new AuthOptions(), CancellationToken.None);

    private Task<HttpResponseMessage> ResetAsync(string token) => _factory.CreateClient().PostAsJsonAsync(
        "/api/auth/reset-password", new { token, newPassword = FromTheLink });

    private async Task SetPasswordAsync() => (await _admin.PostAsJsonAsync(
        $"/api/v1/profile/{_user.Id}/set-password", new { password = FromTheAdministrator })).EnsureSuccessStatusCode();

    private async Task DeactivateAsync() => (await _admin.PutAsJsonAsync(
        "/api/v1/profile/", new { userId = _user.Id, isActive = false })).EnsureSuccessStatusCode();

    private async Task<AuthUser> StoredAsync() => (await _users.GetAsync(_user.Id))!;

    private async Task ChangeAsync(Action<AuthUser> change)
    {
        var account = await StoredAsync();
        change(account);
        await _users.UpdateAsync(account);
    }

    private void BeforeTheNextAccountWrite(Func<Task> act) => _onUserCall = async method =>
    {
        if (method != nameof(IUserStore.UpdateAsync)) return;
        _onUserCall = null;
        await act();
    };

    /// <summary>Each write of the account meets another one; the third can be something else.</summary>
    private void LoseEveryAccountWrite(Func<Task>? third = null)
    {
        var writes = 0;
        Func<string, Task>? hook = null;
        hook = async method =>
        {
            if (method != nameof(IUserStore.UpdateAsync)) return;
            _onUserCall = null;
            if (++writes == 3 && third is not null) await third();
            else await ChangeAsync(a => a.CompanyName = $"Rival {writes}");
            _onUserCall = hook;
        };
        _onUserCall = hook;
    }

    private static async Task<string> BodyAsync(HttpResponseMessage response) =>
        $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";

    private static async Task AssertNoLongerGoodAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} {body}");
        var error = JsonDocument.Parse(body).RootElement.GetProperty("error").GetString();
        Assert.Contains(error, new[] { "invalid_token", "token_expired" });
    }

    private async Task AssertPasswordIsAsync(string password) => Assert.True(
        _factory.Services.GetRequiredService<PasswordHasher>()
            .VerifyPassword(password, (await StoredAsync()).PasswordHash!) != PasswordVerifyResult.Failed,
        $"The password is not {password}.");
}

[Collection("Azurite")]
public sealed class AzurePasswordResetOvertakenTests(AzuriteFixture azurite) : PasswordResetOvertakenScenarios
{
    protected override async Task<(IUserStore Users, IGrantStore Grants)> CreateStoresAsync() =>
        (await new UserStoreSources().AzureAsync(azurite), await GrantStoreBackends.TableAsync(azurite));
}

public sealed class SqlitePasswordResetOvertakenTests : PasswordResetOvertakenScenarios
{
    private readonly UserStoreSources _sources = new();
    private SqlDataSource? _grantSource;

    protected override async Task<(IUserStore Users, IGrantStore Grants)> CreateStoresAsync() =>
        (await _sources.SqlAsync(SqlTestSource.Sqlite()),
            await GrantStoreBackends.SqlAsync(_grantSource = SqlTestSource.Sqlite()));

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _sources.DisposeAsync();
        if (_grantSource is not null) await _grantSource.DisposeAsync();
    }
}

[Collection("Postgres")]
public sealed class PostgresPasswordResetOvertakenTests(PostgresFixture postgres) : PasswordResetOvertakenScenarios
{
    private readonly UserStoreSources _sources = new();
    private SqlDataSource? _grantSource;

    protected override async Task<(IUserStore Users, IGrantStore Grants)> CreateStoresAsync() =>
        (await _sources.SqlAsync(SqlTestSource.Postgres(postgres.ConnectionString)),
            await GrantStoreBackends.SqlAsync(_grantSource = SqlTestSource.Postgres(postgres.ConnectionString)));

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _sources.DisposeAsync();
        if (_grantSource is not null) await _grantSource.DisposeAsync();
    }
}

[Collection("Dynamo")]
public sealed class DynamoPasswordResetOvertakenTests(DynamoFixture dynamo) : PasswordResetOvertakenScenarios
{
    protected override async Task<(IUserStore Users, IGrantStore Grants)> CreateStoresAsync() =>
        (await new UserStoreSources().DynamoAsync(dynamo), await GrantStoreBackends.DynamoAsync(dynamo));
}
