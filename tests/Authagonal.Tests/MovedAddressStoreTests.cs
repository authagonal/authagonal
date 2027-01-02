using System.Net.Http.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.Tests.Infrastructure;
using static Authagonal.Tests.Infrastructure.MovedAddressHost;

namespace Authagonal.Tests;

/// <summary>
/// A directory's change of address, and each proof of the new one, while another of them is being written. Run against
/// each shipped user store, since it is its conditional writes that order the two.
/// </summary>
public abstract class MovedAddressRaceScenarios : IAsyncLifetime
{
    private MovedAddressHost _host = null!;
    private string _userId = null!;
    private string _connection = null!;

    protected abstract Task<IUserStore> CreateStoreAsync();

    public virtual async Task InitializeAsync()
    {
        _host = await MovedAddressHost.StartAsync(await CreateStoreAsync());
        _userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(_userId);
        _connection = await _host.ConnectionAsync("oidc", null, "acme.test");
        await _host.LeaveThePasswordAsync();
        Assert.Equal("/", await _host.FederateAsync(_host.Browser(), "oidc", _connection, AdasSubject, Ada));
    }

    public virtual async Task DisposeAsync() => await _host.DisposeAsync();

    // ── the address moves on while it is being proven ───────────────────────────

    /// <summary>From before the first thing a reset removes to its last write, the one that sets the password.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AMoveDuringAReset_IsWhatStands(int write)
    {
        await _host.MoveAsync("put", _userId, Grace);
        var link = await _host.ResetLinkAsync(Grace);
        BeforeWrite(write, () => _host.MoveAsync("patch", _userId, Heidi));

        Assert.Equal("400 invalid_token", await _host.ResetAsync(link));

        await AssertClosedAsync(Heidi);
        Assert.Equal("401 invalid_credentials", await _host.LoginAsync(Heidi, GracesPassword));
        Assert.Equal("400 invalid_token", await _host.ResetAsync(link));
    }

    /// <summary>Ada is given her account back, and a link mailed to Grace takes nothing from it.</summary>
    [Fact]
    public async Task AMoveBackDuringAReset_KeepsWhatTheAccountHad()
    {
        await _host.MoveAsync("put", _userId, Grace);
        var link = await _host.ResetLinkAsync(Grace);
        BeforeWrite(1, () => _host.MoveAsync("put", _userId, Ada));

        Assert.Equal("400 invalid_token", await _host.ResetAsync(link));

        Assert.False(await _host.WaitsForProofAsync(_userId));
        Assert.Equal("200", await _host.LoginAsync(Ada, AdasPassword));
        Assert.Equal([AdasSubject], await _host.LoginsAsync(_userId));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AMoveDuringSomebodyNewsFirstSignIn_IsWhatStands(int write)
    {
        await _host.MoveAsync("put", _userId, Grace);
        BeforeWrite(write, () => _host.MoveAsync("patch", _userId, Heidi));
        var browser = _host.Browser();

        await FederateAsync(browser, GracesSubject);

        Assert.False(await HasSessionAsync(browser));
        Assert.DoesNotContain(GracesSubject, await _host.LoginsAsync(_userId));
        await AssertClosedAsync(Heidi);
    }

    [Fact]
    public async Task AMoveDuringTheRenamedPersonsSignIn_IsWhatStands()
    {
        await _host.MoveAsync("put", _userId, Grace);
        BeforeWrite(1, () => _host.MoveAsync("patch", _userId, Heidi));
        var browser = _host.Browser();

        await FederateAsync(browser, AdasSubject);

        Assert.False(await HasSessionAsync(browser));
        await AssertClosedAsync(Heidi);
        Assert.Equal([AdasSubject], await _host.LoginsAsync(_userId));
    }

    /// <summary>What an administrator confirmed was grace@, not the address the account has by then.</summary>
    [Theory]
    [InlineData("profile")]
    [InlineData("token")]
    public async Task AMoveDuringAnAdministratorsConfirmation_IsWhatStands(string route)
    {
        await _host.MoveAsync("put", _userId, Grace);
        if (route == "token")
        {
            await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId = _userId, emailConfirmed = false }));
            await OkAsync(_host.Admin.PostAsync($"/api/v1/profile/{_userId}/send-verification-email", null));
        }

        BeforeWrite(1, () => _host.MoveAsync("patch", _userId, Heidi));

        await QuietlyAsync(route == "token"
            ? _host.Admin.PostAsJsonAsync("/api/v1/profile/confirm-email", new { token = _host.LinkToken("verification", Grace) })
            : _host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId = _userId, email = Grace, emailConfirmed = true }));

        await AssertClosedAsync(Heidi);
        Assert.Equal("403 address_changed", await _host.LoginAsync(Heidi, AdasPassword));
    }

    // ── the address is proven while something else is under way ─────────────────

    /// <summary>The renamed person got there first: what they have is theirs, and the link takes none of it.</summary>
    [Fact]
    public async Task TheRenamedPersonsSignInDuringAReset_KeepsWhatTheAccountHad()
    {
        await _host.MoveAsync("put", _userId, Grace);
        var link = await _host.ResetLinkAsync(Grace);
        var browser = _host.Browser();
        BeforeWrite(1, async () => Assert.Equal("/", await _host.FederateAsync(browser, "oidc", _connection, AdasSubject, Grace)));

        Assert.Equal("400 invalid_token", await _host.ResetAsync(link));

        Assert.True(await HasSessionAsync(browser));
        Assert.False(await _host.WaitsForProofAsync(_userId));
        Assert.Equal("200", await _host.LoginAsync(Grace, AdasPassword));
        Assert.Equal([AdasSubject], await _host.LoginsAsync(_userId));
    }

    /// <summary>
    /// A login found on the account before somebody new proved the address, and used once they had, opens nothing. A
    /// sign-in that proves the address after a reset has begun does not outlast it either.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResetDuringASignInWithTheEarlierLogin_IsWhatStands(bool resetHasBegun)
    {
        await _host.MoveAsync("put", _userId, Grace);
        var link = await _host.ResetLinkAsync(Grace);
        if (resetHasBegun)
        {
            var early = _host.Browser();
            var tokens = (Access: "", Refresh: "");
            // The password has gone, and the logins are about to.
            _host.OnUserCall = async (method, _) =>
            {
                if (method != nameof(IUserStore.GetLoginsAsync)) return;
                _host.OnUserCall = null;
                Assert.Equal("/", await _host.FederateAsync(early, "oidc", _connection, AdasSubject, Grace));
                tokens = await _host.TokensAsync(early);
            };
            Assert.Equal("200", await _host.ResetAsync(link));
            Assert.False(await HasSessionAsync(early));
            Assert.Equal("400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
            Assert.Equal(401, await _host.UserinfoAsync(tokens.Access));
            await AssertGracesAsync();
            return;
        }

        BeforeWrite(1, async () => Assert.Equal("200", await _host.ResetAsync(link)));
        var browser = _host.Browser();

        await FederateAsync(browser, AdasSubject);

        Assert.False(await HasSessionAsync(browser));
        await AssertGracesAsync();
    }

    /// <summary>
    /// A company sign-in has found its login, and the whole reset that removes it runs before the account is read. What
    /// is read is Grace's by then, and only the login tells that it is nobody's.
    /// </summary>
    [Theory]
    [InlineData("oidc", Ada)]
    [InlineData("oidc", Grace)]
    [InlineData("saml", Ada)]
    [InlineData("saml", Grace)]
    public async Task AResetBetweenALoginAndItsAccount_LeavesThatLoginNoSession(string kind, string sent)
    {
        var connection = await ConnectAsync(kind, null);
        await _host.MoveAsync("put", _userId, Grace);
        var link = await _host.ResetLinkAsync(Grace);
        var looked = false;
        _host.OnUserCall = async (method, args) =>
        {
            looked |= method == nameof(IUserStore.FindLoginAsync);
            if (!looked || method != nameof(IUserStore.GetAsync) || !Equals(args[0], _userId)) return;
            _host.OnUserCall = null;
            Assert.Equal("200", await _host.ResetAsync(link));
        };
        var browser = _host.Browser();

        var landing = await _host.FederateAsync(browser, kind, connection, AdasSubject, sent);

        Assert.False(await HasSessionAsync(browser));
        Assert.Contains($"error={kind}_error&", landing, StringComparison.Ordinal);
        await AssertGracesAsync();
    }

    /// <summary>
    /// A company login proves the address after a reset has taken the password and before it takes the logins, and the
    /// rest of the reset runs just before the sign-in reads the account again. With an organization's connection that
    /// is the read for its membership, and one more follows, for what a removal took off the account.
    /// </summary>
    [Theory]
    [InlineData("oidc", false)]
    [InlineData("oidc", true)]
    [InlineData("saml", false)]
    [InlineData("saml", true)]
    public async Task ALoginThatProvesTheAddressHalfWayThroughAReset_KeepsNoSession(string kind, bool organization)
    {
        if (organization)
            await _host.OrganizationAsync(verified: true);
        var connection = await ConnectAsync(kind, organization ? Acme : null);
        if (organization)
            await _host.ChangeAsync(_userId, a => a.CustomAttributes[$"{OrganizationOperations.ClearedTagAttribute}org-left"] = "1|org-left");
        await _host.MoveAsync("put", _userId, Grace);
        var link = await _host.ResetLinkAsync(Grace);

        var browser = _host.Browser();
        var signIn = Task.FromResult("");
        var (held, reset) = (new TaskCompletionSource(), new TaskCompletionSource());
        // The mark, and in the callback of OIDC, which was told a name, that name.
        var writes = organization && kind == "oidc" ? 2 : 1;
        _host.OnUserCall = async (method, args) =>
        {
            if (method != nameof(IUserStore.GetLoginsAsync)) return;
            // The reset waits here, so every call from now on is the sign-in's.
            _host.OnUserCall = async (method, args) =>
            {
                if (method == nameof(IUserStore.UpdateAsync)) writes--;
                if (writes > 0 || method != nameof(IUserStore.GetAsync)) return;
                _host.OnUserCall = null;
                held.SetResult();
                await reset.Task;
            };
            signIn = Task.Run(() => _host.FederateAsync(browser, kind, connection, AdasSubject, Grace));
            await Task.WhenAny(held.Task, signIn);
            _host.OnUserCall = null;
        };

        Assert.Equal("200", await _host.ResetAsync(link));
        reset.SetResult();
        var landing = await signIn;

        Assert.True(held.Task.IsCompletedSuccessfully, landing);
        Assert.False(await HasSessionAsync(browser));
        Assert.Contains($"error={kind}_error&", landing, StringComparison.Ordinal);
        await AssertGracesAsync();
    }

    /// <summary>
    /// A company login opens the account after an invitation sent again has taken the password, and before it takes the
    /// logins. The session does not outlast the login.
    /// </summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ALoginHalfWayThroughAnInvitationSentAgain_KeepsNoSession(string kind)
    {
        var connection = await ConnectAsync(kind, null);
        await _host.MoveAsync("put", _userId, Grace);
        var browser = _host.Browser();
        _host.OnUserCall = async (method, _) =>
        {
            if (method != nameof(IUserStore.GetLoginsAsync)) return;
            _host.OnUserCall = null;
            Assert.Equal("/", await _host.FederateAsync(browser, kind, connection, AdasSubject, Grace));
            Assert.True(await HasSessionAsync(browser));
        };

        await QuietlyAsync(_host.Admin.PostAsync($"/api/v1/profile/{_userId}/resend-invite", null));

        Assert.Null(_host.OnUserCall);
        Assert.Empty(await _host.LoginsAsync(_userId));
        Assert.False(await HasSessionAsync(browser));
    }

    // ── a factor confirmed while a reset is under way ───────────────────────────

    /// <summary>
    /// A company login proves the address after a reset has taken the password, and its session begins a factor that
    /// it confirms before the reset ends its sessions. The factor is stored only later, at each point of what is left
    /// of the reset. A passkey follows an authenticator app, so its confirmation changes nothing on the account first; a
    /// first passkey is one whose authenticator app was removed again before it was confirmed.
    /// </summary>
    [Theory]
    [InlineData("totp", "before the factors go")]
    [InlineData("totp", "after the factors have gone")]
    [InlineData("totp", "after the password is written")]
    [InlineData("totp", "after the answer")]
    [InlineData("passkey", "before the factors go")]
    [InlineData("passkey", "after the factors have gone")]
    [InlineData("passkey", "after the password is written")]
    [InlineData("passkey", "after the answer")]
    [InlineData("first passkey", "before the factors go")]
    [InlineData("first passkey", "after the factors have gone")]
    [InlineData("first passkey", "after the password is written")]
    [InlineData("first passkey", "after the answer")]
    public async Task AFactorConfirmedDuringAReset_IsNotLeftOnTheAccount(string factor, string stored)
    {
        await _host.MoveAsync("put", _userId, Grace);
        var link = await _host.ResetLinkAsync(Grace);
        var early = _host.Browser();
        var tokens = (Access: "", Refresh: "");
        TaskCompletionSource held = new(), release = new();
        var confirmation = Task.FromResult<HttpResponseMessage>(null!);
        VirtualAuthenticator? passkey = null;

        async Task ConfirmNowAsync()
        {
            (_host.OnMfaCall, _host.OnGrantCall) = (null, null);
            release.SetResult();
            await confirmation;
        }

        // The password has gone, and the logins are about to.
        _host.OnUserCall = async (method, _) =>
        {
            if (method != nameof(IUserStore.GetLoginsAsync)) return;
            _host.OnUserCall = null;
            Assert.Equal("/", await _host.FederateAsync(early, "oidc", _connection, AdasSubject, Grace));
            Assert.False(await _host.WaitsForProofAsync(_userId));
            tokens = await _host.TokensAsync(early);

            Func<Task<HttpResponseMessage>> confirm;
            if (factor == "totp")
            {
                confirm = await _host.BeginTotpAsync(early, _userId);
            }
            else
            {
                await OkAsync((await _host.BeginTotpAsync(early, _userId))());
                (passkey, confirm) = await _host.BeginPasskeyAsync(early);
                if (factor == "first passkey")
                {
                    var app = Assert.Single(
                        await _host.Mfa.GetCredentialsAsync(_userId), c => c.Type == MfaCredentialType.Totp);
                    await OkAsync(early.DeleteAsync($"/api/auth/mfa/credentials/{app.Id}"));
                }
            }

            // Held past its look at the session, just before it stores the factor.
            var store = factor == "totp"
                ? nameof(IMfaStore.TryActivateCredentialAsync)
                : nameof(IMfaStore.CreateCredentialAsync);
            _host.OnMfaCall = async (method, _) =>
            {
                if (method != store) return;
                _host.OnMfaCall = null;
                held.SetResult();
                await release.Task;
            };
            confirmation = Task.Run(confirm);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(30));

            if (stored == "before the factors go")
                _host.OnMfaCall = async (method, _) =>
                {
                    if (method == nameof(IMfaStore.DeleteAllCredentialsAsync))
                        await ConfirmNowAsync();
                };
            else if (stored == "after the factors have gone")
                _host.OnGrantCall = (_, _) => ConfirmNowAsync();
            else if (stored == "after the password is written")
                _host.OnUserCall = (method, args) =>
                {
                    if (method != nameof(IUserStore.UpdateAsync) || ((AuthUser)args[0]!).PasswordHash is null)
                        return Task.CompletedTask;
                    _host.OnUserCall = null;
                    // The next call on either store follows that write.
                    (_host.OnMfaCall, _host.OnGrantCall) = ((_, _) => ConfirmNowAsync(), (_, _) => ConfirmNowAsync());
                    return Task.CompletedTask;
                };
        };

        Assert.Equal("200", await _host.ResetAsync(link));
        if (stored == "after the answer")
            await ConfirmNowAsync();
        Assert.True(release.Task.IsCompleted);
        await confirmation;

        var account = await _host.AccountAsync(_userId);
        var factors = (await _host.Mfa.GetCredentialsAsync(_userId)).Count(MfaSetupEndpoints.IsConfirmed);
        Assert.Equal("multi-factor off, 0 factors",
            $"multi-factor {(account.MfaEnabled ? "on" : "off")}, {factors} factors");
        Assert.Empty(await _host.LoginsAsync(_userId));
        Assert.False(await HasSessionAsync(early));
        Assert.Equal("400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        Assert.Equal(401, await _host.UserinfoAsync(tokens.Access));
        if (passkey is not null)
        {
            Assert.Null(await _host.Mfa.FindByWebAuthnCredentialIdAsync(passkey.CredentialId));
            Assert.Equal("401 credential_not_found",
                await AnswerAsync(_host.PasskeyAsync(_host.Browser(), passkey, _userId, count: 1)));
        }

        var grace = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(grace, Grace, GracesPassword));
        Assert.True(await HasSessionAsync(grace));
    }

    /// <summary>
    /// A passkey enrolled once the factors have gone, and signed in with after the password is written and before they
    /// go again. That session ends with the reset, and the person's own does not.
    /// </summary>
    [Fact]
    public async Task APasskeySignInBeforeTheSecondRemoval_KeepsNoSession()
    {
        await _host.MoveAsync("put", _userId, Grace);
        var link = await _host.ResetLinkAsync(Grace);
        var early = _host.Browser();
        var other = _host.Browser();
        var signedIn = "";

        // The factors have gone and the password is not yet written: the address is proven by a session that
        // enrols a passkey, which its confirmation keeps because the session still stands.
        async Task ProveAndEnrolAsync()
        {
            _host.OnGrantCall = null;
            Assert.Equal("/", await _host.FederateAsync(early, "oidc", _connection, AdasSubject, Grace));
            await OkAsync((await _host.BeginTotpAsync(early, _userId))());
            var (passkey, confirm) = await _host.BeginPasskeyAsync(early);
            await OkAsync(confirm());
            _host.OnMfaCall = async (method, _) =>
            {
                if (method != nameof(IMfaStore.DeleteAllCredentialsAsync)) return;
                _host.OnMfaCall = null;
                signedIn = await AnswerAsync(_host.PasskeyAsync(other, passkey, _userId, count: 1));
            };
        }

        _host.OnUserCall = (method, _) =>
        {
            if (method != nameof(IUserStore.GetLoginsAsync)) return Task.CompletedTask;
            _host.OnUserCall = null;
            // The next call on the grant store follows the removal of the factors.
            _host.OnGrantCall = (_, _) => ProveAndEnrolAsync();
            return Task.CompletedTask;
        };

        Assert.Equal("200", await _host.ResetAsync(link));

        Assert.StartsWith("200", signedIn);
        Assert.False(await HasSessionAsync(other));
        Assert.Empty(await _host.Mfa.GetCredentialsAsync(_userId));
        var grace = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(grace, Grace, GracesPassword));
        Assert.True(await HasSessionAsync(grace));
    }

    /// <summary>A connection for the domain, with Ada's login of it on the account.</summary>
    private async Task<string> ConnectAsync(string kind, string? organizationId)
    {
        if (kind == "oidc" && organizationId is null)
            return _connection;
        var connection = await _host.ConnectionAsync(kind, organizationId, "acme.test");
        await _host.LeaveThePasswordAsync();
        Assert.Equal("/", await _host.FederateAsync(_host.Browser(), kind, connection, AdasSubject, Ada));
        Assert.Contains(AdasSubject, await _host.LoginsAsync(_userId));
        return connection;
    }

    private async Task AssertGracesAsync()
    {
        Assert.Null(_host.OnUserCall);
        Assert.False(await _host.WaitsForProofAsync(_userId));
        Assert.Empty(await _host.LoginsAsync(_userId));
        Assert.Equal("200", await _host.LoginAsync(Grace, GracesPassword));
        Assert.Equal("401 invalid_credentials", await _host.LoginAsync(Grace, AdasPassword));
    }

    /// <summary>The proof is of grace@: the account the directory then moves to heidi@ waits for one again.</summary>
    [Theory]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task AProofDuringTheNextMove_ProvesNothingOfThatAddress(string verb)
    {
        await _host.MoveAsync("put", _userId, Grace);
        BeforeWrite(1, () => OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId = _userId, email = Grace, emailConfirmed = true })));

        await QuietlyAsync(_host.RequestMoveAsync(verb, _userId, Heidi));

        // Refused for the other write, or made on top of it. Never moved with nothing to prove.
        var account = await _host.AccountAsync(_userId);
        Assert.Equal(account.Email == Heidi, MovedAddress.IsMarked(account));
        await _host.MoveAsync(verb, _userId, Heidi);
        await AssertClosedAsync(Heidi);
    }

    /// <summary>A password checked on the account as it was gives a session on the account as it was, which has ended.</summary>
    [Fact]
    public async Task AMoveWhileAPasswordIsBeingChecked_LeavesNoSession()
    {
        var browser = _host.Browser();
        _host.OnUserCall = async (method, _) =>
        {
            if (method != nameof(IUserStore.RecordSuccessfulLoginAsync)) return;
            _host.OnUserCall = null;
            await _host.MoveAsync("put", _userId, Grace);
        };

        await QuietlyAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));

        Assert.Null(_host.OnUserCall);
        Assert.False(await HasSessionAsync(browser));
        await AssertClosedAsync(Grace);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    private int _writes;

    /// <summary>Has <paramref name="act"/> happen just before the server's n-th write of the account from now on.</summary>
    private void BeforeWrite(int number, Func<Task> act)
    {
        _writes = 0;
        _host.OnUserCall = async (method, args) =>
        {
            if (method != nameof(IUserStore.UpdateAsync) || ((AuthUser)args[0]!).Id != _userId || ++_writes != number) return;
            _host.OnUserCall = null;
            await act();
        };
    }

    private async Task AssertClosedAsync(string address)
    {
        Assert.Null(_host.OnUserCall);
        var account = await _host.AccountAsync(_userId);
        Assert.Equal(address, account.Email);
        Assert.True(MovedAddress.IsMarked(account));
    }

    private Task FederateAsync(HttpClient browser, string subject) =>
        QuietlyAsync(_host.FederateAsync(browser, "oidc", _connection, subject, Grace));

    /// <summary>The test server hands an exception nothing handled to the caller. What counts here is the account afterwards.</summary>
    private static async Task QuietlyAsync(Task request)
    {
        try
        {
            await request;
        }
        catch (InvalidOperationException)
        {
        }
    }
}

[Collection("Azurite")]
public sealed class AzureMovedAddressStoreTests(AzuriteFixture azurite) : MovedAddressRaceScenarios
{
    protected override Task<IUserStore> CreateStoreAsync() => new UserStoreSources().AzureAsync(azurite);
}

public sealed class SqliteMovedAddressStoreTests : MovedAddressRaceScenarios
{
    private readonly UserStoreSources _sources = new();

    protected override Task<IUserStore> CreateStoreAsync() => _sources.SqlAsync(SqlTestSource.Sqlite());

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _sources.DisposeAsync();
    }
}

[Collection("Dynamo")]
public sealed class DynamoMovedAddressStoreTests(DynamoFixture dynamo) : MovedAddressRaceScenarios
{
    protected override Task<IUserStore> CreateStoreAsync() => new UserStoreSources().DynamoAsync(dynamo);
}
