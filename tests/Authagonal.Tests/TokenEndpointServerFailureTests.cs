using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Authority;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Tests;

/// <summary>
/// A token request this server cannot serve says so, instead of <c>invalid_grant</c>, which clients take as
/// the end of the session, and leaves the grant usable.
/// </summary>
public sealed class TokenEndpointServerFailureTests
{
    /// <summary>A node whose key manager has nothing cached until <see cref="ReadKeysAsync"/>.</summary>
    private sealed class Node(IServiceProvider services) : IKeyManager
    {
        private ProtocolKeyManager _manager = ActivatorUtilities.CreateInstance<ProtocolKeyManager>(services);

        public Task ReadKeysAsync() => _manager.ForceRefreshAsync();
        public void Restart() => _manager = ActivatorUtilities.CreateInstance<ProtocolKeyManager>(services);
        public SigningCredentials GetSigningCredentials() => _manager.GetSigningCredentials();
        public IReadOnlyList<JsonWebKey> GetSecurityKeys() => _manager.GetSecurityKeys();
    }

    private sealed class KeyStore(ISigningKeyStore inner) : ISigningKeyStore
    {
        public bool Down;

        private void Reach()
        {
            if (Down) throw new IOException("key store unreachable");
        }

        public Task<Core.Models.SigningKeyInfo?> GetActiveKeyAsync(CancellationToken ct = default) { Reach(); return inner.GetActiveKeyAsync(ct); }
        public Task<IReadOnlyList<Core.Models.SigningKeyInfo>> GetAllAsync(CancellationToken ct = default) { Reach(); return inner.GetAllAsync(ct); }
        public Task StoreAsync(Core.Models.SigningKeyInfo key, CancellationToken ct = default) { Reach(); return inner.StoreAsync(key, ct); }
        public Task DeactivateKeyAsync(string keyId, CancellationToken ct = default) { Reach(); return inner.DeactivateKeyAsync(keyId, ct); }
        public Task DeleteAsync(string keyId, CancellationToken ct = default) { Reach(); return inner.DeleteAsync(keyId, ct); }
    }

    /// <summary>A grant store whose reads fail as a database client does with its pool exhausted.</summary>
    public class ExhaustedPool : DispatchProxy
    {
        public IGrantStore Inner = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IGrantStore.GetAsync)
                ? Task.FromException<Core.Models.PersistedGrant?>(new InvalidOperationException(PoolMessage))
                : targetMethod.Invoke(Inner, args);

        public static IGrantStore Over(IGrantStore inner)
        {
            var store = Create<IGrantStore, ExhaustedPool>();
            ((ExhaustedPool)(object)store).Inner = inner;
            return store;
        }
    }

    /// <summary>A host hook that refuses issuance by throwing.</summary>
    public class RefusingHook : DispatchProxy
    {
        public string Member = nameof(IAuthHook.OnTokenIssuedAsync);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == Member
                ? Task.FromException(new InvalidOperationException("tenant suspended"))
                : Task.CompletedTask;

        public static IAuthHook RefusingAt(string member)
        {
            var hook = Create<IAuthHook, RefusingHook>();
            ((RefusingHook)(object)hook).Member = member;
            return hook;
        }
    }

    private sealed class NeverLimits : IRateLimiter
    {
        public Task<bool> IsRateLimitedAsync(string key, int maxAttempts, TimeSpan window, CancellationToken ct = default) =>
            Task.FromResult(false);
    }

    private const string PoolMessage = "Timeout expired. No connection was available in the pool.";

    private static async Task AssertUnavailableAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.ServiceUnavailable, $"{(int)response.StatusCode} {body}");

        var json = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal("temporarily_unavailable", json.GetProperty("error").GetString());
        Assert.Equal("The server cannot sign tokens at the moment", json.GetProperty("error_description").GetString());
        Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private static async Task<JsonElement> AssertIssuedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {body}");
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.ToDictionary(f => f.Key, f => f.Value));

    // ── Protocol-only host ──────────────────────────────────────────

    /// <summary>A started host that has read no signing key, with the key store unreachable.</summary>
    private static async Task<(ProtocolTestHost Host, HttpClient Client, Node Keys, KeyStore Store)> KeylessHostAsync(
        Action<IServiceCollection>? also = null)
    {
        var host = new ProtocolTestHost();
        var store = new KeyStore(host.SigningKeyStore);
        host.ConfigureServices = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<ISigningKeyStore>(store));
            services.Replace(ServiceDescriptor.Singleton<IKeyManager>(sp => new Node(sp)));
            also?.Invoke(services);
        };
        var client = host.CreateClient();
        var keys = (Node)host.Services.GetRequiredService<IKeyManager>();
        store.Down = true;
        await Assert.ThrowsAsync<IOException>(keys.ReadKeysAsync);
        return (host, client, keys, store);
    }

    private static async Task RecoverAsync(Node keys, KeyStore store)
    {
        store.Down = false;
        await keys.ReadKeysAsync();
    }

    private static async Task<string> RefreshTokenAsync(ProtocolTestHost host)
    {
        var spa = (await host.ClientStore.GetAsync(ProtocolTestHost.SpaClientId))!;
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IProtocolTokenService>().CreateRefreshTokenAsync(
            new OidcSubject { SubjectId = ProtocolTestHost.TestSubjectId }, spa, ["openid", "offline_access"]);
    }

    private static FormUrlEncodedContent RefreshForm(string token) => Form(
        ("grant_type", "refresh_token"), ("client_id", ProtocolTestHost.SpaClientId), ("refresh_token", token));

    private static FormUrlEncodedContent MachineForm() => Form(
        ("grant_type", "client_credentials"), ("client_id", ProtocolTestHost.MachineClientId),
        ("client_secret", ProtocolTestHost.MachineClientSecret), ("scope", "machine-api"));

    [Fact]
    public async Task Refresh_WithNoSigningKey_Answers503_AndTheSameTokenWorksAfterwards()
    {
        var (host, client, keys, store) = await KeylessHostAsync();
        await using var _ = host;
        var token = await RefreshTokenAsync(host);

        await AssertUnavailableAsync(await client.PostAsync("/connect/token", RefreshForm(token)));

        await RecoverAsync(keys, store);
        await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(token)));
    }

    [Fact]
    public async Task AuthorizationCode_WithNoSigningKey_Answers503_AndTheSameCodeWorksAfterwards()
    {
        var (host, client, keys, store) = await KeylessHostAsync();
        await using var _ = host;

        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/test-login")).StatusCode);
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var authorize = await client.GetAsync(
            $"/connect/authorize?client_id={ProtocolTestHost.SpaClientId}&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(ProtocolTestHost.SpaRedirectUri)}&scope=openid&state=xyz" +
            $"&code_challenge={Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))}" +
            "&code_challenge_method=S256");
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"]!;
        FormUrlEncodedContent Redeem() => Form(
            ("grant_type", "authorization_code"), ("client_id", ProtocolTestHost.SpaClientId), ("code", code),
            ("redirect_uri", ProtocolTestHost.SpaRedirectUri), ("code_verifier", verifier));

        await AssertUnavailableAsync(await client.PostAsync("/connect/token", Redeem()));

        await RecoverAsync(keys, store);
        await AssertIssuedAsync(await client.PostAsync("/connect/token", Redeem()));
    }

    [Fact]
    public async Task ClientCredentials_WithNoSigningKey_Answers503()
    {
        var (host, client, _, _) = await KeylessHostAsync();
        await using var disposing = host;

        await AssertUnavailableAsync(await client.PostAsync("/connect/token", MachineForm()));
    }

    [Fact]
    public async Task TokenExchange_WithNoSigningKey_Answers503_AndTheSameSubjectTokenWorksAfterwards()
    {
        var (host, client, keys, store) = await KeylessHostAsync();
        await using var _ = host;
        var machine = (await host.ClientStore.GetAsync(ProtocolTestHost.MachineClientId))!;
        machine.AllowedGrantTypes = ["client_credentials", GrantTypes.TokenExchange];
        await host.ClientStore.UpsertAsync(machine);

        await RecoverAsync(keys, store);
        var issued = await AssertIssuedAsync(
            await client.PostAsync("/connect/token", RefreshForm(await RefreshTokenAsync(host))));
        keys.Restart();
        store.Down = true;
        FormUrlEncodedContent Exchange() => Form(
            ("grant_type", GrantTypes.TokenExchange), ("client_id", ProtocolTestHost.MachineClientId),
            ("client_secret", ProtocolTestHost.MachineClientSecret),
            ("subject_token", issued.GetProperty("access_token").GetString()!),
            ("subject_token_type", "urn:ietf:params:oauth:token-type:access_token"), ("scope", "openid"));

        await AssertUnavailableAsync(await client.PostAsync("/connect/token", Exchange()));

        await RecoverAsync(keys, store);
        await AssertIssuedAsync(await client.PostAsync("/connect/token", Exchange()));
    }

    [Fact]
    public async Task AStoresOwnInvalidOperationException_IsNotAnsweredAsADeadGrant()
    {
        await using var host = new ProtocolTestHost();
        host.ConfigureServices = services =>
            services.Replace(ServiceDescriptor.Singleton<IGrantStore>(ExhaustedPool.Over(host.GrantStore)));
        var client = host.CreateClient();

        HttpResponseMessage? answered = null;
        var thrown = await Record.ExceptionAsync(
            async () => answered = await client.PostAsync("/connect/token", RefreshForm("any-token")));

        // This host has no exception handler of its own, so an unhandled exception reaches the caller here.
        Assert.True(thrown is not null,
            answered is null ? "" : $"{(int)answered.StatusCode} {await answered.Content.ReadAsStringAsync()}");
        Assert.Equal(PoolMessage, Assert.IsType<InvalidOperationException>(thrown).Message);
    }

    [Fact]
    public async Task AHookThatThrowsToRefuse_StillAnswersInvalidGrant()
    {
        await using var host = new ProtocolTestHost
        {
            ConfigureServices = services => services.AddSingleton(DispatchProxy.Create<IAuthHook, RefusingHook>()),
        };
        var client = host.CreateClient();

        var response = await client.PostAsync("/connect/token", MachineForm());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_grant", json.GetProperty("error").GetString());
        Assert.Equal("tenant suspended", json.GetProperty("error_description").GetString());
    }

    // ── Server host ─────────────────────────────────────────────────

    private static AuthagonalTestFactory KeylessServer(Action<IServiceCollection>? also = null) => new()
    {
        ConfigureServicesBeforeCore = services =>
        {
            services.AddSingleton<IKeyManager>(sp => new Node(sp));
            services.AddSingleton<IRateLimiter, NeverLimits>(); // so the device can poll again at once
            also?.Invoke(services);
        },
    };

    private static FormUrlEncodedContent AdminForm(params (string Key, string Value)[] fields) => Form(
    [
        ("client_id", AuthagonalTestFactory.AdminClientId),
        ("client_secret", AuthagonalTestFactory.AdminClientSecret),
        .. fields,
    ]);

    [Fact]
    public async Task ServerClientCredentials_WithNoSigningKey_Answers503()
    {
        await using var factory = KeylessServer();
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();

        await AssertUnavailableAsync(await client.PostAsync("/connect/token",
            AdminForm(("grant_type", "client_credentials"), ("scope", AuthagonalTestFactory.AdminScope))));
    }

    [Fact]
    public async Task ServerDeviceCode_WithNoSigningKey_Answers503_AndTheSameCodeWorksAfterwards()
    {
        await using var factory = KeylessServer();
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        await factory.SeedTestUserAsync();
        var admin = (await factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        admin.AllowedGrantTypes = ["client_credentials", GrantTypes.DeviceCode];
        admin.AllowedScopes = ["openid", "profile"];
        await factory.ClientStore.UpsertAsync(admin);

        var started = await AssertIssuedAsync(
            await client.PostAsync("/connect/deviceauthorization", AdminForm(("scope", "openid profile"))));
        await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        var approval = await client.PostAsync("/api/auth/device/approve",
            Form(("user_code", started.GetProperty("user_code").GetString()!)));
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        FormUrlEncodedContent Poll() => AdminForm(
            ("grant_type", GrantTypes.DeviceCode), ("device_code", started.GetProperty("device_code").GetString()!));

        await AssertUnavailableAsync(await client.PostAsync("/connect/token", Poll()));

        await ((Node)factory.Services.GetRequiredService<IKeyManager>()).ReadKeysAsync();
        await AssertIssuedAsync(await client.PostAsync("/connect/token", Poll()));
    }

    [Fact]
    public async Task ServerHost_AHookThatThrowsFromTheAgentGate_StillAnswersInvalidGrant()
    {
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureServicesBeforeCore = services =>
                services.AddSingleton(RefusingHook.RefusingAt(nameof(IAuthHook.OnTokenIssuingAsync))),
        };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        await factory.AgentProfileStore.UpsertAsync(new AgentProfile
        {
            ClientId = AuthagonalTestFactory.AdminClientId,
            Mode = AgentMode.Both,
            Ceiling = AuthoritySet.Of(new AuthorityGrant { Type = "calendar", Actions = ["read"] }),
            MaxDelegationDepth = 0,
            MaxTokenLifetimeSeconds = 300,
        });

        var response = await client.PostAsync("/connect/token", AdminForm(("grant_type", "client_credentials")));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} {body}");
        var json = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal("invalid_grant", json.GetProperty("error").GetString());
        Assert.Equal("tenant suspended", json.GetProperty("error_description").GetString());
    }

    [Fact]
    public async Task ServerHost_AStoresOwnInvalidOperationException_Is500ServerError()
    {
        await using var factory = new AuthagonalTestFactory { GrantStoreDecorator = ExhaustedPool.Over };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var admin = (await factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!;
        admin.AllowedGrantTypes = ["client_credentials", "refresh_token"];
        await factory.ClientStore.UpsertAsync(admin);

        var response = await client.PostAsync("/connect/token",
            AdminForm(("grant_type", "refresh_token"), ("refresh_token", "any-token")));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.InternalServerError, $"{(int)response.StatusCode} {body}");
        Assert.Equal("server_error", JsonSerializer.Deserialize<JsonElement>(body).GetProperty("error").GetString());
    }

    [Fact]
    public async Task ServerHost_AHookThatRefusesInOnTokenIssued_AnswersInvalidGrant()
    {
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureServicesBeforeCore = services =>
                services.AddSingleton(RefusingHook.RefusingAt(nameof(IAuthHook.OnTokenIssuedAsync))),
        };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();

        var response = await client.PostAsync("/connect/token",
            AdminForm(("grant_type", "client_credentials"), ("scope", AuthagonalTestFactory.AdminScope)));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} {body}");
        var json = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal("invalid_grant", json.GetProperty("error").GetString());
        Assert.Equal("tenant suspended", json.GetProperty("error_description").GetString());
    }
}
