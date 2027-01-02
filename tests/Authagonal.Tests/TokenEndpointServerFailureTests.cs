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
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
        /// <summary>How many more tokens can be signed before the cached key is found to have expired.</summary>
        public int SignaturesLeft = int.MaxValue;

        public SigningCredentials GetSigningCredentials() => SignaturesLeft-- > 0
            ? _manager.GetSigningCredentials()
            : throw new InvalidOperationException("The cached signing key expired");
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

    /// <summary>
    /// A retry inside the reuse grace window, on a node that cannot sign, is asked to come back only while the
    /// window will still be open then: after it, the same token is read as replay.
    /// </summary>
    [Theory]
    // the window in seconds, the Retry-After named
    [InlineData(120, 30)]
    [InlineData(30, 2)]
    [InlineData(10, 2)]
    public async Task GraceRetry_WithNoSigningKey_NamesAWaitThatFitsTheWindow(int window, int retryAfter)
    {
        var (host, client, keys, store, retried, successor) = await RotatedThenKeylessAsync(window);
        await using var _ = host;

        var response = await client.PostAsync("/connect/token", RefreshForm(retried));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(retryAfter), response.Headers.RetryAfter?.Delta);
        await RecoverAsync(keys, store);
        await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(retried)));
        await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(successor)));
    }

    [Fact]
    public async Task GraceRetry_WithNoSigningKey_AndNoTimeToComeBack_IsAskedBack_AndIsNotAskedBackTwice()
    {
        var (host, client, keys, store, retried, successor) = await RotatedThenKeylessAsync(window: 2);
        await using var _ = host;

        var first = await client.PostAsync("/connect/token", RefreshForm(retried));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), first.Headers.RetryAfter?.Delta);

        await Task.Delay(TimeSpan.FromSeconds(2.1));
        var second = await client.PostAsync("/connect/token", RefreshForm(retried));

        var body = await second.Content.ReadAsStringAsync();
        Assert.True(second.StatusCode == HttpStatusCode.BadRequest, $"{(int)second.StatusCode} {body}");
        Assert.Equal("invalid_grant", JsonSerializer.Deserialize<JsonElement>(body).GetProperty("error").GetString());
        Assert.Null(second.Headers.RetryAfter);
        await RecoverAsync(keys, store);
        await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(successor)));
    }

    [Theory]
    // window, seconds after the rotation at which the retry comes
    [InlineData(2, 0)]
    [InlineData(5, 3)]
    [InlineData(30, 29)]
    public async Task GraceRetry_AskedBackPastTheWindowForWantOfAKey_IsServedWhenItReturns(int window, int at)
    {
        var (host, client, keys, store, retried, successor) = await RotatedThenKeylessAsync(window);
        await using var _ = host;
        var clock = await ClockAfterRotationAsync(host, retried, at);

        var asked = await Assert.ThrowsAsync<SigningKeyUnavailableException>(() => RefreshAtAsync(host, clock, retried));

        Assert.Equal(TimeSpan.FromSeconds(2), asked.RetryAfter);
        await RecoverAsync(keys, store);
        clock.Advance(asked.RetryAfter + TimeSpan.FromSeconds(1.9));
        Assert.Equal(successor, (await RefreshAtAsync(host, clock, retried)).RefreshToken);
        await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(successor)));
    }

    /// <summary>The window is run on once: what arrives after that end is replay, as after any window.</summary>
    [Fact]
    public async Task GraceRetry_AfterTheRunOnWindow_IsReplay_AndRevokes()
    {
        var (host, client, keys, store, retried, successor) = await RotatedThenKeylessAsync(window: 2);
        await using var _ = host;
        var clock = await ClockAfterRotationAsync(host, retried, 0);
        await Assert.ThrowsAsync<SigningKeyUnavailableException>(() => RefreshAtAsync(host, clock, retried));
        var recorded = await RunOnAsync(host, successor);
        clock.Advance(TimeSpan.FromSeconds(2.5));
        await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAtAsync(host, clock, retried));
        Assert.Equal(recorded, await RunOnAsync(host, successor));

        await RecoverAsync(keys, store);
        clock.Advance(TimeSpan.FromSeconds(10));
        var replay = await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAtAsync(host, clock, retried));

        Assert.Contains("replay detected", replay.Message);
        Assert.Null(await host.GrantStore.GetAsync(successor));
    }

    /// <summary>A request that arrived after the window is not one a key would have served, and runs nothing on.</summary>
    [Fact]
    public async Task GraceRetry_ThatArrivedAfterTheWindow_WithNoSigningKey_IsReplay()
    {
        var (host, _, _, _, retried, successor) = await RotatedThenKeylessAsync(window: 2);
        await using var _h = host;
        var clock = await ClockAfterRotationAsync(host, retried, 3);

        var replay = await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAtAsync(host, clock, retried));

        Assert.Contains("replay detected", replay.Message);
        Assert.Null(await host.GrantStore.GetAsync(successor));
    }

    /// <summary>Neither is one the host's issuance gate refuses.</summary>
    [Fact]
    public async Task GraceRetry_ThatTheIssuanceGateRefuses_RunsNoWindowOn()
    {
        var hook = RefusingHook.RefusingAt("nothing");
        var (host, _, _, _, retried, successor) =
            await RotatedThenKeylessAsync(window: 2, services => services.AddSingleton(hook));
        await using var _h = host;
        ((RefusingHook)(object)hook).Member = nameof(IAuthHook.OnTokenIssuingAsync);
        var clock = await ClockAfterRotationAsync(host, retried, 0);

        await Assert.ThrowsAsync<ProtocolTokenException>(() => RefreshAtAsync(host, clock, retried));

        Assert.Null(await RunOnAsync(host, successor));
    }

    /// <summary>The run-on window names the token it is for, and stays with that token's successor.</summary>
    [Fact]
    public async Task ARunOnWindow_IsNotInheritedByTheNextToken()
    {
        var (host, client, keys, store, retried, successor) = await RotatedThenKeylessAsync(window: 2);
        await using var _ = host;
        var clock = await ClockAfterRotationAsync(host, retried, 0);
        Assert.Null(await RunOnAsync(host, successor));
        await Assert.ThrowsAsync<SigningKeyUnavailableException>(() => RefreshAtAsync(host, clock, retried));
        Assert.NotNull(await RunOnAsync(host, successor));
        Assert.Contains(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(retried))),
            (await host.GrantStore.GetAsync(successor))!.Data);

        await RecoverAsync(keys, store);
        var next = (await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(successor))))
            .GetProperty("refresh_token").GetString()!;

        Assert.Null(await RunOnAsync(host, next));
        var later = await ClockAfterRotationAsync(host, successor, 3);
        var replay = await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAtAsync(host, later, successor));
        Assert.Contains("replay detected", replay.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASuccessorUsedOrRemovedWhileTheWindowIsBeingRunOn_RecordsNothing(bool removed)
    {
        InterleavingGrantStore grants = null!;
        var (host, _, _, _, retried, successor) = await RotatedThenKeylessAsync(
            window: 2, services => grants = InterleaveGrants(services));
        await using var _h = host;
        var clock = await ClockAfterRotationAsync(host, retried, 0);
        grants.BeforeNextConditionalUpdate = async () =>
        {
            if (removed)
            {
                await host.GrantStore.RemoveAsync(successor);
                return;
            }

            var used = (await host.GrantStore.GetAsync(successor))!;
            used.Key = successor;
            used.ConsumedAt = clock.GetUtcNow();
            Assert.True(await host.GrantStore.TryMarkConsumedAsync(used));
        };

        await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAtAsync(host, clock, retried));

        Assert.Null(grants.BeforeNextConditionalUpdate);
        var left = await host.GrantStore.GetAsync(successor);
        if (removed)
            Assert.Null(left);
        else
            Assert.DoesNotContain("RetryExtended", left!.Data);
    }

    [Fact]
    public async Task TwoRetriesWithNoSigningKeyAtOnce_RunTheWindowOnOnce()
    {
        InterleavingGrantStore grants = null!;
        var (host, _, _, _, retried, successor) = await RotatedThenKeylessAsync(
            window: 2, services => grants = InterleaveGrants(services));
        await using var _h = host;
        var clock = await ClockAfterRotationAsync(host, retried, 0);
        var other = await ClockAfterRotationAsync(host, retried, 0);
        other.Advance(TimeSpan.FromSeconds(0.5));
        Exception? between = null;
        string? recorded = null;
        grants.BeforeNextConditionalUpdate = async () =>
        {
            between = await Record.ExceptionAsync(() => RefreshAtAsync(host, other, retried));
            recorded = await RunOnAsync(host, successor);
        };

        var asked = await Assert.ThrowsAsync<SigningKeyUnavailableException>(() => RefreshAtAsync(host, clock, retried));

        Assert.Equal(TimeSpan.FromSeconds(2), asked.RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.IsType<SigningKeyUnavailableException>(between).RetryAfter);
        Assert.NotNull(recorded);
        Assert.Equal(recorded, await RunOnAsync(host, successor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a store's own timeout
    public async Task GraceRetry_WithNoSigningKey_WhoseWindowCannotBeRecorded_IsRefused_AndEndsNothing(bool timedOut)
    {
        InterleavingGrantStore grants = null!;
        var (host, client, keys, store, retried, successor) = await RotatedThenKeylessAsync(
            window: 2, services => grants = InterleaveGrants(services));
        await using var _ = host;
        var clock = await ClockAfterRotationAsync(host, retried, 0);
        grants.BeforeNextConditionalUpdate = () => throw (timedOut
            ? new TaskCanceledException("grant store timed out")
            : new IOException("grant store unreachable"));

        await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAtAsync(host, clock, retried));

        Assert.Null(await RunOnAsync(host, successor));
        await RecoverAsync(keys, store);
        await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(successor)));
    }

    /// <summary>
    /// The id_token is signed after the access token, so a cached key can expire between the two. The retry that
    /// follows that answer is honoured too.
    /// </summary>
    [Fact]
    public async Task GraceRetry_WhoseKeyExpiresBeforeTheIdToken_IsAskedBack_AndServedWhenItReturns()
    {
        var (host, _, keys, store, retried, successor) = await RotatedThenKeylessAsync(window: 2);
        await using var _h = host;
        var clock = await ClockAfterRotationAsync(host, retried, 0);
        await RecoverAsync(keys, store);
        keys.SignaturesLeft = 1;

        var asked = await Assert.ThrowsAsync<SigningKeyUnavailableException>(() => RefreshAtAsync(host, clock, retried));

        Assert.Equal(TimeSpan.FromSeconds(2), asked.RetryAfter);
        keys.SignaturesLeft = int.MaxValue;
        clock.Advance(asked.RetryAfter);
        Assert.Equal(successor, (await RefreshAtAsync(host, clock, retried)).RefreshToken);
    }

    [Fact]
    public async Task Refresh_WhoseKeyExpiresBeforeTheIdToken_LeavesTheTokenUnused()
    {
        var (host, client, keys, store) = await KeylessHostAsync();
        await using var _ = host;
        await RecoverAsync(keys, store);
        var token = await RefreshTokenAsync(host);
        keys.SignaturesLeft = 1;

        await AssertUnavailableAsync(await client.PostAsync("/connect/token", RefreshForm(token)));

        Assert.Null((await host.GrantStore.GetAsync(token))!.ConsumedAt);
        keys.SignaturesLeft = int.MaxValue;
        await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(token)));
    }

    private static InterleavingGrantStore InterleaveGrants(IServiceCollection services)
    {
        var inner = (IGrantStore)services.Last(d => d.ServiceType == typeof(IGrantStore)).ImplementationInstance!;
        var grants = new InterleavingGrantStore(inner);
        services.Replace(ServiceDescriptor.Singleton<IGrantStore>(grants));
        return grants;
    }

    private static async Task<GraceRetryBusyGrantTests.SteppingClock> ClockAfterRotationAsync(
        ProtocolTestHost host, string spent, int seconds) =>
        new((await host.GrantStore.GetAsync(spent))!.ConsumedAt!.Value
            + TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(100));

    private static async Task<TokenResponse> RefreshAtAsync(ProtocolTestHost host, TimeProvider clock, string token)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var service = (ProtocolTokenService)scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();
        service.Clock = clock;
        return await service.HandleRefreshTokenAsync(token, ProtocolTestHost.SpaClientId);
    }

    /// <summary>The end a grant records for a window run on, or null.</summary>
    private static async Task<string?> RunOnAsync(ProtocolTestHost host, string token) =>
        JsonDocument.Parse((await host.GrantStore.GetAsync(token))!.Data).RootElement
            .TryGetProperty("RetryExtendedUntil", out var until)
            ? until.GetString()
            : null;

    /// <summary>A rotated refresh token and its successor, on a host that has since stopped being able to sign.</summary>
    private static async Task<(ProtocolTestHost Host, HttpClient Client, Node Keys, KeyStore Store, string Retried,
        string Successor)> RotatedThenKeylessAsync(int window, Action<IServiceCollection>? also = null)
    {
        var (host, client, keys, store) = await KeylessHostAsync(also);
        host.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>().Value.RefreshTokenReuseGraceSeconds = window;
        await RecoverAsync(keys, store);
        var retried = await RefreshTokenAsync(host);
        var rotated = await AssertIssuedAsync(await client.PostAsync("/connect/token", RefreshForm(retried)));

        keys.Restart();
        store.Down = true;
        await Assert.ThrowsAsync<IOException>(keys.ReadKeysAsync);
        return (host, client, keys, store, retried, rotated.GetProperty("refresh_token").GetString()!);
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

    // ── A token of this server's own, on a node that has read no key ─

    /// <summary>A server that has issued an access token and then restarted without reading its keys.</summary>
    private static async Task<(AuthagonalTestFactory Factory, HttpClient Client, Node Keys, string AccessToken)>
        ServerThatLostItsKeysAsync()
    {
        var factory = KeylessServer();
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var keys = (Node)factory.Services.GetRequiredService<IKeyManager>();
        await keys.ReadKeysAsync();
        var issued = await AssertIssuedAsync(await client.PostAsync("/connect/token",
            AdminForm(("grant_type", "client_credentials"), ("scope", AuthagonalTestFactory.AdminScope))));
        keys.Restart();
        return (factory, client, keys, issued.GetProperty("access_token").GetString()!);
    }

    private static HttpRequestMessage Userinfo(string accessToken) => new(HttpMethod.Get, "/connect/userinfo")
    {
        Headers = { Authorization = new("Bearer", accessToken) },
    };

    [Theory]
    [InlineData("access_token")]
    [InlineData("refresh_token")]
    public async Task ServerRevocation_OfAnAccessToken_WithNoSigningKey_Answers503_AndRevokesItOnceRead(string hint)
    {
        var (factory, client, keys, accessToken) = await ServerThatLostItsKeysAsync();
        await using var _ = factory;
        var jti = new JsonWebToken(accessToken).Id;
        FormUrlEncodedContent Revoke() => AdminForm(("token", accessToken), ("token_type_hint", hint));

        await AssertUnavailableAsync(await client.PostAsync("/connect/revocation", Revoke()));
        Assert.False(await factory.RevokedTokenStore.IsRevokedAsync(jti));

        await keys.ReadKeysAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/connect/revocation", Revoke())).StatusCode);
        Assert.True(await factory.RevokedTokenStore.IsRevokedAsync(jti));
    }

    /// <summary>A refresh token is opaque, so no key is needed to find and revoke it.</summary>
    [Theory]
    [InlineData("access_token")]
    [InlineData("refresh_token")]
    public async Task ServerRevocation_OfARefreshToken_WithNoSigningKey_IsStillMade(string hint)
    {
        var (factory, client, _, _) = await ServerThatLostItsKeysAsync();
        await using var disposing = factory;
        var spa = (await factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        string token;
        await using (var scope = factory.Services.CreateAsyncScope())
            token = await scope.ServiceProvider.GetRequiredService<IProtocolTokenService>().CreateRefreshTokenAsync(
                new OidcSubject { SubjectId = "someone" }, spa, ["openid", "offline_access"]);

        var response = await client.PostAsync("/connect/revocation", Form(
            ("client_id", AuthagonalTestFactory.TestClientId), ("token", token), ("token_type_hint", hint)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull((await factory.GrantStore.GetAsync(token))!.ConsumedAt);
    }

    /// <summary>RFC 7009 §2.2: an invalid token is not an error.</summary>
    [Fact]
    public async Task ServerRevocation_OfAnInvalidAccessToken_WithTheKeysRead_IsStillOk()
    {
        var (factory, client, keys, accessToken) = await ServerThatLostItsKeysAsync();
        await using var _ = factory;
        await keys.ReadKeysAsync();
        var tampered = accessToken[..accessToken.LastIndexOf('.')] + ".AAAA";

        var response = await client.PostAsync("/connect/revocation",
            AdminForm(("token", tampered), ("token_type_hint", "access_token")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ServerIntrospection_WithNoSigningKey_Answers503_AndNotInactive()
    {
        var (factory, client, keys, accessToken) = await ServerThatLostItsKeysAsync();
        await using var _ = factory;
        FormUrlEncodedContent Introspect() => AdminForm(("token", accessToken));

        await AssertUnavailableAsync(await client.PostAsync("/connect/introspect", Introspect()));

        await keys.ReadKeysAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/connect/introspect", Introspect())).StatusCode);
    }

    [Fact]
    public async Task ServerUserinfo_WithNoSigningKey_Answers503_AndNotInvalidToken()
    {
        var (factory, client, keys, accessToken) = await ServerThatLostItsKeysAsync();
        await using var _ = factory;

        await AssertUnavailableAsync(await client.SendAsync(Userinfo(accessToken)));

        // A machine token carries no openid scope: genuine, and refused for that.
        await keys.ReadKeysAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Userinfo(accessToken))).StatusCode);
    }

    [Fact]
    public async Task Userinfo_WithNoSigningKey_Answers503_AndNotInvalidToken()
    {
        var (host, client, keys, store) = await KeylessHostAsync();
        await using var _ = host;
        await RecoverAsync(keys, store);
        var issued = await AssertIssuedAsync(await client.PostAsync("/connect/token", MachineForm()));
        var accessToken = issued.GetProperty("access_token").GetString()!;
        keys.Restart();

        await AssertUnavailableAsync(await client.SendAsync(Userinfo(accessToken)));

        await keys.ReadKeysAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Userinfo(accessToken))).StatusCode);
    }

    /// <summary>An empty key set would be cached by relying parties, for an hour by the header it is served with.</summary>
    [Fact]
    public async Task Jwks_WithNoSigningKey_Answers503_AndNotAnEmptySet()
    {
        var (factory, client, keys, _) = await ServerThatLostItsKeysAsync();
        await using var disposing = factory;
        const string jwks = "/.well-known/openid-configuration/jwks";
        var (host, hostClient, _, _) = await KeylessHostAsync();
        await using var other = host;

        await AssertUnavailableAsync(await client.GetAsync(jwks));
        await AssertUnavailableAsync(await hostClient.GetAsync(jwks));

        await keys.ReadKeysAsync();
        var served = await client.GetFromJsonAsync<JsonElement>(jwks);
        Assert.NotEmpty(served.GetProperty("keys").EnumerateArray());
    }

    /// <summary>Anyone can ask these, so a node with no key does not write an Error line for each request.</summary>
    [Fact]
    public async Task AnonymousRequestsToANodeWithNoKey_AreNotEachLogged()
    {
        var (factory, client, _, accessToken) = await ServerThatLostItsKeysAsync();
        await using var disposing = factory;

        for (var i = 0; i < 20; i++)
        {
            await AssertUnavailableAsync(await client.GetAsync("/.well-known/openid-configuration/jwks"));
            await AssertUnavailableAsync(await client.SendAsync(Userinfo(accessToken)));
        }

        Assert.Single(factory.LogSink.Messages, m => m.StartsWith("No usable signing key", StringComparison.Ordinal));
    }

    /// <summary>One tenant's line does not stand in for another's, and only so many tenants are remembered.</summary>
    [Theory]
    [InlineData(2, 2)]
    [InlineData(1010, 1001)] // a thousand of their own, and one line for the rest
    public async Task TenantsOfOneHostWithNoKey_AreEachLogged(int tenants, int lines)
    {
        var log = new RecordingLoggerProvider();
        var (host, client, _, _) = await KeylessHostAsync(services =>
        {
            services.AddHttpContextAccessor();
            services.Replace(ServiceDescriptor.Singleton<ITenantContext, TenantPerHostName>());
            services.AddSingleton<ILoggerProvider>(log);
        });
        await using var _h = host;

        for (var i = 0; i < tenants * 2; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/.well-known/openid-configuration/jwks");
            request.Headers.Host = $"tenant{i % tenants}.test";
            await AssertUnavailableAsync(await client.SendAsync(request));
        }

        Assert.Equal(lines, log.Messages.Count(m => m.StartsWith("No usable signing key", StringComparison.Ordinal)));
    }

    private sealed class TenantPerHostName(IHttpContextAccessor accessor) : ITenantContext
    {
        private string Name => accessor.HttpContext?.Request.Host.Host ?? "startup";
        public string TenantId => Name;
        public string Issuer => $"https://{Name}";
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
