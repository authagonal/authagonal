using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// Password sign-in for an MfaEnabled account that has no factor on file enrols one. Any factor on file,
/// usable or not, still has to be presented: enrolling over it would let a password alone replace it.
/// </summary>
public sealed class MfaWithoutFactorLoginTests : IAsyncLifetime
{
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<(HttpClient Client, AuthUser User)> SeedMfaEnabledUserAsync()
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);
        return (client, user);
    }

    private static async Task<JsonElement> LoginAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = Password });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static bool Flag(JsonElement body, string name) => body.TryGetProperty(name, out var v) && v.GetBoolean();

    private Task AddCredentialAsync(string userId, MfaCredentialType type, string name,
        string? secret = null, string? publicKey = null, bool consumed = false)
        => _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = userId,
            Type = type,
            Name = name,
            SecretProtected = secret,
            PublicKeyJson = publicKey,
            IsConsumed = consumed,
            CreatedAt = DateTimeOffset.UtcNow,
        });

    [Fact]
    public async Task With_no_credential_the_sign_in_asks_for_setup_and_issues_no_session()
    {
        var (client, user) = await SeedMfaEnabledUserAsync();

        var body = await LoginAsync(client);

        Assert.True(Flag(body, "mfaSetupRequired"), body.ToString());
        var challenge = await _factory.MfaStore.GetChallengeAsync(body.GetProperty("setupToken").GetString()!);
        Assert.Equal(MfaChallengePurpose.Enrol, challenge!.Purpose);
        Assert.Equal(user.Id, challenge.UserId);
        Assert.NotEqual(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);
    }

    [Theory]
    [InlineData("TOTP (pending)", MfaCredentialType.Totp)]
    [InlineData("WebAuthn (pending)", MfaCredentialType.WebAuthn)]
    public async Task A_half_finished_enrolment_is_not_a_factor(string pendingName, MfaCredentialType type)
    {
        var (client, user) = await SeedMfaEnabledUserAsync();
        await AddCredentialAsync(user.Id, type, pendingName, secret: "not-a-secret");

        var body = await LoginAsync(client);

        Assert.True(Flag(body, "mfaSetupRequired"), body.ToString());
    }

    [Theory]
    [InlineData("totp-unreadable-secret")]
    [InlineData("passkey-unreadable-key")]
    [InlineData("passkey-host-without-webauthn")]
    [InlineData("recovery-codes-spent")]
    [InlineData("name-only-resembling-pending")]
    [InlineData("pending-beside-confirmed")]
    public async Task A_factor_that_cannot_be_used_still_has_to_be_presented(string scenario)
    {
        if (scenario == "passkey-host-without-webauthn")
            _factory.ConfigureAuthOptions = o => o.WebAuthnAllowedHosts = ["elsewhere.example"];
        var (client, user) = await SeedMfaEnabledUserAsync();

        switch (scenario)
        {
            case "totp-unreadable-secret":
                await AddCredentialAsync(user.Id, MfaCredentialType.Totp, "Authenticator app", secret: "%%% not protected data");
                break;
            case "passkey-unreadable-key":
                await AddCredentialAsync(user.Id, MfaCredentialType.WebAuthn, "Passkey", publicKey: "{ not json");
                break;
            case "passkey-host-without-webauthn":
                await AddCredentialAsync(user.Id, MfaCredentialType.WebAuthn, "Passkey",
                    publicKey: """{"credentialId":"AQID","publicKey":"AQID","credType":"public-key","aaguid":""}""");
                break;
            case "recovery-codes-spent":
                await AddCredentialAsync(user.Id, MfaCredentialType.RecoveryCode, "Recovery code 1", secret: "spent", consumed: true);
                break;
            case "name-only-resembling-pending":
                await AddCredentialAsync(user.Id, MfaCredentialType.Totp, "TOTP (pending) on my old phone", secret: "x");
                break;
            case "pending-beside-confirmed":
                await AddCredentialAsync(user.Id, MfaCredentialType.Totp, "TOTP (pending)", secret: "x");
                await AddCredentialAsync(user.Id, MfaCredentialType.Totp, "Authenticator app", secret: "x");
                break;
        }

        var body = await LoginAsync(client);

        Assert.True(Flag(body, "mfaRequired"), body.ToString());
        Assert.False(Flag(body, "mfaSetupRequired"), body.ToString());

        // And the challenge it got cannot be spent on enrolment.
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/mfa/totp/setup");
        request.Headers.Add("X-MFA-Setup-Token", body.GetProperty("challengeId").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);
    }

    // The enrolment is the last step of a password sign-in, so a flagged password gates it like any other.
    [Fact]
    public async Task A_flagged_password_is_changed_after_enrolling_and_before_any_session()
    {
        var (client, user) = await SeedMfaEnabledUserAsync();
        user.PasswordChangeRequired = true;
        await _factory.UserStore.UpdateAsync(user);

        var login = await LoginAsync(client);
        Assert.True(Flag(login, "mfaSetupRequired"), login.ToString());
        var (token, secret) = await StartTotpSetupAsync(client, login, user.Id);
        var confirm = await ConfirmAsync(client, login, token, _factory.Services.GetRequiredService<TotpService>().GenerateCode(secret));

        Assert.Equal(HttpStatusCode.Forbidden, confirm.StatusCode);
        var body = await confirm.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("password_change_required", body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("resetToken").GetString()));
        Assert.NotEqual(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);
    }

    [Fact]
    public async Task A_failed_credential_read_is_an_error_not_an_empty_list()
    {
        var (client, user) = await SeedMfaEnabledUserAsync();
        _factory.MfaStore.FailCredentialReads = true;

        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = Password });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("setupToken", body);
    }

    [Fact]
    public async Task The_success_stamp_waits_for_the_first_sign_in_after_enrolment()
    {
        var (client, user) = await SeedMfaEnabledUserAsync();
        user.AccessFailedCount = 3;
        await _factory.UserStore.UpdateAsync(user);

        var login = await LoginAsync(client);

        Assert.True(Flag(login, "mfaSetupRequired"), login.ToString());
        await AssertNotStampedAsync();

        var (token, secret) = await StartTotpSetupAsync(client, login, user.Id);
        var totp = _factory.Services.GetRequiredService<TotpService>();
        (await ConfirmAsync(client, login, token, totp.GenerateCode(secret))).EnsureSuccessStatusCode();
        await AssertNotStampedAsync();

        var returning = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var next = await LoginAsync(returning);

        Assert.True(Flag(next, "mfaRequired"), next.ToString());
        // That sign-in completes when the factor is accepted. The next time step, since the confirm spent this one.
        await AssertNotStampedAsync();
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + 1;
        (await returning.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId = next.GetProperty("challengeId").GetString(),
            method = "totp",
            code = totp.GenerateCode(secret, step),
        })).EnsureSuccessStatusCode();

        var stamped = (await _factory.UserStore.GetAsync(user.Id))!;
        Assert.Equal(0, stamped.AccessFailedCount);
        Assert.NotNull(stamped.LastLoginAt);

        async Task AssertNotStampedAsync()
        {
            var stored = (await _factory.UserStore.GetAsync(user.Id))!;
            Assert.Equal(3, stored.AccessFailedCount);
            Assert.Null(stored.LastLoginAt);
        }
    }

    [Fact]
    public async Task An_abandoned_setup_can_be_restarted_and_leaves_exactly_one_factor()
    {
        var (client, user) = await SeedMfaEnabledUserAsync();

        // First attempt: a seed is issued and never confirmed.
        var (firstToken, firstSecret) = await StartTotpSetupAsync(client, await LoginAsync(client), user.Id);

        // Signing in again still asks for setup, and starting over replaces the pending row.
        var again = await LoginAsync(client);
        Assert.True(Flag(again, "mfaSetupRequired"), again.ToString());
        var (secondToken, secondSecret) = await StartTotpSetupAsync(client, again, user.Id);

        var totp = _factory.Services.GetRequiredService<TotpService>();
        var stale = await ConfirmAsync(client, again, firstToken, totp.GenerateCode(firstSecret));
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);

        (await ConfirmAsync(client, again, secondToken, totp.GenerateCode(secondSecret))).EnsureSuccessStatusCode();

        var credential = Assert.Single(await _factory.MfaStore.GetCredentialsAsync(user.Id));
        Assert.Equal("Authenticator app", credential.Name);

        var next = await LoginAsync(_factory.CreateClient(new() { AllowAutoRedirect = false }));
        Assert.True(Flag(next, "mfaRequired"), next.ToString());
        Assert.Equal(["totp"], next.GetProperty("methods").EnumerateArray().Select(m => m.GetString()));
    }

    private async Task<(string Token, byte[] Secret)> StartTotpSetupAsync(HttpClient client, JsonElement login, string userId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/mfa/totp/setup");
        request.Headers.Add("X-MFA-Setup-Token", login.GetProperty("setupToken").GetString());
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var credential = await _factory.MfaStore.GetCredentialAsync(userId, token);
        return (token, Convert.FromBase64String(credential!.SecretProtected!));
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, JsonElement login, string token, string code)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/mfa/totp/confirm")
        {
            Content = JsonContent.Create(new { setupToken = token, code }),
        };
        request.Headers.Add("X-MFA-Setup-Token", login.GetProperty("setupToken").GetString());
        return client.SendAsync(request);
    }
}
