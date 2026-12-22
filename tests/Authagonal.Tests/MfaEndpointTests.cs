using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

public class MfaEndpointTests : IAsyncDisposable
{
    private readonly AuthagonalTestFactory _factory = new();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Login_MfaEnrolledUser_IsChallenged_EvenWhenClientPolicyDisabled()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        // Enroll TOTP for user
        await EnrollTotpForUser(user.Id);

        // Client has MfaPolicy=Disabled (default). An enrolled user MUST still be challenged —
        // MFA is a property of the user/session, not of the (returnUrl-derived) client. This is the
        // regression guard for the MFA-bypass fix.
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("challengeId", out _));
        Assert.False(json.TryGetProperty("userId", out _));
    }

    [Fact]
    public async Task Login_MfaEnabled_UserEnrolled_ReturnsMfaRequired()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        // Set client MfaPolicy=Enabled
        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        // Enroll TOTP for user
        await EnrollTotpForUser(user.Id);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("mfaRequired").GetBoolean());
        Assert.True(json.TryGetProperty("challengeId", out _));
        Assert.True(json.TryGetProperty("methods", out var methods));
        Assert.Contains("totp", methods.EnumerateArray().Select(m => m.GetString()));
    }

    [Fact]
    public async Task Login_MfaEnabled_UserNotEnrolled_SignsCookieDirectly()
    {
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();

        // Set client MfaPolicy=Enabled
        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("userId", out _));
        Assert.False(json.TryGetProperty("mfaRequired", out _));
    }

    [Fact]
    public async Task Login_MfaRequired_UserNotEnrolled_ReturnsMfaSetupRequired()
    {
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();

        // Set client MfaPolicy=Required
        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(testClient);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("mfaSetupRequired").GetBoolean());
    }

    [Fact]
    public async Task MfaVerify_ValidTotp_SignsCookie()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        // Set client MfaPolicy=Enabled
        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        // Enroll TOTP
        var secret = await EnrollTotpForUser(user.Id);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Login to get MFA challenge
        var loginResponse = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        var loginJson = await loginResponse.Content.ReadFromJsonAsync<JsonElement>();
        var challengeId = loginJson.GetProperty("challengeId").GetString();

        // Generate valid TOTP code
        var totpService = _factory.Services.GetRequiredService<TotpService>();
        var code = totpService.GenerateCode(secret);

        // Verify MFA
        var verifyResponse = await client.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId,
            method = "totp",
            code
        });
        verifyResponse.EnsureSuccessStatusCode();

        var verifyJson = await verifyResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(user.Id, verifyJson.GetProperty("userId").GetString());
        Assert.Equal("test@example.com", verifyJson.GetProperty("email").GetString());
    }

    // -----------------------------------------------------------------------
    // A user flagged PasswordChangeRequired gets no session from a PASSWORD sign-in, MFA included: the
    // answer after the code (or the enrolment) is password_change_required plus a reset token.
    // -----------------------------------------------------------------------

    private async Task<(AuthUser User, byte[] Secret)> SeedFlaggedMfaUserAsync()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        user.PasswordChangeRequired = true;
        await _factory.UserStore.UpdateAsync(user);
        return (user, await EnrollTotpForUser(user.Id));
    }

    [Fact]
    public async Task MfaVerify_FlaggedUser_PasswordSignInChallenge_AnswersPasswordChangeRequiredAfterTheCode()
    {
        var (user, secret) = await SeedFlaggedMfaUserAsync();
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // The password sign-in challenges (the flag is not acted on before the code is proved).
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        login.EnsureSuccessStatusCode();
        var loginJson = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(loginJson.GetProperty("mfaRequired").GetBoolean());
        var challengeId = loginJson.GetProperty("challengeId").GetString()!;
        Assert.Equal(MfaChallenge.PasswordSignInMethod, (await _factory.MfaStore.GetChallengeAsync(challengeId))!.SignInMethod);

        // A wrong code is still an ordinary wrong code: no token.
        var wrong = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = "000000" });
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.False((await wrong.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("resetToken", out _));

        var code = _factory.Services.GetRequiredService<TotpService>().GenerateCode(secret);
        var verify = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code });

        Assert.Equal(System.Net.HttpStatusCode.Forbidden, verify.StatusCode);
        var json = await verify.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("password_change_required", json.GetProperty("error").GetString());
        var token = json.GetProperty("resetToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.False(json.TryGetProperty("userId", out _));
        Assert.False(verify.Headers.Contains("Set-Cookie"), "no session cookie");
        Assert.NotEqual(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);

        // The code spent the challenge; the token redeems as a password-reset grant and clears the flag.
        Assert.Null(await _factory.MfaStore.GetChallengeAsync(challengeId));
        var reset = await client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "NewPass1234!" });
        Assert.Equal(System.Net.HttpStatusCode.OK, reset.StatusCode);
        Assert.False((await _factory.UserStore.GetAsync(user.Id))!.PasswordChangeRequired);
    }

    [Fact]
    public async Task MfaEnrolConfirm_FlaggedUser_PasswordSignInChallenge_AnswersPasswordChangeRequired()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.PasswordChangeRequired = true;
        await _factory.UserStore.UpdateAsync(user);
        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(testClient);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // The password sign-in must enrol a first factor before any session.
        var login = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        login.EnsureSuccessStatusCode();
        var setupChallengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        Assert.Equal(MfaChallenge.PasswordSignInMethod, (await _factory.MfaStore.GetChallengeAsync(setupChallengeId))!.SignInMethod);

        // Enrol TOTP on that enrolment token.
        var setupReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/mfa/totp/setup");
        setupReq.Headers.Add("X-MFA-Setup-Token", setupChallengeId);
        var setup = await client.SendAsync(setupReq);
        setup.EnsureSuccessStatusCode();
        var setupToken = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var cred = await _factory.MfaStore.GetCredentialAsync(user.Id, setupToken);
        var code = _factory.Services.GetRequiredService<TotpService>().GenerateCode(Convert.FromBase64String(cred!.SecretProtected!));

        var confirmReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/mfa/totp/confirm")
        {
            Content = JsonContent.Create(new { setupToken, code }),
        };
        confirmReq.Headers.Add("X-MFA-Setup-Token", setupChallengeId);
        var confirm = await client.SendAsync(confirmReq);

        Assert.Equal(System.Net.HttpStatusCode.Forbidden, confirm.StatusCode);
        var json = await confirm.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("password_change_required", json.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("resetToken").GetString()));
        // Nothing but the deletion of the spent setup cookie may be set: no session cookie.
        if (confirm.Headers.TryGetValues("Set-Cookie", out var setCookies))
            Assert.All(setCookies, c => Assert.Contains("expires=Thu, 01 Jan 1970", c));
        Assert.NotEqual(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);

        // The enrolment stands, and its token is spent.
        Assert.True((await _factory.UserStore.GetAsync(user.Id))!.MfaEnabled);
        Assert.Null(await _factory.MfaStore.GetChallengeAsync(setupChallengeId));
    }

    [Fact]
    public async Task MfaVerify_FlaggedUser_NonPasswordChallenge_IssuesTheSession()
    {
        var (user, secret) = await SeedFlaggedMfaUserAsync();
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var (recoveryCodes, recoveryCreds) = _factory.Services.GetRequiredService<RecoveryCodeService>().Generate(user.Id);
        foreach (var rc in recoveryCreds)
            await _factory.MfaStore.CreateCredentialAsync(rc);

        // A challenge that did not come from a password sign-in: one stored before the sign-in was recorded
        // (null), and one a federated sign-in made ("saml").
        async Task<string> StoreChallengeAsync(string? signInMethod)
        {
            var challengeId = Guid.NewGuid().ToString("N");
            await _factory.MfaStore.StoreChallengeAsync(new MfaChallenge
            {
                ChallengeId = challengeId,
                UserId = user.Id,
                Purpose = MfaChallengePurpose.Verify,
                SignInMethod = signInMethod,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            });
            return challengeId;
        }

        var legacy = await StoreChallengeAsync(null);
        var code = _factory.Services.GetRequiredService<TotpService>().GenerateCode(secret);
        var first = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId = legacy, method = "totp", code });
        await AssertSessionIssuedAsync(first, user.Id);

        var federated = await StoreChallengeAsync("saml");
        var second = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId = federated, method = "recovery", code = recoveryCodes[0] });
        await AssertSessionIssuedAsync(second, user.Id);
    }

    private static async Task AssertSessionIssuedAsync(HttpResponseMessage verify, string userId)
    {
        Assert.Equal(System.Net.HttpStatusCode.OK, verify.StatusCode);
        var json = await verify.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(userId, json.GetProperty("userId").GetString());
        Assert.False(json.TryGetProperty("resetToken", out _));
        Assert.True(verify.Headers.Contains("Set-Cookie"), "a session is issued");
    }

    [Fact]
    public async Task MfaVerify_WrongTotp_Returns401()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        await EnrollTotpForUser(user.Id);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var loginResponse = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        var loginJson = await loginResponse.Content.ReadFromJsonAsync<JsonElement>();
        var challengeId = loginJson.GetProperty("challengeId").GetString();

        var verifyResponse = await client.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId,
            method = "totp",
            code = "000000"
        });

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, verifyResponse.StatusCode);
    }

    [Fact]
    public async Task MfaVerify_WrongTotpThenCorrect_Succeeds()
    {
        // Regression: a wrong code must NOT burn the one-time challenge. The honest retry with the
        // correct code on the SAME challenge must succeed (previously the first attempt consumed the
        // challenge, so the retry got invalid_challenge / "Verification session expired").
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        var secret = await EnrollTotpForUser(user.Id);
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var loginResponse = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        var challengeId = (await loginResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();

        var totpService = _factory.Services.GetRequiredService<TotpService>();
        var validCode = totpService.GenerateCode(secret);
        var wrongCode = validCode == "000000" ? "111111" : "000000";

        // Wrong code: rejected, but the challenge survives.
        var wrong = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = wrongCode });
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, wrong.StatusCode);

        // Correct code on the SAME challenge: succeeds.
        var right = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = validCode });
        right.EnsureSuccessStatusCode();
        Assert.Equal(user.Id, (await right.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetString());
    }

    [Fact]
    public async Task MfaVerify_TooManyWrongAttempts_BurnsChallenge()
    {
        // The attempt budget bounds TOTP brute-force: the 5th wrong guess consumes the challenge, and
        // even the correct code can't rescue it afterward (forcing a fresh login).
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        var secret = await EnrollTotpForUser(user.Id);
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var loginResponse = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        var challengeId = (await loginResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();

        var totpService = _factory.Services.GetRequiredService<TotpService>();
        var validCode = totpService.GenerateCode(secret);
        var wrongCode = validCode == "000000" ? "111111" : "000000";

        // 5 wrong attempts. The first four are plain rejections; the fifth exhausts the per-ACCOUNT
        // failure budget (the same durable, atomically-incremented counter the password step uses) and
        // locks the account, which also burns the challenge.
        //
        // The per-challenge counter alone was never a real bound: it is a read-modify-write against a
        // blind full-row upsert in every provider, so concurrent guesses shared one value, and an attacker
        // could mint a fresh challenge whenever the budget ran out. The account counter cannot be raced and
        // survives across challenges.
        for (int i = 1; i <= 5; i++)
        {
            var resp = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = wrongCode });
            var err = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
            if (i < 5)
            {
                Assert.Equal(System.Net.HttpStatusCode.Unauthorized, resp.StatusCode);
                Assert.Equal("invalid_code", err);
            }
            else
            {
                Assert.Equal(System.Net.HttpStatusCode.Locked, resp.StatusCode);
                Assert.Equal("locked_out", err);
            }
        }

        // Burned — the correct code no longer works.
        var afterBurn = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = validCode });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, afterBurn.StatusCode);

        // And the lockout is durable, not merely a property of the consumed challenge: a fresh password
        // login is refused too, so the attacker cannot simply request another challenge and keep guessing.
        var relogin = await client.PostAsJsonAsync("/api/auth/login",
            new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(System.Net.HttpStatusCode.Locked, relogin.StatusCode);
    }

    /// <summary>
    /// A user who mistypes and then succeeds must not be left one attempt from a lockout — the success
    /// path resets the same counter the password step resets.
    /// </summary>
    [Fact]
    public async Task MfaVerify_SuccessAfterFailures_ResetsTheAccountCounter()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        var secret = await EnrollTotpForUser(user.Id);
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var loginResponse = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        var challengeId = (await loginResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();

        var totpService = _factory.Services.GetRequiredService<TotpService>();
        var validCode = totpService.GenerateCode(secret);
        var wrongCode = validCode == "000000" ? "111111" : "000000";

        // Two fumbles, then the real code.
        for (var i = 0; i < 2; i++)
            await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = wrongCode });

        var ok = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method = "totp", code = validCode });
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);

        var after = await _factory.UserStore.GetAsync(user.Id);
        Assert.Equal(0, after!.AccessFailedCount);
        Assert.Null(after.LockoutEnd);
    }

    [Fact]
    public async Task MfaVerify_RecoveryCode_WorksOnce_ThenFails()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        await EnrollTotpForUser(user.Id);

        // Generate recovery codes
        var recoveryService = _factory.Services.GetRequiredService<RecoveryCodeService>();
        var (codes, creds) = recoveryService.Generate(user.Id);
        foreach (var cred in creds)
            await _factory.MfaStore.CreateCredentialAsync(cred);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // First use: should succeed
        var loginResponse = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        var loginJson = await loginResponse.Content.ReadFromJsonAsync<JsonElement>();
        var challengeId = loginJson.GetProperty("challengeId").GetString();

        var verifyResponse = await client.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId,
            method = "recovery",
            code = codes[0]
        });
        verifyResponse.EnsureSuccessStatusCode();

        // Second use of same code: should fail
        var loginResponse2 = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        var loginJson2 = await loginResponse2.Content.ReadFromJsonAsync<JsonElement>();
        var challengeId2 = loginJson2.GetProperty("challengeId").GetString();

        var verifyResponse2 = await client.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId = challengeId2,
            method = "recovery",
            code = codes[0]
        });
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, verifyResponse2.StatusCode);
    }

    [Fact]
    public async Task MfaVerify_InvalidChallenge_Returns400()
    {
        await _factory.SeedTestDataAsync();
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId = "nonexistent",
            method = "totp",
            code = "123456"
        });

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task HookOverrides_ClientPolicy()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();

        // Client has Enabled, but hook overrides to Required
        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        _factory.AuthHook.MfaPolicyOverride = (_, _, _, _) => MfaPolicy.Required;

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        // User is not enrolled, Required policy → mfaSetupRequired
        Assert.True(json.GetProperty("mfaSetupRequired").GetBoolean());
    }

    [Fact]
    public async Task AdminResetMfa_UserCanLoginWithoutMfa()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var testClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        testClient!.MfaPolicy = MfaPolicy.Enabled;
        await _factory.ClientStore.UpsertAsync(testClient);

        await EnrollTotpForUser(user.Id);

        var adminClient = _factory.CreateClient();
        var adminToken = await _factory.GetAdminTokenAsync(adminClient);
        adminClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);

        // Admin resets MFA
        var resetResponse = await adminClient.DeleteAsync($"/api/v1/profile/{user.Id}/mfa");
        resetResponse.EnsureSuccessStatusCode();

        // Now login should succeed without MFA challenge
        var loginClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var loginResponse = await loginClient.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = "test@example.com", password = "Test1234!" });
        loginResponse.EnsureSuccessStatusCode();

        var json = await loginResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("userId", out _));
        Assert.False(json.TryGetProperty("mfaRequired", out _));
    }

    [Fact]
    public async Task AdminResetMfa_ClearsWebAuthnIndex_NoStalePointer()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();

        // Enroll a WebAuthn credential with its credential-id index row (as the confirm flow does).
        var credentialId = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var credId = Guid.NewGuid().ToString("N");
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = credId,
            UserId = user.Id,
            Type = MfaCredentialType.WebAuthn,
            Name = "Security key",
            PublicKeyJson = $"{{\"credentialId\":\"{Convert.ToBase64String(credentialId)}\",\"publicKey\":\"x\",\"credType\":\"public-key\",\"aaguid\":\"\"}}",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        Assert.True(await _factory.MfaStore.TryStoreWebAuthnCredentialIdMappingAsync(credentialId, user.Id, credId));

        // Precondition: the index resolves.
        Assert.NotNull(await _factory.MfaStore.FindByWebAuthnCredentialIdAsync(credentialId));

        var adminClient = _factory.CreateClient();
        var adminToken = await _factory.GetAdminTokenAsync(adminClient);
        adminClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        var resetResponse = await adminClient.DeleteAsync($"/api/v1/profile/{user.Id}/mfa");
        resetResponse.EnsureSuccessStatusCode();

        // The credential is gone AND the index row is gone — no stale pointer, re-registrable.
        Assert.Empty(await _factory.MfaStore.GetCredentialsAsync(user.Id));
        Assert.Null(await _factory.MfaStore.FindByWebAuthnCredentialIdAsync(credentialId));
    }

    private async Task<byte[]> EnrollTotpForUser(string userId)
    {
        var totpService = _factory.Services.GetRequiredService<TotpService>();
        var secret = totpService.GenerateSecret();
        var secretBase64 = Convert.ToBase64String(secret);

        var cred = new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = userId,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = secretBase64, // PlaintextSecretProvider in tests
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await _factory.MfaStore.CreateCredentialAsync(cred);
        return secret;
    }
}
