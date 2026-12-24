using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A request that is still in flight when its user is deleted, driven through the HTTP API. The write tests
/// run over the real Azure Table user store, with a cipher that parks in <c>ProtectAsync</c>, which the write
/// reaches between its read and its conditional replace.
/// </summary>
[Collection("Azurite")]
public sealed class UserWriteAfterDeleteHttpTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task SetPassword_InFlightWhenTheUserIsDeleted_Answers404_AndTheUserStaysGone()
    {
        var cipher = new GatedCipher();
        var store = AzureStores.UserStore(azurite.ConnectionString, $"wad{Guid.NewGuid():N}", cipher);
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton<IUserStore>(store),
        };
        await factory.SeedTestDataAsync();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));

        await store.CreateAsync(new AuthUser
        {
            Id = "u1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST",
            IsActive = true, SecurityStamp = "stamp-v1", CreatedAt = DateTimeOffset.UtcNow,
        });

        cipher.Gate.Arm();
        var setPassword = client.PostAsJsonAsync("/api/v1/profile/u1/set-password", new { password = "N3w-Passw0rd!x" });
        await cipher.Gate.WaitUntilReachedAsync();
        var delete = await client.DeleteAsync("/api/v1/profile/u1");
        cipher.Gate.Release();
        var written = await setPassword.WaitAsync(TimeSpan.FromSeconds(30));
        var read = await client.GetAsync("/api/v1/profile/u1");

        Console.WriteLine($"SURFACE65: DELETE={(int)delete.StatusCode} set-password={(int)written.StatusCode} " +
                          $"body={await written.Content.ReadAsStringAsync()} GET-after={(int)read.StatusCode}");
        Assert.Equal(HttpStatusCode.NotFound, written.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
    }

    [Fact]
    public async Task ScimPut_InFlightWhenTheUserIsDeleted_AnswersAScim404()
    {
        var cipher = new GatedCipher();
        var store = AzureStores.UserStore(azurite.ConnectionString, $"wad{Guid.NewGuid():N}", cipher);
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton<IUserStore>(store),
        };
        await factory.SeedTestDataAsync();
        var (clientId, rawToken) = await factory.SeedScimClientAsync();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);

        await store.CreateAsync(new AuthUser
        {
            Id = "u1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", IsActive = true,
            SecurityStamp = "stamp-v1", ScimProvisionedByClientId = clientId, CreatedAt = DateTimeOffset.UtcNow,
        });

        cipher.Gate.Arm();
        var put = client.PutAsJsonAsync("/scim/v2/Users/u1", new
        {
            schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
            userName = "ada@acme.test",
            active = true,
        });
        await cipher.Gate.WaitUntilReachedAsync();
        await store.DeleteAsync("u1");
        cipher.Gate.Release();
        var written = await put.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(HttpStatusCode.NotFound, written.StatusCode);
        Assert.Equal("application/scim+json", written.Content.Headers.ContentType?.MediaType);
        var error = await written.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("404", error.GetProperty("status").GetString());
        Assert.Null(await store.GetAsync("u1"));
    }

    private sealed class ConfirmationsHook : IAuthHook
    {
        public List<string> Confirmed { get; } = [];

        public Task OnUserAuthenticatedAsync(string userId, string email, string method, string? clientId = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnUserCreatedAsync(string userId, string email, string createdVia, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnLoginFailedAsync(string email, string reason, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnTokenIssuedAsync(string? subjectId, string clientId, string grantType, CancellationToken ct = default) => Task.CompletedTask;
        public Task<MfaPolicy> ResolveMfaPolicyAsync(string userId, string email, MfaPolicy clientPolicy, string clientId, CancellationToken ct = default) => Task.FromResult(clientPolicy);
        public Task OnMfaVerifiedAsync(string userId, string email, string mfaMethod, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnUserUpdatedAsync(string userId, string email, string updatedVia, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnUserDeletedAsync(string userId, string email, string deletedVia, CancellationToken ct = default) => Task.CompletedTask;
        public Task OnEmailConfirmedAsync(string userId, string email, CancellationToken ct = default)
        {
            Confirmed.Add(userId);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A confirmation link for a user who is deleted just before the handler's write. <paramref name="claim"/> is a
    /// password staged by a passwordless-account claim, which the link then has to name.
    /// </summary>
    private static async Task<(AuthagonalTestFactory Factory, ConfirmationsHook Hook, string Token)> ConfirmationOfADoomedUserAsync(
        string? claim = null)
    {
        var hook = new ConfirmationsHook();
        var factory = new AuthagonalTestFactory();
        factory.OverrideStores = services =>
        {
            services.AddSingleton(DeletedBeforeUpdate.Wrap(factory.UserStore, "u1"));
            services.AddSingleton<IAuthHook>(hook);
        };
        await factory.SeedTestDataAsync();
        await factory.UserStore.CreateAsync(new AuthUser
        {
            Id = "u1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", IsActive = true,
            SecurityStamp = "stamp-v1", PendingPasswordHash = claim, CreatedAt = DateTimeOffset.UtcNow,
        });

        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var bound = claim is null ? "" : "||pc=" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(claim))).ToLowerInvariant()[..16];
        return (factory, hook, Convert.ToBase64String(Encoding.UTF8.GetBytes($"stamp-v1||ada@acme.test||{expires}{bound}")));
    }

    private static FormUrlEncodedContent Form(string token) =>
        new([new KeyValuePair<string, string>("token", token)]);

    [Fact]
    public async Task ConfirmEmail_FromThePage_UserDeletedBeforeTheWrite_RedirectsWithInvalidToken()
    {
        var (factory, hook, token) = await ConfirmationOfADoomedUserAsync();
        await using var _ = factory;
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.PostAsync("/api/auth/confirm-email", Form(token));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("error=invalid_token", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Empty(hook.Confirmed);
        Assert.Null(await factory.UserStore.GetAsync("u1"));
    }

    [Fact]
    public async Task ConfirmEmail_AsJson_UserDeletedBeforeTheWrite_AnswersInvalidToken()
    {
        var (factory, hook, token) = await ConfirmationOfADoomedUserAsync();
        await using var _ = factory;
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.PostAsJsonAsync("/api/auth/confirm-email", new { token });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_token", error.GetProperty("error").GetString());
        Assert.Empty(hook.Confirmed);
    }

    [Fact]
    public async Task ConfirmEmail_ClaimRefused_UserDeletedBeforeTheCleanUp_StillRedirectsWithTheRefusal()
    {
        var (factory, hook, token) = await ConfirmationOfADoomedUserAsync(claim: "staged-hash");
        await using var _ = factory;
        factory.Provisioning.DuringReprovision = user => throw new ProvisioningException("crm", "seat limit reached");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.PostAsync("/api/auth/confirm-email", Form(token));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("error=provisioning_rejected", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Empty(hook.Confirmed);
    }

    [Fact]
    public async Task SessionCookie_IssuedForAUserDeletedMidSignIn_IsRejectedOnItsFirstUse()
    {
        await using var factory = new AuthagonalTestFactory();
        await factory.SeedTestDataAsync();
        var user = await factory.SeedTestUserAsync();
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        factory.AuthHook.Authenticated = id => factory.UserStore.DeleteAsync(id);

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = user.Email, password = "Test1234!" });
        var session = await client.GetAsync("/api/auth/session");

        Console.WriteLine($"SURFACE65: login={(int)login.StatusCode} session-after={(int)session.StatusCode}");
        Assert.True(login.Headers.Contains("Set-Cookie"), "the sign-in issued no cookie to reject");
        Assert.Null(await factory.UserStore.GetAsync(user.Id));
        // An unauthenticated request on the cookie scheme is challenged with a redirect to the login page.
        Assert.Equal(HttpStatusCode.Redirect, session.StatusCode);
        Assert.Equal("/login", session.Headers.Location!.AbsolutePath);
    }
}
