using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Fido2NetLib;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// The failed-login count is shared by the password step and the second-factor step, so it is cleared only
/// when a sign-in completes. Each case runs with all three kinds of second factor enrolled.
/// </summary>
public sealed class FailedCountAcrossMfaTests : IAsyncDisposable
{
    private const string RpId = "test.authagonal.local";
    private const string Origin = "https://test.authagonal.local";
    private const string Email = "test@example.com";
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new()
    {
        ConfigureAuthOptions = o => o.WebAuthnAllowedHosts = [RpId],
    };

    private readonly VirtualAuthenticator _passkey = new(RpId, Origin);
    private byte[] _totpSecret = [];
    private string[] _recoveryCodes = [];
    private AuthUser _user = null!;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private HttpClient CreateClient()
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        client.BaseAddress = new Uri(Origin + "/");
        return client;
    }

    private IUserStore Users => _factory.UserStore;

    private TotpService Totp => _factory.Services.GetRequiredService<TotpService>();

    private async Task<int> FailedCountAsync()
        => (await _factory.UserStore.GetAsync(_user.Id))!.AccessFailedCount;

    private async Task EnrolAllFactorsAsync()
    {
        await _factory.SeedTestDataAsync();
        _user = await _factory.SeedTestUserAsync(Email, Password);
        _user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(_user);

        _totpSecret = Totp.GenerateSecret();
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = _user.Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(_totpSecret),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        var (codes, credentials) = _factory.Services.GetRequiredService<RecoveryCodeService>().Generate(_user.Id);
        foreach (var credential in credentials)
            await _factory.MfaStore.CreateCredentialAsync(credential);
        _recoveryCodes = codes;

        // Signing in with a recovery code leaves every TOTP step unused for the test itself.
        var client = CreateClient();
        var (challengeId, _) = await PasswordStepAsync(client);
        (await VerifyAsync(client, new { challengeId, method = "recovery", code = _recoveryCodes[^1] }))
            .EnsureSuccessStatusCode();

        var setup = await client.PostAsync("/api/auth/mfa/webauthn/setup", null);
        setup.EnsureSuccessStatusCode();
        var setupJson = await setup.Content.ReadFromJsonAsync<JsonElement>();
        var options = CredentialCreateOptions.FromJson(setupJson.GetProperty("options").GetRawText());
        (await client.PostAsJsonAsync("/api/auth/mfa/webauthn/confirm", new
        {
            setupToken = setupJson.GetProperty("setupToken").GetString(),
            attestationResponse = JsonSerializer.Serialize(_passkey.Attestation(options.Challenge)),
        })).EnsureSuccessStatusCode();
    }

    private static async Task<(string ChallengeId, JsonElement Body)> PasswordStepAsync(HttpClient client)
    {
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        login.EnsureSuccessStatusCode();
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("challengeId").GetString()!, body);
    }

    private static Task<HttpResponseMessage> VerifyAsync(HttpClient client, object request)
        => client.PostAsJsonAsync("/api/auth/mfa/verify", request);

    private object Answer(string method, string challengeId, JsonElement login, bool right)
    {
        if (method == "totp")
            return new { challengeId, method, code = right ? Totp.GenerateCode(_totpSecret) : "000000x" };
        if (method == "recovery")
            return new { challengeId, method, code = right ? _recoveryCodes[0] : "NOT-A-CODE" };

        var options = AssertionOptions.FromJson(login.GetProperty("webAuthn").GetRawText());
        var signed = right ? options.Challenge : RandomNumberGenerator.GetBytes(32);
        return new { challengeId, method, assertion = JsonSerializer.Serialize(_passkey.Assertion(signed, signCount: 5)) };
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("recovery")]
    [InlineData("webauthn")]
    public async Task WrongSecondFactorsAcrossSeveralSignIns_LockTheAccount(string method)
    {
        await EnrolAllFactorsAsync();
        var client = CreateClient();

        var (challengeId, login) = await PasswordStepAsync(client);
        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await VerifyAsync(client, Answer(method, challengeId, login, right: false))).StatusCode);

        (challengeId, login) = await PasswordStepAsync(client);
        var fifth = await VerifyAsync(client, Answer(method, challengeId, login, right: false));

        Assert.Equal(HttpStatusCode.Locked, fifth.StatusCode);
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("recovery")]
    [InlineData("webauthn")]
    public async Task TheCount_IsClearedOnlyOnceTheSecondFactorIsAccepted(string method)
    {
        await EnrolAllFactorsAsync();
        for (var i = 0; i < 3; i++)
            await Users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10));
        var client = CreateClient();

        var (challengeId, login) = await PasswordStepAsync(client);
        Assert.Equal(3, await FailedCountAsync());

        (await VerifyAsync(client, Answer(method, challengeId, login, right: true))).EnsureSuccessStatusCode();
        Assert.Equal(0, await FailedCountAsync());
    }

    [Fact]
    public async Task APasskeySignIn_ClearsTheCount()
    {
        await EnrolAllFactorsAsync();
        var client = CreateClient();
        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = "wrong" })).StatusCode);

        await PasskeySignInAsync(CreateClient());
        var (challengeId, login) = await PasswordStepAsync(client);
        var mistyped = await VerifyAsync(client, Answer("totp", challengeId, login, right: false));

        Assert.Equal(HttpStatusCode.Unauthorized, mistyped.StatusCode);
        Assert.Equal(1, await FailedCountAsync());
        Assert.Null((await _factory.UserStore.GetAsync(_user.Id))!.LockoutEnd);
    }

    private async Task PasskeySignInAsync(HttpClient client)
    {
        var begin = await client.PostAsync("/api/auth/mfa/passwordless/begin", null);
        begin.EnsureSuccessStatusCode();
        var json = await begin.Content.ReadFromJsonAsync<JsonElement>();
        var options = AssertionOptions.FromJson(json.GetProperty("options").GetRawText());

        (await client.PostAsJsonAsync("/api/auth/mfa/passwordless/complete", new
        {
            challengeId = json.GetProperty("challengeId").GetString(),
            assertion = JsonSerializer.Serialize(_passkey.Assertion(
                options.Challenge, signCount: 1, userHandle: Encoding.UTF8.GetBytes(_user.Id))),
        })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task ALockedAccount_IsRefusedAtTheSecondFactorStep()
    {
        await EnrolAllFactorsAsync();
        var client = CreateClient();
        var (challengeId, login) = await PasswordStepAsync(client);
        for (var i = 0; i < 5; i++)
            await Users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10));

        var verify = await VerifyAsync(client, Answer("totp", challengeId, login, right: true));

        Assert.Equal(HttpStatusCode.Locked, verify.StatusCode);
    }

    /// <summary>A password sign-in that policy sends to enrolment first: the setup token, not yet used.</summary>
    private async Task<(HttpClient Client, string CredentialId, string Code)> BeginForcedEnrolmentAsync()
    {
        await _factory.SeedTestDataAsync();
        var oauthClient = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        oauthClient.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(oauthClient);
        _user = await _factory.SeedTestUserAsync(Email, Password);

        var client = CreateClient();
        var login = await client.PostAsJsonAsync(
            $"/api/auth/login?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}",
            new { email = Email, password = Password });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString();
        client.DefaultRequestHeaders.Add("X-MFA-Setup-Token", token);

        var setup = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        setup.EnsureSuccessStatusCode();
        var credentialId = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var credential = await _factory.MfaStore.GetCredentialAsync(_user.Id, credentialId);
        return (client, credentialId, Totp.GenerateCode(Convert.FromBase64String(credential!.SecretProtected!)));
    }

    [Fact]
    public async Task CompletingForcedEnrolment_ClearsTheCount()
    {
        var (client, credentialId, code) = await BeginForcedEnrolmentAsync();
        await Users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10));

        (await client.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new { setupToken = credentialId, code }))
            .EnsureSuccessStatusCode();

        Assert.Equal(0, await FailedCountAsync());
    }

    [Fact]
    public async Task ALockedAccount_CannotCompleteForcedEnrolment()
    {
        var (client, credentialId, code) = await BeginForcedEnrolmentAsync();
        for (var i = 0; i < 5; i++)
            await Users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10));

        var confirm = await client.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new { setupToken = credentialId, code });

        Assert.Equal(HttpStatusCode.Locked, confirm.StatusCode);
        Assert.True((await _factory.UserStore.GetAsync(_user.Id))!.LockoutEnd > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task WithoutASecondFactor_ThePasswordSignInClearsTheCount()
    {
        await _factory.SeedTestDataAsync();
        _user = await _factory.SeedTestUserAsync(Email, Password);
        for (var i = 0; i < 3; i++)
            await Users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10));

        var login = await CreateClient().PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });

        login.EnsureSuccessStatusCode();
        Assert.Equal(0, await FailedCountAsync());
    }

    [Fact]
    public async Task WithASecondFactorPending_AnOldPasswordHashIsStillUpgraded()
    {
        await EnrolAllFactorsAsync();
        var user = (await _factory.UserStore.GetAsync(_user.Id))!;
        var oldHash = BCrypt.Net.BCrypt.HashPassword(Password);
        user.PasswordHash = oldHash;
        await _factory.UserStore.UpdateAsync(user);
        await Users.RecordFailedLoginAsync(_user.Id, 5, TimeSpan.FromMinutes(10));

        await PasswordStepAsync(CreateClient());

        Assert.NotEqual(oldHash, (await _factory.UserStore.GetAsync(_user.Id))!.PasswordHash);
        Assert.Equal(1, await FailedCountAsync());
    }
}

/// <summary>Storing a rehashed password on each provider leaves the failed-login count as it was.</summary>
internal static class PasswordRehashScenario
{
    public static async Task RunAsync(IUserStore store)
    {
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"), Email = "rehash@example.com", NormalizedEmail = "REHASH@EXAMPLE.COM",
            PasswordHash = "old", LockoutEnabled = true, CreatedAt = DateTimeOffset.UtcNow,
        };
        await store.CreateAsync(user);
        await store.RecordFailedLoginAsync(user.Id, 5, TimeSpan.FromMinutes(10));
        await store.RecordFailedLoginAsync(user.Id, 5, TimeSpan.FromMinutes(10));

        await store.RecordPasswordRehashAsync(user.Id, "old", "new");

        var stored = (await store.GetAsync(user.Id))!;
        Assert.Equal("new", stored.PasswordHash);
        Assert.Equal(2, stored.AccessFailedCount);
    }
}

[Collection("Azurite")]
public class TablePasswordRehashTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task Rehash_LeavesTheFailedCount()
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        var prefix = $"rh{Guid.NewGuid():N}"[..16];
        TableClient T(string name)
        {
            var table = service.GetTableClient(prefix + name);
            table.CreateIfNotExists();
            return table;
        }

        await PasswordRehashScenario.RunAsync(new TableUserStore(
            T("Users"), T("Emails"), T("Logins"), T("ExtIds"), T("First"), T("Last"), EnvPartitioner.Live));
    }
}

public class SqlPasswordRehashTests
{
    [Fact]
    public async Task Rehash_LeavesTheFailedCount()
    {
        await using var source = SqlTestSource.Sqlite();
        var t = await source.EnsureTablesAsync([
            "Users", "UserEmails", "UserLogins", "UserExternalIds", "UserFirstNames", "UserLastNames"]);

        await PasswordRehashScenario.RunAsync(new SqlUserStore(t["Users"], t["UserEmails"], t["UserLogins"],
            t["UserExternalIds"], t["UserFirstNames"], t["UserLastNames"], EnvPartitioner.Live));
    }
}

[Collection("Dynamo")]
public class DynamoPasswordRehashTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task Rehash_LeavesTheFailedCount()
    {
        var db = dynamo.CreateClient();
        var prefix = $"rh{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        await PasswordRehashScenario.RunAsync(new DynamoUserStore(await T("Users"), await T("Emails"),
            await T("Logins"), await T("ExtIds"), await T("FirstNames"), await T("LastNames"), EnvPartitioner.Live));
    }
}
