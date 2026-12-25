using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Tests.Infrastructure;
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
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory.GrantStoreDecorator = inner => _grants = new InterleavingGrantStore(inner);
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

    /// <summary>Ten at once, all working from the same read: each succeeds and each is tracked.</summary>
    [Fact]
    public async Task TenConcurrentRefreshes_AllSucceedAndAreAllTracked()
    {
        const int concurrent = 10;
        var token = await SignInAsync();
        _grants.GatherReads(token, concurrent);

        var accessTokens = await Task.WhenAll(
            Enumerable.Range(0, concurrent).Select(_ => Task.Run(() => RefreshAsync(token))));

        var tracked = await TrackedJtisAsync(_factory.GrantStore, token);
        Assert.Empty(accessTokens.Select(Jti).Except(tracked));
        await RevokeAsync(token);
        foreach (var accessToken in accessTokens)
            Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(accessToken)).StatusCode);
    }

    internal static string Jti(string accessToken) => new JsonWebToken(accessToken).Id;

    /// <summary>The access tokens recorded on a refresh grant, which are the ones revoking it can reach.</summary>
    internal static async Task<List<string>> TrackedJtisAsync(IGrantStore store, string refreshToken)
    {
        var grant = (await store.GetAsync(refreshToken))!;
        var data = JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.RefreshTokenData)!;
        return [.. data.AccessTokens?.Select(t => t.Jti) ?? []];
    }

    private async Task<string> SignInAsync()
    {
        await _factory.SeedTestUserAsync();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        var authorize = await _client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            "&response_type=code&scope=openid+offline_access&state=t" +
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

    private async Task RevokeAsync(string token)
    {
        var response = await PostFormAsync("/connect/revocation", new()
        {
            ["token"] = token,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task<HttpResponseMessage> CallUserinfoAsync(string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return _client.SendAsync(request);
    }
}
