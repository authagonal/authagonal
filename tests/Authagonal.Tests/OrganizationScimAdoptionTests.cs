using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Scim;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// What an account keeps when a directory's create links it: everything if its address was confirmed or the
/// directory made it, and no earlier way of signing in if it was neither.
/// </summary>
public sealed class OrganizationScimAdoptionTests : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Users = "/scim/v2/Users";
    private const string Email = "person@acme.test";
    private const string Outside = "person@elsewhere.test";
    private const string Password = "Test1234!";
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";

    private readonly AuthagonalTestFactory _factory = new()
    {
        ConfigureAuthOptions = options => options.SecurityStampRevalidationMinutes = 0,
    };
    private HttpClient _earlier = null!;
    private HttpClient _client = null!;
    private HttpClient _directory = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _earlier = _factory.CreateClient(new() { AllowAutoRedirect = false });
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await SeedOrganizationAsync(autoMembership: false);
        _directory = Bearer((await _factory.SeedScimClientAsync("directory-acme", Acme, organizationScoped: true)).RawToken);
        _admin = Bearer(await _factory.GetAdminTokenAsync(_client));
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task LinkingAnUnconfirmedAccount_RemovesItsEarlierSignInMethods()
    {
        var account = await ArrangeAsync(emailConfirmed: false);
        await AssertKeptAsync(account, confirmed: false);

        await CreatesAsync(Email);

        await AssertRemovedAsync(account);
    }

    [Fact]
    public async Task LinkingAConfirmedAccount_KeepsItsSignInMethods()
    {
        var account = await ArrangeAsync(emailConfirmed: true);

        await CreatesAsync(Email);

        await AssertKeptAsync(account, confirmed: true);
        Assert.True((await RefreshAsync(account.RefreshToken)).IsSuccessStatusCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AddingItsOwnAccountAgain_KeepsItsSignInMethods(bool inDomain, bool autoMembership)
    {
        await SeedOrganizationAsync(autoMembership);
        var email = inDomain ? Email : Outside;
        var body = new { userName = Email, emails = new[] { new { value = email, type = "work" } }, active = true };
        var id = await CreatesAsync(body);
        var made = (await _factory.UserStore.GetAsync(id))!;
        Assert.Equal(inDomain, made.EmailConfirmed);
        // With no removed row left, an address in the domain is confirmed as the directory made it.
        var account = await ArrangeAsync(made, emailConfirmed: inDomain && !autoMembership);
        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        Assert.Equal(id, await CreatesAsync(body));

        await AssertKeptAsync(account, confirmed: inDomain && !autoMembership);
    }

    // Once the directory has linked an account, deleting the person and adding them again takes nothing from it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletedAndAddedAgain_KeepsItsSignInMethods_EveryTime(bool directoryMade)
    {
        // Each way a DELETE leaves a removed row: for an address outside the domains, and with auto-membership on.
        await SeedOrganizationAsync(autoMembership: !directoryMade);
        var email = directoryMade ? Outside : Email;
        var body = new { userName = Email, emails = new[] { new { value = email, type = "work" } }, active = true };
        if (!directoryMade)
            await _factory.SeedTestUserAsync(Email, Password, emailConfirmed: false);
        var id = await CreatesAsync(body);
        // What the person signs in with is set up after the link, with the address still unconfirmed.
        var account = await ArrangeAsync((await _factory.UserStore.GetAsync(id))!, emailConfirmed: false);
        var refreshToken = account.RefreshToken;

        for (var time = 1; time <= 3; time++)
        {
            await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);
            Assert.Equal("removed", (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);

            Assert.Equal(id, await CreatesAsync(body));

            await AssertKeptAsync(account, confirmed: false, time);
            refreshToken = (await OkAsync(RefreshAsync(refreshToken))).GetProperty("refresh_token").GetString()!;
            await OkAsync(_earlier.GetAsync("/api/auth/session"));
        }
    }

    // A removed row for somebody the directory never linked says nothing about an earlier link.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMemberNeverLinked_DeletedAndThenCreated_LosesItsEarlierSignInMethods(bool inDomain)
    {
        await SeedOrganizationAsync(autoMembership: true);
        var email = inDomain ? Email : Outside;
        var seeded = await _factory.SeedTestUserAsync(email, Password);
        if (!inDomain)
        {
            seeded.OrganizationId = Acme;
            await _factory.UserStore.UpdateAsync(seeded);
        }
        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members",
            new { userId = seeded.Id, status = MembershipStatus.Active }), HttpStatusCode.Created);
        var account = await ArrangeAsync(seeded, emailConfirmed: false);
        await OkAsync(_directory.DeleteAsync($"{Users}/{seeded.Id}"), HttpStatusCode.NoContent);
        Assert.Equal("removed", (await _factory.OrganizationMembershipStore.GetAsync(Acme, seeded.Id))!.Status);

        Assert.Equal(seeded.Id,
            await CreatesAsync(new { userName = Email, emails = new[] { new { value = email, type = "work" } } }));

        await AssertRemovedAsync(account);
    }

    [Fact]
    public async Task FinishingItsOwnUnfinishedCreate_KeepsTheAccountsFactors()
    {
        var made = await _factory.SeedTestUserAsync(Outside, Password, emailConfirmed: false);
        made.PasswordHash = null;
        made.OrganizationId = Acme;
        made.CustomAttributes[OrganizationScimWriter.PendingCreateAttribute] = Acme;
        await _factory.UserStore.UpdateAsync(made);
        await AddFactorAsync(made.Id, MfaCredentialType.Totp);

        Assert.Equal(made.Id, await CreatesAsync(
            new { userName = Email, emails = new[] { new { value = Outside, type = "work" } } }));

        Assert.Single(await _factory.MfaStore.GetCredentialsAsync(made.Id));
        Assert.Equal(made.SecurityStamp, (await _factory.UserStore.GetAsync(made.Id))!.SecurityStamp);
    }

    // A lapsed claim is no proof of an address: the directory still removes what was there before the link, and
    // the account is not remembered as adopted by one trusted for the address.
    [Fact]
    public async Task LinkingAnAccountAtALapsedDomain_RemembersTheAdoptionForItsOrganizationOnly()
    {
        const string lapsed = "person@acme-old.test";
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.Domains.Add(new OrganizationDomain
        {
            Domain = "acme-old.test",
            VerifiedAt = DateTimeOffset.UtcNow.AddDays(-30),
            LapsedAt = DateTimeOffset.UtcNow,
        });
        await _factory.OrganizationStore.UpsertAsync(organization);
        var seeded = await _factory.SeedTestUserAsync(lapsed, Password, emailConfirmed: false);
        seeded.OrganizationId = Acme;
        await _factory.UserStore.UpdateAsync(seeded);

        Assert.Equal(seeded.Id, await CreatesAsync(
            new { userName = Email, emails = new[] { new { value = lapsed, type = "work" } } }));

        var account = (await _factory.UserStore.GetAsync(seeded.Id))!;
        Assert.Null(account.PasswordHash);
        Assert.Equal($"organization:{Acme}|{account.NormalizedEmail}",
            account.CustomAttributes[FederatedAdoptionReset.Attribute]);
    }

    [Fact]
    public async Task ARefusedCreate_LeavesTheSignInMethods()
    {
        var account = await ArrangeAsync(emailConfirmed: false);
        _factory.Provisioning.OnProvision = _ => throw new Authagonal.Core.Services.ProvisioningException("app", "No seats left");

        var response = await _directory.PostAsJsonAsync(Users, new { userName = Email });

        Assert.False(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(Acme, account.UserId));
        await AssertKeptAsync(account, confirmed: false);
        Assert.True((await RefreshAsync(account.RefreshToken)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task WhereAnUnconfirmedAddressMaySignIn_TheEarlierPasswordStopsWorkingAtTheLink()
    {
        _factory.TenantContext.RequireConfirmedEmailForLogin = false;
        var seeded = await _factory.SeedTestUserAsync(Email, Password, emailConfirmed: false);
        await OkAsync(_earlier.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password }));
        Assert.Contains("code=", (await AuthorizeAsync(_earlier)).Headers.Location!.ToString());

        Assert.Equal(seeded.Id, await CreatesAsync(Email));

        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        AssertSentToSignIn(await AuthorizeAsync(_earlier));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInvitationNotYetAccepted_IsStillAcceptedAfterTheLink(bool withEarlierMethods)
    {
        var (userId, token) = await InviteAsync(Email);
        if (withEarlierMethods)
        {
            var invited = (await _factory.UserStore.GetAsync(userId))!;
            invited.PasswordHash = _factory.Services.GetRequiredService<PasswordHasher>().HashPassword(Password);
            await _factory.UserStore.UpdateAsync(invited);
            await AddFactorAsync(userId, MfaCredentialType.Totp);
            await AddLoginAsync(userId);
            await AddRefreshGrantAsync(userId);
        }

        Assert.Equal(userId, await CreatesAsync(Email));

        var linked = (await _factory.UserStore.GetAsync(userId))!;
        Assert.Null(linked.PasswordHash);
        Assert.Empty(await _factory.MfaStore.GetCredentialsAsync(userId));
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(userId));
        Assert.Null(await _factory.GrantStore.GetAsync($"earlier-{userId}"));
        await OkAsync(_client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "NewPass1234!" }));
        await OkAsync(_client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = "NewPass1234!" }));
        Assert.Equal(MembershipStatus.Active,
            (await _factory.OrganizationMembershipStore.GetAsync(Acme, userId))!.Status);
    }

    // The sign-in's own reset token is in the hands of whoever had the password, not of the mailbox.
    [Fact]
    public async Task AResetTokenTheSignInHandedOut_DoesNotOutliveTheLink()
    {
        var (userId, _) = await InviteAsync(Email);
        var invited = (await _factory.UserStore.GetAsync(userId))!;
        var gate = await PasswordResetTokens.MintAsync(
            _factory.GrantStore, invited, null, new AuthOptions(), CancellationToken.None, gateMinted: true);

        await CreatesAsync(Email);

        var redeemed = await _client.PostAsJsonAsync(
            "/api/auth/reset-password", new { token = gate, newPassword = "NewPass1234!" });
        Assert.Equal(HttpStatusCode.BadRequest, redeemed.StatusCode);
    }

    // ----- helpers -----

    private sealed record Account(string UserId, string SecurityStamp, string RefreshToken);

    private Task SeedOrganizationAsync(bool autoMembership) => _factory.OrganizationStore.UpsertAsync(new Organization
    {
        Id = Acme,
        Slug = "acme",
        DisplayName = "Acme Corporation",
        CreatedAt = DateTimeOffset.UtcNow,
        AllowAutoMembership = autoMembership,
        Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
    });

    private async Task<Account> ArrangeAsync(bool emailConfirmed) =>
        await ArrangeAsync(await _factory.SeedTestUserAsync(Email, Password), emailConfirmed);

    /// <summary>A live session and refresh token, a password, a factor and an external login.</summary>
    private async Task<Account> ArrangeAsync(AuthUser seeded, bool emailConfirmed)
    {
        var user = (await _factory.UserStore.GetAsync(seeded.Id))!;
        user.PasswordHash = _factory.Services.GetRequiredService<PasswordHasher>().HashPassword(Password);
        user.EmailConfirmed = true;
        await _factory.UserStore.UpdateAsync(user);

        await OkAsync(_earlier.PostAsJsonAsync("/api/auth/login", new { email = user.Email, password = Password }));
        var authorize = await AuthorizeAsync(_earlier);
        var code = HttpUtility.ParseQueryString(new Uri(authorize.Headers.Location!.ToString()).Query)["code"];
        var token = await OkAsync(_earlier.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code!,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["code_verifier"] = Verifier,
        })));

        user = (await _factory.UserStore.GetAsync(seeded.Id))!;
        user.EmailConfirmed = emailConfirmed;
        user.MfaEnabled = true;
        user.PendingPasswordHash = "staged";
        user.PendingClaimJson = "{}";
        await _factory.UserStore.UpdateAsync(user);
        await AddFactorAsync(user.Id, MfaCredentialType.Totp);
        await AddLoginAsync(user.Id);

        return new Account(user.Id, user.SecurityStamp!, token.GetProperty("refresh_token").GetString()!);
    }

    private Task AddFactorAsync(string userId, MfaCredentialType type) => _factory.MfaStore.CreateCredentialAsync(new MfaCredential
    {
        Id = type.ToString(),
        UserId = userId,
        Type = type,
        SecretProtected = "secret",
        CreatedAt = DateTimeOffset.UtcNow,
    });

    private Task AddLoginAsync(string userId) => _factory.UserStore.AddLoginAsync(new ExternalLoginInfo
    {
        UserId = userId,
        Provider = "google",
        ProviderKey = "google-person",
        DisplayName = "Google",
    });

    private Task AddRefreshGrantAsync(string userId) => _factory.GrantStore.StoreAsync(new PersistedGrant
    {
        Key = $"earlier-{userId}",
        Type = "refresh_token",
        SubjectId = userId,
        ClientId = AuthagonalTestFactory.TestClientId,
        Data = "{}",
        CreatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
    });

    private async Task AssertKeptAsync(Account account, bool confirmed, int? time = null)
    {
        var user = (await _factory.UserStore.GetAsync(account.UserId))!;
        var credentials = (await _factory.MfaStore.GetCredentialsAsync(user.Id)).Count;
        var logins = (await _factory.UserStore.GetLoginsAsync(user.Id)).Count;
        var suffix = time is null ? "" : $" (time {time})";
        Assert.True(user.PasswordHash is not null && user.MfaEnabled && credentials == 1 && logins == 1
                && user.SecurityStamp == account.SecurityStamp,
            $"expected kept{suffix}: password {(user.PasswordHash is null ? "removed" : "kept")}, factors {credentials}, " +
            $"logins {logins}, stamp {(user.SecurityStamp == account.SecurityStamp ? "unchanged" : "rotated")}");
        Assert.Equal("staged", user.PendingPasswordHash);
        Assert.Equal(confirmed, user.EmailConfirmed);
    }

    private async Task AssertRemovedAsync(Account account)
    {
        var user = (await _factory.UserStore.GetAsync(account.UserId))!;
        var credentials = (await _factory.MfaStore.GetCredentialsAsync(user.Id)).Count;
        var logins = (await _factory.UserStore.GetLoginsAsync(user.Id)).Count;
        Assert.True(user.PasswordHash is null && credentials == 0 && logins == 0,
            $"expected removed: password {(user.PasswordHash is null ? "removed" : "kept")}, factors {credentials}, logins {logins}");
        Assert.Null(user.PendingPasswordHash);
        Assert.Null(user.PendingClaimJson);
        Assert.False(user.MfaEnabled);
        Assert.NotEqual(account.SecurityStamp, user.SecurityStamp);
        Assert.False((await RefreshAsync(account.RefreshToken)).IsSuccessStatusCode);
        AssertSentToSignIn(await AuthorizeAsync(_earlier));

        user.EmailConfirmed = true;
        await _factory.UserStore.UpdateAsync(user);
        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email = user.Email, password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    /// <summary>Accepting the mailed invitation answers the same for an invited member the directory turned off,
    /// whether or not the domain had lapsed when it did.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptingAnInvitationAfterTheDirectoryTurnedThemOff_LeavesThemOff(bool lapsed)
    {
        var (userId, token) = await InviteAsync("newcomer@acme.test");
        if (lapsed)
        {
            var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
            organization.Domains.Single(d => d.Domain == "acme.test").LapsedAt = DateTimeOffset.UtcNow;
            await _factory.OrganizationStore.UpsertAsync(organization);
            using var scope = _factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<SignInRuleService>().Invalidate();
        }

        await OkAsync(_directory.PatchAsJsonAsync(
            $"{Users}/{userId}", new { Operations = new[] { new { op = "Replace", path = "active", value = false } } }));

        await OkAsync(_client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "Another1234!" }));

        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, userId))!;
        Assert.Equal(MembershipStatus.Suspended, row.Status);
        Assert.True((await _factory.UserStore.GetAsync(userId))!.EmailConfirmed);
    }

    private async Task<(string UserId, string Token)> InviteAsync(string email)
    {
        var invited = await OkAsync(_admin.PostAsJsonAsync("/api/v1/profile/invite", new { email, organizationId = Acme }));
        var url = _factory.EmailService.SentEmails.Last().CallbackUrl;
        return (invited.GetProperty("userId").GetString()!, HttpUtility.ParseQueryString(new Uri(url).Query)["p"]!);
    }

    private Task<string> CreatesAsync(string userName) => CreatesAsync(new { userName });

    private async Task<string> CreatesAsync(object body) =>
        (await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    private static void AssertSentToSignIn(HttpResponseMessage response)
    {
        var location = response.Headers.Location!.ToString();
        Assert.DoesNotContain("code=", location);
        Assert.StartsWith("/login?returnUrl=", location, StringComparison.Ordinal);
    }

    private static Task<HttpResponseMessage> AuthorizeAsync(HttpClient client)
    {
        var challenge = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope={Uri.EscapeDataString("openid offline_access")}&state=xyz" +
            $"&code_challenge={challenge}&code_challenge_method=S256");
    }

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));
}
