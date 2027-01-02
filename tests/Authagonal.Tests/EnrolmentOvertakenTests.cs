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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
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
    private bool _readsDown;
    private readonly TaskCompletionSource _confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // What each telling of an enrolment said, and whether its token had been cancelled.
    private readonly List<(string UserId, string Method, bool Cancelled)> _enrolled = [];
    private bool _enrolledHookThrows;

    private sealed record Moment(Func<string, object?[], bool> When, bool After, Func<Task> Act);

    protected abstract Task<(IUserStore Users, IMfaStore Mfa)> CreateStoresAsync();

    public async Task InitializeAsync()
    {
        (_users, _mfa) = await CreateStoresAsync();
        _factory.OverrideStores = services =>
        {
            services.AddSingleton(Intercept<IUserStore>.Around(_users, Run));
            services.AddSingleton(Intercept<IMfaStore>.Around(_mfa, Run));
            services.AddSingleton<IStartupFilter>(new ConfirmationEnded(_confirmed));
            services.AddSingleton(Intercept<IAuthHook>.Around(new TestAuthHook(), (method, args, call) =>
            {
                if (method.Name != nameof(IAuthHook.OnMfaEnrolledAsync)) return call();
                _enrolled.Add(((string)args[0]!, (string)args[2]!, ((CancellationToken)args[3]!).IsCancellationRequested));
                return _enrolledHookThrows ? throw new InvalidOperationException("The hook failed.") : call();
            }));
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

        if (_readsDown && method.Name.StartsWith("Get", StringComparison.Ordinal))
            throw new IOException("The store stopped answering.");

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

    // Another write lands inside every try to turn multi-factor on, without ending any session.
    private void NeverStandStillAtTheLastWrite() => _moment = new(
        (name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
        false, async () =>
        {
            var account = await StoredUserAsync();
            account.CompanyName = Guid.NewGuid().ToString("N");
            await _users.UpdateAsync(account);
            NeverStandStillAtTheLastWrite();
        });

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFirstEnrolmentThatCannotTurnMultiFactorOn_IsUndoneAndCanBeTriedAgain(string method)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var client = await PasswordSessionAsync();
        var confirm = await BeginAsync(method, client);
        // Added by a password sign-in while the factor was being activated.
        Before(
            method == "totp" ? nameof(IMfaStore.TryActivateCredentialAsync) : nameof(IMfaStore.CreateCredentialAsync),
            async () =>
            {
                await AddCredentialAsync(MfaCredentialType.RecoveryCode, "Recovery code 1");
                NeverStandStillAtTheLastWrite();
            });

        var response = await confirm();

        _moment = null;
        await AssertConcurrentUpdateAsync(response);
        Assert.False((await StoredUserAsync()).MfaEnabled);
        Assert.DoesNotContain(await CredentialsAsync(),
            c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        Assert.DoesNotContain(await CredentialsAsync(), c => c.Type == MfaCredentialType.RecoveryCode);
        Assert.Null(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));

        // The same session begins again.
        var again = await (await BeginAsync(method, client))();
        Assert.True(again.IsSuccessStatusCode, await BodyAsync(again));
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    // A password sign-in that is told to enrol, and so holds a set-up token and no session.
    private async Task<(HttpClient Client, string Token)> SetUpTokenSignInAsync()
    {
        var registered = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        registered.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(registered);
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        client.BaseAddress = new Uri(Origin + "/");
        var login = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = Email, password = Password });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        client.DefaultRequestHeaders.Add("X-MFA-Setup-Token", token);
        return (client, token);
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFirstEnrolmentWithASetUpTokenThatCannotTurnMultiFactorOn_CanBeTriedAgainWithIt(string method)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var (client, token) = await SetUpTokenSignInAsync();
        var confirm = await BeginAsync(method, client);
        NeverStandStillAtTheLastWrite();

        var response = await confirm();

        _moment = null;
        await AssertConcurrentUpdateAsync(response);
        Assert.False((await StoredUserAsync()).MfaEnabled);

        var again = await (await BeginAsync(method, client))();
        Assert.True(again.IsSuccessStatusCode, await BodyAsync(again));
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Null(await _mfa.GetChallengeAsync(token));
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task ASetUpTokenKeptAfterAnUndoneEnrolment_ExpiresWhenItDid(string method)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var (client, token) = await SetUpTokenSignInAsync();
        var confirm = await BeginAsync(method, client);
        var expires = (await _mfa.GetChallengeAsync(token))!.ExpiresAt;
        NeverStandStillAtTheLastWrite();

        var response = await confirm();

        _moment = null;
        await AssertConcurrentUpdateAsync(response);
        Assert.Equal(expires, (await _mfa.GetChallengeAsync(token))!.ExpiresAt);
    }

    // The account never stands still at the last write, and the store fails to put the taken set-up token back.
    private void CannotTurnMultiFactorOnNorKeepTheToken()
    {
        var method = "";
        _moment = new(
            (name, args) => (method = name) == nameof(IMfaStore.StoreChallengeAsync)
                || name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
            false, async () =>
            {
                if (method == nameof(IMfaStore.StoreChallengeAsync))
                    throw new IOException("The store stopped answering.");
                var account = await StoredUserAsync();
                account.CompanyName = Guid.NewGuid().ToString("N");
                await _users.UpdateAsync(account);
                CannotTurnMultiFactorOnNorKeepTheToken();
            });
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task ASetUpTokenThatCannotBeKeptAfterAnUndoneEnrolment_IsStillAnsweredAsAConflict(string method)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var (client, _) = await SetUpTokenSignInAsync();
        var confirm = await BeginAsync(method, client);
        CannotTurnMultiFactorOnNorKeepTheToken();

        var response = await confirm();

        _moment = null;
        await AssertConcurrentUpdateAsync(response);
        Assert.False((await StoredUserAsync()).MfaEnabled);
        Assert.DoesNotContain(await CredentialsAsync(),
            c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
    }

    // The store stops answering at the write that turns multi-factor on, which is not a write it refused.
    private void FailTheLastWrite() => _moment = new(
        (name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
        false, () => throw new IOException("The store stopped answering."));

    // The store stops answering at the first such read once the factor is active.
    private void FailAReadAfterActivation(string method, string read) => Before(
        method == "totp" ? nameof(IMfaStore.TryActivateCredentialAsync) : nameof(IMfaStore.CreateCredentialAsync),
        () =>
        {
            Before(read, () => throw new IOException("The store stopped answering."));
            return Task.CompletedTask;
        });

    // No read named: the write that turns multi-factor on is what fails. The authenticator alone looks at the other
    // factors once its own is active.
    [Theory]
    [InlineData("totp", false, null)]
    [InlineData("totp", true, null)]
    [InlineData("webauthn", false, null)]
    [InlineData("webauthn", true, null)]
    [InlineData("totp", false, nameof(IUserStore.GetAsync))]
    [InlineData("totp", true, nameof(IUserStore.GetAsync))]
    [InlineData("webauthn", false, nameof(IUserStore.GetAsync))]
    [InlineData("webauthn", true, nameof(IUserStore.GetAsync))]
    [InlineData("totp", false, nameof(IMfaStore.GetCredentialAsync))]
    [InlineData("totp", true, nameof(IMfaStore.GetCredentialAsync))]
    [InlineData("webauthn", false, nameof(IMfaStore.GetCredentialAsync))]
    [InlineData("webauthn", true, nameof(IMfaStore.GetCredentialAsync))]
    [InlineData("totp", false, nameof(IMfaStore.GetCredentialsAsync))]
    [InlineData("totp", true, nameof(IMfaStore.GetCredentialsAsync))]
    public async Task AFirstEnrolmentWhoseAccountWriteFails_IsUndoneAndCanBeTriedAgain(
        string method, bool setUpToken, string? failingRead)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var client = setUpToken ? (await SetUpTokenSignInAsync()).Client : await PasswordSessionAsync();
        var confirm = await BeginAsync(method, client);
        if (failingRead is null)
            FailTheLastWrite();
        else
            FailAReadAfterActivation(method, failingRead);

        var failed = await Record.ExceptionAsync(async () => (await confirm()).EnsureSuccessStatusCode());

        Assert.NotNull(failed);
        Assert.Null(_moment);
        Assert.False((await StoredUserAsync()).MfaEnabled);
        Assert.DoesNotContain(await CredentialsAsync(),
            c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        Assert.Null(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));

        var again = await (await BeginAsync(method, client))();
        Assert.True(again.IsSuccessStatusCode, await BodyAsync(again));
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    // A delete takes the factors just after multi-factor is turned on, and the write that would turn it off again is
    // refused to the last try.
    private void DeleteTheFactorsAndRefuseTheSwitchOff() => _moment = new(
        (name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
        true, async () =>
        {
            foreach (var factor in (await CredentialsAsync()).Where(MfaSetupEndpoints.IsConfirmed))
                await _mfa.DeleteCredentialAsync(_user.Id, factor.Id);
            RefuseTheSwitchOff(times: 3);
        });

    private void RefuseTheSwitchOff(int times) => _moment = new(
        (name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: false },
        false, async () =>
        {
            var account = await StoredUserAsync();
            account.CompanyName = Guid.NewGuid().ToString("N");
            await _users.UpdateAsync(account);
            if (times > 1)
                RefuseTheSwitchOff(times - 1);
        });

    [Theory]
    [InlineData("totp", false)]
    [InlineData("totp", true)]
    [InlineData("webauthn", false)]
    [InlineData("webauthn", true)]
    public async Task AnEnrolmentUndoneAfterMultiFactorWentOn_DoesNotLeaveItOnWithNoFactor(string method, bool setUpToken)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var client = setUpToken ? (await SetUpTokenSignInAsync()).Client : await PasswordSessionAsync();
        var confirm = await BeginAsync(method, client);
        DeleteTheFactorsAndRefuseTheSwitchOff();

        var response = await confirm();

        Assert.Null(_moment);
        await AssertConcurrentUpdateAsync(response);
        Assert.False((await StoredUserAsync()).MfaEnabled);
        Assert.DoesNotContain(await CredentialsAsync(), MfaSetupEndpoints.IsConfirmed);

        // The same session, or token, sets up again.
        var again = await (await BeginAsync("totp", client))();
        Assert.True(again.IsSuccessStatusCode, await BodyAsync(again));
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    // Somebody else's new stamp, or the token used up elsewhere, and the token stays refused.
    [Theory]
    [InlineData("totp", "stamp moved during")]
    [InlineData("webauthn", "stamp moved during")]
    [InlineData("totp", "stamp moved after")]
    [InlineData("webauthn", "stamp moved after")]
    [InlineData("totp", "token used up")]
    [InlineData("webauthn", "token used up")]
    public async Task ASetUpTokenSomebodyElseEndedAsTheEnrolmentWasUndone_StaysRefused(string method, string meanwhile)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var (client, token) = await SetUpTokenSignInAsync();
        var confirm = await BeginAsync(method, client);
        if (meanwhile == "stamp moved after")
        {
            NeverStandStillAtTheLastWrite();
        }
        else
        {
            // As the last write is first tried.
            _moment = new((name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
                false, async () =>
                {
                    if (meanwhile == "token used up")
                    {
                        await _mfa.ConsumeChallengeAsync(token);
                        var account = await StoredUserAsync();
                        account.CompanyName = "Elsewhere";
                        await _users.UpdateAsync(account);
                    }
                    else
                    {
                        await MoveStampAsync();
                    }

                    NeverStandStillAtTheLastWrite();
                });
        }

        var response = await confirm();

        _moment = null;
        await AssertConcurrentUpdateAsync(response);
        if (meanwhile == "stamp moved after")
            await MoveStampAsync();

        var refused = await client.PostAsync($"/api/auth/mfa/{method}/setup", null);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        if (meanwhile == "token used up")
            Assert.Null(await _mfa.GetChallengeAsync(token));
    }

    // ----- A fault once the first factor is active -----

    // Signals when the server has done with a confirmation: one the client gave up on has no response to wait for.
    private sealed class ConfirmationEnded(TaskCompletionSource ended) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                try
                {
                    await rest(context);
                }
                finally
                {
                    if (context.Request.Path.Value!.EndsWith("/confirm", StringComparison.Ordinal))
                        ended.TrySetResult();
                }
            });
            next(app);
        };
    }

    // The session cookie or set-up token is carried by hand, so that a cookie a response sets is not taken up unasked.
    private async Task<HttpClient> CarriedByHandAsync(bool setUpToken)
    {
        if (setUpToken)
        {
            var registered = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
            registered.MfaPolicy = MfaPolicy.Required;
            await _factory.ClientStore.UpsertAsync(registered);
        }

        var server = (TestServer)_factory.Services.GetRequiredService<IServer>();
        var client = new HttpClient(server.CreateHandler()) { BaseAddress = new Uri(Origin + "/") };
        var login = await client.PostAsJsonAsync(
            setUpToken ? $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}"
                : "/api/auth/login",
            new { email = Email, password = Password });
        login.EnsureSuccessStatusCode();
        if (setUpToken)
        {
            client.DefaultRequestHeaders.Add("X-MFA-Setup-Token",
                (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!);
        }
        else
        {
            client.DefaultRequestHeaders.Add("Cookie", CookiesOf(login));
        }

        return client;
    }

    private static string CookiesOf(HttpResponseMessage response)
        => string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));

    private static string ActivationOf(string method)
        => method == "totp" ? nameof(IMfaStore.TryActivateCredentialAsync) : nameof(IMfaStore.CreateCredentialAsync);

    private static bool TurnsMultiFactorOn(string name, object?[] args)
        => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true };

    private static Task StopAnswering() => throw new IOException("The store stopped answering.");

    // Arms what ends the confirmation, counted from the write that turns multi-factor on.
    private void ArmTheFault(string fault, HttpClient client)
    {
        var aborted = CancellationToken.None;
        void AfterTheWrite(Func<Task> act) => _moment = new(
            (name, args) =>
            {
                if (!TurnsMultiFactorOn(name, args)) return false;
                aborted = (CancellationToken)args[1]!;
                return true;
            },
            true, act);

        switch (fault)
        {
            case "a read before the write":
                Before(nameof(IMfaStore.GetCredentialAsync), StopAnswering);
                break;
            case "the write":
                _moment = new(TurnsMultiFactorOn, false, StopAnswering);
                break;
            case "the write, made":
                AfterTheWrite(StopAnswering);
                break;
            case "a read after it":
                AfterTheWrite(() =>
                {
                    Before(nameof(IMfaStore.GetCredentialAsync), StopAnswering);
                    return Task.CompletedTask;
                });
                break;
            case "the write, made, and removing what was added":
                AfterTheWrite(() =>
                {
                    Before(nameof(IMfaStore.GetCredentialsAsync), StopAnswering);
                    return StopAnswering();
                });
                break;
            case "removing what was added":
                AfterTheWrite(() =>
                {
                    Before(nameof(IMfaStore.GetCredentialsAsync), StopAnswering);
                    return Task.CompletedTask;
                });
                break;
            case "removing the overtaken factor":
                AfterTheWrite(() =>
                {
                    Before(nameof(IMfaStore.DeleteCredentialAsync), StopAnswering);
                    return Task.CompletedTask;
                });
                break;
            case "the switch-off":
                AfterTheWrite(() =>
                {
                    _moment = new(
                        (name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: false },
                        false, StopAnswering);
                    return Task.CompletedTask;
                });
                break;
            case "a disconnect after it":
                AfterTheWrite(() =>
                {
                    client.CancelPendingRequests();
                    Assert.True(aborted.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)), "the server saw no disconnect");
                    return Task.CompletedTask;
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
        }
    }

    /// <summary>
    /// A first enrolment that a fault ends, after somebody else did <paramref name="by"/> to the password, if anything,
    /// between the first write of the account and the one that turns multi-factor on. <paramref name="added"/> is
    /// what is added to the account while the factor is being written. Reports what was answered, what was left, and
    /// what the session cookie or set-up token held before, and any new cookie, are then told.
    /// </summary>
    private async Task<string> FaultedEnrolmentAsync(
        string method, bool setUpToken, string? by, string fault, Func<Task>? added = null)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var admin = by == "set-password" ? await AdminAsync("password") : null;
        var client = await CarriedByHandAsync(setUpToken);
        var confirm = await BeginAsync(method, client);
        Before(ActivationOf(method), async () =>
        {
            if (added is not null)
                await added();
            // The first read of the account once the factor is being written.
            Before(nameof(IUserStore.GetAsync), async () =>
            {
                if (by == "reset")
                {
                    var link = await PasswordResetTokens.MintAsync(
                        _factory.Services.GetRequiredService<IGrantStore>(), await StoredUserAsync(), null,
                        new AuthOptions(), CancellationToken.None);
                    (await ResetAsync(link)).EnsureSuccessStatusCode();
                }
                else if (admin is not null)
                {
                    (await admin()).EnsureSuccessStatusCode();
                }

                ArmTheFault(fault, client);
            });
        });

        HttpResponseMessage? response = null;
        try
        {
            response = await confirm();
        }
        catch (OperationCanceledException)
        {
            // The client gave up.
        }

        await _confirmed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(_moment);
        Assert.Equal(by is not null, await PasswordIsAsync(NewPassword));

        var kept = (await CredentialsAsync()).Any(c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        if (method == "webauthn")
            Assert.Equal(kept, await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId) is not null);
        var on = (await StoredUserAsync()).MfaEnabled;
        var old = (int)(await client.GetAsync("/api/auth/mfa/status")).StatusCode;
        var handed = "none";
        if (response is not null && SessionTickets.Read(_factory, response) is not null)
        {
            client.DefaultRequestHeaders.Remove("Cookie");
            client.DefaultRequestHeaders.Add("Cookie", CookiesOf(response));
            handed = ((int)(await client.GetAsync("/api/auth/mfa/status")).StatusCode).ToString();
        }

        return Outcome(response is null ? "none" : ((int)response.StatusCode).ToString(), kept, on, old, handed);
    }

    private static string Outcome(string answer, bool kept, bool on, int old, string handed)
        => $"answer {answer}; factor {(kept ? "kept" : "removed")}; multi-factor {(on ? "on" : "off")}; "
            + $"old {old}; new cookie {handed}";

    public static TheoryData<string, bool, string, string> FaultsAfterAPasswordChange()
    {
        var data = new TheoryData<string, bool, string, string>();
        foreach (var method in new[] { "totp", "webauthn" })
        foreach (var setUpToken in new[] { false, true })
        {
            foreach (var fault in new[]
                {
                    "a read before the write", "the write", "the write, made", "a read after it",
                    "a disconnect after it", "removing what was added", "removing the overtaken factor",
                })
                data.Add(method, setUpToken, "reset", fault);
            data.Add(method, setUpToken, "set-password", "the write, made");
            data.Add(method, setUpToken, "set-password", "a read after it");
        }

        // A passkey's account holds an authenticator app, so its multi-factor is never switched off again.
        data.Add("totp", false, "reset", "the switch-off");
        data.Add("totp", true, "reset", "the switch-off");

        return data;
    }

    [Theory]
    [MemberData(nameof(FaultsAfterAPasswordChange))]
    public async Task APasswordChangeBetweenTheWritesOfAFirstEnrolmentThatThenFails_EndsWhatWasEnrolling(
        string method, bool setUpToken, string by, string fault)
    {
        var outcome = await FaultedEnrolmentAsync(method, setUpToken, by, fault);

        var gone = fault == "a disconnect after it";
        // A passkey enrolment starts from an authenticator app already on file: multi-factor stays on for it where the
        // write was made, and a set-up token is then told to sign in with it.
        var on = method == "webauthn" && fault is not ("a read before the write" or "the write");
        // A session is sent a cookie on the stamp from before the change, which is refused like the one it had.
        Assert.Equal(
            Outcome(gone ? "none" : "500", false, on, setUpToken && on ? 403 : 401,
                gone || setUpToken ? "none" : "401"),
            outcome);
    }

    public static TheoryData<string, bool, string?, bool> FaultsAtTheActivation()
    {
        var data = new TheoryData<string, bool, string?, bool>();
        foreach (var method in new[] { "totp", "webauthn" })
        foreach (var setUpToken in new[] { false, true })
        foreach (var by in new[] { null, "reset" })
        foreach (var made in new[] { false, true })
            data.Add(method, setUpToken, by, made);
        return data;
    }

    // A passkey's account holds an authenticator app already, with multi-factor off.
    [Theory]
    [MemberData(nameof(FaultsAtTheActivation))]
    public async Task AFirstFactorWhoseActivationFails_IsNotLeftActiveWithMultiFactorOff(
        string method, bool setUpToken, string? by, bool made)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var client = await CarriedByHandAsync(setUpToken);
        var confirm = await BeginAsync(method, client);
        _moment = new((name, _) => name == ActivationOf(method), made, async () =>
        {
            if (by == "reset")
            {
                var link = await PasswordResetTokens.MintAsync(
                    _factory.Services.GetRequiredService<IGrantStore>(), await StoredUserAsync(), null,
                    new AuthOptions(), CancellationToken.None);
                (await ResetAsync(link)).EnsureSuccessStatusCode();
            }

            await StopAnswering();
        });

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var factors = (await CredentialsAsync()).Where(c => c.Type == TypeOf(method)).ToList();
        Assert.DoesNotContain(factors, MfaSetupEndpoints.IsConfirmed);
        if (method == "webauthn")
            Assert.Null(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
        Assert.False((await StoredUserAsync()).MfaEnabled);

        // What was enrolling is from before the account's new stamp. A session is sent a cookie on that stamp, which is
        // good to try again with unless the password was reset meanwhile.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/mfa/status")).StatusCode);
        if (setUpToken)
            return;

        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", CookiesOf(response));
        if (by is not null)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/mfa/status")).StatusCode);
            return;
        }

        (await (await BeginAsync(method, client))()).EnsureSuccessStatusCode();
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    // As where another confirmation of the same set-up finished while this one was writing.
    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFailedActivationLeavesAFactorThatMultiFactorIsOnFor(string method)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var client = await CarriedByHandAsync(false);
        var confirm = await BeginAsync(method, client);
        _moment = new((name, _) => name == ActivationOf(method), true, async () =>
        {
            var user = await StoredUserAsync();
            user.MfaEnabled = true;
            await _users.UpdateAsync(user);
            await StopAnswering();
        });

        Assert.Equal(HttpStatusCode.InternalServerError, (await confirm()).StatusCode);

        Assert.Null(_moment);
        Assert.Contains(await CredentialsAsync(), c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    public static TheoryData<string, bool, string> FaultsInAFirstEnrolment()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var method in new[] { "totp", "webauthn" })
        foreach (var setUpToken in new[] { false, true })
        foreach (var fault in new[]
            {
                "a read before the write", "the write", "the write, made",
                "the write, made, and removing what was added", "a read after it", "a disconnect after it",
                "removing what was added",
            })
            data.Add(method, setUpToken, fault);
        return data;
    }

    [Theory]
    [MemberData(nameof(FaultsInAFirstEnrolment))]
    public async Task AFaultInAFirstEnrolment_UndoesItOnlyBeforeItIsFinished(string method, bool setUpToken, string fault)
    {
        var outcome = await FaultedEnrolmentAsync(method, setUpToken, null, fault);

        // Finished once the write that turns multi-factor on has returned: what was enrolling is then refused, being
        // from before the factor, and so is the cookie a session's request renewed as it arrived.
        if (fault is "a read after it" or "a disconnect after it" or "removing what was added")
        {
            var gone = fault == "a disconnect after it";
            Assert.Equal(
                Outcome(gone ? "none" : "500", true, true, setUpToken ? 403 : 401, gone || setUpToken ? "none" : "401"),
                outcome);
            return;
        }

        // Undone: the token, or the session on a new cookie, is good to try again with. A passkey's account keeps
        // multi-factor on, for its authenticator app, where the write was made.
        var on = method == "webauthn" && fault.StartsWith("the write, made", StringComparison.Ordinal);
        Assert.Equal(
            Outcome("500", false, on, setUpToken ? 200 : 401, setUpToken ? "none" : "200"), outcome);
    }

    [Theory]
    [InlineData("totp", "a read after it")]
    [InlineData("webauthn", "a read after it")]
    [InlineData("totp", "a disconnect after it")]
    [InlineData("webauthn", "a disconnect after it")]
    [InlineData("totp", "removing what was added")]
    [InlineData("webauthn", "removing what was added")]
    public async Task WhatWasAddedDuringAFirstEnrolment_StillGoesWhenAFaultFollowsIt(string method, string fault)
    {
        var outcome = await FaultedEnrolmentAsync(
            method, false, null, fault, () => AddCredentialAsync(MfaCredentialType.RecoveryCode, "Recovery code 1"));

        var gone = fault == "a disconnect after it";
        Assert.Equal(Outcome(gone ? "none" : "500", true, true, 401, gone ? "none" : "401"), outcome);
        Assert.DoesNotContain(await CredentialsAsync(), c => c.Type == MfaCredentialType.RecoveryCode);
    }

    [Theory]
    [InlineData("totp", false)]
    [InlineData("totp", true)]
    [InlineData("webauthn", false)]
    [InlineData("webauthn", true)]
    public async Task AStoreThatStopsReadingAfterAFirstEnrolment_LeavesItOnWithItsFactor(string method, bool setUpToken)
    {
        if (method == "webauthn")
            await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var client = setUpToken ? (await SetUpTokenSignInAsync()).Client : await PasswordSessionAsync();
        var confirm = await BeginAsync(method, client);
        _moment = new(TurnsMultiFactorOn, true, () =>
        {
            _readsDown = true;
            return Task.CompletedTask;
        });

        var response = await confirm();

        _readsDown = false;
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Contains(await CredentialsAsync(), c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        var signIn = await _factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = Email, password = Password });
        Assert.True((await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaRequired").GetBoolean());
    }

    // A read may throw what a refused write throws. Once the enrolment is finished it is not one.
    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AReadThatThrowsAfterAFirstEnrolmentAsARefusedWriteWould_LeavesItFinished(string method)
    {
        var confirm = await BeginFirstFactorAsync(method);
        _moment = new(TurnsMultiFactorOn, true, () =>
        {
            Before(nameof(IMfaStore.GetCredentialAsync), () => throw new InvalidOperationException("Not a write."));
            return Task.CompletedTask;
        });

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Contains(await CredentialsAsync(), c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
    }

    // A sign-in made while the factor was being activated deleted it before multi-factor was on, and the read that
    // would have found that out fails.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedLookForAFactorADeleteHasTaken_DoesNotLeaveMultiFactorOn(bool setUpToken)
    {
        var client = setUpToken ? (await SetUpTokenSignInAsync()).Client : await PasswordSessionAsync();
        var confirm = await BeginAsync("totp", client);
        _moment = new(TurnsMultiFactorOn, false, async () =>
        {
            var factor = Assert.Single(await CredentialsAsync(), MfaSetupEndpoints.IsConfirmed);
            await _mfa.DeleteCredentialAsync(_user.Id, factor.Id);
            Before(nameof(IMfaStore.GetCredentialAsync), StopAnswering);
        });

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.False((await StoredUserAsync()).MfaEnabled);
        Assert.DoesNotContain(await CredentialsAsync(), MfaSetupEndpoints.IsConfirmed);
    }

    // ----- Beside another enrolment -----

    private async Task<List<MfaCredentialType>> StoredFactorsAsync()
        => (await CredentialsAsync())
            .Where(c => c.Type != MfaCredentialType.RecoveryCode && MfaSetupEndpoints.IsConfirmed(c))
            .Select(c => c.Type).ToList();

    private async Task AssertASecondFactorIsAskedForAsync()
    {
        var signIn = await _factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = Email, password = Password });
        Assert.True((await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaRequired").GetBoolean());
    }

    // Enrols another sign-in's factor, start to finish.
    private async Task EnrolAnotherSignInAsync(string method)
        => (await (await BeginAsync(method, await PasswordSessionAsync()))()).EnsureSuccessStatusCode();

    // Another sign-in's passkey is confirmed between the authenticator's activation and the write that turns
    // multi-factor on, and a fault then ends the authenticator's confirmation. A passkey answered for stays a
    // reason to ask for a second factor.
    [Theory]
    [InlineData("the write that turns multi-factor on", MfaCredentialType.WebAuthn)]
    [InlineData("the look for another factor", MfaCredentialType.WebAuthn)]
    [InlineData("the read for what was added", MfaCredentialType.Totp)]
    [InlineData("removing what was added", MfaCredentialType.Totp)]
    public async Task AFaultAfterAnotherSignInHasEnrolled_DoesNotLeaveMultiFactorOff(
        string fault, MfaCredentialType stays)
    {
        var confirm = await BeginAsync("totp", await PasswordSessionAsync());
        _moment = new((name, _) => name == ActivationOf("totp"), true, async () =>
        {
            await EnrolAnotherSignInAsync("webauthn");
            switch (fault)
            {
                case "the write that turns multi-factor on":
                    _moment = new(TurnsMultiFactorOn, false, StopAnswering);
                    break;
                case "removing what was added":
                    Before(nameof(IMfaStore.DeleteCredentialAsync), StopAnswering);
                    break;
                default:
                    // After the write, the list is read to look for another factor, then to remove what was added.
                    _moment = new(TurnsMultiFactorOn, true, () =>
                    {
                        Before(nameof(IMfaStore.GetCredentialsAsync), fault == "the look for another factor"
                            ? StopAnswering
                            : () =>
                            {
                                Before(nameof(IMfaStore.GetCredentialsAsync), StopAnswering);
                                return Task.CompletedTask;
                            });
                        return Task.CompletedTask;
                    });
                    break;
            }
        });

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Equal([stays], await StoredFactorsAsync());
        await AssertASecondFactorIsAskedForAsync();
    }

    // The second sign-in's passkey is held before its turn-on write, and the authenticator's confirmation removes it
    // as added meanwhile. Finding its own factor gone must not switch off what the other one turned on.
    [Fact]
    public async Task AnEnrolmentWhoseFactorAnotherHasRemoved_LeavesMultiFactorOnForTheOthersFactor()
    {
        var first = await BeginAsync("totp", await PasswordSessionAsync());
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<HttpResponseMessage>? second = null;
        _moment = new((name, _) => name == ActivationOf("totp"), true, async () =>
        {
            var confirm = await BeginAsync("webauthn", await PasswordSessionAsync());
            _moment = new(TurnsMultiFactorOn, false, async () =>
            {
                held.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            });
            second = confirm();
            await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        });

        (await first()).EnsureSuccessStatusCode();
        release.SetResult();
        var refused = await second!;

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("setup_expired", await BodyAsync(refused));
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Equal([MfaCredentialType.Totp], await StoredFactorsAsync());
        await AssertASecondFactorIsAskedForAsync();
    }

    // A factor reset and another enrolment both land between the last look for the factor and the turn-on write.
    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AnEnrolmentHeldAcrossAFactorResetAndAnotherEnrolment_TakesNothingOfTheOthers(string method)
    {
        var confirm = await BeginFirstFactorAsync(method);
        var admin = await AdminClientAsync();
        _moment = new(TurnsMultiFactorOn, false, async () =>
        {
            (await admin.DeleteAsync($"/api/v1/profile/{_user.Id}/mfa")).EnsureSuccessStatusCode();
            await EnrolAnotherSignInAsync("totp");
            await AddCredentialAsync(MfaCredentialType.RecoveryCode, "Recovery code 1");
        });

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("setup_expired", await BodyAsync(response));
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Equal([MfaCredentialType.Totp], await StoredFactorsAsync());
        Assert.Contains(await CredentialsAsync(), c => c.Type == MfaCredentialType.RecoveryCode);
        await AssertASecondFactorIsAskedForAsync();
    }

    // One set-up confirmed twice. The activation of the confirmation that arrived first fails, and the other finishes
    // between that one's look at the account and its removal of the factor.
    [Fact]
    public async Task ASetUpConfirmedWhileAnotherFailedConfirmationRemovesIt_KeepsItsFactor()
    {
        var client = await PasswordSessionAsync();
        var setup = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        var setupToken = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var secret = Convert.FromBase64String((await _mfa.GetCredentialAsync(_user.Id, setupToken))!.SecretProtected!);
        var totp = _factory.Services.GetRequiredService<TotpService>();
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        Task<HttpResponseMessage> Confirm(HttpClient with, long at) => with.PostAsJsonAsync(
            "/api/auth/mfa/totp/confirm", new { setupToken, code = totp.GenerateCode(secret, at) });
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<HttpResponseMessage>? other = null;
        Before(ActivationOf("totp"), async () =>
        {
            // The other is held with the factor activated until the failed one is about to remove it.
            var later = await PasswordSessionAsync();
            _moment = new((name, _) => name == ActivationOf("totp"), true, async () =>
            {
                activated.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            });
            other = Confirm(later, step + 1);
            await activated.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Before(nameof(IMfaStore.DeleteCredentialAsync), async () =>
            {
                release.SetResult();
                (await other).EnsureSuccessStatusCode();
            });
            await StopAnswering();
        });

        var failed = await Confirm(client, step);

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Equal([MfaCredentialType.Totp], await StoredFactorsAsync());
        await AssertASecondFactorIsAskedForAsync();
    }

    // Multi-factor goes on with no other factor stored, just as the failed activation's factor is removed. A passkey's
    // account has its authenticator taken too, so that the passkey is the factor left to ask for.
    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFactorMultiFactorWentOnForAsItWasBeingRemoved_IsPutBack(string method)
    {
        var confirm = await BeginFirstFactorAsync(method);
        _moment = new((name, _) => name == ActivationOf(method), true, () =>
        {
            Before(nameof(IMfaStore.DeleteCredentialAsync), async () =>
            {
                var user = await StoredUserAsync();
                user.MfaEnabled = true;
                await _users.UpdateAsync(user);
                foreach (var other in (await CredentialsAsync()).Where(c => c.Type != TypeOf(method)))
                    await _mfa.DeleteCredentialAsync(_user.Id, other.Id);
            });
            return StopAnswering();
        });

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Equal([TypeOf(method)], await StoredFactorsAsync());
        if (method == "webauthn")
            Assert.NotNull(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
    }

    // One set-up confirmed twice. The activation of the confirmation that arrived first fails; the password is then
    // set or reset, or the account deactivated; and the other confirmation turns multi-factor on and takes the factor
    // out again before the failed one, removing it too, reads the account. The factor is not put back.
    [Theory]
    [InlineData("reset")]
    [InlineData("set-password")]
    [InlineData("deactivate")]
    public async Task AFailedActivationsFactor_IsNotPutBackOnAnAccountChangedSinceItsEnrolmentBegan(string act)
    {
        var client = await PasswordSessionAsync();
        var setup = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        var setupToken = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var secret = Convert.FromBase64String((await _mfa.GetCredentialAsync(_user.Id, setupToken))!.SecretProtected!);
        var totp = _factory.Services.GetRequiredService<TotpService>();
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        Task<HttpResponseMessage> Confirm(HttpClient with, long at) => with.PostAsJsonAsync(
            "/api/auth/mfa/totp/confirm", new { setupToken, code = totp.GenerateCode(secret, at) });
        var change = await ChangeAsync(act);
        Pause activation = new(), turnOn = new(), removal = new(), takenOut = new();

        Before(ActivationOf("totp"), async () =>
        {
            await activation.HereAsync();
            await StopAnswering();
        });
        var failing = Task.Run(() => Confirm(client, step));
        await activation.Reached;

        var later = await PasswordSessionAsync();
        _moment = new(TurnsMultiFactorOn, false, turnOn.HereAsync);
        var other = Task.Run(() => Confirm(later, step + 1));
        await turnOn.Reached;

        Before(nameof(IMfaStore.DeleteCredentialAsync), removal.HereAsync);
        activation.Resume();
        await removal.Reached;
        await change();

        // The other is held once it has removed the factor, with multi-factor still on.
        _moment = new((name, _) => name == nameof(IMfaStore.DeleteCredentialAsync), true, takenOut.HereAsync);
        turnOn.Resume();
        await takenOut.Reached;
        removal.Resume();
        var failed = await failing;
        takenOut.Resume();
        var overtaken = await other;

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, overtaken.StatusCode);
        Assert.Empty(await StoredFactorsAsync());
        Assert.False((await StoredUserAsync()).MfaEnabled);
    }

    // ----- Telling the hooks of an enrolment that a fault followed -----

    [Theory]
    [InlineData("totp", false, "a read after it")]
    [InlineData("totp", true, "a read after it")]
    [InlineData("webauthn", false, "a read after it")]
    [InlineData("webauthn", true, "a read after it")]
    [InlineData("totp", false, "a disconnect after it")]
    [InlineData("totp", true, "a disconnect after it")]
    [InlineData("webauthn", false, "a disconnect after it")]
    [InlineData("webauthn", true, "a disconnect after it")]
    public async Task AFinishedEnrolmentThatThenFaults_TellsTheEnrolledHookOnce(
        string method, bool setUpToken, string fault)
    {
        await FaultedEnrolmentAsync(method, setUpToken, null, fault);

        Assert.Equal([(_user.Id, method, false)], _enrolled);
    }

    [Fact]
    public async Task AnEnrolledHookThatThrowsAfterAFault_LeavesTheRequestFailingWithTheFault()
    {
        _enrolledHookThrows = true;

        var outcome = await FaultedEnrolmentAsync("totp", false, null, "a read after it");

        Assert.Equal(Outcome("500", true, true, 401, "401"), outcome);
        Assert.Single(_enrolled);
        Assert.Contains(_factory.LogSink.Messages, m => m.Contains("enrolled-factor hook failed"));
    }

    // A delete took the factor before the fault: there is no enrolment to tell of.
    [Fact]
    public async Task AFinishedEnrolmentWhoseFactorHasGone_TellsNoEnrolledHook()
    {
        var confirm = await BeginFirstFactorAsync("totp");
        _moment = new(TurnsMultiFactorOn, true, () =>
        {
            Before(nameof(IMfaStore.GetCredentialAsync), async () =>
            {
                var factor = Assert.Single(await CredentialsAsync(), MfaSetupEndpoints.IsConfirmed);
                await _mfa.DeleteCredentialAsync(_user.Id, factor.Id);
                await StopAnswering();
            });
            return Task.CompletedTask;
        });

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Empty(_enrolled);
    }

    // ----- A further factor -----

    // On an account that has one: begins an enrolment from a session that has proved a factor, and returns the
    // request that completes it.
    private async Task<Func<Task<HttpResponseMessage>>> BeginFurtherFactorAsync(string method)
    {
        var client = await PasswordSessionAsync();
        (await (await BeginAsync("totp", client))()).EnsureSuccessStatusCode();
        if (method == "totp")
        {
            await AddCredentialAsync(MfaCredentialType.WebAuthn, "Passkey");
            foreach (var authenticator in (await CredentialsAsync()).Where(c => c.Type == MfaCredentialType.Totp))
                await _mfa.DeleteCredentialAsync(_user.Id, authenticator.Id);
        }
        return await BeginAsync(method, client);
    }

    private async Task<List<string>> ConfirmedIdsAsync()
        => (await CredentialsAsync()).Where(MfaSetupEndpoints.IsConfirmed).Select(c => c.Id).Order().ToList();

    [Theory]
    [InlineData("totp", false)]
    [InlineData("totp", true)]
    [InlineData("webauthn", false)]
    [InlineData("webauthn", true)]
    public async Task AFurtherFactorWhoseSessionEndsAsItIsStored_IsNotKept(string method, bool afterTheStore)
    {
        var confirm = await BeginFurtherFactorAsync(method);
        var held = await ConfirmedIdsAsync();
        var write = method == "totp"
            ? nameof(IMfaStore.TryActivateCredentialAsync)
            : nameof(IMfaStore.CreateCredentialAsync);
        _moment = new((name, _) => name == write, afterTheStore, () => MoveStampAsync());

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(SessionTickets.Read(_factory, response));
        Assert.Equal(held, await ConfirmedIdsAsync());
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Null(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFurtherFactorFromASessionThatStillStands_IsKept(string method)
    {
        var confirm = await BeginFurtherFactorAsync(method);
        var held = await ConfirmedIdsAsync();

        var response = await confirm();

        Assert.True(response.IsSuccessStatusCode, await BodyAsync(response));
        var now = await ConfirmedIdsAsync();
        Assert.Equal(held.Count + 1, now.Count);
        Assert.Subset(now.ToHashSet(), held.ToHashSet());
        if (method == "webauthn")
            Assert.NotNull(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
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

    // The password set or reset, or the account deactivated. Call before arming a moment; run what it returns inside.
    private async Task<Func<Task>> ChangeAsync(string act)
    {
        var admin = await AdminClientAsync();
        return async () => (act switch
        {
            "reset" => await ResetAsync(await PasswordResetTokens.MintAsync(
                _factory.Services.GetRequiredService<IGrantStore>(), await StoredUserAsync(), null,
                new AuthOptions(), CancellationToken.None)),
            "set-password" => await admin.PostAsJsonAsync(
                $"/api/v1/profile/{_user.Id}/set-password", new { password = NewPassword }),
            "deactivate" => await admin.PutAsJsonAsync("/api/v1/profile", new { userId = _user.Id, isActive = false }),
            _ => throw new ArgumentOutOfRangeException(nameof(act), act, null),
        }).EnsureSuccessStatusCode();
    }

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
        // Neither leaves the factor: the session that was enrolling it ended while it was being turned on. A passkey
        // enrolment starts from an authenticator app already on file; that stays, and multi-factor stays on for it.
        Assert.Equal(act == "password" && method == "webauthn", stored.MfaEnabled);
        Assert.DoesNotContain(await CredentialsAsync(),
            c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        Assert.Null(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
        if (act == "password")
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.True(await PasswordIsAsync(NewPassword));
        }
    }

    // Recovery codes left from an earlier authenticator are not a factor: with the overtaken enrolment's factor gone
    // they must not leave multi-factor on, or the next sign-in asks for a recovery code and nothing else.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOvertakenFirstEnrolmentBesideOldRecoveryCodes_LeavesMultiFactorOff(bool atTheLastWrite)
    {
        await AddCredentialAsync(MfaCredentialType.RecoveryCode, "Recovery code");
        var confirm = await BeginFirstFactorAsync("totp");
        var admin = await AdminClientAsync();
        async Task Act() => (await admin.PostAsJsonAsync($"/api/v1/profile/{_user.Id}/set-password",
            new { password = NewPassword })).EnsureSuccessStatusCode();
        _moment = atTheLastWrite
            ? new((name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
                false, Act)
            : new((name, _) => name == nameof(IMfaStore.TryActivateCredentialAsync), true, Act);

        var response = await confirm();

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain(await CredentialsAsync(), c => c.Type == MfaCredentialType.Totp);
        Assert.False((await StoredUserAsync()).MfaEnabled);
        var signIn = await _factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = Email, password = NewPassword });
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        Assert.DoesNotContain("mfaRequired", await BodyAsync(signIn), StringComparison.Ordinal);
    }

    // ----- A delete that an enrolment lands inside -----

    // A delete of the new factor by a password session signed in while the factor was being turned on: it passes
    // its checks before multi-factor is on, and reaches the store after the enrolment has read the factor for the
    // last time.
    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task ADeleteThatArrivesAfterTheEnrolmentsLastLook_LeavesTheNewFactor(string method)
    {
        var confirm = await BeginFirstFactorAsync(method);
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Task<HttpResponseMessage>? deletion = null;
        _moment = new((name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
            false, async () =>
            {
                var other = await PasswordSessionAsync();
                var factor = Assert.Single(await CredentialsAsync(),
                    c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
                _moment = new((name, _) => name == nameof(IMfaStore.DeleteCredentialAsync), false, async () =>
                {
                    held.SetResult();
                    await release.Task;
                });
                deletion = Task.Run(() => other.DeleteAsync($"/api/auth/mfa/credentials/{factor.Id}"));
                await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
            });

        var confirmed = await confirm();
        release.SetResult();
        var response = await deletion!;

        Assert.True(confirmed.IsSuccessStatusCode, await BodyAsync(confirmed));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Single(await CredentialsAsync(), c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        if (method == "webauthn")
            Assert.NotNull(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
    }

    // An administrator's reset takes every factor and switches multi-factor off; a delete under way beside it must
    // not bring its one back.
    [Fact]
    public async Task ADeleteAnAdministratorsResetLandsInside_LeavesTheFactorsRemoved()
    {
        await AddCredentialAsync(MfaCredentialType.Totp, "Authenticator app");
        var factor = Assert.Single(await CredentialsAsync());
        var client = await PasswordSessionAsync();
        var admin = await AdminClientAsync();
        Before(nameof(IMfaStore.DeleteCredentialAsync), async () =>
            (await admin.DeleteAsync($"/api/v1/profile/{_user.Id}/mfa")).EnsureSuccessStatusCode());

        var response = await client.DeleteAsync($"/api/auth/mfa/credentials/{factor.Id}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await CredentialsAsync());
    }

    // A delete of the factor being enrolled passes its checks before multi-factor is on. The password is then set or
    // reset, or the account deactivated, and the enrolment turns multi-factor on and takes its factor out again before
    // the delete looks at the account. The delete does not put the factor back.
    [Theory]
    [InlineData("totp", "reset")]
    [InlineData("totp", "set-password")]
    [InlineData("totp", "deactivate")]
    [InlineData("webauthn", "reset")]
    [InlineData("webauthn", "set-password")]
    [InlineData("webauthn", "deactivate")]
    public async Task ADeleteBegunBeforeMultiFactorWasOn_DoesNotPutTheFactorBackOnAChangedAccount(
        string method, string act)
    {
        var confirm = await BeginFirstFactorAsync(method);
        var change = await ChangeAsync(act);
        Pause turnOn = new(), removal = new(), takenOut = new();
        _moment = new(TurnsMultiFactorOn, false, turnOn.HereAsync);
        var enrolling = Task.Run(confirm);
        await turnOn.Reached;

        var factor = Assert.Single(await CredentialsAsync(),
            c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        var other = await PasswordSessionAsync();
        Before(nameof(IMfaStore.DeleteCredentialAsync), removal.HereAsync);
        var deleting = Task.Run(() => other.DeleteAsync($"/api/auth/mfa/credentials/{factor.Id}"));
        await removal.Reached;
        await change();

        _moment = new((name, _) => name == nameof(IMfaStore.DeleteCredentialAsync), true, takenOut.HereAsync);
        turnOn.Resume();
        await takenOut.Reached;
        removal.Resume();
        var deleted = await deleting;
        takenOut.Resume();
        var confirmed = await enrolling;

        Assert.Equal(HttpStatusCode.Unauthorized, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, confirmed.StatusCode);
        Assert.DoesNotContain(await CredentialsAsync(),
            c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        // A passkey's account holds an authenticator app, which keeps multi-factor on.
        Assert.Equal(method == "webauthn", (await StoredUserAsync()).MfaEnabled);
        Assert.Null(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
    }

    // Multi-factor was on when the delete's session was checked, so the factor is the owner's: what ends the session
    // after that does not let the delete take it.
    [Theory]
    [InlineData("reset")]
    [InlineData("set-password")]
    [InlineData("deactivate")]
    public async Task ADeleteOfAnEnrolledFactorAcrossAChangeToTheAccount_PutsItBack(string act)
    {
        var client = await PasswordSessionAsync();
        (await (await BeginAsync("totp", client))()).EnsureSuccessStatusCode();
        var factor = Assert.Single(await CredentialsAsync(), MfaSetupEndpoints.IsConfirmed);
        var change = await ChangeAsync(act);
        Before(nameof(IMfaStore.DeleteCredentialAsync), change);

        var response = await client.DeleteAsync($"/api/auth/mfa/credentials/{factor.Id}");

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal([MfaCredentialType.Totp], await StoredFactorsAsync());
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    // ----- A delete that takes the factor before the enrolment has looked for it -----

    private sealed class Pause
    {
        private readonly TaskCompletionSource _reached = new(), _resume = new();

        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Resume() => _resume.SetResult();

        public Task HereAsync()
        {
            _reached.SetResult();
            return _resume.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    // A delete of the new factor by a password session signed in while it was being turned on. It passes its checks
    // before multi-factor is on, removes the factor just before the enrolment looks for it, and is about to put it
    // back, being no longer the account's session, when the enrolment finds it gone. The factor goes back before the
    // enrolment looks for another one, which is before it could switch multi-factor off, or after it has answered.
    private async Task<(HttpResponseMessage Confirmed, HttpResponseMessage Deleted)> DeleteAcrossTheEnrolmentsLookAsync(
        string method, bool putBackBeforeTheSwitchOff, Action? oncePutBack = null)
    {
        var confirm = await BeginFirstFactorAsync(method);
        Pause removal = new(), putBack = new();
        Task<HttpResponseMessage>? deletion = null;

        async Task AtTheLookAsync()
        {
            removal.Resume();
            await putBack.Reached;
            if (putBackBeforeTheSwitchOff)
                Before(nameof(IMfaStore.GetCredentialsAsync), async () =>
                {
                    putBack.Resume();
                    await deletion!;
                    oncePutBack?.Invoke();
                });
        }

        _moment = new((name, args) => name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser { MfaEnabled: true },
            false, async () =>
            {
                var other = await PasswordSessionAsync();
                var factor = Assert.Single(await CredentialsAsync(),
                    c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
                Before(nameof(IMfaStore.DeleteCredentialAsync), async () =>
                {
                    await removal.HereAsync();
                    Before(nameof(IMfaStore.CreateCredentialAsync), putBack.HereAsync);
                });
                deletion = Task.Run(() => other.DeleteAsync($"/api/auth/mfa/credentials/{factor.Id}"));
                await removal.Reached;
                Before(nameof(IMfaStore.GetCredentialAsync), AtTheLookAsync);
            });

        var confirmed = await confirm();
        if (!putBackBeforeTheSwitchOff)
            putBack.Resume();
        return (confirmed, await deletion!);
    }

    private async Task<string> MultiFactorAndFactorAsync(string method) =>
        $"multi-factor {((await StoredUserAsync()).MfaEnabled ? "on" : "off")}, factor "
        + ((await CredentialsAsync()).Any(c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c))
            ? "stored"
            : "gone");

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFactorPutBackBeforeTheEnrolmentSwitchesMultiFactorOff_IsKeptAndAskedFor(string method)
    {
        var (confirmed, deleted) = await DeleteAcrossTheEnrolmentsLookAsync(method, putBackBeforeTheSwitchOff: true);

        Assert.Equal("multi-factor on, factor stored", await MultiFactorAndFactorAsync(method));
        Assert.True(confirmed.IsSuccessStatusCode, await BodyAsync(confirmed));
        Assert.Equal(HttpStatusCode.Unauthorized, deleted.StatusCode);
        if (method == "webauthn")
            Assert.NotNull(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
        var signIn = await _factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        Assert.True((await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaRequired").GetBoolean());
    }

    // Multi-factor goes on a second time for the factor put back, and the enrolment is finished by that write.
    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AFaultAfterMultiFactorWentOnAgainForAFactorPutBack_LeavesBoth(string method)
    {
        var (confirmed, _) = await DeleteAcrossTheEnrolmentsLookAsync(method, putBackBeforeTheSwitchOff: true,
            oncePutBack: () => _moment = new(TurnsMultiFactorOn, true, () =>
            {
                Before(nameof(IMfaStore.GetCredentialsAsync), StopAnswering);
                return Task.CompletedTask;
            }));

        Assert.Null(_moment);
        Assert.Equal(HttpStatusCode.InternalServerError, confirmed.StatusCode);
        Assert.Equal("multi-factor on, factor stored", await MultiFactorAndFactorAsync(method));
    }

    [Fact]
    public async Task AFactorPutBackAfterTheEnrolmentSwitchedMultiFactorOff_IsRemovedAgain()
    {
        var (confirmed, deleted) = await DeleteAcrossTheEnrolmentsLookAsync("totp", putBackBeforeTheSwitchOff: false);

        Assert.Equal("multi-factor off, factor gone", await MultiFactorAndFactorAsync("totp"));
        Assert.Equal(HttpStatusCode.BadRequest, confirmed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, deleted.StatusCode);
    }

    // A passkey is enrolled beside an authenticator app, which keeps multi-factor on, so the delete that no session of
    // the account's made is undone however late it puts the passkey back. The enrolment has answered by then.
    [Fact]
    public async Task APasskeyPutBackAfterItsEnrolmentAnswered_IsKeptBesideTheAuthenticatorApp()
    {
        var (confirmed, deleted) = await DeleteAcrossTheEnrolmentsLookAsync("webauthn", putBackBeforeTheSwitchOff: false);

        Assert.Equal("multi-factor on, factor stored", await MultiFactorAndFactorAsync("webauthn"));
        Assert.Equal(HttpStatusCode.BadRequest, confirmed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, deleted.StatusCode);
        Assert.NotNull(await _mfa.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
        await AssertASecondFactorIsAskedForAsync();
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
