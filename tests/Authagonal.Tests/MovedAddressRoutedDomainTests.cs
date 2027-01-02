using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static Authagonal.Tests.Infrastructure.MovedAddressHost;

namespace Authagonal.Tests;

/// <summary>
/// An account a directory moved to an address where a password cannot sign in: its domain is routed to a company
/// connection, or its organization's sign-in rule leaves the password out. A password link is no way in there, so
/// nothing takes the company login off the account for one, and an administrator opens it.
/// </summary>
public sealed class MovedAddressRoutedDomainTests : IAsyncLifetime
{
    private const string Alias = "a.lovelace@acme.test";
    private const string Contact = "address_changed_contact_admin";

    private MovedAddressHost _host = null!;

    public async Task InitializeAsync() => _host = await MovedAddressHost.StartAsync(
        options: o => o.AllowPasswordlessAccountClaim = true);

    public async Task DisposeAsync() => await _host.DisposeAsync();

    // ── the reset, asked for ────────────────────────────────────────────────────

    /// <summary>A provider that has not caught up with the directory, or that never sends the address it uses.</summary>
    [Theory]
    [InlineData("oidc", Ada, true)]
    [InlineData("oidc", Ada, false)]
    [InlineData("oidc", Alias, true)]
    [InlineData("oidc", Alias, false)]
    [InlineData("saml", Ada, true)]
    [InlineData("saml", Ada, false)]
    [InlineData("saml", Alias, true)]
    [InlineData("saml", Alias, false)]
    public async Task OnARoutedDomain_AResetTakesNothingAndTheAdministratorOpensTheAccount(string kind, string sent, bool password)
    {
        var (userId, connection) = await MovedAsync(kind, password);
        var browser = _host.Browser();

        // The company sign-in says where to turn, and following the login page's reset link leads nowhere worse.
        Assert.Contains($"error={Contact}&", await _host.FederateAsync(browser, kind, connection, AdasSubject, sent), StringComparison.Ordinal);
        await AssertNothingIsMailedAsync(Grace);
        Assert.Contains($"error={Contact}&", await _host.FederateAsync(browser, kind, connection, AdasSubject, sent), StringComparison.Ordinal);

        Assert.False(await HasSessionAsync(browser));
        Assert.Equal([AdasSubject], await _host.LoginsAsync(userId));
        Assert.Equal(password, (await _host.AccountAsync(userId)).PasswordHash is { Length: > 0 });
        Assert.Equal([userId], await AccountsAtAcmeAsync());

        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = Grace, emailConfirmed = true }));

        foreach (var _ in new[] { "now", "at the next sign-in" })
        {
            browser = _host.Browser();
            Assert.Equal("/", await _host.FederateAsync(browser, kind, connection, AdasSubject, sent));
            Assert.Equal(userId, await SessionUserAsync(browser));
        }
        Assert.Equal([AdasSubject], await _host.LoginsAsync(userId));
        Assert.Equal([userId], await AccountsAtAcmeAsync());
    }

    /// <summary>Whether the account is there, marked or not mailed for another reason is not told by the answer.</summary>
    [Fact]
    public async Task OnARoutedDomain_TheAnswerIsTheOneEveryAddressGets()
    {
        await MovedAsync("oidc", password: true);

        var (marked, markedTook) = await ForgotAsync(Grace);
        var (unknown, unknownTook) = await ForgotAsync("nobody@acme.test");

        Assert.Equal(unknown, marked);
        // The delay an address without an account is answered after, 100 ms at least.
        Assert.True(markedTook >= TimeSpan.FromMilliseconds(95) && unknownTook >= TimeSpan.FromMilliseconds(95), $"{markedTook} {unknownTook}");
    }

    /// <summary>An account nobody moved: one with a password is mailed a link, and one without is not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnARoutedDomain_AnAccountNobodyMovedIsAnsweredAsEver(bool password)
    {
        var userId = await _host.CreateAsync("tenant");
        if (password)
            await _host.SetPasswordAsync(userId);
        await _host.ConnectionAsync("oidc", null, "acme.test");
        Assert.NotNull(await _host.Factory.SsoDomainStore.GetAsync("acme.test"));

        await ForgotAsync(Ada);

        Assert.Equal(password ? 1 : 0, _host.MailsTo(Ada));
        if (password)
            Assert.Equal("200", await _host.ResetAsync(_host.LinkToken("password_reset", Ada)));
    }

    // ── the reset, followed ─────────────────────────────────────────────────────

    /// <summary>The link was mailed before the domain was routed. It takes nothing, and is good again afterwards.</summary>
    [Theory]
    [InlineData("a company login")]
    [InlineData("an authenticator app")]
    public async Task ALinkFollowedOnceTheDomainIsRouted_TakesNothingAndStaysGood(string has)
    {
        var (userId, connection) = has == "a company login"
            ? await MovedAsync("oidc", password: true)
            : (await _host.CreateAsync("tenant"), await _host.ConnectionAsync("oidc", null, "acme.test"));
        if (has != "a company login")
        {
            await _host.SetPasswordAsync(userId);
            await _host.EnrolTotpAsync(userId);
            await _host.MoveAsync("put", userId, Grace);
        }
        await _host.LeaveThePasswordAsync();
        var link = await _host.ResetLinkAsync(Grace);
        await RouteAsync(connection);
        var before = await StateAsync(userId);

        Assert.Equal($"403 {Contact}", await _host.ResetAsync(link));

        Assert.Equal(before, await StateAsync(userId));
        Assert.True(await _host.WaitsForProofAsync(userId));

        await _host.LeaveThePasswordAsync();
        Assert.Equal("200", await _host.ResetAsync(link));
        Assert.Equal("200", await _host.LoginAsync(Grace, GracesPassword));
        Assert.Empty(await _host.LoginsAsync(userId));
        Assert.Empty(await _host.Mfa.GetCredentialsAsync(userId));
    }

    /// <summary>
    /// Its link would set a password that signs in nowhere, after taking the company login and the second factor off.
    /// The administrator is sent to confirming the address instead, with everything still on the account.
    /// </summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnInvitationSentAgainOnARoutedDomain_IsRefusedAndTakesNothing(string kind)
    {
        var (userId, connection) = await MovedAsync(kind, password: true);
        await _host.EnrolTotpAsync(userId);
        var before = await StateAsync(userId);

        await AssertInvitationIsRefusedAsync(userId);

        Assert.Equal(before, await StateAsync(userId));
        Assert.True(await _host.WaitsForProofAsync(userId));

        await OkAsync(_host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId, email = Grace, emailConfirmed = true }));
        Assert.False(await _host.WaitsForProofAsync(userId));
        Assert.Equal([AdasSubject], await _host.LoginsAsync(userId));
        Assert.Single(await _host.Mfa.GetCredentialsAsync(userId));
        Assert.DoesNotContain("error=", await _host.FederateAsync(_host.Browser(), kind, connection, AdasSubject, Grace), StringComparison.Ordinal);
    }

    // ── a password claimed by registering ───────────────────────────────────────

    [Fact]
    public async Task RegisteringOnARoutedDomain_StagesNothingOnAMovedAccount()
    {
        var (userId, _) = await MovedAsync("oidc", password: false);
        var before = await StateAsync(userId);

        var answer = await OkAsync(RegisterAsync());

        Assert.True(answer.GetProperty("success").GetBoolean());
        Assert.NotEqual(userId, answer.GetProperty("userId").GetString());
        Assert.DoesNotContain(_host.Factory.EmailService.SentEmails, m => m.Type == "verification");
        Assert.Equal(before, await StateAsync(userId));
        Assert.Null((await _host.AccountAsync(userId)).PendingPasswordHash);
    }

    /// <summary>The registration was sent before the domain was routed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARegistrationConfirmedOnceTheDomainIsRouted_TakesNothingAndStaysGood(bool fromThePage)
    {
        var (userId, connection) = await MovedAsync("oidc", password: false);
        await _host.LeaveThePasswordAsync();
        await OkAsync(RegisterAsync());
        var link = _host.LinkToken("verification", Grace);
        await RouteAsync(connection);
        var before = await StateAsync(userId);

        if (fromThePage)
        {
            var landing = await _host.Browser().PostAsync("/api/auth/confirm-email",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = link }));
            Assert.Contains($"/login?error={Contact}", landing.Headers.Location?.OriginalString, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal($"403 {Contact}", await AnswerAsync(ConfirmAsync(link)));
        }

        Assert.Equal(before, await StateAsync(userId));
        Assert.True(await _host.WaitsForProofAsync(userId));

        await _host.LeaveThePasswordAsync();
        var confirmed = await OkAsync(ConfirmAsync(link));
        Assert.Contains("/login/reset-password?p=", confirmed.GetProperty("setPasswordUrl").GetString(), StringComparison.Ordinal);
        Assert.False(await _host.WaitsForProofAsync(userId));
    }

    // ── a sign-in rule that leaves the password out ─────────────────────────────

    /// <summary>
    /// The password itself is refused by the rule, before anybody looks at the account, as it is at every address of
    /// the organization.
    /// </summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task WhereTheRuleLeavesOutThePassword_ARightSignInIsSentToTheAdministrator(string kind)
    {
        await _host.OrganizationAsync(verified: true);
        var userId = await _host.CreateAsync("org");
        await _host.SetPasswordAsync(userId);
        var secret = await _host.EnrolTotpAsync(userId);
        var browser = _host.Browser();
        var login = await OkAsync(_host.RequestLoginAsync(browser, Ada, AdasPassword));
        await OkAsync(_host.VerifyTotpAsync(browser, login.GetProperty("challengeId").GetString()!, _host.Totp.GenerateCode(secret)));
        var passkey = await _host.EnrolPasskeyAsync(browser);
        var connection = await _host.ConnectionAsync(kind, Acme, "acme.test");
        await _host.LeaveThePasswordAsync();
        await _host.Users.AddLoginAsync(new ExternalLoginInfo { UserId = userId, Provider = $"{kind}:{connection}", ProviderKey = AdasSubject });
        await _host.MoveAsync("put", userId, Grace);
        Assert.Equal("403 address_changed", await AnswerAsync(_host.PasskeyAsync(_host.Browser(), passkey, userId, 1)));
        Assert.Contains("error=address_changed&", await _host.FederateAsync(_host.Browser(), kind, connection, AdasSubject, Ada), StringComparison.Ordinal);

        await SetRuleAsync(OrganizationSignInRules.Passkey, connection);

        var refused = await _host.PasskeyAsync(_host.Browser(), passkey, userId, 2);
        Assert.Equal($"403 {Contact}", await AnswerAsync(Task.FromResult(refused)));
        Assert.Equal(
            "The email address of this account has changed, and this sign-in did not confirm the new one. Contact your administrator.",
            JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("message").GetString());
        Assert.Contains($"error={Contact}&", await _host.FederateAsync(_host.Browser(), kind, connection, AdasSubject, Ada), StringComparison.Ordinal);
        Assert.Equal("403 sign_in_method_not_allowed", await _host.LoginAsync(Grace, AdasPassword));
        Assert.Equal("403 sign_in_method_not_allowed", await _host.LoginAsync(Grace, "not-the-password"));
        Assert.Equal("403 sign_in_method_not_allowed", await AnswerAsync(
            _host.Browser().PostAsJsonAsync("/api/auth/forgot-password", new { email = Grace })));
        Assert.Equal(0, _host.MailsTo(Grace));
    }

    /// <summary>The domain is routed nowhere: only the rule leaves the password out, as it does at send time.</summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task WhereTheRuleLeavesOutThePassword_AnInvitationSentAgainIsRefusedAndTakesNothing(string kind)
    {
        await _host.OrganizationAsync(verified: true);
        var userId = await _host.CreateAsync("org");
        await _host.SetPasswordAsync(userId);
        await _host.EnrolTotpAsync(userId);
        var connection = await _host.ConnectionAsync(kind, Acme, "acme.test");
        await _host.LeaveThePasswordAsync();
        await _host.Users.AddLoginAsync(new ExternalLoginInfo { UserId = userId, Provider = $"{kind}:{connection}", ProviderKey = AdasSubject });
        await _host.MoveAsync("put", userId, Grace);
        await SetRuleAsync(connection);
        var before = await StateAsync(userId);

        await AssertInvitationIsRefusedAsync(userId);

        Assert.Equal(before, await StateAsync(userId));
        Assert.True(await _host.WaitsForProofAsync(userId));
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Ada, whose company login was put on the directory's account by her first sign-in, moved to grace@ on a domain
    /// routed to the connection.
    /// </summary>
    private async Task<(string UserId, string Connection)> MovedAsync(string kind, bool password)
    {
        var userId = await _host.CreateAsync("tenant");
        if (password)
            await _host.SetPasswordAsync(userId);
        var connection = await _host.ConnectionAsync(kind, null, "acme.test");
        Assert.Equal(connection, (await _host.Factory.SsoDomainStore.GetAsync("acme.test"))?.ConnectionId);
        Assert.Equal("/", await _host.FederateAsync(_host.Browser(), kind, connection, AdasSubject, Ada));
        await _host.MoveAsync("put", userId, Grace);
        Assert.Equal("409 sso_required", await _host.LoginAsync(Grace, AdasPassword));
        return (userId, connection);
    }

    private async Task AssertInvitationIsRefusedAsync(string userId)
    {
        var response = await _host.Admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null);
        Assert.Equal("409 address_confirmation_required", await AnswerAsync(Task.FromResult(response)));
        Assert.Contains("emailConfirmed", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, _host.MailsTo(Grace));
    }

    private async Task SetRuleAsync(params string[] methods)
    {
        var organization = (await _host.Factory.OrganizationStore.GetAsync(Acme))!;
        organization.SignInRules = new OrganizationSignInRules { Methods = [.. methods] };
        await _host.Factory.OrganizationStore.UpsertAsync(organization);
        using var scope = _host.Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SignInRuleService>().Invalidate();
    }

    private Task RouteAsync(string connection) => _host.Factory.SsoDomainStore.UpsertAsync(new SsoDomain
    {
        Domain = "acme.test", ProviderType = "oidc", ConnectionId = connection, Scheme = $"oidc-{connection}",
    });

    private async Task AssertNothingIsMailedAsync(string address)
    {
        await ForgotAsync(address);
        Assert.Equal(0, _host.MailsTo(address));
    }

    private async Task<(string Answer, TimeSpan Took)> ForgotAsync(string address)
    {
        var clock = Stopwatch.StartNew();
        var response = await _host.Browser().PostAsJsonAsync("/api/auth/forgot-password", new { email = address });
        return ($"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}", clock.Elapsed);
    }

    private Task<HttpResponseMessage> RegisterAsync() =>
        _host.Browser().PostAsJsonAsync("/api/auth/register", new { email = Grace, password = GracesPassword });

    private Task<HttpResponseMessage> ConfirmAsync(string token) =>
        _host.Browser().PostAsJsonAsync("/api/auth/confirm-email", new { token });

    /// <summary>What opens the account, and the stamp every change of it replaces.</summary>
    private async Task<string> StateAsync(string userId)
    {
        var account = await _host.AccountAsync(userId);
        return JsonSerializer.Serialize(new
        {
            account.PasswordHash,
            account.PendingPasswordHash,
            account.SecurityStamp,
            account.MfaEnabled,
            Logins = await _host.LoginsAsync(userId),
            Factors = (await _host.Mfa.GetCredentialsAsync(userId)).Select(c => c.Id),
        });
    }

    private async Task<string[]> AccountsAtAcmeAsync() =>
        [.. (await _host.Users.ListAsync(null, 0, 100)).Users.Where(u => u.Email.EndsWith("@acme.test", StringComparison.OrdinalIgnoreCase)).Select(u => u.Id)];

    private static async Task<string?> SessionUserAsync(HttpClient browser) =>
        (await OkAsync(browser.GetAsync("/api/auth/session"))).GetProperty("userId").GetString();
}
