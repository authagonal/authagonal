using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>A set-up token no longer changes sign-in methods once the account has a factor.</summary>
public sealed class MfaSetupTokenAfterFactorTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>A token issued while the account had no factor.</summary>
    private async Task<(HttpClient Client, AuthUser User, string Token)> SignInToSetUpAsync()
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        return (client, user, body.GetProperty("setupToken").GetString()!);
    }

    private Task AddCredentialAsync(string userId, string id, MfaCredentialType type, string name, bool consumed = false)
        => _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = id, UserId = userId, Type = type, Name = name, SecretProtected = "x", IsConsumed = consumed,
            CreatedAt = DateTimeOffset.UtcNow,
        });

    private static async Task<(HttpStatusCode Status, string Body)> CallAsync(HttpClient client, string token, string call)
    {
        var request = call == "delete"
            ? new HttpRequestMessage(HttpMethod.Delete, "/api/auth/mfa/credentials/existing")
            : new HttpRequestMessage(HttpMethod.Post, $"/api/auth/mfa/{call}")
            {
                Content = JsonContent.Create(new { setupToken = "pending", code = "000000", attestationResponse = "{}" }),
            };
        request.Headers.Add("X-MFA-Setup-Token", token);
        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("totp/setup", "mfa_required")]
    [InlineData("totp/confirm", "mfa_required")]
    [InlineData("webauthn/setup", "mfa_required")]
    [InlineData("webauthn/confirm", "mfa_required")]
    [InlineData("recovery/generate", "session_required")]
    [InlineData("delete", "session_required")]
    public async Task With_a_factor_on_the_account_each_change_is_refused(string call, string code)
    {
        var (client, user, token) = await SignInToSetUpAsync();
        await AddCredentialAsync(user.Id, "existing", MfaCredentialType.Totp, "Authenticator app");
        await AddCredentialAsync(user.Id, "pending", MfaCredentialType.Totp, "TOTP (pending)");

        var (status, body) = await CallAsync(client, token, call);

        Assert.True(status == HttpStatusCode.Forbidden, $"{(int)status} {body}");
        var error = JsonDocument.Parse(body).RootElement;
        Assert.Equal(code, error.GetProperty("error").GetString());
        if (code == "mfa_required")
            Assert.Equal("Sign in again with your second factor to change your sign-in methods.",
                error.GetProperty("message").GetString());
        Assert.Equal(["existing", "pending"],
            (await _factory.MfaStore.GetCredentialsAsync(user.Id)).Select(c => c.Id).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(MfaCredentialType.WebAuthn, "Passkey")]
    [InlineData(MfaCredentialType.RecoveryCode, "Recovery code 1")]
    public async Task A_passkey_or_an_unused_recovery_code_is_a_factor(MfaCredentialType type, string name)
    {
        var (client, user, token) = await SignInToSetUpAsync();
        await AddCredentialAsync(user.Id, "existing", type, name);

        var (status, body) = await CallAsync(client, token, "totp/setup");

        Assert.True(status == HttpStatusCode.Forbidden && body.Contains("mfa_required"), $"{(int)status} {body}");
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("pending rows")]
    [InlineData("spent recovery code")]
    [InlineData("mfa turned off")]
    public async Task Without_an_active_factor_the_token_still_enrols(string held)
    {
        var (client, user, token) = await SignInToSetUpAsync();
        switch (held)
        {
            case "pending rows":
                await AddCredentialAsync(user.Id, "p1", MfaCredentialType.Totp, "TOTP (pending)");
                await AddCredentialAsync(user.Id, "p2", MfaCredentialType.WebAuthn, "WebAuthn (pending)");
                break;
            case "spent recovery code":
                await AddCredentialAsync(user.Id, "r1", MfaCredentialType.RecoveryCode, "Recovery code 1", consumed: true);
                break;
            case "mfa turned off":
                await AddCredentialAsync(user.Id, "existing", MfaCredentialType.WebAuthn, "Passkey");
                user.MfaEnabled = false;
                await _factory.UserStore.UpdateAsync(user);
                break;
        }

        var (status, body) = await CallAsync(client, token, "totp/setup");

        Assert.True(status == HttpStatusCode.OK, $"{(int)status} {body}");
    }

    [Theory]
    [InlineData("recovery/generate")]
    [InlineData("delete")]
    public async Task Without_a_factor_the_calls_that_need_a_session_still_say_so(string call)
    {
        var (client, _, token) = await SignInToSetUpAsync();

        var (status, body) = await CallAsync(client, token, call);

        Assert.True(status == HttpStatusCode.Forbidden && body.Contains("session_required"), $"{(int)status} {body}");
    }

    [Fact]
    public async Task The_status_call_the_set_up_page_makes_after_confirming_still_answers()
    {
        var (client, user, token) = await SignInToSetUpAsync();
        await AddCredentialAsync(user.Id, "existing", MfaCredentialType.Totp, "Authenticator app");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/mfa/status");
        request.Headers.Add("X-MFA-Setup-Token", token);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
    }
}
