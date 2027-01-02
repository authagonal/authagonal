using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.IdentityModel.JsonWebTokens;
using static Authagonal.Tests.Infrastructure.MovedAddressHost;

namespace Authagonal.Tests;

/// <summary>
/// What proves the address a directory moved an account to, for whom, and what it leaves on the account; and that
/// nothing begun or issued before the move gets round it.
/// </summary>
public sealed class MovedAddressProofTests : IAsyncLifetime
{
    private MovedAddressHost _host = null!;

    public async Task InitializeAsync() => _host = await MovedAddressHost.StartAsync(
        options: o => o.AllowPasswordlessAccountClaim = true);

    public async Task DisposeAsync() => await _host.DisposeAsync();

    // ── one person, renamed ─────────────────────────────────────────────────────

    /// <summary>One company sign-in with the new address, and everything is as it was before.</summary>
    [Theory]
    [InlineData("tenant", "put", "oidc")]
    [InlineData("tenant", "patch", "saml")]
    [InlineData("org", "put", "saml")]
    [InlineData("org", "patch", "oidc")]
    public async Task ARenamedPerson_KeepsEverythingAfterOneCompanySignIn(string scim, string verb, string kind)
    {
        var (userId, connection, secret, passkey) = await EstablishedAsync(scim, kind);
        var before = await _host.LoginsAsync(userId);

        await _host.MoveAsync(verb, userId, Grace);
        Assert.Equal("403 address_changed", await _host.LoginAsync(Grace, AdasPassword));

        var browser = _host.Browser();
        var landing = await _host.FederateAsync(browser, kind, connection, AdasSubject, Grace);

        // Held behind her own second factor, as at any sign-in.
        await FinishWithTotpAsync(browser, landing, secret);
        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Equal(before, await _host.LoginsAsync(userId));
        Assert.Equal(2, (await _host.Mfa.GetCredentialsAsync(userId)).Count);
        var login = await OkAsync(_host.RequestLoginAsync(_host.Browser(), Grace, AdasPassword));
        Assert.True(login.GetProperty("mfaRequired").GetBoolean());
        Assert.Equal("200", await AnswerAsync(_host.PasskeyAsync(_host.Browser(), passkey, userId, 1)));
    }

    [Theory]
    [InlineData("tenant", "put")]
    [InlineData("tenant", "patch")]
    [InlineData("org", "put")]
    [InlineData("org", "patch")]
    public async Task MovedBackToTheAddressLastProven_OpensAsBefore(string scim, string verb)
    {
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));

        await _host.MoveAsync(verb, userId, Grace);
        await _host.MoveAsync(verb, userId, Ada);

        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.False(await HasSessionAsync(browser));
        Assert.Equal("200", await _host.LoginAsync(Ada, AdasPassword));
    }

    /// <summary>The address last proven stays ada@, whichever the account was moved from the second time.</summary>
    [Theory]
    [InlineData("tenant", "put")]
    [InlineData("tenant", "patch")]
    [InlineData("org", "put")]
    [InlineData("org", "patch")]
    public async Task MovedTwice_StillWaitsForProof(string scim, string verb)
    {
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);

        await _host.MoveAsync(verb, userId, Grace);
        await _host.MoveAsync(verb, userId, Heidi);
        Assert.Equal("403 address_changed", await _host.LoginAsync(Heidi, AdasPassword));

        // Back to one nobody ever proved.
        await _host.MoveAsync(verb, userId, Grace);
        Assert.Equal("403 address_changed", await _host.LoginAsync(Grace, AdasPassword));

        await _host.MoveAsync(verb, userId, Ada);
        Assert.Equal("200", await _host.LoginAsync(Ada, AdasPassword));
    }

    [Theory]
    [InlineData("tenant", "put")]
    [InlineData("tenant", "patch")]
    [InlineData("org", "put")]
    [InlineData("org", "patch")]
    public async Task AnotherLetterCase_IsNoMove(string scim, string verb)
    {
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        var tokens = await _host.TokensAsync(browser);
        var stamp = (await _host.AccountAsync(userId)).SecurityStamp;

        await _host.MoveAsync(verb, userId, "Ada@Acme.Test");

        var account = await _host.AccountAsync(userId);
        Assert.Equal(stamp, account.SecurityStamp);
        Assert.False(MovedAddress.IsMarked(account));
        Assert.True(await HasSessionAsync(browser));
        Assert.Equal("200", await _host.RefreshAsync(tokens.Refresh));
        Assert.Equal(200, await _host.UserinfoAsync(tokens.Access));
        Assert.Equal("200", await _host.LoginAsync(Ada, AdasPassword));
    }

    // ── which company login proves it ───────────────────────────────────────────

    /// <summary>
    /// A login already on the account and one never seen before, through the same connection with the same address. The
    /// first is let in wherever the second is, and besides that only where a later sign-in has its address recorded as
    /// accepted.
    /// </summary>
    [Theory]
    [InlineData("oidc", "organization, domain verified", true, true, true)]
    [InlineData("saml", "organization, domain verified", true, true, true)]
    [InlineData("oidc", "organization, domain listed and not verified", true, true, false)]
    [InlineData("saml", "organization, domain listed and not verified", true, true, false)]
    [InlineData("oidc", "organization, domain listed and its claim lapsed", true, true, false)]
    [InlineData("saml", "organization, domain listed and its claim lapsed", true, true, false)]
    [InlineData("oidc", "tenant, domain listed", true, true, true)]
    [InlineData("saml", "tenant, domain listed", true, true, true)]
    [InlineData("oidc", "tenant, no domain listed", true, false, true)]
    [InlineData("saml", "tenant, no domain listed", true, false, true)]
    [InlineData("oidc", "tenant, another domain listed", false, false, false)]
    [InlineData("saml", "tenant, another domain listed", false, false, false)]
    [InlineData("oidc", "organization, another domain listed", false, false, false)]
    [InlineData("saml", "organization, another domain listed", false, false, false)]
    [InlineData("oidc", "organization, another holds the domain", false, false, false)]
    [InlineData("saml", "organization, another holds the domain", false, false, false)]
    [InlineData("oidc", "tenant, domain listed and routed elsewhere", false, false, false)]
    [InlineData("saml", "tenant, domain listed and routed elsewhere", false, false, false)]
    [InlineData("oidc", "organization, not verified, routed elsewhere", false, false, false)]
    [InlineData("saml", "organization, not verified, routed elsewhere", false, false, false)]
    [InlineData("oidc", "organization, not verified, a member of another", false, false, false)]
    [InlineData("saml", "organization, not verified, a member of another", false, false, false)]
    [InlineData("oidc", "tenant, the provider disowns the address", false, false, false)]
    [InlineData("oidc", "organization, the provider disowns the address", false, false, false)]
    public async Task ACompanyLoginAlreadyThere_OpensNoMoreThanANewOneCould(
        string kind, string connection, bool known, bool unknown, bool recorded)
    {
        var (userId, connectionId) = await MovedWithALoginAsync(kind, connection);
        var password = (await _host.AccountAsync(userId)).PasswordHash;
        var browser = _host.Browser();

        var landing = await _host.FederateAsync(browser, kind, connectionId, AdasSubject, Grace);

        var account = await _host.AccountAsync(userId);
        Assert.Equal((known, known, !known), (landing == "/", await HasSessionAsync(browser), MovedAddress.IsMarked(account)));
        // A connection that lists domains and not this one is refused before the account is looked at, as ever. Where the
        // domain is routed a password cannot sign in, so a reset is not offered.
        if (!known)
            Assert.Contains(
                connection.EndsWith("another domain listed", StringComparison.Ordinal) ? "error=access_denied&"
                    : await _host.Factory.SsoDomainStore.GetAsync("acme.test") is null ? "error=address_changed&"
                    : "error=address_changed_contact_admin&",
                landing, StringComparison.Ordinal);
        Assert.Equal(password, account.PasswordHash);
        Assert.Equal([AdasSubject], await _host.LoginsAsync(userId));
        Assert.Equal(recorded, AcceptedAt(account, Grace));

        // The same from the start, with somebody the connection has not sent before.
        await _host.DisposeAsync();
        await InitializeAsync();
        (userId, connectionId) = await MovedWithALoginAsync(kind, connection);
        browser = _host.Browser();

        await _host.FederateAsync(browser, kind, connectionId, GracesSubject, Grace);

        Assert.Equal((unknown, !unknown), (await HasSessionAsync(browser), await _host.WaitsForProofAsync(userId)));
        Assert.Equal([unknown ? GracesSubject : AdasSubject], await _host.LoginsAsync(userId));
    }

    /// <summary>
    /// A sign-in an application asked for goes back to authorize, which has no session to go on with and sends the
    /// person to the login page. The page learns why from the code alone.
    /// </summary>
    [Theory]
    [InlineData("oidc", "tenant, no domain listed", "address_changed")]
    [InlineData("saml", "tenant, no domain listed", "address_changed")]
    [InlineData("oidc", "tenant, domain listed", "address_changed_contact_admin")]
    [InlineData("saml", "tenant, domain listed", "address_changed_contact_admin")]
    public async Task ACompanyLoginRefusedForAnApplication_ReachesTheLoginPageWithItsReason(string kind, string connection, string reason)
    {
        var (_, connectionId) = await MovedWithALoginAsync(kind, connection);
        var browser = _host.Browser();
        var asked = $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}"
            + $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}&response_type=code&scope=openid&state=s"
            + "&code_challenge=Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4Zm9vYmFyYmF6cXV4&code_challenge_method=S256";

        var landing = await _host.FederateAsync(browser, kind, connectionId, AdasSubject, Ada, returnUrl: asked);

        Assert.StartsWith($"{asked}&error={reason}&error_description=", landing, StringComparison.Ordinal);
        var login = await browser.GetAsync(landing);
        var query = HttpUtility.ParseQueryString(login.Headers.Location!.OriginalString.Split('?', 2)[1]);
        Assert.StartsWith("/login?", login.Headers.Location.OriginalString, StringComparison.Ordinal);
        Assert.Equal((reason, asked), (query["error"], query["returnUrl"]));
    }

    private static bool AcceptedAt(AuthUser account, string address) =>
        account.CustomAttributes.GetValueOrDefault(UserInviteOperations.ConfirmedByLinkAttribute) == PasswordResetTokens.AddressHash(address);

    private async Task<(string UserId, string ConnectionId)> MovedWithALoginAsync(string kind, string connection)
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var organization = connection.StartsWith("organization", StringComparison.Ordinal) ? Acme : null;
        if (organization is not null)
            await _host.OrganizationAsync(
                verified: connection.EndsWith("domain verified", StringComparison.Ordinal) || connection.EndsWith("lapsed", StringComparison.Ordinal),
                lapsed: connection.EndsWith("lapsed", StringComparison.Ordinal));
        if (connection.EndsWith("another holds the domain", StringComparison.Ordinal))
            await _host.OrganizationAsync(verified: true, id: "org-other");
        if (connection.EndsWith("a member of another", StringComparison.Ordinal))
        {
            await _host.OrganizationAsync(verified: false, id: "org-other");
            _host.Factory.OrganizationMembershipStore.With("org-other", userId, MembershipStatus.Active);
        }

        string[] domains = connection.EndsWith("no domain listed", StringComparison.Ordinal) ? []
            : connection.EndsWith("another domain listed", StringComparison.Ordinal) ? ["other.test"]
            : ["acme.test"];
        var id = await _host.ConnectionAsync(kind, organization, domains);
        if (connection.EndsWith("routed elsewhere", StringComparison.Ordinal))
            await _host.Factory.SsoDomainStore.UpsertAsync(new SsoDomain
            {
                Domain = "acme.test", ProviderType = "oidc", ConnectionId = "somebody-elses", Scheme = "oidc-somebody-elses",
            });
        _host.Oidc.EmailVerified = !connection.EndsWith("disowns the address", StringComparison.Ordinal);
        await _host.Users.AddLoginAsync(new ExternalLoginInfo { UserId = userId, Provider = $"{kind}:{id}", ProviderKey = AdasSubject });
        await _host.MoveAsync("put", userId, Grace);
        return (userId, id);
    }

    // ── an administrator ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("tenant", "profile")]
    [InlineData("org", "profile")]
    [InlineData("org-outside", "profile")]
    [InlineData("org-outside", "token")]
    public async Task AnAdministratorConfirmingTheAddress_KeepsEverything(string scim, string route)
    {
        var moved = scim == "org-outside" ? GraceElsewhere : Grace;
        var (userId, _, secret, passkey) = await EstablishedAsync(scim, "oidc");
        var logins = await _host.LoginsAsync(userId);
        await _host.MoveAsync("put", userId, moved);
        Assert.Equal("403 address_changed", await _host.LoginAsync(moved, AdasPassword));

        if (route == "token")
        {
            await OkAsync(_host.Admin.PostAsync($"/api/v1/profile/{userId}/send-verification-email", null));
            await OkAsync(_host.Admin.PostAsJsonAsync("/api/v1/profile/confirm-email", new { token = _host.LinkToken("verification", moved) }));
        }
        else
        {
            // Neither a change that says nothing of the address nor one that takes the confirmation away proves it.
            await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, lastName = "Hopper" }));
            await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, emailConfirmed = false }));
            Assert.True(await _host.WaitsForProofAsync(userId));
            await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = moved, emailConfirmed = true }));
        }

        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.True((await _host.AccountAsync(userId)).EmailConfirmed);
        Assert.Equal(logins, await _host.LoginsAsync(userId));
        var browser = _host.Browser();
        var login = await OkAsync(_host.RequestLoginAsync(browser, moved, AdasPassword));
        await OkAsync(_host.VerifyTotpAsync(browser, login.GetProperty("challengeId").GetString()!, _host.NextCode(secret)));
        Assert.True(await HasSessionAsync(browser));
        Assert.Equal("200", await AnswerAsync(_host.PasskeyAsync(_host.Browser(), passkey, userId, 1)));
    }

    /// <summary>A tenant's directory leaves the address confirmed, so the value an administrator sends is no change.</summary>
    [Fact]
    public async Task AConfirmationResent_CountsWhereTheAddressWasConfirmedAllAlong()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        await _host.MoveAsync("put", userId, Grace);
        Assert.True((await _host.AccountAsync(userId)).EmailConfirmed);

        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = Grace, emailConfirmed = true }));

        Assert.Equal("200", await _host.LoginAsync(Grace, AdasPassword));
    }

    /// <summary>
    /// A form that sends back the confirmation it was shown, or an administrator who looked before the directory moved
    /// the account, has not vouched for the new address: the request has to name it.
    /// </summary>
    [Theory]
    [InlineData("emailConfirmed", null)]
    [InlineData("emailConfirmed", Ada)]
    [InlineData("emailConfirmed", "somebody@acme.test")]
    [InlineData("emailVerified", null)]
    public async Task AConfirmationThatDoesNotNameTheNewAddress_ChangesNothing(string field, string? named)
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        await _host.MoveAsync("put", userId, Grace);
        var before = await _host.AccountAsync(userId);

        var response = await _host.Admin.PutAsJsonAsync("/api/v1/profile",
            new Dictionary<string, object?> { ["userId"] = userId, ["lastName"] = "Hopper", ["email"] = named, [field] = true });

        Assert.Equal("409 confirmed_email_required", await AnswerAsync(Task.FromResult(response)));
        Assert.Contains("as \"email\"", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error_description").GetString(), StringComparison.Ordinal);
        var account = await _host.AccountAsync(userId);
        Assert.Equal((before.Email, before.LastName, before.EmailConfirmed, before.SecurityStamp),
            (account.Email, account.LastName, account.EmailConfirmed, account.SecurityStamp));
        Assert.True(await _host.WaitsForProofAsync(userId));
        Assert.Equal("403 address_changed", await _host.LoginAsync(Grace, AdasPassword));

        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile",
            new { userId, email = Grace.ToUpperInvariant(), emailConfirmed = true }));

        Assert.Equal(Grace, (await _host.AccountAsync(userId)).Email);
        Assert.Equal("200", await _host.LoginAsync(Grace, AdasPassword));
    }

    /// <summary>With no address waiting, the request means what it did, and <c>email</c> changes nothing.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("somebody@acme.test")]
    public async Task AConfirmationOfAnUnmovedAccount_NeedsNoAddress(string? named)
    {
        var userId = await _host.CreateAsync("tenant");
        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, emailConfirmed = false }));

        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = named, emailConfirmed = true }));

        var account = await _host.AccountAsync(userId);
        Assert.True(account.EmailConfirmed);
        Assert.Equal(Ada, account.Email);
    }

    /// <summary>A click on the mailed link does not say whose click it was.</summary>
    [Fact]
    public async Task TheConfirmationLinkFollowedByAPerson_ConfirmsTheAddressAndProvesNothing()
    {
        var userId = await _host.CreateAsync("org");
        await _host.SetPasswordAsync(userId);
        await _host.MoveAsync("put", userId, GraceElsewhere);
        await OkAsync(_host.Admin.PostAsync($"/api/v1/profile/{userId}/send-verification-email", null));

        await OkAsync(_host.Browser().PostAsJsonAsync(
            "/api/auth/confirm-email", new { token = _host.LinkToken("verification", GraceElsewhere) }));

        var account = await _host.AccountAsync(userId);
        Assert.True(account.EmailConfirmed);
        Assert.True(MovedAddress.IsMarked(account));
        Assert.Equal("403 address_changed", await _host.LoginAsync(GraceElsewhere, AdasPassword));
        Assert.Equal("400 already_confirmed", await AnswerAsync(_host.Admin.PostAsync($"/api/v1/profile/{userId}/send-verification-email", null)));
        Assert.Equal("200", await _host.ResetAsync(await _host.ResetLinkAsync(GraceElsewhere)));
        Assert.Equal("200", await _host.LoginAsync(GraceElsewhere, GracesPassword));
    }

    /// <summary>A token made for a marked account by an administrator is the administrator's own act.</summary>
    [Fact]
    public async Task AnAdministratorsTokenForTheAccount_Works()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.MoveAsync("put", userId, Grace);
        // Later than the move by the whole seconds a token counts in.
        await Task.Delay(TimeSpan.FromSeconds(1.1));

        var minted = await OkAsync(_host.Admin.PostAsync(
            $"/api/v1/token?clientId={AuthagonalTestFactory.TestClientId}&userId={userId}&scopes={Uri.EscapeDataString("openid email offline_access")}", null));

        Assert.True(await _host.WaitsForProofAsync(userId));
        Assert.Equal(200, await _host.UserinfoAsync(minted.GetProperty("access_token").GetString()!));
        Assert.Equal("200", await _host.RefreshAsync(minted.GetProperty("refresh_token").GetString()!));
    }

    /// <summary>
    /// An administrator's password is not a proof of the address: it is refused as the earlier one is, until the
    /// address is confirmed.
    /// </summary>
    [Fact]
    public async Task APasswordAnAdministratorSets_WaitsForTheProof()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.MoveAsync("put", userId, Grace);

        await _host.SetPasswordAsync(userId, GracesPassword);

        Assert.Equal("403 address_changed", await _host.LoginAsync(Grace, GracesPassword));
        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = Grace, emailConfirmed = true }));
        Assert.Equal("200", await _host.LoginAsync(Grace, GracesPassword));
    }

    // ── what the move could not end, once the account is opened and kept ────────

    /// <summary>
    /// A company login already on the account and an administrator leave everything on it. The grants a move could not
    /// remove are not among that: they were refused while the address waited to be proven, and stay so.
    /// </summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    [InlineData("profile")]
    [InlineData("token")]
    public async Task AGrantTheMoveCouldNotRemove_IsGoneOnceTheAccountIsOpened(string proof)
    {
        var (userId, tokens, prove) = await MovedWithItsGrantsLeftAsync(proof);

        await prove();

        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Equal("400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        Assert.Equal(401, await _host.UserinfoAsync(tokens.Access));
        Assert.Equal("200", await _host.LoginAsync(Grace, AdasPassword));
    }

    /// <summary>The grants go first, so the account is not opened while they cannot be removed, and the next try does both.</summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    [InlineData("profile")]
    [InlineData("token")]
    public async Task WhereTheGrantsCannotBeRemoved_TheAccountStaysClosedUntilTheNextTry(string proof)
    {
        var (userId, tokens, prove) = await MovedWithItsGrantsLeftAsync(proof);
        _host.OnGrantCall = TheGrantsCannotBeRemoved(userId);

        Assert.Contains("server_error", (await Record.ExceptionAsync(prove))?.Message ?? "it was opened", StringComparison.Ordinal);

        _host.OnGrantCall = null;
        Assert.True(await _host.WaitsForProofAsync(userId));
        Assert.Equal("403 address_changed", await _host.LoginAsync(Grace, AdasPassword));

        await prove();

        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Equal("400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        Assert.Equal("200", await _host.LoginAsync(Grace, AdasPassword));
    }

    /// <summary>A link mailed to the new address is no grant from before the move.</summary>
    [Fact]
    public async Task AnInvitationSentToTheNewAddress_OutlastsTheAdministratorsConfirmation()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.MoveAsync("put", userId, Grace);
        await OkAsync(_host.Admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));

        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = Grace, emailConfirmed = true }));

        Assert.Equal("200", await _host.ResetAsync(_host.LinkToken("password_reset", Grace)));
        Assert.Equal("200", await _host.LoginAsync(Grace, GracesPassword));
    }

    /// <summary>
    /// Ada's account moved to grace@ while the grant store was away, by a directory that then sent the change again, and
    /// what opens it: a company login already on it, or an administrator's confirmation by either route.
    /// </summary>
    private async Task<(string UserId, (string Access, string Refresh) Tokens, Func<Task> Prove)> MovedWithItsGrantsLeftAsync(string proof)
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var kind = proof is "oidc" or "saml" ? proof : "oidc";
        var connection = await _host.ConnectionAsync(kind, null, "acme.test");
        await _host.LeaveThePasswordAsync();
        var browser = _host.Browser();
        Assert.Equal("/", await _host.FederateAsync(browser, kind, connection, AdasSubject, Ada));
        var tokens = await _host.TokensAsync(browser);
        _host.OnGrantCall = TheGrantsCannotBeRemoved(userId);
        Assert.False((await _host.RequestMoveAsync("put", userId, Grace)).IsSuccessStatusCode);
        _host.OnGrantCall = null;
        await _host.MoveAsync("put", userId, Grace);
        Assert.Equal("400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        if (proof == "token")
        {
            await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, emailConfirmed = false }));
            await OkAsync(_host.Admin.PostAsync($"/api/v1/profile/{userId}/send-verification-email", null));
        }

        return (userId, tokens, proof switch
        {
            "profile" => () => OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = Grace, emailConfirmed = true })),
            "token" => () => OkAsync(_host.Admin.PostAsJsonAsync(
                "/api/v1/profile/confirm-email", new { token = _host.LinkToken("verification", Grace) })),
            _ => async () => Assert.Equal("/", await _host.FederateAsync(_host.Browser(), kind, connection, AdasSubject, Grace)),
        });
    }

    private static Func<string, object?[], Task> TheGrantsCannotBeRemoved(string userId) => (method, args) =>
        method is "GetBySubjectAsync" or "RemoveBySubjectAsync" or "RemoveAllBySubjectAsync" && Equals(args[0], userId)
            ? throw new IOException("The grant store is away.")
            : Task.CompletedTask;

    // ── a password claimed by registering ───────────────────────────────────────

    [Fact]
    public async Task APasswordClaimedByRegistering_CountsAsSomebodyNew()
    {
        var connection = await _host.ConnectionAsync("oidc", null, "acme.test");
        await _host.LeaveThePasswordAsync();
        var userId = await _host.CreateAsync("tenant");
        Assert.Equal("/", await _host.FederateAsync(_host.Browser(), "oidc", connection, AdasSubject, Ada));
        await _host.EnrolTotpAsync(userId);
        await _host.MoveAsync("put", userId, Grace);

        const string typed = "SomebodyElses1!";
        await OkAsync(_host.Browser().PostAsJsonAsync("/api/auth/register", new { email = Grace, password = typed }));
        Assert.True(await _host.WaitsForProofAsync(userId));
        var confirmed = await OkAsync(
            _host.Browser().PostAsJsonAsync("/api/auth/confirm-email", new { token = _host.LinkToken("verification", Grace) }));

        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Empty(await _host.LoginsAsync(userId));
        Assert.Empty(await _host.Mfa.GetCredentialsAsync(userId));
        // The password typed at registration does not become the account's.
        Assert.NotEqual("200", await _host.LoginAsync(Grace, typed));
        // The answer to the click leads to where the mailbox's reader chooses one.
        var link = new Uri(confirmed.GetProperty("setPasswordUrl").GetString()!);
        Assert.Equal("200", await _host.ResetAsync(HttpUtility.ParseQueryString(link.Query)["p"]!));
        var browser = _host.Browser();
        Assert.Equal("200", await AnswerAsync(_host.RequestLoginAsync(browser, Grace, GracesPassword)));
        Assert.True(await HasSessionAsync(browser));
    }

    // ── begun or issued before the move ─────────────────────────────────────────

    [Fact]
    public async Task ASecondFactorAskedForBeforeTheMove_DoesNotFinishTheSignIn()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var secret = await _host.EnrolTotpAsync(userId);
        var browser = _host.Browser();
        var login = await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));

        await _host.MoveAsync("put", userId, Grace);
        var verified = await AnswerAsync(_host.VerifyTotpAsync(
            browser, login.GetProperty("challengeId").GetString()!, _host.Totp.GenerateCode(secret)));

        Assert.Equal("400 invalid_challenge", verified);
        Assert.False(await HasSessionAsync(browser));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACodeFromBeforeTheMove_GivesNoTokens(bool device)
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        var redeem = device ? await ApprovedDeviceAsync(browser) : await AuthorizedAsync(browser);

        await _host.MoveAsync("put", userId, Grace);

        Assert.Equal("400 invalid_grant", await AnswerAsync(redeem()));
    }

    /// <summary>The move has removed the account's grants by the time this one is stored.</summary>
    [Fact]
    public async Task ACodeWrittenWhileTheMoveIsUnderWay_GivesNoTokens()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        _host.OnGrantCall = async (method, args) =>
        {
            if (method != nameof(IGrantStore.StoreAsync) || ((PersistedGrant)args[0]!).Type != PersistedGrantTypes.AuthorizationCode) return;
            _host.OnGrantCall = null;
            await _host.MoveAsync("put", userId, Grace);
        };

        var redeem = await AuthorizedAsync(browser);

        Assert.Null(_host.OnGrantCall);
        Assert.Contains(await _host.Grants.GetBySubjectAsync(userId), g => g.Type == PersistedGrantTypes.AuthorizationCode);
        Assert.Equal("400 invalid_grant", await AnswerAsync(redeem()));
    }

    /// <summary>
    /// The account is closed by the write that moves it. The grants are removed after that, and where the store fails
    /// then they are refused at every use.
    /// </summary>
    [Theory]
    [InlineData("tenant", "put")]
    [InlineData("tenant", "patch")]
    [InlineData("org", "put")]
    [InlineData("org", "patch")]
    public async Task GrantsTheMoveCouldNotRemove_OpenNothing(string scim, string verb)
    {
        await LetTheClientExchangeAsync();
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        var tokens = await _host.TokensAsync(browser);
        var redeemDevice = await ApprovedDeviceAsync(browser);
        var redeemCode = await AuthorizedAsync(browser);
        var adasLink = await _host.ResetLinkAsync(Ada);
        Assert.Equal(200, await _host.UserinfoAsync(tokens.Access));
        _host.OnGrantCall = (method, args) => method is "GetBySubjectAsync" or "RemoveAllBySubjectAsync" && Equals(args[0], userId)
            ? throw new IOException("The grant store is away.")
            : Task.CompletedTask;

        var response = await _host.RequestMoveAsync(verb, userId, Grace);

        Assert.False(response.IsSuccessStatusCode);
        _host.OnGrantCall = null;
        Assert.Equal(Grace, (await _host.AccountAsync(userId)).Email);
        Assert.NotEmpty(await _host.Grants.GetBySubjectAsync(userId));
        Assert.False(await HasSessionAsync(browser));
        Assert.Equal("400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        Assert.Equal(401, await _host.UserinfoAsync(tokens.Access));
        Assert.Equal("400 invalid_grant", await AnswerAsync(ExchangeAsync(tokens.Access)));
        Assert.Equal("400 invalid_grant", await AnswerAsync(redeemDevice()));
        Assert.Equal("400 invalid_grant", await AnswerAsync(redeemCode()));
        Assert.Equal("400 invalid_token", await _host.ResetAsync(adasLink));

        // And whoever proves the address finds none of them.
        Assert.Equal("200", await _host.ResetAsync(await _host.ResetLinkAsync(Grace)));
        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Equal("400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        Assert.Equal(401, await _host.UserinfoAsync(tokens.Access));
    }

    // ── a store that fails while somebody new is proving the address ────────────

    public static TheoryData<string, string> Failures()
    {
        var cases = new TheoryData<string, string>();
        foreach (var how in new[] { "reset", "oidc", "saml" })
            foreach (var call in new[] { "UpdateAsync 1", "RemoveLoginAsync 1", "DeleteAllCredentialsAsync 1", "UpdateAsync 2", "the grants", "UpdateAsync 3" })
                // A reset leaves the links mailed to the address, the one being followed among them.
                cases.Add(how, call != "the grants" ? call : how == "reset" ? "RemoveBySubjectAsync 1" : "RemoveAllBySubjectAsync 1");
        return cases;
    }

    /// <summary>Wherever it stops, the account stays closed to what was there before, and the next try finishes.</summary>
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task ARemovalThatStopsPartWay_LeavesTheAccountClosed(string how, string call)
    {
        var kind = how == "reset" ? "oidc" : how;
        var (userId, connection, _, passkey) = await EstablishedAsync("tenant", kind);
        await _host.MoveAsync("put", userId, Grace);
        var link = how == "reset" ? await _host.ResetLinkAsync(Grace) : null;
        var seen = 0;
        Task FailAt(string method, object?[] args)
        {
            if (method != call.Split(' ')[0] || (method == "UpdateAsync" && ((AuthUser)args[0]!).Id != userId))
                return Task.CompletedTask;
            return ++seen == int.Parse(call.Split(' ')[1]) ? throw new IOException("The store is away.") : Task.CompletedTask;
        }
        (_host.OnUserCall, _host.OnMfaCall, _host.OnGrantCall) = (FailAt, FailAt, FailAt);

        await ProveAsync();

        Assert.True(seen > 0, $"{call} was never made");
        (_host.OnUserCall, _host.OnMfaCall, _host.OnGrantCall) = (null, null, null);
        Assert.True(await _host.WaitsForProofAsync(userId));
        Assert.NotEqual("200", await _host.LoginAsync(Grace, AdasPassword));
        Assert.NotEqual("200", await AnswerAsync(_host.PasskeyAsync(_host.Browser(), passkey, userId, 1)));
        var adasBrowser = _host.Browser();
        await _host.FederateAsync(adasBrowser, kind, connection, AdasSubject, Ada);
        Assert.NotEqual(userId, await SessionUserAsync(adasBrowser));

        link = how == "reset" ? await _host.ResetLinkAsync(Grace) : null;
        await ProveAsync();

        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Empty(await _host.Mfa.GetCredentialsAsync(userId));
        Assert.Equal(how == "reset" ? [] : [GracesSubject], await _host.LoginsAsync(userId));
        Assert.Equal(how == "reset" ? "200" : "401 invalid_credentials", await _host.LoginAsync(Grace, GracesPassword));
        Assert.Equal("401 invalid_credentials", await _host.LoginAsync(Grace, AdasPassword));

        async Task ProveAsync()
        {
            try
            {
                if (link is not null)
                    await _host.ResetAsync(link);
                else
                    await _host.FederateAsync(_host.Browser(), kind, connection, GracesSubject, Grace);
            }
            catch (IOException)
            {
                // The test server hands an unhandled exception to the caller.
            }
        }
    }

    // ── no room for the mark ────────────────────────────────────────────────────

    [Theory]
    [InlineData("tenant", "put")]
    [InlineData("tenant", "patch")]
    [InlineData("org", "put")]
    [InlineData("org", "patch")]
    public async Task WithNoRoomToRecordTheMove_ItIsRefused(string scim, string verb)
    {
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);
        await _host.ChangeAsync(userId, a => a.CustomAttributes["notes"] = new string('x', 32_700));

        var refused = await _host.RequestMoveAsync(verb, userId, Grace);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var error = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalidValue", error.GetProperty("scimType").GetString());
        Assert.Equal(MovedAddress.NoRoomMessage, error.GetProperty("detail").GetString());
        Assert.Equal(Ada, (await _host.AccountAsync(userId)).Email);
        Assert.Equal("200", await _host.LoginAsync(Ada, AdasPassword));
    }

    /// <summary>An organization's directory is never refused for turning somebody off.</summary>
    [Fact]
    public async Task WithNoRoomToRecordTheMove_ADeactivationSentWithItStillGoesThrough()
    {
        var userId = await _host.CreateAsync("org");
        await _host.SetPasswordAsync(userId);
        await _host.ChangeAsync(userId, a => a.CustomAttributes["notes"] = new string('x', 32_700));

        var response = await _host.RequestMoveAsync("put", userId, Grace, active: false);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(Ada, (await _host.AccountAsync(userId)).Email);
        Assert.Equal(MembershipStatus.Suspended, (await _host.Factory.OrganizationMembershipStore.GetAsync(Acme, userId))!.Status);
    }

    /// <summary>
    /// A tenant's directory is not refused for turning somebody off either, or for keeping them off: the address stays
    /// and the rest of what it sends applies.
    /// </summary>
    [Theory]
    [InlineData("put", true)]
    [InlineData("patch", true)]
    [InlineData("put", false)]
    [InlineData("patch", false)]
    public async Task WithNoRoomToRecordTheMove_ATenantDirectoryStillHasTheRestApplied(string verb, bool turnsOff)
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        var tokens = await _host.TokensAsync(browser);
        await _host.ChangeAsync(userId, a =>
        {
            a.CustomAttributes["notes"] = new string('x', 32_700);
            a.IsActive = turnsOff;
        });
        Assert.NotEmpty(await _host.Grants.GetBySubjectAsync(userId));

        var put = new Dictionary<string, object>
        {
            ["schemas"] = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
            ["userName"] = Grace,
            ["externalId"] = "emp-2",
            ["name"] = new { givenName = "Augusta" },
            ["emails"] = new[] { new { value = Grace, primary = true, type = "work" } },
        };
        var operations = new List<object>
        {
            new { op = "replace", path = "userName", value = Grace },
            new { op = "replace", path = "externalId", value = "emp-2" },
            new { op = "replace", path = "name.givenName", value = "Augusta" },
        };
        if (turnsOff)
        {
            put["active"] = false;
            operations.Add(new { op = "replace", path = "active", value = false });
        }

        var answer = await OkAsync(verb == "put"
            ? _host.Directory.PutAsJsonAsync($"/scim/v2/Users/{userId}", put)
            : _host.Directory.PatchAsJsonAsync($"/scim/v2/Users/{userId}", new { Operations = operations }));

        Assert.Equal(Ada, answer.GetProperty("userName").GetString());
        Assert.Equal(Ada, answer.GetProperty("emails")[0].GetProperty("value").GetString());
        Assert.False(answer.GetProperty("active").GetBoolean());
        var account = await _host.AccountAsync(userId);
        Assert.Equal((Ada, Ada.ToUpperInvariant(), true), (account.Email, account.NormalizedEmail, account.EmailConfirmed));
        Assert.Equal((false, "Augusta", "emp-2"), (account.IsActive, account.FirstName, account.ExternalId));
        Assert.False(MovedAddress.IsMarked(account));
        Assert.Empty(await _host.Grants.GetBySubjectAsync(userId));
        Assert.Equal("400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
    }

    /// <summary>The record of an address accepted earlier gives way to the mark.</summary>
    [Fact]
    public async Task WithRoomForOneRecordOnly_TheMarkIsKept()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        await _host.ChangeAsync(userId, a =>
        {
            a.CustomAttributes[UserInviteOperations.ConfirmedByLinkAttribute] = PasswordResetTokens.AddressHash(Ada);
            a.CustomAttributes["notes"] = "";
            // A hundred characters short of full: less than either record takes.
            a.CustomAttributes["notes"] = new string('x', OwnMarks.RoomForAttributes - 100 - JsonSerializer.Serialize(a.CustomAttributes).Length);
        });

        await _host.MoveAsync("put", userId, Grace);

        Assert.Equal("403 address_changed", await _host.LoginAsync(Grace, AdasPassword));
        Assert.DoesNotContain(UserInviteOperations.ConfirmedByLinkAttribute, (await _host.AccountAsync(userId)).CustomAttributes.Keys);
    }

    // ── issued or signed in before the proof ────────────────────────────────────

    /// <summary>
    /// A token no refresh token records, which a move cannot revoke: refused while the address waits, and still after
    /// somebody has proven it.
    /// </summary>
    [Theory]
    [InlineData("reset")]
    [InlineData("profile")]
    [InlineData("oidc")]
    public async Task AnAccessTokenFromBeforeTheProof_StaysRefused(string proof)
    {
        await LetTheClientExchangeAsync();
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var connection = await _host.ConnectionAsync("oidc", null, "acme.test");
        await _host.LeaveThePasswordAsync();
        Assert.Equal("/", await _host.FederateAsync(_host.Browser(), "oidc", connection, AdasSubject, Ada));
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        var access = await UnrecordedTokenAsync(browser);
        var exchanged = (await OkAsync(ExchangeAsync(access))).GetProperty("access_token").GetString()!;
        Assert.Equal(200, await _host.UserinfoAsync(access));
        Assert.True(await ActiveAsync(access));

        await _host.MoveAsync("put", userId, Grace);
        Assert.False(await ActiveAsync(access));
        var theirs = await ProveAndSignInAsync(proof, userId, connection);

        foreach (var earlier in new[] { access, exchanged })
        {
            Assert.Equal(401, await _host.UserinfoAsync(earlier));
            Assert.False(await ActiveAsync(earlier));
            Assert.Equal("400 invalid_grant", await AnswerAsync(ExchangeAsync(earlier)));
        }

        // Whoever proved the address is refused nothing, the moment they are in.
        var next = await UnrecordedTokenAsync(theirs);
        Assert.Equal(200, await _host.UserinfoAsync(next));
        Assert.True(await ActiveAsync(next));
        await OkAsync(ExchangeAsync(next));
        var tokens = await _host.TokensAsync(theirs);
        Assert.True(await ActiveAsync(tokens.Refresh));
        Assert.Equal("200", await _host.RefreshAsync(tokens.Refresh));
    }

    /// <summary>
    /// Within one second, which is as finely as iat counts: a token from before the proof is refused, and one given
    /// to whoever proved the address is not.
    /// </summary>
    [Fact]
    public async Task AnAccessToken_IsPlacedAgainstTheProofToTheMillisecond()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        var access = await UnrecordedTokenAsync(browser);
        var token = new JsonWebToken(access);
        // The id begins with the milliseconds of issue.
        var issued = Convert.ToInt64(token.Id[..12], 16);
        Assert.Equal(token.GetPayloadValue<long>("iat"), issued / 1000);

        foreach (var (provenAt, expected) in new[] { (issued - 1, 200), (issued, 401), (issued + 1, 401) })
        {
            await _host.ChangeAsync(userId, a => a.CustomAttributes[MovedAddress.ProvenAttribute] = provenAt.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(expected, await _host.UserinfoAsync(access));
        }
    }

    /// <summary>A resource server is told nothing is good while the address waits to be proven.</summary>
    [Fact]
    public async Task IntrospectionWhileTheAddressWaits_SaysInactive()
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.MoveAsync("put", userId, Grace);
        // Later than the move by the whole seconds a token counts in.
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        var minted = await OkAsync(_host.Admin.PostAsync(
            $"/api/v1/token?clientId={AuthagonalTestFactory.TestClientId}&userId={userId}&scopes={Uri.EscapeDataString("openid email offline_access")}", null));

        Assert.False(await ActiveAsync(minted.GetProperty("access_token").GetString()!));
        Assert.False(await ActiveAsync(minted.GetProperty("refresh_token").GetString()!));
    }

    /// <summary>
    /// A request under way when the address moved stores its refresh token only once the new address has been proven.
    /// </summary>
    [Theory]
    [InlineData("code")]
    [InlineData("device")]
    public async Task ARefreshTokenStoredAfterTheProofForAnEarlierSignIn_IsRefused(string request)
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        var send = request == "code" ? await AuthorizedAsync(browser) : await ApprovedDeviceAsync(browser, "openid offline_access");
        MoveAndProveBeforeTheNext(PersistedGrantTypes.RefreshToken, userId);

        var late = (await OkAsync(send())).GetProperty("refresh_token").GetString()!;

        Assert.Null(_host.OnGrantCall);
        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Equal("400 invalid_grant", await _host.RefreshAsync(late));
        Assert.False(await ActiveAsync(late));
        // Refused as any refresh is: nothing is revoked over it.
        Assert.Contains(await _host.Grants.GetBySubjectAsync(userId), g => g.Type == PersistedGrantTypes.RefreshToken);
        var theirs = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(theirs, Grace, GracesPassword));
        Assert.Equal("200", await _host.RefreshAsync((await _host.TokensAsync(theirs)).Refresh));
    }

    /// <summary>
    /// The authorization or the device approval was under way when the address moved, and is written once the new
    /// address has been proven.
    /// </summary>
    [Theory]
    [InlineData("code")]
    [InlineData("device")]
    public async Task ASignInWrittenAfterTheProof_GivesNoTokens(string request)
    {
        var userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(userId);
        var browser = _host.Browser();
        await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        MoveAndProveBeforeTheNext(
            request == "code" ? PersistedGrantTypes.AuthorizationCode : PersistedGrantTypes.DeviceCode, userId,
            // The device's request is stored once before anybody approves it.
            approved: request == "device");

        var redeem = request == "code" ? await AuthorizedAsync(browser) : await ApprovedDeviceAsync(browser);

        Assert.Null(_host.OnGrantCall);
        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Equal("400 invalid_grant", await AnswerAsync(redeem()));
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// A directory moves the account and Grace resets the password, between a request's last look at the account and
    /// its write of the next grant of this type.
    /// </summary>
    private void MoveAndProveBeforeTheNext(string type, string userId, bool approved = false) =>
        _host.OnGrantCall = async (method, args) =>
        {
            if (method != nameof(IGrantStore.StoreAsync) || ((PersistedGrant)args[0]!).Type != type
                || (approved && ((PersistedGrant)args[0]!).SubjectId != userId)) return;
            _host.OnGrantCall = null;
            await _host.MoveAsync("put", userId, Grace);
            Assert.Equal("200", await _host.ResetAsync(await _host.ResetLinkAsync(Grace)));
        };

    /// <summary>Proves Grace's address the given way, and signs in whoever proved it.</summary>
    private async Task<HttpClient> ProveAndSignInAsync(string proof, string userId, string connection)
    {
        var browser = _host.Browser();
        if (proof == "oidc")
        {
            Assert.Equal("/", await _host.FederateAsync(browser, "oidc", connection, AdasSubject, Grace));
            return browser;
        }

        var password = AdasPassword;
        if (proof == "reset")
        {
            Assert.Equal("200", await _host.ResetAsync(await _host.ResetLinkAsync(Grace)));
            password = GracesPassword;
        }
        else
        {
            await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = Grace, emailConfirmed = true }));
        }

        await OkAsync(_host.RequestLoginAsync(browser, Grace, password));
        return browser;
    }

    /// <summary>An access token with no refresh token to record it.</summary>
    private async Task<string> UnrecordedTokenAsync(HttpClient browser)
    {
        var tokens = await OkAsync((await AuthorizedAsync(browser, "openid email"))());
        Assert.False(tokens.TryGetProperty("refresh_token", out var refresh) && refresh.GetString() is not null);
        return tokens.GetProperty("access_token").GetString()!;
    }

    /// <summary>
    /// What introspection says: to the admin client, which the test client's access tokens are addressed to, or of a
    /// refresh token to the test client itself, made confidential for the one question as the endpoint demands.
    /// </summary>
    private async Task<bool> ActiveAsync(string token)
    {
        var clients = _host.Factory.ClientStore;
        var admin = (await clients.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        var client = (await clients.GetAsync(AuthagonalTestFactory.TestClientId))!;
        var caller = token.Contains('.') ? admin : client;
        if (ReferenceEquals(caller, admin))
            admin.Audiences = [.. admin.Audiences.Union(client.Audiences)];
        else
            (client.RequireClientSecret, client.ClientSecretHashes) = (true, admin.ClientSecretHashes);
        await clients.UpsertAsync(caller);

        var answer = await OkAsync(_host.Browser().PostAsync("/connect/introspect", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["token"] = token,
                ["client_id"] = caller.ClientId,
                ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            })));

        if (ReferenceEquals(caller, client))
        {
            (client.RequireClientSecret, client.ClientSecretHashes) = (false, []);
            await clients.UpsertAsync(client);
        }

        return answer.GetProperty("active").GetBoolean();
    }


    /// <summary>
    /// Ada, with a password, an authenticator app, a passkey and a company login. The current code of the app is used.
    /// </summary>
    private async Task<(string UserId, string Connection, byte[] Secret, VirtualAuthenticator Passkey)> EstablishedAsync(string scim, string kind)
    {
        if (IsOrganization(scim))
            await _host.OrganizationAsync(verified: true);
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);
        var secret = await _host.EnrolTotpAsync(userId);
        var browser = _host.Browser();
        var login = await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        await OkAsync(_host.VerifyTotpAsync(browser, login.GetProperty("challengeId").GetString()!, _host.Totp.GenerateCode(secret)));
        var passkey = await _host.EnrolPasskeyAsync(browser);
        var connection = await _host.ConnectionAsync(kind, IsOrganization(scim) ? Acme : null, "acme.test");
        await _host.LeaveThePasswordAsync();
        Assert.Contains("/mfa-challenge?", await _host.FederateAsync(_host.Browser(), kind, connection, AdasSubject, Ada), StringComparison.Ordinal);
        Assert.Equal([AdasSubject], await _host.LoginsAsync(userId));
        return (userId, connection, secret, passkey);
    }

    private async Task FinishWithTotpAsync(HttpClient browser, string landing, byte[] secret)
    {
        Assert.Contains("/mfa-challenge?", landing, StringComparison.Ordinal);
        Assert.False(await HasSessionAsync(browser));
        var challengeId = HttpUtility.ParseQueryString(landing[(landing.IndexOf('?') + 1)..])["challengeId"]!;
        await OkAsync(_host.VerifyTotpAsync(browser, challengeId, _host.NextCode(secret)));
        Assert.True(await HasSessionAsync(browser));
    }

    private static async Task<string?> SessionUserAsync(HttpClient browser)
    {
        var session = await browser.GetAsync("/api/auth/session");
        return session.IsSuccessStatusCode
            ? JsonDocument.Parse(await session.Content.ReadAsStringAsync()).RootElement.GetProperty("userId").GetString()
            : null;
    }

    private async Task<Func<Task<HttpResponseMessage>>> AuthorizedAsync(HttpClient browser, string scope = "openid email offline_access")
    {
        const string verifier = "a-verifier-of-at-least-forty-three-characters-0";
        var code = await _host.CodeAsync(browser, verifier, scope);
        return () => _host.RedeemAsync(code, verifier);
    }

    /// <summary>A device's request that this browser approved, ready to be redeemed.</summary>
    private async Task<Func<Task<HttpResponseMessage>>> ApprovedDeviceAsync(HttpClient browser, string scope = "openid")
    {
        await AllowAsync(GrantTypes.DeviceCode);
        var codes = await OkAsync(_host.Browser().PostAsync("/connect/deviceauthorization", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["client_id"] = AuthagonalTestFactory.TestClientId, ["scope"] = scope })));
        await OkAsync(browser.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = codes.GetProperty("user_code").GetString()! })));
        return () => _host.TokenAsync(new()
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = codes.GetProperty("device_code").GetString()!,
        });
    }

    private Task LetTheClientExchangeAsync() => AllowAsync(GrantTypes.TokenExchange);

    private async Task AllowAsync(string grantType)
    {
        var client = (await _host.Factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedGrantTypes = [.. client.AllowedGrantTypes.Append(grantType).Distinct()];
        await _host.Factory.ClientStore.UpsertAsync(client);
    }

    private Task<HttpResponseMessage> ExchangeAsync(string accessToken) => _host.TokenAsync(new()
    {
        ["grant_type"] = GrantTypes.TokenExchange,
        ["subject_token"] = accessToken,
        ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
    });
}
