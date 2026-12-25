using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

public class MfaSetupEndpointTests : IAsyncDisposable
{
    private readonly AuthagonalTestFactory _factory = new();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task MfaStatus_NoCredentials_ReturnsDisabled()
    {
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();

        var client = await LoginAndGetAuthenticatedClient();
        var response = await client.GetAsync("/api/auth/mfa/status");
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json.GetProperty("enabled").GetBoolean());
        Assert.Empty(json.GetProperty("methods").EnumerateArray().ToList());
    }

    [Fact]
    public async Task TotpSetup_ReturnsQrCodeAndSetupToken()
    {
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();

        var client = await LoginAndGetAuthenticatedClient();
        var response = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("setupToken", out _));
        Assert.True(json.TryGetProperty("qrCodeDataUri", out var qr));
        Assert.StartsWith("data:image/png;base64,", qr.GetString());
    }

    [Fact]
    public async Task TotpSetup_IsLimitedPerAccount_AsConfirmIs()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();
        await _factory.SeedTestUserAsync("other@example.com", "Test1234!");
        var client = await LoginAndGetAuthenticatedClient();

        for (var i = 0; i < 10; i++)
            (await client.PostAsync("/api/auth/mfa/totp/setup", null)).EnsureSuccessStatusCode();
        var refused = await client.PostAsync("/api/auth/mfa/totp/setup", null);

        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, refused.StatusCode);
        var json = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("too_many_attempts", json.GetProperty("error").GetString());
        Assert.Equal(10, (await _factory.MfaStore.GetCredentialsAsync(user.Id)).Count);

        // Signing in again does not give the account a new allowance; another account has its own.
        var again = await LoginAndGetAuthenticatedClient();
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests,
            (await again.PostAsync("/api/auth/mfa/totp/setup", null)).StatusCode);
        var other = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await other.PostAsJsonAsync("/api/auth/login", new { email = "other@example.com", password = "Test1234!" });
        (await other.PostAsync("/api/auth/mfa/totp/setup", null)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task TotpConfirm_ValidCode_Succeeds()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();

        var client = await LoginAndGetAuthenticatedClient();

        // Setup TOTP
        var setupResponse = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        var setupJson = await setupResponse.Content.ReadFromJsonAsync<JsonElement>();
        var setupToken = setupJson.GetProperty("setupToken").GetString();

        // Get the secret from the credential
        var cred = await _factory.MfaStore.GetCredentialAsync(user.Id, setupToken!);
        Assert.NotNull(cred);
        var secretBase64 = cred!.SecretProtected!; // PlaintextSecretProvider
        var secret = Convert.FromBase64String(secretBase64);

        // Generate valid code
        var totpService = _factory.Services.GetRequiredService<TotpService>();
        var code = totpService.GenerateCode(secret);

        // Confirm
        var confirmResponse = await client.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new
        {
            setupToken,
            code
        });
        confirmResponse.EnsureSuccessStatusCode();

        // Verify MFA is now enabled
        var updatedUser = await _factory.UserStore.GetAsync(user.Id);
        Assert.True(updatedUser!.MfaEnabled);
    }

    [Fact]
    public async Task TotpConfirm_InvalidCode_Returns400()
    {
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();

        var client = await LoginAndGetAuthenticatedClient();

        // Setup TOTP
        var setupResponse = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        var setupJson = await setupResponse.Content.ReadFromJsonAsync<JsonElement>();
        var setupToken = setupJson.GetProperty("setupToken").GetString();

        // Confirm with wrong code
        var confirmResponse = await client.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new
        {
            setupToken,
            code = "000000"
        });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, confirmResponse.StatusCode);
    }

    [Fact]
    public async Task RecoveryGenerate_RequiresPrimaryMethod()
    {
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();

        var client = await LoginAndGetAuthenticatedClient();

        // Try to generate recovery codes without TOTP enrolled
        var response = await client.PostAsync("/api/auth/mfa/recovery/generate", null);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RecoveryGenerate_WithTotp_ReturnsCodes()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();

        // Enroll TOTP directly
        var totpService = _factory.Services.GetRequiredService<TotpService>();
        var secret = totpService.GenerateSecret();
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(secret),
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var client = await LoginAndGetAuthenticatedClient();
        var response = await client.PostAsync("/api/auth/mfa/recovery/generate", null);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var codes = json.GetProperty("codes").EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.Equal(10, codes.Count);
    }

    [Fact]
    public async Task DeleteCredential_RemovesAndUpdatesUser()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync();

        // Enrol a TOTP factor, then sign in through it: removing a factor takes a session that proved one.
        var totpService = _factory.Services.GetRequiredService<TotpService>();
        var secret = totpService.GenerateSecret();
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);
        var credId = Guid.NewGuid().ToString("N");
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = credId,
            UserId = user.Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(secret),
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        var challengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        (await client.PostAsJsonAsync("/api/auth/mfa/verify",
            new { challengeId, method = "totp", code = totpService.GenerateCode(secret) })).EnsureSuccessStatusCode();

        var response = await client.DeleteAsync($"/api/auth/mfa/credentials/{credId}");
        response.EnsureSuccessStatusCode();

        // MfaEnabled should be false now (last strong factor removed)
        var updatedUser = await _factory.UserStore.GetAsync(user.Id);
        Assert.False(updatedUser!.MfaEnabled);
    }

    private async Task<HttpClient> LoginAndGetAuthenticatedClient()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        return client;
    }
}
