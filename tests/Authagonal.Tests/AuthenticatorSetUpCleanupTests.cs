using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>Which authenticator set-ups an account keeps, and when one is confirmed.</summary>
public sealed class AuthenticatorSetUpCleanupTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private readonly List<string> _activations = [];
    private string _userId = "";

    public async Task InitializeAsync()
    {
        _factory.MfaStoreDecorator = inner => Intercept<IMfaStore>.Around(inner, (method, args, call) =>
        {
            if (method.Name == nameof(IMfaStore.TryActivateCredentialAsync))
                _activations.Add((string)args[1]!);
            return call();
        });
        _factory.CreateClient().Dispose();
        await _factory.SeedTestDataAsync();
        _userId = (await _factory.SeedTestUserAsync()).Id;
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<(HttpClient Client, JsonElement Login)> LoginAsync(string returnUrl = "")
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync("/api/auth/login" + returnUrl,
            new { email = "test@example.com", password = "Test1234!" });
        response.EnsureSuccessStatusCode();
        return (client, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static async Task<string> SetUpAsync(HttpClient client)
    {
        var response = await client.PostAsync("/api/auth/mfa/totp/setup", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
    }

    private async Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string setupToken)
    {
        var credential = await _factory.MfaStore.GetCredentialAsync(_userId, setupToken);
        Assert.NotNull(credential);
        var code = _factory.Services.GetRequiredService<TotpService>()
            .GenerateCode(Convert.FromBase64String(credential.SecretProtected!));
        return await client.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new { setupToken, code });
    }

    private async Task<List<MfaCredential>> AuthenticatorsAsync() =>
        (await _factory.MfaStore.GetCredentialsAsync(_userId)).Where(c => c.Type == MfaCredentialType.Totp).ToList();

    [Fact]
    public async Task ARefusedSetUp_LeavesTheLastQrCodeUsable()
    {
        var relyingParty = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        relyingParty.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(relyingParty);
        // Marked for multi-factor with no factor on file: every set-up replaces the one before it.
        var user = (await _factory.UserStore.GetAsync(_userId))!;
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);
        var (client, login) = await LoginAsync($"?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}");
        client.DefaultRequestHeaders.Add("X-MFA-Setup-Token", login.GetProperty("setupToken").GetString());

        var last = "";
        for (var i = 0; i < 10; i++)
            last = await SetUpAsync(client);
        var refused = await client.PostAsync("/api/auth/mfa/totp/setup", null);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        (await ConfirmAsync(client, last)).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetUpsFromASessionAndWithASetupToken_AreCountedApart(bool tokenFirst)
    {
        var relyingParty = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        relyingParty.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(relyingParty);
        var (session, _) = await LoginAsync();
        var (holder, login) = await LoginAsync($"?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}");
        holder.DefaultRequestHeaders.Add("X-MFA-Setup-Token", login.GetProperty("setupToken").GetString());

        foreach (var caller in tokenFirst ? new[] { holder, session } : [session, holder])
        {
            for (var i = 0; i < 10; i++)
                await SetUpAsync(caller);
            var refused = await caller.PostAsync("/api/auth/mfa/totp/setup", null);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        }
    }

    [Fact]
    public async Task ConfirmsFromASession_DoNotUseUpTheSetupTokensConfirms()
    {
        var relyingParty = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        relyingParty.MfaPolicy = MfaPolicy.Required;
        await _factory.ClientStore.UpsertAsync(relyingParty);
        var (session, _) = await LoginAsync();
        var (holder, login) = await LoginAsync($"?returnUrl=/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}");
        holder.DefaultRequestHeaders.Add("X-MFA-Setup-Token", login.GetProperty("setupToken").GetString());

        var theirs = await SetUpAsync(session);
        Task<HttpResponseMessage> GuessAsync() =>
            session.PostAsJsonAsync("/api/auth/mfa/totp/confirm", new { setupToken = theirs, code = "000000x" });
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await GuessAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GuessAsync()).StatusCode);

        var confirmed = await ConfirmAsync(holder, await SetUpAsync(holder));

        Assert.True(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ConfirmingAFirstAuthenticator_RemovesTheUnfinishedOnes()
    {
        var (client, _) = await LoginAsync();
        await SetUpAsync(client);
        var second = await SetUpAsync(client);

        (await ConfirmAsync(client, second)).EnsureSuccessStatusCode();

        var kept = Assert.Single(await AuthenticatorsAsync());
        Assert.Equal(second, kept.Id);
        Assert.True(MfaSetupEndpoints.IsConfirmed(kept));
    }

    [Fact]
    public async Task ConfirmingAnAuthenticatorBesideAPasskey_RemovesTheUnfinishedOnes()
    {
        var (client, _) = await LoginAsync();
        (await ConfirmAsync(client, await SetUpAsync(client))).EnsureSuccessStatusCode();
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = "passkey-1",
            UserId = _userId,
            Type = MfaCredentialType.WebAuthn,
            Name = "Passkey",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        foreach (var authenticator in await AuthenticatorsAsync())
            await _factory.MfaStore.DeleteCredentialAsync(_userId, authenticator.Id);
        await SetUpAsync(client);
        var second = await SetUpAsync(client);

        (await ConfirmAsync(client, second)).EnsureSuccessStatusCode();

        Assert.Equal(second, Assert.Single(await AuthenticatorsAsync()).Id);
    }

    [Fact]
    public async Task ASecondAuthenticator_IsNeverActivated()
    {
        var (client, _) = await LoginAsync();
        (await ConfirmAsync(client, await SetUpAsync(client))).EnsureSuccessStatusCode();
        // A set-up begun elsewhere that this confirmation did not see.
        var other = new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = _userId,
            Type = MfaCredentialType.Totp,
            Name = MfaSetupEndpoints.PendingTotpName,
            SecretProtected = (await AuthenticatorsAsync())[0].SecretProtected,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _factory.MfaStore.CreateCredentialAsync(other);
        _activations.Clear();

        var response = await ConfirmAsync(client, other.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("totp_already_enrolled",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Empty(_activations);
    }
}
