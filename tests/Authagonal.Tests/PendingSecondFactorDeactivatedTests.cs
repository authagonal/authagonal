using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>A sign-in waiting on its second step does not complete for an account deactivated meanwhile.</summary>
public sealed class PendingSecondFactorDeactivatedTests : IAsyncDisposable
{
    private const string Email = "test@example.com";
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new();
    private byte[] _totpSecret = [];
    private string[] _recoveryCodes = [];

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<AuthUser> EnrolledUserAsync()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync(Email, Password);
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);

        var totp = _factory.Services.GetRequiredService<TotpService>();
        _totpSecret = totp.GenerateSecret();
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"), UserId = user.Id, Type = MfaCredentialType.Totp,
            Name = "Authenticator app", SecretProtected = Convert.ToBase64String(_totpSecret),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        var (codes, credentials) = _factory.Services.GetRequiredService<RecoveryCodeService>().Generate(user.Id);
        foreach (var credential in credentials)
            await _factory.MfaStore.CreateCredentialAsync(credential);
        _recoveryCodes = codes;
        return user;
    }

    // As a SCIM replace or delete leaves it: the flag changes and the security stamp does not.
    private async Task DeactivateAsync(string userId)
    {
        var stored = (await _factory.UserStore.GetAsync(userId))!;
        stored.IsActive = false;
        await _factory.UserStore.UpdateAsync(stored);
    }

    private static bool SetsSession(HttpResponseMessage response)
        => response.Headers.TryGetValues("Set-Cookie", out var cookies)
           && cookies.Any(c => c.StartsWith(".Authagonal", StringComparison.OrdinalIgnoreCase)
                               || c.Contains("Cookies=", StringComparison.OrdinalIgnoreCase));

    [Theory]
    [InlineData("totp")]
    [InlineData("recovery")]
    public async Task APendingSecondFactor_DoesNotCompleteForADeactivatedAccount(string method)
    {
        var user = await EnrolledUserAsync();
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        var challengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        await DeactivateAsync(user.Id);

        var code = method == "totp"
            ? _factory.Services.GetRequiredService<TotpService>().GenerateCode(_totpSecret)
            : _recoveryCodes[0];
        var response = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, method, code });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("account_disabled",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Null((await _factory.UserStore.GetAsync(user.Id))!.LastLoginAt);
        Assert.DoesNotContain(await _factory.MfaStore.GetCredentialsAsync(user.Id), c => c.IsConsumed);
    }

    [Fact]
    public async Task APendingEnrolment_DoesNotCompleteForADeactivatedAccount()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync(Email, Password);
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        client.DefaultRequestHeaders.Add("X-MFA-Setup-Token", token);
        var setup = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        var setupJson = await setup.Content.ReadFromJsonAsync<JsonElement>();
        await DeactivateAsync(user.Id);

        var response = await client.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new
        {
            setupToken = setupJson.GetProperty("setupToken").GetString(),
            code = _factory.Services.GetRequiredService<TotpService>().GenerateCode(
                Base32(setupJson.GetProperty("manualKey").GetString()!)),
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(SetsSession(response));
    }

    private static byte[] Base32(string text)
    {
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant))
        {
            buffer = (buffer << 5) | "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c);
            bits += 5;
            if (bits >= 8) bytes.Add((byte)(buffer >> (bits -= 8)));
        }
        return [.. bytes];
    }
}
