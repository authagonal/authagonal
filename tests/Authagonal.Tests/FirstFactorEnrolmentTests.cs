using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Fido2NetLib;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// Enrolling an account's first factor, by authenticator app and by passkey: what another session can do while
/// the factor is being turned on, what a failed enrolment leaves behind, and what a passkey enrolment does to
/// the session, the failed-login count and a locked account.
/// </summary>
public sealed class FirstFactorEnrolmentTests : IAsyncDisposable
{
    private const string RpId = "test.authagonal.local";
    private const string Origin = "https://test.authagonal.local";
    private const string Email = "test@example.com";
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new()
    {
        ConfigureAuthOptions = o => o.WebAuthnAllowedHosts = [RpId],
    };

    private readonly VirtualAuthenticator _passkey = new(RpId, Origin);
    private readonly InterposingUserStore _users;
    private readonly InterposingMfaStore _mfa = null!;
    private AuthUser _user = null!;

    public FirstFactorEnrolmentTests()
    {
        var (users, userHooks) = InterposingUserStore.Over(_factory.UserStore);
        _factory.UserStoreOverride = users;
        _users = userHooks;

        InterposingMfaStore? mfaHooks = null;
        _factory.MfaStoreDecorator = inner =>
        {
            var (store, hooks) = InterposingMfaStore.Over(inner);
            mfaHooks = hooks;
            return store;
        };
        // Starting the host runs the decorator.
        _ = _factory.Services;
        _mfa = mfaHooks!;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private HttpClient CreateClient()
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        client.BaseAddress = new Uri(Origin + "/");
        return client;
    }

    private async Task SeedAsync()
    {
        await _factory.SeedTestDataAsync();
        _user = await _factory.SeedTestUserAsync(Email, Password);
    }

    private async Task<AuthUser> StoredUserAsync() => (await _factory.UserStore.GetAsync(_user.Id))!;

    private async Task<List<MfaCredential>> CredentialsAsync()
        => (await _factory.MfaStore.GetCredentialsAsync(_user.Id)).ToList();

    private async Task<HttpClient> PasswordSessionAsync()
    {
        var client = CreateClient();
        (await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password }))
            .EnsureSuccessStatusCode();
        // A first request, so that the cookie handler has already revalidated this session.
        (await client.GetAsync("/api/auth/mfa/status")).EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>A stored authenticator app on an account with multi-factor off, so a passkey is the first factor.</summary>
    private async Task AddTotpWithMultiFactorOffAsync()
    {
        var totp = _factory.Services.GetRequiredService<TotpService>();
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = _user.Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(totp.GenerateSecret()),
            CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    /// <summary>Begins an enrolment and returns the request that completes it.</summary>
    private async Task<Func<Task<HttpResponseMessage>>> BeginAsync(
        string method, HttpClient client, VirtualAuthenticator? passkey = null)
    {
        var setup = await client.PostAsync($"/api/auth/mfa/{method}/setup", null);
        setup.EnsureSuccessStatusCode();
        var json = await setup.Content.ReadFromJsonAsync<JsonElement>();
        var setupToken = json.GetProperty("setupToken").GetString()!;

        if (method == "totp")
        {
            var credential = await _factory.MfaStore.GetCredentialAsync(_user.Id, setupToken);
            var secret = Convert.FromBase64String(credential!.SecretProtected!);
            var totp = _factory.Services.GetRequiredService<TotpService>();
            return () => client.PostAsJsonAsync("/api/auth/mfa/totp/confirm",
                new { setupToken, code = totp.GenerateCode(secret) });
        }

        var options = CredentialCreateOptions.FromJson(json.GetProperty("options").GetRawText());
        var attestationResponse = JsonSerializer.Serialize((passkey ?? _passkey).Attestation(options.Challenge));
        return () => client.PostAsJsonAsync("/api/auth/mfa/webauthn/confirm", new { setupToken, attestationResponse });
    }

    private static MfaCredentialType TypeOf(string method)
        => method == "totp" ? MfaCredentialType.Totp : MfaCredentialType.WebAuthn;

    private async Task<(HttpClient Other, HttpClient Client, Func<Task<HttpResponseMessage>> Confirm)>
        BeginFirstFactorBesideAnotherSessionAsync(string method)
    {
        await SeedAsync();
        if (method == "webauthn")
            await AddTotpWithMultiFactorOffAsync();
        var other = await PasswordSessionAsync();
        var client = await PasswordSessionAsync();
        return (other, client, await BeginAsync(method, client));
    }

    // ----- While the factor is being turned on -----

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task AnotherSession_BetweenActivationAndTheFinalWrite_CanChangeNothing(string method)
    {
        var (other, _, confirm) = await BeginFirstFactorBesideAnotherSessionAsync(method);
        HttpStatusCode? generate = null, delete = null;
        _users.BeforeMultiFactorIsTurnedOn = async () =>
        {
            var added = (await CredentialsAsync()).Single(c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
            generate = (await other.PostAsync("/api/auth/mfa/recovery/generate", null)).StatusCode;
            delete = (await other.DeleteAsync($"/api/auth/mfa/credentials/{added.Id}")).StatusCode;
        };

        (await confirm()).EnsureSuccessStatusCode();

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (generate, delete));
        var credentials = await CredentialsAsync();
        Assert.Contains(credentials, c => c.Type == TypeOf(method) && MfaSetupEndpoints.IsConfirmed(c));
        Assert.DoesNotContain(credentials, c => c.Type == MfaCredentialType.RecoveryCode);
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task ASignInMadeWhileTheFirstFactorIsBeingTurnedOn_IsEndedWhenItIs(string method)
    {
        var (_, _, confirm) = await BeginFirstFactorBesideAnotherSessionAsync(method);
        HttpClient? late = null;
        _users.BeforeMultiFactorIsTurnedOn = async () => late = await PasswordSessionAsync();

        (await confirm()).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await late!.GetAsync("/api/auth/mfa/status")).StatusCode);
    }

    // ----- What a sign-in made while the factor is being turned on leaves behind -----

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task RecoveryCodesGeneratedInsideTheWindow_AreRemoved(string method)
    {
        var (_, _, confirm) = await BeginFirstFactorBesideAnotherSessionAsync(method);
        string[] codes = [];
        _mfa.AfterFactorIsActivated = async () =>
        {
            var generated = await (await PasswordSessionAsync()).PostAsync("/api/auth/mfa/recovery/generate", null);
            generated.EnsureSuccessStatusCode();
            codes = (await generated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codes")
                .EnumerateArray().Select(c => c.GetString()!).ToArray();
        };

        (await confirm()).EnsureSuccessStatusCode();

        Assert.NotEmpty(codes);
        var client = CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        login.EnsureSuccessStatusCode();
        var challengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        var verify = await client.PostAsJsonAsync("/api/auth/mfa/verify",
            new { challengeId, method = "recovery", code = codes[0] });
        Assert.False(verify.IsSuccessStatusCode, $"The recovery code still signs in: {verify.StatusCode}");
        Assert.Null(SessionTickets.Read(_factory, verify));
        Assert.DoesNotContain(await CredentialsAsync(), c => c.Type == MfaCredentialType.RecoveryCode);
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task APasskeyAndAPendingSetupAddedInsideTheWindow_AreRemoved(string method)
    {
        var (_, _, confirm) = await BeginFirstFactorBesideAnotherSessionAsync(method);
        var theirs = new VirtualAuthenticator(RpId, Origin);
        HttpClient? late = null;
        _mfa.AfterFactorIsActivated = async () =>
        {
            late = await PasswordSessionAsync();
            (await (await BeginAsync("webauthn", late, theirs))()).EnsureSuccessStatusCode();
            (await late.PostAsync("/api/auth/mfa/webauthn/setup", null)).EnsureSuccessStatusCode();
        };

        (await confirm()).EnsureSuccessStatusCode();

        var credentials = await CredentialsAsync();
        MfaCredentialType[] expected = method == "totp"
            ? [MfaCredentialType.Totp]
            : [MfaCredentialType.Totp, MfaCredentialType.WebAuthn];
        Assert.Equal(expected, credentials.Select(c => c.Type).Order());
        Assert.All(credentials, c => Assert.True(MfaSetupEndpoints.IsConfirmed(c)));
        Assert.Null(await _factory.MfaStore.FindByWebAuthnCredentialIdAsync(theirs.CredentialId));
        Assert.True((await StoredUserAsync()).MfaEnabled);
        Assert.Equal(HttpStatusCode.Unauthorized, (await late!.GetAsync("/api/auth/mfa/status")).StatusCode);
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task APasswordSetAsAnotherSessionEnrolsInsideTheWindow_KeepsNoSession(string method)
    {
        var (_, _, confirm) = await BeginFirstFactorBesideAnotherSessionAsync(method);
        var theirs = new VirtualAuthenticator(RpId, Origin);
        _mfa.AfterFactorIsActivated = async () =>
        {
            var late = await PasswordSessionAsync();
            (await (await BeginAsync("webauthn", late, theirs))()).EnsureSuccessStatusCode();
            var account = await StoredUserAsync();
            account.PasswordHash = _factory.Services.GetRequiredService<PasswordHasher>().HashPassword("Other-Passw0rd!");
            account.SecurityStamp = Guid.NewGuid().ToString("N");
            await _factory.UserStore.UpdateAsync(account);
        };

        var response = await confirm();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotEqual((await StoredUserAsync()).SecurityStamp,
            SessionTickets.Read(_factory, response)?.Principal.FindFirst("security_stamp")?.Value);
    }

    [Theory]
    [InlineData("totp", false)]
    [InlineData("webauthn", false)]
    [InlineData("totp", true)]
    [InlineData("webauthn", true)]
    public async Task TheNewFactorDeletedInsideTheWindow_IsNotEnrolled(string method, bool asItIsTurnedOn)
    {
        var (other, client, confirm) = await BeginFirstFactorBesideAnotherSessionAsync(method);
        var held = (await CredentialsAsync()).Where(MfaSetupEndpoints.IsConfirmed).Select(c => c.Id).ToHashSet();
        Func<Task> delete = async () =>
        {
            var added = (await CredentialsAsync()).Single(c => MfaSetupEndpoints.IsConfirmed(c) && !held.Contains(c.Id));
            (await (await PasswordSessionAsync()).DeleteAsync($"/api/auth/mfa/credentials/{added.Id}"))
                .EnsureSuccessStatusCode();
        };
        // Either right after the factor becomes active, or after it has been found still there.
        if (asItIsTurnedOn)
            _users.BeforeMultiFactorIsTurnedOn = delete;
        else
            _mfa.AfterFactorIsActivated = delete;

        var response = await confirm();

        var user = await StoredUserAsync();
        // A passkey is enrolled beside an authenticator app. Deleted as multi-factor is being turned on, it leaves
        // that on for the app; deleted before then, and with an authenticator app of its own, it never goes on.
        Assert.Equal(method == "webauthn" && asItIsTurnedOn, user.MfaEnabled);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("setup_expired",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var ticket = SessionTickets.Read(_factory, response);
        Assert.NotNull(ticket);
        Assert.Equal(user.SecurityStamp, ticket.Principal.FindFirst("security_stamp")?.Value);
        Assert.Null(ticket.Principal.FindFirst(CookieSignInHelper.MfaAuthenticatedClaim));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/mfa/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/auth/mfa/status")).StatusCode);
        Assert.Null(await _factory.MfaStore.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task OlderCredentialsOfAnAccountWithMultiFactorOff_AreKept(string method)
    {
        await SeedAsync();
        if (method == "webauthn")
            await AddTotpWithMultiFactorOffAsync();
        else
            await AddCredentialAsync(MfaCredentialType.WebAuthn, "Passkey");
        await AddCredentialAsync(MfaCredentialType.RecoveryCode, "Recovery code 1");
        var older = (await CredentialsAsync()).Select(c => c.Id).ToList();
        var confirm = await BeginAsync(method, await PasswordSessionAsync());

        (await confirm()).EnsureSuccessStatusCode();

        var credentials = await CredentialsAsync();
        Assert.Equal(older.Count + 1, credentials.Count);
        Assert.All(older, id => Assert.Contains(credentials, c => c.Id == id));
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    private Task AddCredentialAsync(MfaCredentialType type, string name)
        => _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = _user.Id,
            Type = type,
            Name = name,
            SecretProtected = "older",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-30),
        });

    // ----- An activation that fails -----

    [Theory]
    [InlineData("totp", HttpStatusCode.BadRequest)] // the pending credential is revoked
    [InlineData("webauthn", HttpStatusCode.InternalServerError)] // the store throws creating the passkey
    public async Task WhenActivationFails_TheEnrollingSessionIsKept_WithoutAProvedFactor(
        string method, HttpStatusCode answer)
    {
        var (other, client, confirm) = await BeginFirstFactorBesideAnotherSessionAsync(method);
        var stampBefore = (await StoredUserAsync()).SecurityStamp;
        _mfa.FailActivation = true;

        var response = await confirm();

        Assert.Equal(answer, response.StatusCode);
        var user = await StoredUserAsync();
        Assert.NotEqual(stampBefore, user.SecurityStamp);
        Assert.False(user.MfaEnabled);
        var ticket = SessionTickets.Read(_factory, response);
        Assert.NotNull(ticket);
        Assert.Equal(user.SecurityStamp, ticket.Principal.FindFirst("security_stamp")?.Value);
        Assert.Null(ticket.Principal.FindFirst(CookieSignInHelper.MfaAuthenticatedClaim));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/mfa/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/auth/mfa/status")).StatusCode);
        Assert.Null(await _factory.MfaStore.FindByWebAuthnCredentialIdAsync(_passkey.CredentialId));
    }

    // ----- A passkey as the first factor, and with a setup token -----

    [Fact]
    public async Task APasskeyAsTheFirstFactor_KeepsTheEnrollingSession_MarksItAsProved_AndEndsTheOthers()
    {
        var (other, client, confirm) = await BeginFirstFactorBesideAnotherSessionAsync("webauthn");
        var stampBefore = (await StoredUserAsync()).SecurityStamp;

        var response = await confirm();
        response.EnsureSuccessStatusCode();

        var user = await StoredUserAsync();
        Assert.NotEqual(stampBefore, user.SecurityStamp);
        Assert.True(user.MfaEnabled);
        var ticket = SessionTickets.Read(_factory, response);
        Assert.NotNull(ticket);
        Assert.Equal(user.SecurityStamp, ticket.Principal.FindFirst("security_stamp")?.Value);
        Assert.Equal("true", ticket.Principal.FindFirst(CookieSignInHelper.MfaAuthenticatedClaim)?.Value);
        (await client.PostAsync("/api/auth/mfa/recovery/generate", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/auth/mfa/status")).StatusCode);
    }

    /// <summary>A password sign-in that policy sends to enrolment, holding its setup token.</summary>
    private async Task<HttpClient> SetupTokenForAPasskeyAsync()
    {
        await SeedAsync();
        await AddTotpWithMultiFactorOffAsync();
        await RequireMultiFactorAsync();
        return await SetupTokenAsync();
    }

    private async Task RequireMultiFactorAsync()
    {
        var oauthClient = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        oauthClient.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(oauthClient);
    }

    /// <summary>Signs in with the password alone and holds the setup token that answers it.</summary>
    private async Task<HttpClient> SetupTokenAsync()
    {
        var client = CreateClient();
        var login = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = Email, password = Password });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString();
        client.DefaultRequestHeaders.Add("X-MFA-Setup-Token", token);
        return client;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmingAPasskey_RemovesTheUnfinishedAuthenticators(bool holdsAPasskeyAlready)
    {
        await SeedAsync();
        await AddTotpWithMultiFactorOffAsync();
        var client = await PasswordSessionAsync();
        if (holdsAPasskeyAlready)
            (await (await BeginAsync("webauthn", client, new VirtualAuthenticator(RpId, Origin)))())
                .EnsureSuccessStatusCode();
        // A set-up begun beside the confirmed one, and written after that confirmation had removed the others.
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = _user.Id,
            Type = MfaCredentialType.Totp,
            Name = MfaSetupEndpoints.PendingTotpName,
            SecretProtected = Convert.ToBase64String(_factory.Services.GetRequiredService<TotpService>().GenerateSecret()),
            CreatedAt = DateTimeOffset.UtcNow,
        });

        (await (await BeginAsync("webauthn", client))()).EnsureSuccessStatusCode();

        var left = await CredentialsAsync();
        Assert.DoesNotContain(left, c => c.Name == MfaSetupEndpoints.PendingTotpName);
        Assert.Single(left, c => c.Type == MfaCredentialType.Totp);
        Assert.Equal(holdsAPasskeyAlready ? 2 : 1, left.Count(c => c.Type == MfaCredentialType.WebAuthn));
    }

    [Fact]
    public async Task APasskeyEnrolledWithASetupToken_SignsInOnTheNewStamp_AndClearsTheFailedCount()
    {
        var client = await SetupTokenForAPasskeyAsync();
        var confirm = await BeginAsync("webauthn", client);
        IUserStore users = _factory.UserStore;
        await users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10));
        var stampBefore = (await StoredUserAsync()).SecurityStamp;

        var response = await confirm();
        response.EnsureSuccessStatusCode();

        var user = await StoredUserAsync();
        Assert.NotEqual(stampBefore, user.SecurityStamp);
        Assert.True(user.MfaEnabled);
        Assert.Equal(0, user.AccessFailedCount);
        var ticket = SessionTickets.Read(_factory, response);
        Assert.NotNull(ticket);
        Assert.Equal(user.SecurityStamp, ticket.Principal.FindFirst("security_stamp")?.Value);
        Assert.Equal("true", ticket.Principal.FindFirst(CookieSignInHelper.MfaAuthenticatedClaim)?.Value);
    }

    [Fact]
    public async Task ALockedAccount_CannotEnrolAPasskeyWithASetupToken()
    {
        var client = await SetupTokenForAPasskeyAsync();
        var confirm = await BeginAsync("webauthn", client);
        IUserStore users = _factory.UserStore;
        for (var i = 0; i < 5; i++)
            await users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10));

        var response = await confirm();

        Assert.Equal(HttpStatusCode.Locked, response.StatusCode);
        Assert.Null(SessionTickets.Read(_factory, response));
        Assert.True((await StoredUserAsync()).LockoutEnd > DateTimeOffset.UtcNow);
        Assert.DoesNotContain(await CredentialsAsync(),
            c => c.Type == MfaCredentialType.WebAuthn && MfaSetupEndpoints.IsConfirmed(c));
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    public async Task ADeactivatedAccount_CannotCompleteAnEnrolmentWithASetupToken(string method)
    {
        HttpClient client;
        if (method == "webauthn")
        {
            client = await SetupTokenForAPasskeyAsync();
        }
        else
        {
            await SeedAsync();
            await RequireMultiFactorAsync();
            client = await SetupTokenAsync();
        }
        var confirm = await BeginAsync(method, client);
        // As a SCIM deactivation leaves the account: inactive, on the same security stamp.
        var user = await StoredUserAsync();
        user.IsActive = false;
        await _factory.UserStore.UpdateAsync(user);
        var held = (await CredentialsAsync()).Count(MfaSetupEndpoints.IsConfirmed);

        var response = await confirm();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(SessionTickets.Read(_factory, response));
        Assert.False((await StoredUserAsync()).MfaEnabled);
        Assert.Equal(held, (await CredentialsAsync()).Count(MfaSetupEndpoints.IsConfirmed));
    }

    // ----- Two enrolments of one account -----

    [Fact]
    public async Task ASetupTokenEnrolment_OverlappingAnActivation_LeavesTheActivatedFactor()
    {
        await SeedAsync();
        await RequireMultiFactorAsync();
        var first = await SetupTokenAsync();
        var second = await SetupTokenAsync();
        var confirm = await BeginAsync("totp", first);
        HttpResponseMessage? confirmed = null;
        // The second setup reads the credentials twice: to decide whether a proved factor is needed, then to
        // list what is there. The first enrolment completes after that second read.
        _mfa.CredentialReadsBeforeActing = 1;
        _mfa.AfterCredentialsAreRead = async () => confirmed = await confirm();

        await second.PostAsync("/api/auth/mfa/totp/setup", null);

        confirmed!.EnsureSuccessStatusCode();
        var factor = Assert.Single(await CredentialsAsync(), MfaSetupEndpoints.IsConfirmed);
        Assert.Equal(MfaCredentialType.Totp, factor.Type);
        Assert.True((await StoredUserAsync()).MfaEnabled);
    }

    [Fact]
    public async Task ASetupTokenEnrolment_BegunBeforeAnotherIsConfirmed_LeavesItsPendingSetup()
    {
        await SeedAsync();
        await RequireMultiFactorAsync();
        var first = await SetupTokenAsync();
        var second = await SetupTokenAsync();
        var confirm = await BeginAsync("totp", first);
        var confirmSecond = await BeginAsync("totp", second);

        (await confirm()).EnsureSuccessStatusCode();

        var refused = await confirmSecond();
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("mfa_required", await refused.Content.ReadAsStringAsync());
        Assert.Single(await CredentialsAsync(), MfaSetupEndpoints.IsConfirmed);
    }
}

/// <summary>A user store that lets a test act just before the write that turns multi-factor on.</summary>
public class InterposingUserStore : DispatchProxy
{
    private IUserStore _inner = null!;

    public Func<Task>? BeforeMultiFactorIsTurnedOn { get; set; }

    public static (IUserStore Store, InterposingUserStore Hooks) Over(IUserStore inner)
    {
        var store = Create<IUserStore, InterposingUserStore>();
        var hooks = (InterposingUserStore)(object)store;
        hooks._inner = inner;
        return (store, hooks);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IUserStore.UpdateAsync) && args![0] is AuthUser { MfaEnabled: true }
            && BeforeMultiFactorIsTurnedOn is { } act)
        {
            BeforeMultiFactorIsTurnedOn = null;
            return ActThenWriteAsync();

            async Task ActThenWriteAsync()
            {
                await act();
                await (Task)targetMethod.Invoke(_inner, args)!;
            }
        }

        return targetMethod.Invoke(_inner, args);
    }
}

/// <summary>
/// An MFA store that lets a test act just after a factor is activated, or fail its activation: the pending
/// authenticator app is revoked just before it is activated, and creating the passkey throws.
/// </summary>
public class InterposingMfaStore : DispatchProxy
{
    private IMfaStore _inner = null!;

    public bool FailActivation { get; set; }

    /// <summary>Runs once, after the read of the account's credentials that follows
    /// <see cref="CredentialReadsBeforeActing"/> others.</summary>
    public Func<Task>? AfterCredentialsAreRead { get; set; }

    public int CredentialReadsBeforeActing { get; set; }

    /// <summary>Runs once, after the authenticator app is activated or the passkey is created.</summary>
    public Func<Task>? AfterFactorIsActivated { get; set; }

    public static (IMfaStore Store, InterposingMfaStore Hooks) Over(IMfaStore inner)
    {
        var store = Create<IMfaStore, InterposingMfaStore>();
        var hooks = (InterposingMfaStore)(object)store;
        hooks._inner = inner;
        return (store, hooks);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (FailActivation && targetMethod!.Name == nameof(IMfaStore.TryActivateCredentialAsync))
            _inner.DeleteCredentialAsync((string)args![0]!, (string)args[1]!).GetAwaiter().GetResult();

        if (FailActivation && targetMethod!.Name == nameof(IMfaStore.CreateCredentialAsync)
            && args![0] is MfaCredential { Type: MfaCredentialType.WebAuthn } credential
            && MfaSetupEndpoints.IsConfirmed(credential))
            return Task.FromException(new IOException("The passkey could not be stored."));

        if (AfterCredentialsAreRead is { } afterRead && targetMethod!.Name == nameof(IMfaStore.GetCredentialsAsync)
            && CredentialReadsBeforeActing-- == 0)
        {
            AfterCredentialsAreRead = null;
            return ReadThenActAsync((Task<IReadOnlyList<MfaCredential>>)targetMethod.Invoke(_inner, args)!, afterRead);
        }

        if (AfterFactorIsActivated is { } act)
        {
            if (targetMethod!.Name == nameof(IMfaStore.TryActivateCredentialAsync))
            {
                AfterFactorIsActivated = null;
                return ThenActAsync((Task<bool>)targetMethod.Invoke(_inner, args)!, act);
            }

            if (targetMethod.Name == nameof(IMfaStore.CreateCredentialAsync)
                && args![0] is MfaCredential { Type: MfaCredentialType.WebAuthn } passkey
                && MfaSetupEndpoints.IsConfirmed(passkey))
            {
                AfterFactorIsActivated = null;
                return ThenActAsync((Task)targetMethod.Invoke(_inner, args)!, act);
            }
        }

        return targetMethod!.Invoke(_inner, args);
    }

    private static async Task<IReadOnlyList<MfaCredential>> ReadThenActAsync(
        Task<IReadOnlyList<MfaCredential>> read, Func<Task> act)
    {
        // Copied, so that the caller keeps what was stored before the act rather than the store's live list.
        var result = (await read).ToList();
        await act();
        return result;
    }

    private static async Task<bool> ThenActAsync(Task<bool> write, Func<Task> act)
    {
        var result = await write;
        await act();
        return result;
    }

    private static async Task ThenActAsync(Task write, Func<Task> act)
    {
        await write;
        await act();
    }
}
