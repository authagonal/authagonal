using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// A client that reuses its refresh token has the grant amended on each refresh. A grant that was revoked
/// while the refresh was being served is not written back.
/// </summary>
public sealed class ReusedRefreshTokenWriteTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private InterleavingGrantStore _grants = null!;
    private RefusingRevokedTokenStore _revoked = null!;
    private HttpClient _client = null!;
    private bool _steppingClocks;

    public async Task InitializeAsync()
    {
        _factory.GrantStoreDecorator = inner => _grants = new InterleavingGrantStore(inner);
        _revoked = new RefusingRevokedTokenStore(_factory.RevokedTokenStore);
        _factory.ConfigureServices = services =>
        {
            services.AddSingleton<IRevokedTokenStore>(_revoked);
            services.AddScoped<IProtocolTokenService>(provider =>
            {
                var service = ActivatorUtilities.CreateInstance<ProtocolTokenService>(provider);
                if (_steppingClocks)
                    service.Clock = new GraceRetryBusyGrantTests.SteppingClock(DateTimeOffset.UtcNow);
                return service;
            });
        };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.RefreshTokenUsage = RefreshTokenUsage.ReUse;
        await _factory.ClientStore.UpsertAsync(client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task AGrantRevokedDuringARefresh_StaysRevoked()
    {
        var token = await SignInAsync();
        _grants.AfterNextRead(token, () => RevokeAsync(token));

        var response = await PostRefreshAsync(token);

        await AssertInvalidGrantAsync(response);
        Assert.NotNull((await _factory.GrantStore.GetAsync(token))!.ConsumedAt);
        await AssertInvalidGrantAsync(await PostRefreshAsync(token));
    }

    [Fact]
    public async Task AGrantConsumedDuringARefresh_IsNotMadeLiveAgain()
    {
        var token = await SignInAsync();
        _grants.AfterNextRead(token, () => _factory.GrantStore.ConsumeAsync(token));

        var response = await PostRefreshAsync(token);

        await AssertInvalidGrantAsync(response);
        Assert.NotNull((await _factory.GrantStore.GetAsync(token))!.ConsumedAt);
    }

    /// <summary>The control: the token is reused, and each access token is recorded on its grant.</summary>
    [Fact]
    public async Task ALiveGrant_IsReusedAndTracksWhatItIssued()
    {
        var token = await SignInAsync();

        var first = await RefreshAsync(token);
        var second = await RefreshAsync(token);
        await RevokeAsync(token);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(second)).StatusCode);
    }

    /// <summary>A write that loses to another writer of a still-live grant is made again, not refused.</summary>
    [Fact]
    public async Task AWriteLostOnALiveGrant_IsRedone()
    {
        var token = await SignInAsync();
        _grants.ConditionalUpdatesToLose = 1;

        var accessToken = await RefreshAsync(token);

        Assert.Equal(0, _grants.ConditionalUpdatesToLose);
        await RevokeAsync(token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(accessToken)).StatusCode);
    }

    [Fact]
    public async Task AWriteLostOnAGrantThatNoLongerDeserialises_IsRefused()
    {
        var token = await SignInAsync();
        _grants.ConditionalUpdatesToLose = 1;
        _grants.WhenWriteLost = () => _grants.SpoilDataAsync(token);

        var response = await PostRefreshAsync(token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
        Assert.Equal("Failed to deserialize refresh token data", body.GetProperty("error_description").GetString());
    }

    /// <summary>Two refreshes of one token that overlap each record their access token.</summary>
    [Fact]
    public async Task TwoOverlappingRefreshes_BothAccessTokensAreRevocable()
    {
        var token = await SignInAsync();
        string? inside = null;
        _grants.AfterNextRead(token, async () => inside = await RefreshAsync(token));

        var outside = await RefreshAsync(token);
        await RevokeAsync(token);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(inside!)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(outside)).StatusCode);
    }

    /// <summary>
    /// Ten at once, all working from the same read: each succeeds and each is tracked. Each request is timed by a
    /// clock of its own that only its pauses between attempts move.
    /// </summary>
    [Fact]
    public async Task TenConcurrentRefreshes_AllSucceedAndAreAllTracked()
    {
        const int concurrent = 10;
        var token = await SignInAsync();
        _steppingClocks = true;
        _grants.GatherReads(token, concurrent);

        var accessTokens = await Task.WhenAll(
            Enumerable.Range(0, concurrent).Select(_ => Task.Run(() => RefreshAsync(token))));

        var tracked = await TrackedJtisAsync(_factory.GrantStore, token);
        Assert.Empty(accessTokens.Select(Jti).Except(tracked));
        await RevokeAsync(token);
        foreach (var accessToken in accessTokens)
            Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(accessToken)).StatusCode);
    }

    /// <summary>A revocation beaten to the grant by a refresh revokes what that refresh issued as well.</summary>
    [Fact]
    public async Task ARevocationThatLosesItsClaimToARefresh_RevokesWhatThatRefreshIssued()
    {
        var token = await SignInAsync();
        var earlier = await RefreshAsync(token);
        string? during = null;
        _grants.LoseNextClaimTo(async () => during = await RefreshAsync(token));

        await RevokeAsync(token);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(earlier)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(during!)).StatusCode);
    }

    /// <summary>
    /// A claim beaten many times over is still made, as any other grant write is. Timed by a clock that only the
    /// pauses between attempts move.
    /// </summary>
    [Fact]
    public async Task ARevocationBeatenManyTimes_IsStillMade()
    {
        var token = await SignInAsync();
        var accessToken = await RefreshAsync(token);
        _grants.ClaimsToLose = 25;
        using var scope = _factory.Services.CreateScope();
        var service = (ProtocolTokenService)scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();
        service.Clock = new GraceRetryBusyGrantTests.SteppingClock(DateTimeOffset.UtcNow);

        Assert.True(await service.RevokeRefreshTokenAsync(token, AuthagonalTestFactory.TestClientId));

        Assert.Equal(0, _grants.ClaimsToLose);
        await AssertInvalidGrantAsync(await PostRefreshAsync(token));
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(accessToken)).StatusCode);
    }

    /// <summary>A revocation that cannot finish is not answered as done, and can be sent again.</summary>
    [Fact]
    public async Task ARevocationThatCannotBeMade_IsAnsweredTemporarilyUnavailable()
    {
        var token = await SignInAsync();
        _grants.ClaimsToLose = int.MaxValue;
        var clock = Stopwatch.StartNew();

        var response = await PostRevocationAsync(token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(20));
        Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("temporarily_unavailable", body.GetProperty("error").GetString());

        _grants.ClaimsToLose = 0;
        await RevokeAsync(token);
        await AssertInvalidGrantAsync(await PostRefreshAsync(token));
    }

    /// <summary>An access token the revoked-token store would not take is not reported as revoked.</summary>
    [Theory]
    [InlineData("access_token")]
    [InlineData(null)]
    public async Task AnAccessTokenRevocationTheStoreRefuses_IsNotAnsweredAsDone(string? hint)
    {
        var accessToken = await RefreshAsync(await SignInAsync());
        _revoked.Refuse = true;

        var response = await PostRevocationAsync(accessToken, hint);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        _revoked.Refuse = false;
        Assert.Equal(HttpStatusCode.OK, (await PostRevocationAsync(accessToken, hint)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(accessToken)).StatusCode);
    }

    /// <summary>A retry of a rotated token answers with the scopes the client has now, as a refresh does.</summary>
    [Fact]
    public async Task AScopeTakenFromTheClient_StaysOutOfAGraceWindowRetry()
    {
        var (presented, _) = await AnAmendingRefreshTokenAsync(RefreshTokenUsage.OneTime, "openid+email+offline_access");
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedScopes = [.. client.AllowedScopes.Where(s => s != "email")];
        await _factory.ClientStore.UpsertAsync(client);

        var response = await PostRefreshAsync(presented);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["offline_access", "openid"], body.GetProperty("scope").GetString()!.Split(' ').Order());
        var idToken = new JsonWebToken(body.GetProperty("id_token").GetString()!);
        Assert.DoesNotContain(idToken.Claims, c => c.Type == "email");
        var accessToken = new JsonWebToken(body.GetProperty("access_token").GetString()!);
        Assert.DoesNotContain(accessToken.Claims.Where(c => c.Type == "scope"), c => c.Value.Split(' ').Contains("email"));
    }

    /// <summary>
    /// A retry for a client that has lost every scope of the grant is refused, as a refresh is, without being
    /// taken for replay: the successor works again once the client has its scopes back.
    /// </summary>
    [Fact]
    public async Task ARetryForAClientAllowedNoneOfTheGrantsScopes_IsRefused_AndEndsNothing()
    {
        var (presented, successor) = await AnAmendingRefreshTokenAsync(RefreshTokenUsage.OneTime);
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        var allowed = client.AllowedScopes;
        client.AllowedScopes = ["profile"];
        await _factory.ClientStore.UpsertAsync(client);

        await AssertInvalidGrantAsync(await PostRefreshAsync(presented));

        client.AllowedScopes = allowed;
        await _factory.ClientStore.UpsertAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(successor)).StatusCode);
    }

    /// <summary>
    /// The host's gate is asked about a retry as about any refresh, and its refusal ends nothing: no token is
    /// recorded, and both the retry and the successor work once the host allows them.
    /// </summary>
    [Fact]
    public async Task AGraceWindowRetryTheHostRefuses_IsAccessDenied_AndEndsNothing()
    {
        var (presented, successor) = await AnAmendingRefreshTokenAsync(
            RefreshTokenUsage.OneTime, "openid+email+offline_access");
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedScopes = [.. client.AllowedScopes.Where(s => s != "email")];
        await _factory.ClientStore.UpsertAsync(client);
        var tracked = await TrackedJtisAsync(_factory.GrantStore, successor);
        _factory.AuthHook.IssuanceGateCalls.Clear();
        _factory.AuthHook.RefuseIssuance = _ => "not right now";

        var response = await PostRefreshAsync(presented);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("access_denied", body.GetProperty("error").GetString());
        Assert.Equal("not right now", body.GetProperty("error_description").GetString());
        var call = Assert.Single(_factory.AuthHook.IssuanceGateCalls);
        Assert.Equal(AuthagonalTestFactory.TestClientId, call.ClientId);
        Assert.Equal((await _factory.GrantStore.GetAsync(successor))!.SubjectId, call.SubjectId);
        Assert.Equal(GrantTypes.RefreshToken, call.GrantType);
        Assert.Equal(["offline_access", "openid"], call.Scopes.Order());
        Assert.Equal(tracked, await TrackedJtisAsync(_factory.GrantStore, successor));

        _factory.AuthHook.RefuseIssuance = null;
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(presented)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(successor)).StatusCode);
    }

    /// <summary>A write made again still answers with the scopes the client has now, not those the grant was given.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AScopeTakenFromTheClient_StaysOutOfTheAnswer_HoweverManyWritesAreLost(int lost)
    {
        var token = await SignInAsync("openid+email+offline_access");
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedScopes = [.. client.AllowedScopes.Where(s => s != "email")];
        await _factory.ClientStore.UpsertAsync(client);
        _grants.ConditionalUpdatesToLose = lost;

        var response = await PostRefreshAsync(token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["offline_access", "openid"], body.GetProperty("scope").GetString()!.Split(' ').Order());
        var idToken = new JsonWebToken(body.GetProperty("id_token").GetString()!);
        Assert.DoesNotContain(idToken.Claims, c => c.Type == "email");
        var accessToken = new JsonWebToken(body.GetProperty("access_token").GetString()!);
        Assert.DoesNotContain(accessToken.Claims.Where(c => c.Type == "scope"), c => c.Value.Split(' ').Contains("email"));
    }

    /// <summary>
    /// A write beaten many times over is still made: what ends the attempts is time, not their number. Both ways a
    /// grant is amended: a reused token's own, and the successor's when a rotated token is retried. Time is read from
    /// a clock that only the pauses between attempts move, so how fast the machine runs does not come into it.
    /// </summary>
    [Theory]
    [InlineData(RefreshTokenUsage.ReUse)]
    [InlineData(RefreshTokenUsage.OneTime)]
    public async Task AWriteBeatenManyTimes_IsStillMade(RefreshTokenUsage usage)
    {
        var (presented, amended) = await AnAmendingRefreshTokenAsync(usage);
        _grants.ConditionalUpdatesToLose = 25;
        using var scope = _factory.Services.CreateScope();
        var service = (ProtocolTokenService)scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();
        service.Clock = new GraceRetryBusyGrantTests.SteppingClock(DateTimeOffset.UtcNow);

        var response = await service.HandleRefreshTokenAsync(presented, AuthagonalTestFactory.TestClientId);

        Assert.Equal(0, _grants.ConditionalUpdatesToLose);
        Assert.Contains(Jti(response.AccessToken), await TrackedJtisAsync(_factory.GrantStore, amended));
    }

    /// <summary>
    /// A write that cannot be made is answered as temporary: no access token leaves, and the client is not told
    /// its refresh token is bad, which would have it discard one that still works.
    /// </summary>
    [Theory]
    [InlineData(RefreshTokenUsage.ReUse)]
    [InlineData(RefreshTokenUsage.OneTime)]
    public async Task AWriteThatCannotBeMade_IsAnsweredTemporarilyUnavailable(RefreshTokenUsage usage)
    {
        var (presented, _) = await AnAmendingRefreshTokenAsync(usage);
        _grants.ConditionalUpdatesToLose = int.MaxValue;
        var clock = Stopwatch.StartNew();

        var response = await PostRefreshAsync(presented);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(20));
        Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("temporarily_unavailable", body.GetProperty("error").GetString());
        Assert.False(body.TryGetProperty("access_token", out _));

        _grants.ConditionalUpdatesToLose = 0;
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(presented)).StatusCode);
    }

    /// <summary>
    /// A token whose refresh amends a grant, and the key of that grant: itself for a client that reuses it, and
    /// its successor for one that rotates, where presenting the rotated token again within the grace window does.
    /// </summary>
    private async Task<(string Presented, string Amended)> AnAmendingRefreshTokenAsync(
        RefreshTokenUsage usage, string scope = "openid+offline_access")
    {
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.RefreshTokenUsage = usage;
        await _factory.ClientStore.UpsertAsync(client);

        var token = await SignInAsync(scope);
        if (usage == RefreshTokenUsage.ReUse)
            return (token, token);

        _factory.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>().Value.RefreshTokenReuseGraceSeconds = 60;
        var rotated = await PostRefreshAsync(token);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var successor = (await rotated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;
        return (token, successor);
    }

    internal static string Jti(string accessToken) => new JsonWebToken(accessToken).Id;

    /// <summary>The access tokens recorded on a refresh grant, which are the ones revoking it can reach.</summary>
    internal static async Task<List<string>> TrackedJtisAsync(IGrantStore store, string refreshToken)
    {
        var grant = (await store.GetAsync(refreshToken))!;
        var data = JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.RefreshTokenData)!;
        return [.. data.AccessTokens?.Select(t => t.Jti) ?? []];
    }

    private async Task<string> SignInAsync(string scope = "openid+offline_access")
    {
        await _factory.SeedTestUserAsync();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        var authorize = await _client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            $"&response_type=code&scope={scope}&state=t" +
            $"&code_challenge={challenge}&code_challenge_method=S256");
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"]!;

        var response = await PostFormAsync("/connect/token", new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://app.test/callback",
            ["code_verifier"] = verifier,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private Task<HttpResponseMessage> PostFormAsync(string path, Dictionary<string, string> form) =>
        _client.PostAsync(path, new FormUrlEncodedContent(form));

    private Task<HttpResponseMessage> PostRefreshAsync(string refreshToken) =>
        PostFormAsync("/connect/token", new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        });

    /// <summary>Refreshes, asserting the same refresh token comes back, and returns the access token.</summary>
    private async Task<string> RefreshAsync(string refreshToken)
    {
        var response = await PostRefreshAsync(refreshToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(refreshToken, body.GetProperty("refresh_token").GetString());
        return body.GetProperty("access_token").GetString()!;
    }

    private static async Task AssertInvalidGrantAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
    }

    private async Task RevokeAsync(string token) =>
        Assert.Equal(HttpStatusCode.OK, (await PostRevocationAsync(token)).StatusCode);

    private Task<HttpResponseMessage> PostRevocationAsync(string token, string? hint = null)
    {
        var form = new Dictionary<string, string>
        {
            ["token"] = token,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        };
        if (hint is not null)
            form["token_type_hint"] = hint;
        return PostFormAsync("/connect/revocation", form);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("access_token")]
    [InlineData("refresh_token")]
    public async Task ACallerThatHangsUpDuringTheWrite_IsNotLoggedAsAnError(string? hint)
    {
        var accessToken = await RefreshAsync(await SignInAsync());
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _revoked.Held = held;
        var form = new Dictionary<string, string>
        {
            ["token"] = accessToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        };
        if (hint is not null)
            form["token_type_hint"] = hint;
        using var caller = new CancellationTokenSource();

        var sent = _client.PostAsync("/connect/revocation", new FormUrlEncodedContent(form), caller.Token);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sent);
        await _revoked.GivenUp.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromSeconds(1)); // the server finishes after its caller has gone

        Assert.DoesNotContain(_factory.LogSink.Messages,
            m => m.StartsWith("Unhandled exception", StringComparison.Ordinal));
    }

    private Task<HttpResponseMessage> CallUserinfoAsync(string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return _client.SendAsync(request);
    }

    private sealed class RefusingRevokedTokenStore(IRevokedTokenStore inner) : IRevokedTokenStore
    {
        public bool Refuse { get; set; }

        /// <summary>When set, a write waits for its token; completed once one is waiting.</summary>
        public TaskCompletionSource? Held { get; set; }

        /// <summary>Completed once a held write has seen its token cancelled.</summary>
        public TaskCompletionSource GivenUp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task AddAsync(string jti, DateTimeOffset expiresAt, string? clientId = null, CancellationToken ct = default)
        {
            if (Refuse)
                throw new IOException("The store stopped answering.");
            if (Held is { } held)
            {
                held.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    GivenUp.TrySetResult();
                }
            }
            await inner.AddAsync(jti, expiresAt, clientId, ct);
        }

        public Task<bool> IsRevokedAsync(string jti, CancellationToken ct = default) => inner.IsRevokedAsync(jti, ct);

        public Task<bool> TryClaimOnceAsync(
            string key, DateTimeOffset expiresAt, string? clientId = null, CancellationToken ct = default) =>
            inner.TryClaimOnceAsync(key, expiresAt, clientId, ct);
    }
}
