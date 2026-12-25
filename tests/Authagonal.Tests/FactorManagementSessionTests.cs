using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// Once an account has an active second factor, changing its factors takes a session that has proved one.
/// The first factor can be enrolled from a password-only session, and doing so ends the other sessions.
/// </summary>
public sealed class FactorManagementSessionTests : IAsyncDisposable
{
    private const string Email = "test@example.com";
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new();
    private AuthUser _user = null!;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private IUserStore Users => _factory.UserStore;

    private TotpService Totp => _factory.Services.GetRequiredService<TotpService>();

    private async Task SeedAsync()
    {
        await _factory.SeedTestDataAsync();
        _user = await _factory.SeedTestUserAsync(Email, Password);
    }

    private HttpClient CreateClient() => _factory.CreateClient(new() { AllowAutoRedirect = false });

    private async Task<HttpClient> PasswordSessionAsync()
    {
        var client = CreateClient();
        (await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password }))
            .EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>Gives the account a confirmed TOTP factor without touching any session.</summary>
    private async Task<(string CredentialId, byte[] Secret)> AddActiveTotpAsync()
    {
        var secret = Totp.GenerateSecret();
        var id = Guid.NewGuid().ToString("N");
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = id,
            UserId = _user.Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(secret),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        var stored = (await _factory.UserStore.GetAsync(_user.Id))!;
        stored.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(stored);
        return (id, secret);
    }

    private async Task<(string SetupToken, byte[] Secret)> BeginTotpAsync(HttpClient client, string? setupHeader = null)
    {
        var response = await SendAsync(client, HttpMethod.Post, "/api/auth/mfa/totp/setup", setupHeader);
        response.EnsureSuccessStatusCode();
        var setupToken = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var credential = await _factory.MfaStore.GetCredentialAsync(_user.Id, setupToken);
        return (setupToken, Convert.FromBase64String(credential!.SecretProtected!));
    }

    private Task<HttpResponseMessage> ConfirmTotpAsync(HttpClient client, string setupToken, byte[] secret, string? setupHeader = null)
        => SendAsync(client, HttpMethod.Post, "/api/auth/mfa/totp/confirm", setupHeader,
            new { setupToken, code = Totp.GenerateCode(secret) });

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string? setupHeader = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (setupHeader is not null)
            request.Headers.Add("X-MFA-Setup-Token", setupHeader);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return client.SendAsync(request);
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return text.Length == 0 ? null
            : JsonDocument.Parse(text).RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
    }

    private async Task<List<MfaCredential>> CredentialsAsync()
        => (await _factory.MfaStore.GetCredentialsAsync(_user.Id)).ToList();

    [Theory]
    [InlineData("totp/setup")]
    [InlineData("webauthn/setup")]
    [InlineData("recovery/generate")]
    [InlineData("credentials")]
    public async Task WithAnActiveFactor_ASessionWithoutOne_CannotChangeFactors(string route)
    {
        await SeedAsync();
        var client = await PasswordSessionAsync();
        var (credentialId, _) = await AddActiveTotpAsync();

        var response = route == "credentials"
            ? await client.DeleteAsync($"/api/auth/mfa/credentials/{credentialId}")
            : await client.PostAsync($"/api/auth/mfa/{route}", null);

        Assert.Equal((HttpStatusCode.Forbidden, "mfa_required"), (response.StatusCode, await ErrorAsync(response)));
        Assert.Equal([credentialId], (await CredentialsAsync()).Select(c => c.Id));
    }

    [Fact]
    public async Task WithAnActiveFactor_AnEnrolmentBegunEarlier_CannotBeConfirmedWithoutOne()
    {
        await SeedAsync();
        var client = await PasswordSessionAsync();
        var (setupToken, secret) = await BeginTotpAsync(client);
        var (credentialId, _) = await AddActiveTotpAsync();

        var response = await ConfirmTotpAsync(client, setupToken, secret);

        Assert.Equal((HttpStatusCode.Forbidden, "mfa_required"), (response.StatusCode, await ErrorAsync(response)));
        Assert.DoesNotContain(await CredentialsAsync(),
            c => c.Id != credentialId && c.Name == "Authenticator app");
    }

    [Fact]
    public async Task WithAnActiveFactor_ASessionThatProvedIt_CanChangeFactors()
    {
        await SeedAsync();
        var (credentialId, secret) = await AddActiveTotpAsync();
        var client = CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        var challengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        (await client.PostAsJsonAsync("/api/auth/mfa/verify",
            new { challengeId, method = "totp", code = Totp.GenerateCode(secret) })).EnsureSuccessStatusCode();

        (await client.PostAsync("/api/auth/mfa/recovery/generate", null)).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/auth/mfa/credentials/{credentialId}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task WithOnlyAnUnusedRecoveryCode_ASessionWithoutAFactor_CannotEnrol()
    {
        await SeedAsync();
        var client = await PasswordSessionAsync();
        var (_, credentials) = _factory.Services.GetRequiredService<RecoveryCodeService>().Generate(_user.Id);
        await _factory.MfaStore.CreateCredentialAsync(credentials[0]);
        var stored = (await _factory.UserStore.GetAsync(_user.Id))!;
        stored.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(stored);

        var response = await client.PostAsync("/api/auth/mfa/totp/setup", null);

        Assert.Equal((HttpStatusCode.Forbidden, "mfa_required"), (response.StatusCode, await ErrorAsync(response)));
    }

    [Fact]
    public async Task WithAFactorThatLoginDoesNotAskFor_APasswordSessionCanStillRemoveIt()
    {
        // A stored credential on an account with multi-factor switched off is never asked for at sign-in,
        // so no session could prove it.
        await SeedAsync();
        var (credentialId, _) = await AddActiveTotpAsync();
        var stored = (await _factory.UserStore.GetAsync(_user.Id))!;
        stored.MfaEnabled = false;
        await _factory.UserStore.UpdateAsync(stored);

        var client = await PasswordSessionAsync();

        (await client.DeleteAsync($"/api/auth/mfa/credentials/{credentialId}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task RemovingTheAuthenticatorApp_WithAPasskeySetupAbandoned_TurnsMultiFactorOff()
    {
        await SeedAsync();
        var (credentialId, secret) = await AddActiveTotpAsync();
        var client = CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        var challengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        (await client.PostAsJsonAsync("/api/auth/mfa/verify",
            new { challengeId, method = "totp", code = Totp.GenerateCode(secret) })).EnsureSuccessStatusCode();
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = _user.Id,
            Type = MfaCredentialType.WebAuthn,
            Name = MfaSetupEndpoints.PendingWebAuthnName,
            PublicKeyJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        (await client.DeleteAsync($"/api/auth/mfa/credentials/{credentialId}")).EnsureSuccessStatusCode();

        Assert.False((await _factory.UserStore.GetAsync(_user.Id))!.MfaEnabled);
    }

    [Fact]
    public async Task WithMultiFactorOnButNoCredential_APasswordSessionCanEnrol()
    {
        await SeedAsync();
        var client = await PasswordSessionAsync();
        var stored = (await _factory.UserStore.GetAsync(_user.Id))!;
        stored.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(stored);

        var (setupToken, secret) = await BeginTotpAsync(client);

        (await ConfirmTotpAsync(client, setupToken, secret)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task EnrollingTheFirstFactor_KeepsTheEnrollingSession_AndMarksItAsProved()
    {
        await SeedAsync();
        var client = await PasswordSessionAsync();
        var stampBefore = (await _factory.UserStore.GetAsync(_user.Id))!.SecurityStamp;

        // The first request after login renews the cookie with a new expiry, so the ticket to compare against
        // is the one the setup response leaves.
        var setup = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        setup.EnsureSuccessStatusCode();
        var before = Ticket(setup)!;
        var setupToken = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var secret = Convert.FromBase64String(
            (await _factory.MfaStore.GetCredentialAsync(_user.Id, setupToken))!.SecretProtected!);
        var confirm = await ConfirmTotpAsync(client, setupToken, secret);
        confirm.EnsureSuccessStatusCode();

        var stampAfter = (await _factory.UserStore.GetAsync(_user.Id))!.SecurityStamp;
        Assert.NotEqual(stampBefore, stampAfter);
        var after = Ticket(confirm);
        Assert.NotNull(after);
        Assert.Equal("true", after.Principal.FindFirst(CookieSignInHelper.MfaAuthenticatedClaim)?.Value);
        Assert.Equal(stampAfter, after.Principal.FindFirst("security_stamp")?.Value);
        foreach (var claim in new[] { "sub", "sid", CookieSignInHelper.AuthTimeClaim })
            Assert.Equal(before.Principal.FindFirst(claim)!.Value, after.Principal.FindFirst(claim)!.Value);
        Assert.Equal(
            CookieSignInHelper.SessionStartedAt(before.Properties), CookieSignInHelper.SessionStartedAt(after.Properties));
        Assert.Equal(before.Properties.ExpiresUtc, after.Properties.ExpiresUtc);

        (await client.PostAsync("/api/auth/mfa/recovery/generate", null)).EnsureSuccessStatusCode();
        (await client.PostAsync("/api/auth/mfa/webauthn/setup", null)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task EnrollingTheFirstFactor_EndsTheOtherSessions()
    {
        await SeedAsync();
        var other = await PasswordSessionAsync();
        var client = await PasswordSessionAsync();
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/auth/mfa/status")).StatusCode);

        var (setupToken, secret) = await BeginTotpAsync(client);
        (await ConfirmTotpAsync(client, setupToken, secret)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/auth/mfa/status")).StatusCode);
    }

    [Fact]
    public async Task AForcedEnrolment_SignsInOnTheNewStamp_AndCanCarryOnEnrolling()
    {
        await SeedAsync();
        var client = CreateClient();
        var token = await PasswordStepRequiringEnrolmentAsync(client);
        var stampBefore = (await _factory.UserStore.GetAsync(_user.Id))!.SecurityStamp;

        var (setupToken, secret) = await BeginTotpAsync(client, token);
        var confirm = await ConfirmTotpAsync(client, setupToken, secret, token);
        confirm.EnsureSuccessStatusCode();

        var stampAfter = (await _factory.UserStore.GetAsync(_user.Id))!.SecurityStamp;
        Assert.NotEqual(stampBefore, stampAfter);
        Assert.Equal(stampAfter, Ticket(confirm)!.Principal.FindFirst("security_stamp")?.Value);
        (await client.PostAsync("/api/auth/mfa/recovery/generate", null)).EnsureSuccessStatusCode();
        (await client.PostAsync("/api/auth/mfa/webauthn/setup", null)).EnsureSuccessStatusCode();
    }

    private AuthenticationTicket? Ticket(HttpResponseMessage response) => SessionTickets.Read(_factory, response);

    [Fact]
    public async Task EnrollingBeforeVerifying_EndsTheVerificationLink_AndAPasswordResetStillConfirmsTheAddress()
    {
        const string email = "unverified@example.com";
        _factory.TenantContext.RequireConfirmedEmailForLogin = false;
        await _factory.SeedTestDataAsync();
        var client = CreateClient();
        (await client.PostAsJsonAsync("/api/auth/register", new { email, password = Password }))
            .EnsureSuccessStatusCode();
        var verification = QueryValue(_factory.EmailService.SentEmails.Single(e => e.Type == "verification").CallbackUrl, "token");
        (await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password })).EnsureSuccessStatusCode();
        _user = (await Users.FindByEmailAsync(email))!;
        var (setupToken, secret) = await BeginTotpAsync(client);
        (await ConfirmTotpAsync(client, setupToken, secret)).EnsureSuccessStatusCode();

        var link = await CreateClient().PostAsJsonAsync("/api/auth/confirm-email", new { token = verification });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_token"), (link.StatusCode, await ErrorAsync(link)));
        Assert.False((await Users.GetAsync(_user.Id))!.EmailConfirmed);

        var anonymous = CreateClient();
        (await anonymous.PostAsJsonAsync("/api/auth/forgot-password", new { email })).EnsureSuccessStatusCode();
        var reset = QueryValue(_factory.EmailService.SentEmails.Single(e => e.Type == "password_reset").CallbackUrl, "p");
        (await anonymous.PostAsJsonAsync("/api/auth/reset-password", new { token = reset, newPassword = "Another1234!" }))
            .EnsureSuccessStatusCode();

        Assert.True((await Users.GetAsync(_user.Id))!.EmailConfirmed);
        var login = await anonymous.PostAsJsonAsync("/api/auth/login", new { email, password = "Another1234!" });
        login.EnsureSuccessStatusCode();
        Assert.True((await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaRequired").GetBoolean());
        Assert.Null(Ticket(login));
    }

    private static string QueryValue(string url, string name)
        => System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)[name]!;

    // ----- Flows begun before the account's security stamp changed -----

    private async Task<string> PasswordStepRequiringEnrolmentAsync(HttpClient client)
    {
        var oauthClient = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        oauthClient.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(oauthClient);

        var login = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = Email, password = Password });
        login.EnsureSuccessStatusCode();
        return (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
    }

    /// <summary>What a password change, or a federated sign-in adopting the account, leaves behind.</summary>
    private async Task RotateStampAndRemovePasswordAsync()
    {
        var stored = (await _factory.UserStore.GetAsync(_user.Id))!;
        stored.SecurityStamp = Guid.NewGuid().ToString("N");
        stored.PasswordHash = null;
        await _factory.UserStore.UpdateAsync(stored);
    }

    [Fact]
    public async Task ASetupToken_IsRefusedOnceTheStampHasChanged()
    {
        await SeedAsync();
        var client = CreateClient();
        var token = await PasswordStepRequiringEnrolmentAsync(client);
        await RotateStampAndRemovePasswordAsync();

        var setup = await SendAsync(client, HttpMethod.Post, "/api/auth/mfa/totp/setup", token);

        Assert.Equal(HttpStatusCode.Unauthorized, setup.StatusCode);
        Assert.Empty(await CredentialsAsync());
    }

    [Fact]
    public async Task AnEnrolmentBegunWithASetupToken_CannotFinishOnceTheStampHasChanged()
    {
        await SeedAsync();
        var client = CreateClient();
        var token = await PasswordStepRequiringEnrolmentAsync(client);
        var (setupToken, secret) = await BeginTotpAsync(client, token);
        await RotateStampAndRemovePasswordAsync();

        var confirm = await ConfirmTotpAsync(client, setupToken, secret, token);

        Assert.Equal(HttpStatusCode.Unauthorized, confirm.StatusCode);
        Assert.Null(Ticket(confirm));
        Assert.False((await _factory.UserStore.GetAsync(_user.Id))!.MfaEnabled);
    }

    [Fact]
    public async Task AnEnrolmentBegunInASession_CannotFinishOnceTheStampHasChanged()
    {
        await SeedAsync();
        var client = await PasswordSessionAsync();
        var (setupToken, secret) = await BeginTotpAsync(client);
        await RotateStampAndRemovePasswordAsync();

        var confirm = await ConfirmTotpAsync(client, setupToken, secret);

        Assert.Equal(HttpStatusCode.Unauthorized, confirm.StatusCode);
        Assert.Null(Ticket(confirm));
        Assert.False((await _factory.UserStore.GetAsync(_user.Id))!.MfaEnabled);
    }

    [Fact]
    public async Task AVerificationChallenge_IsRefusedOnceTheStampHasChanged()
    {
        await SeedAsync();
        var (_, secret) = await AddActiveTotpAsync();
        var client = CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        var challengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        await RotateStampAndRemovePasswordAsync();

        var verify = await client.PostAsJsonAsync("/api/auth/mfa/verify",
            new { challengeId, method = "totp", code = Totp.GenerateCode(secret) });

        Assert.Equal((HttpStatusCode.BadRequest, "invalid_challenge"), (verify.StatusCode, await ErrorAsync(verify)));
        Assert.Null(Ticket(verify));
    }

    [Fact]
    public async Task AChallengeStoredWithoutAStamp_IsAcceptedUntilItExpires()
    {
        await SeedAsync();
        var (_, secret) = await AddActiveTotpAsync();
        var client = CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        var challengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString()!;

        var challenge = (await _factory.MfaStore.GetChallengeAsync(challengeId))!;
        Assert.NotNull(challenge.SecurityStamp);
        challenge.SecurityStamp = null;
        await _factory.MfaStore.StoreChallengeAsync(challenge);

        (await client.PostAsJsonAsync("/api/auth/mfa/verify",
            new { challengeId, method = "totp", code = Totp.GenerateCode(secret) })).EnsureSuccessStatusCode();
    }
}

internal static class ChallengeStampScenario
{
    public static async Task RunAsync(IMfaStore store)
    {
        var id = Guid.NewGuid().ToString("N");
        await store.StoreChallengeAsync(new MfaChallenge
        {
            ChallengeId = id, UserId = "u1", SecurityStamp = "stamp-1",
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        });

        Assert.Equal("stamp-1", (await store.GetChallengeAsync(id))!.SecurityStamp);
        Assert.Equal("stamp-1", (await store.ConsumeChallengeAsync(id))!.SecurityStamp);
    }
}

[Collection("Azurite")]
public class TableChallengeStampTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task AChallenge_KeepsItsStamp()
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        var prefix = $"cs{Guid.NewGuid():N}"[..16];
        TableClient T(string name)
        {
            var table = service.GetTableClient(prefix + name);
            table.CreateIfNotExists();
            return table;
        }

        await ChallengeStampScenario.RunAsync(new TableMfaStore(
            T("Credentials"), T("Challenges"), T("WebAuthn"), EnvPartitioner.Live));
    }
}

public class SqlChallengeStampTests
{
    [Fact]
    public async Task AChallenge_KeepsItsStamp()
    {
        await using var source = SqlTestSource.Sqlite();
        var t = await source.EnsureTablesAsync(["MfaCredentials", "MfaChallenges", "MfaWebAuthnIndex"]);

        await ChallengeStampScenario.RunAsync(new SqlMfaStore(
            t["MfaCredentials"], t["MfaChallenges"], t["MfaWebAuthnIndex"], EnvPartitioner.Live));
    }
}

[Collection("Dynamo")]
public class DynamoChallengeStampTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task AChallenge_KeepsItsStamp()
    {
        var db = dynamo.CreateClient();
        var prefix = $"cs{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        await ChallengeStampScenario.RunAsync(new DynamoMfaStore(
            await T("Credentials"), await T("Challenges"), await T("WebAuthn"), EnvPartitioner.Live));
    }
}
