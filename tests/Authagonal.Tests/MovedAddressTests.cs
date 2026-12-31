using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using static Authagonal.Tests.Infrastructure.MovedAddressHost;

namespace Authagonal.Tests;

/// <summary>
/// A directory changes an account's address from ada@ to grace@. It cannot say whether that is one person's new name
/// or another person, so nothing the account had before opens it until the new address is proven, and somebody new who
/// proves it finds none of it there.
/// </summary>
public sealed class MovedAddressTests : IAsyncLifetime
{
    private readonly List<string> _wrong = [];
    private MovedAddressHost _host = null!;

    public async Task InitializeAsync() => _host = await MovedAddressHost.StartAsync();

    public async Task DisposeAsync() => await _host.DisposeAsync();

    /// <summary>One cell of the table. All of a test's are read before it fails, so that it names every wrong one.</summary>
    private void Cell<T>(string what, T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            _wrong.Add($"{what}: expected {expected}, was {actual}");
    }

    private void AssertCells() => Assert.True(_wrong.Count == 0, "\n" + string.Join("\n", _wrong));

    private static async Task<(string Answer, bool Challenged)> SignInAsync(MovedAddressHost host, HttpClient browser, string email, string password)
    {
        var response = await host.RequestLoginAsync(browser, email, password);
        var body = await response.Content.ReadAsStringAsync();
        return (await AnswerAsync(Task.FromResult(response)), body.Contains("challengeId", StringComparison.Ordinal));
    }

    // ── password, second factor, passkey, session, tokens, mailed link ──────────

    [Theory]
    [InlineData("tenant", "put", false)]
    [InlineData("tenant", "patch", false)]
    [InlineData("org", "put", false)]
    [InlineData("org", "patch", false)]
    [InlineData("org-outside", "put", false)]
    [InlineData("org-outside", "patch", false)]
    [InlineData("tenant", "put", true)]
    [InlineData("tenant", "patch", true)]
    [InlineData("org", "put", true)]
    [InlineData("org", "patch", true)]
    [InlineData("org-outside", "put", true)]
    [InlineData("org-outside", "patch", true)]
    public async Task PasswordFactorAndPasskey(string scim, string verb, bool factors)
    {
        var moved = scim == "org-outside" ? GraceElsewhere : Grace;
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);
        var secret = factors ? await _host.EnrolTotpAsync(userId) : null;
        var adasBrowser = _host.Browser();
        var login = await OkAsync(_host.RequestLoginAsync(adasBrowser, Ada, AdasPassword));
        if (factors)
            await OkAsync(_host.VerifyTotpAsync(adasBrowser, login.GetProperty("challengeId").GetString()!, _host.Totp.GenerateCode(secret!)));
        var passkey = factors ? await _host.EnrolPasskeyAsync(adasBrowser) : null;
        var tokens = await _host.TokensAsync(adasBrowser);
        var adasLink = await _host.ResetLinkAsync(Ada);
        var stamp = (await _host.AccountAsync(userId)).SecurityStamp;

        await _host.MoveAsync(verb, userId, moved);

        var account = await _host.AccountAsync(userId);
        Cell("confirmed, as before the change", scim != "org-outside", account.EmailConfirmed);
        Cell("the stamp is another", true, stamp != account.SecurityStamp);
        Cell("the address waits for proof", true, MovedAddress.IsMarked(account));

        // What Ada still holds.
        Cell("Ada's session", false, await HasSessionAsync(adasBrowser));
        Cell("Ada's refresh token", "400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        Cell("Ada's access token at userinfo", 401, await _host.UserinfoAsync(tokens.Access));
        Cell("the old address, Ada's password", "401 invalid_credentials", await _host.LoginAsync(Ada, AdasPassword));
        var adaAgain = _host.Browser();
        Cell("the new address, Ada's password", ("403 address_changed", false), await SignInAsync(_host, adaAgain, moved, AdasPassword));
        Cell("  its session", false, await HasSessionAsync(adaAgain));
        Cell("the new address, a wrong password", "401 invalid_credentials", await _host.LoginAsync(moved, "Nobodys1234!"));
        if (factors)
        {
            Cell("Ada's passkey", "403 address_changed", await AnswerAsync(_host.PasskeyAsync(adaAgain, passkey!, userId, 1)));
            Cell("  its session", false, await HasSessionAsync(adaAgain));
        }

        Cell("the reset link mailed to Ada", "400 invalid_token", await _host.ResetAsync(adasLink));

        // Grace has the mailbox.
        Cell("Grace's reset", "200", await _host.ResetAsync(await _host.ResetLinkAsync(moved)));
        var gracesBrowser = _host.Browser();
        Cell("Grace's password", ("200", false), await SignInAsync(_host, gracesBrowser, moved, GracesPassword));
        Cell("Grace's session", true, await HasSessionAsync(gracesBrowser));
        account = await _host.AccountAsync(userId);
        Cell("the address still waits for proof", false, MovedAddress.IsMarked(account));
        Cell("the account has a second factor", false, account.MfaEnabled);
        Cell("its factors and passkeys", 0, (await _host.Mfa.GetCredentialsAsync(userId)).Count);

        // What Ada holds after that.
        Cell("Ada's session, afterwards", false, await HasSessionAsync(adasBrowser));
        Cell("Ada's refresh token, afterwards", "400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        Cell("Ada's access token, afterwards", 401, await _host.UserinfoAsync(tokens.Access));
        Cell("Ada's password, afterwards", "401 invalid_credentials", await _host.LoginAsync(moved, AdasPassword));
        if (factors)
            Cell("Ada's passkey, afterwards", "401 credential_not_found", await AnswerAsync(_host.PasskeyAsync(_host.Browser(), passkey!, userId, 2)));
        AssertCells();
    }

    /// <summary>An organization's directory may move an account it was only linked to, in the organization's domain.</summary>
    [Theory]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task AnAccountTheDirectoryDidNotMake_IsTheSame(string verb)
    {
        var made = await OkAsync(_host.Admin.PostAsJsonAsync("/api/v1/profile/", new { email = Ada, password = AdasPassword }));
        var userId = made.GetProperty("id").GetString()!;
        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, emailConfirmed = true }));
        Assert.Equal(userId, await _host.CreateAsync("org"));
        Assert.Equal("200", await _host.LoginAsync(Ada, AdasPassword));

        await _host.MoveAsync(verb, userId, Grace);

        Assert.True(await _host.WaitsForProofAsync(userId));
        Assert.Equal("403 address_changed", await _host.LoginAsync(Grace, AdasPassword));
    }

    /// <summary>Whichever field of the request moves the account.</summary>
    [Theory]
    [InlineData("tenant", "emails")]
    [InlineData("tenant", "userName")]
    [InlineData("org", "emails")]
    [InlineData("org", "userName")]
    public async Task HoweverTheDirectorySendsTheAddress_ItIsTheSame(string scim, string path)
    {
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);

        await OkAsync(_host.Directory.PatchAsJsonAsync($"/scim/v2/Users/{userId}", new
        {
            Operations = new object[]
            {
                new { op = "replace", path, value = path == "userName" ? Grace : (object)new[] { new { value = Grace, primary = true, type = "work" } } },
                new { op = "replace", path = "externalId", value = "emp-2" },
            },
        }));

        Assert.Equal(Grace, (await _host.AccountAsync(userId)).Email);
        Assert.True(await _host.WaitsForProofAsync(userId));
        Assert.Equal("403 address_changed", await _host.LoginAsync(Grace, AdasPassword));
    }

    // ── company logins ──────────────────────────────────────────────────────────

    public static TheoryData<string, string, string> CompanyLogins()
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var scim in new[] { "tenant", "org", "org-outside" })
            foreach (var verb in new[] { "put", "patch" })
                foreach (var kind in new[] { "oidc", "saml", "saml-email" })
                    cases.Add(scim, verb, kind);
        return cases;
    }

    /// <summary>The provider goes on saying ada@ for Ada, and has another person with the new address.</summary>
    [Theory]
    [MemberData(nameof(CompanyLogins))]
    public async Task CompanyLogin(string scim, string verb, string kind)
    {
        var outside = scim == "org-outside";
        // The tenant's connection has the domain routed to it, so nobody signs in there with a password.
        var routed = scim == "tenant";
        var moved = outside ? GraceElsewhere : Grace;
        if (IsOrganization(scim))
            await _host.OrganizationAsync(verified: true);
        var connection = await _host.ConnectionAsync(kind, IsOrganization(scim) ? Acme : null, "acme.test");
        var userId = await _host.CreateAsync(scim);
        var adasBrowser = _host.Browser();
        Assert.Equal("/", await _host.FederateAsync(adasBrowser, kind, connection, AdasSubject, Ada));
        var tokens = await _host.TokensAsync(adasBrowser);
        await _host.EnrolTotpAsync(userId);
        var adasLogins = await _host.LoginsAsync(userId);

        await _host.MoveAsync(verb, userId, moved);

        Cell("confirmed, as before the change", !outside, (await _host.AccountAsync(userId)).EmailConfirmed);
        Cell("Ada's session", false, await HasSessionAsync(adasBrowser));
        Cell("Ada's refresh token", "400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        Cell("Ada's access token at userinfo", 401, await _host.UserinfoAsync(tokens.Access));
        var adaAgain = _host.Browser();
        var landing = await _host.FederateAsync(adaAgain, kind, connection, AdasSubject, Ada);
        var reason = routed ? "address_changed_contact_admin" : "address_changed";
        Cell("Ada's company login says why", true, landing.Contains($"error={reason}&error_description=", StringComparison.Ordinal));
        Cell("  its session", false, await HasSessionAsync(adaAgain));
        Cell("  the address still waits for proof", true, await _host.WaitsForProofAsync(userId));
        Cell("  her login is still on the account", string.Join(",", adasLogins), string.Join(",", await _host.LoginsAsync(userId)));

        // Somebody with no password can still have one mailed, where it would sign them in.
        var mails = _host.MailsTo(moved);
        await OkAsync(_host.Browser().PostAsJsonAsync("/api/auth/forgot-password", new { email = moved }));
        Cell("a reset is mailed to the new address", mails + (routed ? 0 : 1), _host.MailsTo(moved));

        var gracesBrowser = _host.Browser();
        landing = await _host.FederateAsync(gracesBrowser, kind, connection, GracesSubject, moved);
        if (outside)
        {
            // The connection does not list the new domain, so it can no more bring Grace in than it could before.
            Cell("Grace's company login", true, landing.Contains("error=access_denied", StringComparison.Ordinal));
            Cell("  its session", false, await HasSessionAsync(gracesBrowser));
            Cell("  the address still waits for proof", true, await _host.WaitsForProofAsync(userId));
            Cell("  the logins on the account", string.Join(",", adasLogins), string.Join(",", await _host.LoginsAsync(userId)));
            AssertCells();
            return;
        }

        Cell("Grace's company login", "/", landing);
        Cell("  its session", true, await HasSessionAsync(gracesBrowser));
        Cell("  the address still waits for proof", false, await _host.WaitsForProofAsync(userId));
        Cell("  the logins on the account", kind == "saml-email" ? moved : GracesSubject, string.Join(",", await _host.LoginsAsync(userId)));
        Cell("  its factors", 0, (await _host.Mfa.GetCredentialsAsync(userId)).Count);

        // Ada has an account of her own from now on, and never this one.
        var adaLater = _host.Browser();
        await _host.FederateAsync(adaLater, kind, connection, AdasSubject, Ada);
        Cell("Ada's company login opens Grace's account", false, await SessionUserAsync(adaLater) == userId);
        Cell("Ada's refresh token, afterwards", "400 invalid_grant", await _host.RefreshAsync(tokens.Refresh));
        AssertCells();
    }

    private static async Task<string?> SessionUserAsync(HttpClient browser)
    {
        var session = await browser.GetAsync("/api/auth/session");
        if (!session.IsSuccessStatusCode)
            return null;
        return JsonDocument.Parse(await session.Content.ReadAsStringAsync()).RootElement.GetProperty("userId").GetString();
    }

    // ── invitations and confirmation links ──────────────────────────────────────

    [Theory]
    [InlineData("tenant", "put", false)]
    [InlineData("tenant", "patch", true)]
    [InlineData("org", "put", false)]
    [InlineData("org", "patch", true)]
    [InlineData("org-outside", "put", false)]
    [InlineData("org-outside", "patch", true)]
    public async Task AnInvitationSentAgain_StartsTheAccountAfresh(string scim, string verb, bool unconfirmed)
    {
        var moved = scim == "org-outside" ? GraceElsewhere : Grace;
        var userId = await _host.CreateAsync(scim);
        await _host.SetPasswordAsync(userId);
        await _host.EnrolTotpAsync(userId);
        string? adasLink = null;
        if (unconfirmed)
        {
            await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, emailConfirmed = false }));
            await OkAsync(_host.Admin.PostAsync($"/api/v1/profile/{userId}/send-verification-email", null));
            adasLink = _host.LinkToken("verification", Ada);
        }

        await _host.MoveAsync(verb, userId, moved);

        if (adasLink is not null)
            Cell("the confirmation link mailed to Ada", "400 invalid_token",
                await AnswerAsync(_host.Browser().PostAsJsonAsync("/api/auth/confirm-email", new { token = adasLink })));
        var mails = _host.MailsTo(moved);
        Cell("the invitation", "200", await AnswerAsync(_host.Admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null)));
        Cell("  mailed to the new address", mails + 1, _host.MailsTo(moved));
        Cell("  Ada's password", "401 invalid_credentials", await _host.LoginAsync(moved, AdasPassword));
        Cell("  her factors", 0, (await _host.Mfa.GetCredentialsAsync(userId)).Count);
        Cell("  the address waits for proof until the link is used", true, await _host.WaitsForProofAsync(userId));
        AssertCells();

        Assert.Equal("200", await _host.ResetAsync(_host.LinkToken("password_reset", moved)));

        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Equal("200", await _host.LoginAsync(moved, GracesPassword));
        Assert.Equal("400 already_accepted", await AnswerAsync(_host.Admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null)));
    }
}
