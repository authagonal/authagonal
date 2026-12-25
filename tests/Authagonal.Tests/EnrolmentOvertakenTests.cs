using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Fido2NetLib;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// Changing sign-in factors with a session the account moves past while the request runs: another session turns a
/// first factor on, or the password is changed. Nothing that session writes may stay, and it takes nothing away.
/// Run against each shipped user and MFA store, since it is their conditional writes that order the two.
/// </summary>
public abstract class EnrolmentOvertakenScenarios : IAsyncLifetime
{
    private const string RpId = "test.authagonal.local";
    private const string Origin = "https://test.authagonal.local";
    private const string Email = "overtaken@example.com";
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new()
    {
        ConfigureAuthOptions = o => o.WebAuthnAllowedHosts = [RpId],
    };

    private readonly VirtualAuthenticator _passkey = new(RpId, Origin);
    private IUserStore _users = null!;
    private IMfaStore _mfa = null!;
    private AuthUser _user = null!;
    private Moment? _moment;
    private Barrier? _activations;

    private sealed record Moment(Func<string, object?[], bool> When, bool After, Func<Task> Act);

    protected abstract Task<(IUserStore Users, IMfaStore Mfa)> CreateStoresAsync();

    public async Task InitializeAsync()
    {
        (_users, _mfa) = await CreateStoresAsync();
        _factory.OverrideStores = services =>
        {
            services.AddSingleton(Intercept<IUserStore>.Around(_users, Run));
            services.AddSingleton(Intercept<IMfaStore>.Around(_mfa, Run));
        };
        await _factory.SeedTestDataAsync();
        _user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = Email,
            NormalizedEmail = Email.ToUpperInvariant(),
            PasswordHash = _factory.Services.GetRequiredService<PasswordHasher>().HashPassword(Password),
            EmailConfirmed = true,
            LockoutEnabled = true,
            SecurityStamp = NewStamp(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _users.CreateAsync(_user);
    }

    public virtual async Task DisposeAsync() => await _factory.DisposeAsync();

    /// <summary>Runs the armed act once, around the first store call it matches.</summary>
    private object? Run(MethodInfo method, object?[] args, Func<object?> call)
    {
        // Two confirmations held together: both at the write of their credential, and both past it.
        if (_activations is { } both && method.Name == nameof(IMfaStore.TryActivateCredentialAsync))
        {
            Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(30)));
            var written = call();
            ((Task)written!).GetAwaiter().GetResult();
            Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(30)));
            return written;
        }

        if (_moment is not { } moment || !moment.When(method.Name, args))
            return call();

        _moment = null;
        if (!moment.After)
            moment.Act().GetAwaiter().GetResult();
        var result = call();
        if (moment.After)
        {
            ((Task)result!).GetAwaiter().GetResult();
            moment.Act().GetAwaiter().GetResult();
        }
        return result;
    }

    private void Before(string method, Func<Task> act) => _moment = new((name, _) => name == method, false, act);

    private static string NewStamp() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private async Task<AuthUser> StoredUserAsync() => (await _users.GetAsync(_user.Id))!;

    private async Task<List<MfaCredential>> CredentialsAsync() => (await _mfa.GetCredentialsAsync(_user.Id)).ToList();

    /// <summary>What an enrolment or a password change elsewhere does to the account: its stamp moves on.</summary>
    private async Task<string> MoveStampAsync()
    {
        var user = await StoredUserAsync();
        user.SecurityStamp = NewStamp();
        await _users.UpdateAsync(user);
        return user.SecurityStamp;
    }

    private async Task<HttpClient> PasswordSessionAsync()
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        client.BaseAddress = new Uri(Origin + "/");
        (await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password }))
            .EnsureSuccessStatusCode();
        (await client.GetAsync("/api/auth/mfa/status")).EnsureSuccessStatusCode();
        return client;
    }

    private Task AddCredentialAsync(MfaCredentialType type, string name) => _mfa.CreateCredentialAsync(new MfaCredential
    {
        Id = Guid.NewGuid().ToString("N"),
        UserId = _user.Id,
        Type = type,
        Name = name,
        SecretProtected = "older",
        CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
    });

    /// <summary>Begins an enrolment and returns the request that completes it.</summary>
    private async Task<Func<Task<HttpResponseMessage>>> BeginAsync(string method, HttpClient client)
    {
        var setup = await client.PostAsync($"/api/auth/mfa/{method}/setup", null);
        setup.EnsureSuccessStatusCode();
        var json = await setup.Content.ReadFromJsonAsync<JsonElement>();
        var setupToken = json.GetProperty("setupToken").GetString()!;

        if (method == "totp")
        {
            var credential = await _mfa.GetCredentialAsync(_user.Id, setupToken);
            var secret = Convert.FromBase64String(credential!.SecretProtected!);
            var totp = _factory.Services.GetRequiredService<TotpService>();
            return () => client.PostAsJsonAsync("/api/auth/mfa/totp/confirm",
                new { setupToken, code = totp.GenerateCode(secret) });
        }

        var options = CredentialCreateOptions.FromJson(json.GetProperty("options").GetRawText());
        var attestationResponse = JsonSerializer.Serialize(_passkey.Attestation(options.Challenge));
        return () => client.PostAsJsonAsync("/api/auth/mfa/webauthn/confirm", new { setupToken, attestationResponse });
    }

    private async Task<Func<Task<HttpResponseMessage>>> BeginFirstFactorAsync(string method)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        return await BeginAsync(method, await PasswordSessionAsync());
    }

    private static MfaCredentialType TypeOf(string method)
        => method == "totp" ? MfaCredentialType.Totp : MfaCredentialType.WebAuthn;

    /// <summary>Refused, with no session handed out and the factor this request brought not on file.</summary>
    private async Task AssertNothingEnrolledAsync(string method, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(SessionTickets.Read(_factory, response));
        Assert.False((await StoredUserAsync()).MfaEnabled);
        // A passkey enrolment starts from an authenticator app already on file; it stays.
        Assert.DoesNotContain(await CredentialsAsync(),
            c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        Assert.Null(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
    }

    // ----- Confirming a factor -----

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFirstEnrolmentOvertakenBeforeItChangesTheAccount_WritesNothing(string method)
    {
        var confirm = await BeginFirstFactorAsync(method);
        string? theirs = null;
        _moment = new((name, _) => name == nameof(IMfaStore.GetCredentialsAsync), true,
            async () => theirs = await MoveStampAsync());

        var response = await confirm();

        await AssertNothingEnrolledAsync(method, response);
        Assert.Equal(theirs, (await StoredUserAsync()).SecurityStamp);
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFirstEnrolmentOvertakenBetweenReadingAndWritingTheAccount_WritesNothing(string method)
    {
        var confirm = await BeginFirstFactorAsync(method);
        string? theirs = null;
        Before(nameof(IUserStore.UpdateAsync), async () => theirs = await MoveStampAsync());

        var response = await confirm();

        await AssertNothingEnrolledAsync(method, response);
        Assert.Equal(theirs, (await StoredUserAsync()).SecurityStamp);
    }

    [Theory]
    [InlineData("totp", false)]
    [InlineData("totp", true)]
    [InlineData("webauthn", false)]
    [InlineData("webauthn", true)]
    public async Task AFailedSignInCountedDuringAFirstEnrolment_DoesNotStopIt(string method, bool atTheLastWrite)
    {
        var confirm = await BeginFirstFactorAsync(method);
        // The account is written twice: the stamp changes before the factor is activated, and MFA goes on after.
        _moment = new((name, args) => name == nameof(IUserStore.UpdateAsync)
                && args[0] is AuthUser user && user.MfaEnabled == atTheLastWrite,
            false, () => _users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10)));

        (await confirm()).EnsureSuccessStatusCode();

        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Contains(await CredentialsAsync(), c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
    }

    // ----- Two sessions of one account -----

    [Fact]
    public async Task SettingUpFromAnOlderSession_LeavesTheAuthenticatorAnotherSessionIsConfirming()
    {
        var older = await PasswordSessionAsync();
        var confirm = await BeginAsync("totp", await PasswordSessionAsync());

        await older.PostAsync("/api/auth/mfa/totp/setup", null);

        (await confirm()).EnsureSuccessStatusCode();
        Assert.Single(await CredentialsAsync(), c => c.Type == MfaCredentialType.Totp && MfaSetupEndpoints.IsConfirmed(c));
    }

    [Fact]
    public async Task SettingUpFromAnOlderSession_LeavesTheAuthenticatorAnotherSessionHasJustConfirmed()
    {
        var older = await PasswordSessionAsync();
        var confirm = await BeginAsync("totp", await PasswordSessionAsync());
        var reads = 0;
        // The older request reads the credentials twice; the confirmation lands right after the second.
        _moment = new((name, _) => name == nameof(IMfaStore.GetCredentialsAsync) && ++reads == 2, true,
            async () => (await confirm()).EnsureSuccessStatusCode());

        await older.PostAsync("/api/auth/mfa/totp/setup", null);

        Assert.Equal(2, reads);
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Single(await CredentialsAsync(), c => c.Type == MfaCredentialType.Totp && MfaSetupEndpoints.IsConfirmed(c));
    }

    // A session that has proved a factor, on an account that holds a passkey and no authenticator, and two
    // authenticator set-ups begun from it.
    private async Task<(Func<Task<HttpResponseMessage>> One, Func<Task<HttpResponseMessage>> Other)> TwoSetUpsAsync()
    {
        var client = await PasswordSessionAsync();
        (await (await BeginAsync("totp", client))()).EnsureSuccessStatusCode();
        await AddCredentialAsync(MfaCredentialType.WebAuthn, "Passkey");
        foreach (var authenticator in (await CredentialsAsync()).Where(c => c.Type == MfaCredentialType.Totp))
            await _mfa.DeleteCredentialAsync(_user.Id, authenticator.Id);
        return (await BeginAsync("totp", client), await BeginAsync("totp", client));
    }

    private async Task AssertOneAuthenticatorAsync() =>
        Assert.Single(await CredentialsAsync(), c => c.Type == MfaCredentialType.Totp && MfaSetupEndpoints.IsConfirmed(c));

    private static async Task AssertAlreadyEnrolledAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("totp_already_enrolled",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task ASecondAuthenticator_IsNotConfirmed()
    {
        var (one, other) = await TwoSetUpsAsync();
        (await one()).EnsureSuccessStatusCode();

        await AssertAlreadyEnrolledAsync(await other());

        await AssertOneAuthenticatorAsync();
    }

    [Fact]
    public async Task OfTwoAuthenticatorsConfirmedAtOnce_OneIsKept()
    {
        var (one, other) = await TwoSetUpsAsync();
        _activations = new Barrier(2);

        var answers = await Task.WhenAll(Task.Run(one), Task.Run(other));

        await AssertAlreadyEnrolledAsync(Assert.Single(answers, a => !a.IsSuccessStatusCode));
        await AssertOneAuthenticatorAsync();
    }

    // ----- A profile change beside another write -----

    [Fact]
    public async Task AProfileChangeThatAFirstEnrolmentLandsInside_KeepsBoth()
    {
        var confirm = await BeginFirstFactorAsync("totp");
        var client = await PasswordSessionAsync();
        Before(nameof(IUserStore.UpdateAsync), async () => (await confirm()).EnsureSuccessStatusCode());

        var response = await client.PatchAsJsonAsync("/api/auth/profile", new { firstName = "Ada" });

        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var stored = await StoredUserAsync();
        Assert.Equal("Ada", stored.FirstName);
        Assert.True(stored.MfaEnabled);
    }

    [Fact]
    public async Task AProfileChangeTheAccountNeverStandsStillFor_IsAConflict()
    {
        var client = await PasswordSessionAsync();
        void Arm() => Before(nameof(IUserStore.UpdateAsync), async () =>
        {
            await MoveStampAsync();
            Arm();
        });
        Arm();

        var response = await client.PatchAsJsonAsync("/api/auth/profile", new { firstName = "Ada" });

        _moment = null;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("concurrent_update", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Null((await StoredUserAsync()).FirstName);
    }

    // ----- A password reset and an administrator's writes beside an enrolment -----

    private const string NewPassword = "Changed-Passw0rd!";

    private Task<string> ResetLinkAsync() => PasswordResetTokens.MintAsync(
        _factory.Services.GetRequiredService<IGrantStore>(), _user, null, new AuthOptions(), CancellationToken.None);

    private Task<HttpResponseMessage> ResetAsync(string token) => _factory.CreateClient().PostAsJsonAsync(
        "/api/auth/reset-password", new { token, newPassword = NewPassword });

    private async Task<bool> PasswordIsAsync(string password) => _factory.Services.GetRequiredService<PasswordHasher>()
        .VerifyPassword(password, (await StoredUserAsync()).PasswordHash!) != PasswordVerifyResult.Failed;

    private static async Task<string> BodyAsync(HttpResponseMessage response) =>
        $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";

    private void Rearm() => Before(nameof(IUserStore.UpdateAsync), async () =>
    {
        await MoveStampAsync();
        Rearm();
    });

    private static async Task AssertConcurrentUpdateAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("concurrent_update",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task APasswordResetThatAFirstEnrolmentLandsInside_ChangesThePassword()
    {
        var confirm = await BeginFirstFactorAsync("totp");
        var token = await ResetLinkAsync();
        Before(nameof(IUserStore.UpdateAsync), async () => (await confirm()).EnsureSuccessStatusCode());

        var response = await ResetAsync(token);

        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        Assert.True(await PasswordIsAsync(NewPassword));
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResetAsync(token)).StatusCode);
    }

    [Fact]
    public async Task APasswordResetTheAccountNeverStandsStillFor_IsAConflict_AndKeepsTheLink()
    {
        var token = await ResetLinkAsync();
        // A rival that leaves the security stamp alone: a reset whose stamp moved ends the link instead.
        void Rival() => Before(nameof(IUserStore.UpdateAsync), async () =>
        {
            var users = _factory.Services.GetRequiredService<IUserStore>();
            var account = (await users.GetAsync(_user.Id))!;
            account.CompanyName = Guid.NewGuid().ToString("N");
            await users.UpdateAsync(account);
            Rival();
        });
        Rival();

        var response = await ResetAsync(token);

        _moment = null;
        await AssertConcurrentUpdateAsync(response);
        Assert.True(await PasswordIsAsync(Password));
        var again = await ResetAsync(token);
        Assert.True(again.IsSuccessStatusCode, await BodyAsync(again));
        Assert.True(await PasswordIsAsync(NewPassword));
    }

    [Fact]
    public async Task APasswordResetWhoseWriteFails_KeepsTheLink()
    {
        var token = await ResetLinkAsync();
        Before(nameof(IUserStore.UpdateAsync), () => throw new IOException("The store stopped answering."));

        var failed = await Record.ExceptionAsync(() => ResetAsync(token));

        var again = await ResetAsync(token);
        Assert.True(again.IsSuccessStatusCode, $"{await BodyAsync(again)} (first: {failed?.Message})");
        Assert.True(await PasswordIsAsync(NewPassword));
    }

    private async Task<HttpClient> AdminClientAsync()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(client));
        return client;
    }

    private async Task<Func<Task<HttpResponseMessage>>> AdminAsync(string operation)
    {
        var client = await AdminClientAsync();
        return operation switch
        {
            "password" => () => client.PostAsJsonAsync($"/api/v1/profile/{_user.Id}/set-password", new { password = NewPassword }),
            "unlock" => () => client.PostAsync($"/api/v1/profile/{_user.Id}/unlock", null),
            _ => () => client.PutAsJsonAsync("/api/v1/profile", new { userId = _user.Id, firstName = "Ada" }),
        };
    }

    [Theory]
    [InlineData("password")]
    [InlineData("unlock")]
    [InlineData("profile")]
    public async Task AnAdministratorsWriteThatAFirstEnrolmentLandsInside_KeepsBoth(string operation)
    {
        var confirm = await BeginFirstFactorAsync("totp");
        var write = await AdminAsync(operation);
        Before(nameof(IUserStore.UpdateAsync), async () => (await confirm()).EnsureSuccessStatusCode());

        var response = await write();

        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        var stored = await StoredUserAsync();
        Assert.True(stored.MfaEnabled);
        if (operation == "password") Assert.True(await PasswordIsAsync(NewPassword));
        if (operation == "profile") Assert.Equal("Ada", stored.FirstName);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("unlock")]
    [InlineData("profile")]
    public async Task AnAdministratorsWriteTheAccountNeverStandsStillFor_IsAConflict(string operation)
    {
        var write = await AdminAsync(operation);
        Rearm();

        var response = await write();

        _moment = null;
        await AssertConcurrentUpdateAsync(response);
        Assert.True(await PasswordIsAsync(Password));
        Assert.Null((await StoredUserAsync()).FirstName);
    }

    // ----- A form that sends back what it read -----

    // Somebody else's change to one field, made between the read of the account and its write.
    private static void TheirChange(string what, AuthUser account)
    {
        switch (what)
        {
            case "deactivated": account.IsActive = false; break;
            case "organisation": account.OrganizationId = "org-theirs"; break;
            case "company": account.CompanyName = "Theirs"; break;
            case "phone": (account.Phone, account.PhoneNumberConfirmed) = ("+15550199", true); break;
            case "address":
                (account.Email, account.NormalizedEmail, account.EmailConfirmed) =
                    ("moved@example.com", "MOVED@EXAMPLE.COM", false);
                break;
        }
    }

    private async Task FillInTheProfileAsync()
    {
        var account = await StoredUserAsync();
        (account.FirstName, account.LastName, account.CompanyName) = ("Grace", "Hopper", "Initech");
        (account.Phone, account.PhoneNumberConfirmed, account.OrganizationId) = ("+15550100", true, "org-a");
        await _users.UpdateAsync(account);
    }

    private void MeanwhileTheirs(string what) => Before(nameof(IUserStore.UpdateAsync), async () =>
    {
        var account = await StoredUserAsync();
        TheirChange(what, account);
        await _users.UpdateAsync(account);
    });

    private static void AssertTheirsStands(string what, AuthUser stored)
    {
        Assert.Equal(what != "deactivated", stored.IsActive);
        Assert.Equal(what == "organisation" ? "org-theirs" : "org-a", stored.OrganizationId);
        Assert.Equal(what == "company" ? "Theirs" : "Initech", stored.CompanyName);
        Assert.Equal(what == "phone" ? "+15550199" : "+15550100", stored.Phone);
        Assert.True(what == "address" ? !stored.EmailConfirmed : stored.EmailConfirmed);
    }

    [Theory]
    [InlineData("deactivated")]
    [InlineData("organisation")]
    [InlineData("company")]
    [InlineData("phone")]
    [InlineData("address")]
    public async Task AnAdministratorsChange_LeavesTheNewerValueOfAFieldItDidNotChange(string theirs)
    {
        await FillInTheProfileAsync();
        var admin = await AdminClientAsync();
        MeanwhileTheirs(theirs);

        var response = await admin.PutAsJsonAsync("/api/v1/profile", new
        {
            userId = _user.Id,
            firstName = "Ada",
            lastName = "Hopper",
            companyName = "Initech",
            phone = "+15550100",
            organizationId = "org-a",
            isActive = true,
            emailConfirmed = true,
        });

        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        var stored = await StoredUserAsync();
        Assert.Equal("Ada", stored.FirstName);
        AssertTheirsStands(theirs, stored);
    }

    [Fact]
    public async Task AnAdministratorsConfirmationOfAnAddress_IsNotGivenToOneMovedToMeanwhile()
    {
        await FillInTheProfileAsync();
        var account = await StoredUserAsync();
        account.EmailConfirmed = false;
        await _users.UpdateAsync(account);
        var admin = await AdminClientAsync();
        MeanwhileTheirs("address");

        var response = await admin.PutAsJsonAsync("/api/v1/profile", new { userId = _user.Id, emailConfirmed = true });

        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        var stored = await StoredUserAsync();
        Assert.Equal("moved@example.com", stored.Email);
        Assert.False(stored.EmailConfirmed);
    }

    [Theory]
    [InlineData("company")]
    [InlineData("phone")]
    public async Task AProfileChange_LeavesTheNewerValueOfAFieldItDidNotChange(string theirs)
    {
        await FillInTheProfileAsync();
        var client = await PasswordSessionAsync();
        MeanwhileTheirs(theirs);

        // The account page sends every field it shows.
        var response = await client.PatchAsJsonAsync("/api/auth/profile", new
        {
            firstName = "Ada",
            lastName = "Hopper",
            companyName = "Initech",
            phone = "+15550100",
            locale = "",
        });

        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        var stored = await StoredUserAsync();
        Assert.Equal("Ada", stored.FirstName);
        AssertTheirsStands(theirs, stored);
        Assert.True(stored.PhoneNumberConfirmed);
    }

    // ----- What is done to an account while its first factor is being turned on -----

    [Theory]
    [InlineData("totp", "password", false)]
    [InlineData("webauthn", "password", false)]
    [InlineData("totp", "password", true)]
    [InlineData("webauthn", "password", true)]
    [InlineData("totp", "reset the factors", false)]
    [InlineData("webauthn", "reset the factors", false)]
    [InlineData("totp", "reset the factors", true)]
    [InlineData("webauthn", "reset the factors", true)]
    public async Task AFirstEnrolmentAnAdministratorActsInTheMiddleOf_KeepsNoSession(
        string method, string act, bool atTheLastWrite)
    {
        var confirm = await BeginFirstFactorAsync(method);
        var admin = await AdminClientAsync();
        async Task Act() => (act == "password"
            ? await admin.PostAsJsonAsync($"/api/v1/profile/{_user.Id}/set-password", new { password = NewPassword })
            : await admin.DeleteAsync($"/api/v1/profile/{_user.Id}/mfa")).EnsureSuccessStatusCode();
        // Both after the change of the stamp that ends earlier sessions: while the factor is being written, or
        // before the write that turns multi-factor on.
        var write = method == "totp"
            ? nameof(IMfaStore.TryActivateCredentialAsync)
            : nameof(IMfaStore.CreateCredentialAsync);
        _moment = atTheLastWrite
            ? new((name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
                false, Act)
            : new((name, _) => name == write, true, Act);

        var response = await confirm();

        Assert.Null(_moment);
        Assert.False(response.IsSuccessStatusCode, await BodyAsync(response));
        var stored = await StoredUserAsync();
        // No cookie on the account's stamp as it now is: one on an earlier stamp is refused when next checked.
        Assert.NotEqual(stored.SecurityStamp,
            SessionTickets.Read(_factory, response)?.Principal.FindFirst("security_stamp")?.Value);
        Assert.Equal(act == "password", stored.MfaEnabled);
        if (act == "password")
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.True(await PasswordIsAsync(NewPassword));
        }
    }

    // ----- Recovery codes -----

    [Fact]
    public async Task RecoveryCodesWrittenForASessionTheAccountHasLeftBehind_AreNotKept()
    {
        // A confirmed factor with multi-factor not yet on, which is how an enrolment in progress leaves it.
        await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var client = await PasswordSessionAsync();
        _moment = new((name, _) => name == nameof(IMfaStore.CreateCredentialAsync), false, () => MoveStampAsync());

        var response = await client.PostAsync("/api/auth/mfa/recovery/generate", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain(await CredentialsAsync(), c => c.Type == MfaCredentialType.RecoveryCode);
    }

    [Fact]
    public async Task ASessionTheAccountHasLeftBehind_DoesNotReplaceTheRecoveryCodesWrittenSince()
    {
        await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var client = await PasswordSessionAsync();
        var reads = 0;
        // The request reads the credentials twice; the other session's codes are written before the second.
        _moment = new((name, _) => name == nameof(IMfaStore.GetCredentialsAsync) && ++reads == 2, false, async () =>
        {
            await MoveStampAsync();
            await AddCredentialAsync(MfaCredentialType.RecoveryCode, "Recovery code 1");
        });

        var response = await client.PostAsync("/api/auth/mfa/recovery/generate", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Single(await CredentialsAsync(), c => c.Type == MfaCredentialType.RecoveryCode);
    }

    [Fact]
    public async Task ASessionTheAccountHasLeftBehind_CannotRemoveAFactor()
    {
        await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var factor = Assert.Single(await CredentialsAsync());
        var client = await PasswordSessionAsync();
        Before(nameof(IMfaStore.GetCredentialAsync), () => MoveStampAsync());

        var response = await client.DeleteAsync($"/api/auth/mfa/credentials/{factor.Id}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Single(await CredentialsAsync());
    }
}

[Collection("Azurite")]
public sealed class AzureEnrolmentOvertakenTests(AzuriteFixture azurite) : EnrolmentOvertakenScenarios
{
    protected override Task<(IUserStore Users, IMfaStore Mfa)> CreateStoresAsync()
    {
        var prefix = "eo" + Guid.NewGuid().ToString("N")[..10];
        var cs = azurite.ConnectionString;
        IMfaStore mfa = new TableMfaStore(
            AzureStores.Table(cs, prefix + "Mfa"), AzureStores.Table(cs, prefix + "Challenges"),
            AzureStores.Table(cs, prefix + "WebAuthnIdx"), EnvPartitioner.Live);
        return Task.FromResult(((IUserStore)AzureStores.UserStore(cs, prefix), mfa));
    }
}

public abstract class SqlEnrolmentOvertakenScenarios : EnrolmentOvertakenScenarios
{
    private SqlDataSource? _source;

    protected abstract SqlDataSource NewSource();

    protected override async Task<(IUserStore Users, IMfaStore Mfa)> CreateStoresAsync()
    {
        _source = NewSource();
        var t = await _source.EnsureTablesAsync(
            ["Users", "UserEmails", "UserLogins", "UserExternalIds", "MfaCredentials", "MfaChallenges", "MfaWebAuthnIndex"]);
        return (
            new SqlUserStore(t["Users"], t["UserEmails"], t["UserLogins"], t["UserExternalIds"], null, null, EnvPartitioner.Live),
            new SqlMfaStore(t["MfaCredentials"], t["MfaChallenges"], t["MfaWebAuthnIndex"], EnvPartitioner.Live));
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_source is not null) await _source.DisposeAsync();
    }
}

public sealed class SqliteEnrolmentOvertakenTests : SqlEnrolmentOvertakenScenarios
{
    protected override SqlDataSource NewSource() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresEnrolmentOvertakenTests(PostgresFixture postgres) : SqlEnrolmentOvertakenScenarios
{
    protected override SqlDataSource NewSource() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoEnrolmentOvertakenTests(DynamoFixture dynamo) : EnrolmentOvertakenScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"eo{Guid.NewGuid():N}"[..16];

    private async Task<DynamoTable> TableAsync(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
        return new DynamoTable(_db, $"{_prefix}{name}");
    }

    protected override async Task<(IUserStore Users, IMfaStore Mfa)> CreateStoresAsync() => (
        new DynamoUserStore(await TableAsync("Users"), await TableAsync("Emails"), await TableAsync("Logins"),
            await TableAsync("ExtIds"), null, null, EnvPartitioner.Live),
        new DynamoMfaStore(await TableAsync("Mfa"), await TableAsync("Challenges"), await TableAsync("WebAuthnIdx"),
            EnvPartitioner.Live));
}
