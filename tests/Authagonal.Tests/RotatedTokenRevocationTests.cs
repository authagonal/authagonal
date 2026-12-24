using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Protocol;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// Revoking any refresh token of a rotation chain ends the live end of that chain, not only the row
/// that was named, and leaves the user's other chains at the client alone.
/// </summary>
public sealed class RotatedTokenRevocationTests : IAsyncLifetime
{
    private const string OtherClientId = "other-client";

    private readonly AuthagonalTestFactory _factory = new();
    private InterleavingGrantStore _grants = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory.GrantStoreDecorator = inner => _grants = new InterleavingGrantStore(inner);
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();
        await _factory.ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = OtherClientId,
            ClientName = "Other",
            RequireClientSecret = false,
        });
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData(null)]
    [InlineData("refresh_token")]
    [InlineData("access_token")]
    public async Task RevokingARotatedToken_EndsItsSuccessor(string? hint)
    {
        var (first, _) = await SignInAsync();
        var (second, secondAccess) = await RefreshAsync(first);
        Assert.Equal(HttpStatusCode.OK, (await CallUserinfoAsync(secondAccess)).StatusCode);

        await RevokeAsync(first, hint: hint);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(secondAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(second)).StatusCode);
    }

    [Fact]
    public async Task RevokingAnOlderTokenOfALongerChain_EndsTheLiveEnd()
    {
        var (first, _) = await SignInAsync();
        var (second, _) = await RefreshAsync(first);
        var (third, thirdAccess) = await RefreshAsync(second);

        await RevokeAsync(first);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(thirdAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(third)).StatusCode);
    }

    /// <summary>The control: the live token is revocable.</summary>
    [Fact]
    public async Task RevokingTheLiveToken_EndsIt()
    {
        var (first, _) = await SignInAsync();
        var (second, secondAccess) = await RefreshAsync(first);

        await RevokeAsync(second);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(secondAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(second)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherClient_CannotRevokeTheChain(bool nameTheRotatedToken)
    {
        var (first, _) = await SignInAsync();
        var (second, secondAccess) = await RefreshAsync(first);

        await RevokeAsync(nameTheRotatedToken ? first : second, OtherClientId);

        Assert.Equal(HttpStatusCode.OK, (await CallUserinfoAsync(secondAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(second)).StatusCode);
    }

    [Fact]
    public async Task RevokingARotatedToken_LeavesTheUsersOtherSessionAlone()
    {
        var (first, _) = await SignInAsync();
        var (other, otherAccess) = await SignInElsewhereAsync();
        var (second, secondAccess) = await RefreshAsync(first);

        await RevokeAsync(first);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(secondAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(second)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CallUserinfoAsync(otherAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>The control: presenting a rotated token for a refresh is replay, which ends every session.</summary>
    [Fact]
    public async Task ReusingARotatedToken_StillEndsTheUsersOtherSession()
    {
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        await RefreshAsync(first);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(first)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>The second revocation finds the token claimed by the first, which has not finished.</summary>
    [Fact]
    public async Task ATokenRevokedTwiceAtOnce_LeavesTheUsersOtherSessionAlone()
    {
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        _grants.AfterNextConsume(() => RevokeAsync(first));

        await RevokeAsync(first);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    [Fact]
    public async Task ATokenRotatedWhileItIsBeingRevoked_LeavesNoLiveSuccessor()
    {
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        (string RefreshToken, string AccessToken) successor = default;
        _grants.AfterNextRead(first, async () => successor = await RefreshAsync(first));

        await RevokeAsync(first);

        Assert.NotNull(successor.RefreshToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(successor.AccessToken!)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(successor.RefreshToken!)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>The refresh arrives after the revocation has claimed the token and before it has finished.</summary>
    [Theory]
    [InlineData(RefreshTokenUsage.OneTime)]
    [InlineData(RefreshTokenUsage.ReUse)]
    public async Task ARefreshMeetingATokenBeingRevoked_IsRefusedAndLeavesTheOtherSessionAlone(RefreshTokenUsage usage)
    {
        await UseRefreshTokensAsync(usage);
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        HttpResponseMessage? racing = null;
        _grants.AfterNextConsume(async () => racing = await PostRefreshAsync(first));

        await RevokeAsync(first);

        await AssertInvalidGrantAsync(racing!);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>The refresh reads the token while it is live, and the revocation claims it before the refresh can.</summary>
    [Theory]
    [InlineData(RefreshTokenUsage.OneTime)]
    [InlineData(RefreshTokenUsage.ReUse)]
    public async Task ARefreshOvertakenByARevocation_IsRefusedAndLeavesTheOtherSessionAlone(RefreshTokenUsage usage)
    {
        await UseRefreshTokensAsync(usage);
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        var claimed = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var revocation = Task.CompletedTask;
        _grants.AfterNextRead(first, async () =>
        {
            _grants.AfterNextConsume(() =>
            {
                claimed.SetResult();
                return release.Task;
            });
            revocation = Task.Run(() => RevokeAsync(first));
            await claimed.Task;
        });

        var refresh = await PostRefreshAsync(first);
        release.SetResult();
        await revocation;

        await AssertInvalidGrantAsync(refresh);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>
    /// A client that retries the token it has just rotated, within the grace window, while the successor is
    /// being revoked.
    /// </summary>
    [Fact]
    public async Task ARetryWhoseSuccessorIsBeingRevoked_IsRefusedAndLeavesTheOtherSessionAlone()
    {
        OpenGraceWindow();
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        var (second, _) = await RefreshAsync(first);
        HttpResponseMessage? retry = null;
        _grants.AfterNextConsume(async () => retry = await PostRefreshAsync(first));

        await RevokeAsync(second);

        await AssertInvalidGrantAsync(retry!);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>
    /// A client that retries the token it has just rotated, within the grace window, while a revocation of that
    /// token has claimed its successor and not yet removed the token itself.
    /// </summary>
    [Fact]
    public async Task ARetryOfARotatedTokenBeingRevoked_IsRefusedAndLeavesTheOtherSessionAlone()
    {
        OpenGraceWindow();
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        await RefreshAsync(first);
        HttpResponseMessage? retry = null;
        _grants.AfterNextConsume(async () => retry = await PostRefreshAsync(first));

        await RevokeAsync(first);

        await AssertInvalidGrantAsync(retry!);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>
    /// A client that retries the token it has just rotated, within the grace window: the retry reads the token,
    /// and a revocation of it runs to completion before the retry looks for the successor.
    /// </summary>
    [Fact]
    public async Task ARetryOvertakenByACompletedRevocation_IsRefusedAndLeavesTheOtherSessionAlone()
    {
        OpenGraceWindow();
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        await RefreshAsync(first);
        _grants.AfterNextRead(first, () => RevokeAsync(first));

        var retry = await PostRefreshAsync(first);

        await AssertInvalidGrantAsync(retry);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>
    /// The store stops answering when the revocation comes to remove the presented token. The access tokens are
    /// revoked by then and the successor is claimed, so there is nothing to use whether or not the client asks
    /// again, and presenting either token ends nothing else.
    /// </summary>
    [Fact]
    public async Task ARevocationThatFailsAtItsRemove_LeavesNothingUsable()
    {
        OpenGraceWindow();
        var (first, firstAccess) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        var (second, secondAccess) = await RefreshAsync(first);
        _grants.FailNextRemove();
        var form = new Dictionary<string, string> { ["token"] = first, ["client_id"] = AuthagonalTestFactory.TestClientId };
        Assert.Equal(HttpStatusCode.InternalServerError, (await PostFormAsync("/connect/revocation", form)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(firstAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(secondAccess)).StatusCode);
        await AssertInvalidGrantAsync(await PostRefreshAsync(first));
        await AssertInvalidGrantAsync(await PostRefreshAsync(second));

        await RevokeAsync(first);

        await AssertInvalidGrantAsync(await PostRefreshAsync(first));
        await AssertInvalidGrantAsync(await PostRefreshAsync(second));
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>
    /// The live token is revoked, and the client then retries the one it rotated to get it, within the grace window.
    /// </summary>
    [Fact]
    public async Task ARetryAfterTheLiveTokenIsRevoked_IsRefusedAndLeavesTheOtherSessionAlone()
    {
        OpenGraceWindow();
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        var (second, _) = await RefreshAsync(first);
        await RevokeAsync(second);

        await AssertInvalidGrantAsync(await PostRefreshAsync(first));

        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>
    /// The first token of a chain of three is revoked, and the client then retries the second, within the grace
    /// window.
    /// </summary>
    [Fact]
    public async Task ARetryAfterAnOlderTokenIsRevoked_IsRefusedAndLeavesTheOtherSessionAlone()
    {
        OpenGraceWindow();
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        var (second, _) = await RefreshAsync(first);
        await RefreshAsync(second);
        await RevokeAsync(first);

        await AssertInvalidGrantAsync(await PostRefreshAsync(second));

        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    [Fact]
    public async Task ARevokedLiveToken_IsKeptAndIntrospectsAsInactive()
    {
        OpenGraceWindow();
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        var (second, _) = await RefreshAsync(first);
        Assert.True(await IntrospectsAsActiveAsync(second));

        await RevokeAsync(second);

        Assert.NotNull(await _factory.GrantStore.GetAsync(second));
        Assert.False(await IntrospectsAsActiveAsync(second));
        // Asked again, the revocation answers the same and changes nothing.
        await RevokeAsync(second);
        Assert.False(await IntrospectsAsActiveAsync(second));
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>The first attempt fails after claiming the live end of the chain; the client asks again.</summary>
    [Fact]
    public async Task ARevocationRetriedAfterAFailure_StillEndsTheLiveEndAndItsAccessTokens()
    {
        var (first, _) = await SignInAsync();
        var (other, _) = await SignInElsewhereAsync();
        var (second, secondAccess) = await RefreshAsync(first);
        var (third, thirdAccess) = await RefreshAsync(second);
        _grants.AfterNextConsume(() => throw new IOException("The store stopped answering."));
        var form = new Dictionary<string, string> { ["token"] = first, ["client_id"] = AuthagonalTestFactory.TestClientId };
        Assert.Equal(HttpStatusCode.InternalServerError, (await PostFormAsync("/connect/revocation", form)).StatusCode);

        await RevokeAsync(first);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(secondAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallUserinfoAsync(thirdAccess)).StatusCode);
        await AssertInvalidGrantAsync(await PostRefreshAsync(third));
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    // The server host refuses any reuse by default; this is the deployment that opens a window.
    private void OpenGraceWindow() =>
        _factory.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>().Value
            .RefreshTokenReuseGraceSeconds = 30;

    /// <summary>
    /// Introspects a refresh token as the client it was issued to, which holds a secret for the length of the call:
    /// introspection refuses a public client.
    /// </summary>
    private async Task<bool> IntrospectsAsActiveAsync(string refreshToken)
    {
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.RequireClientSecret = true;
        client.ClientSecretHashes =
            (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId))!.ClientSecretHashes;
        await _factory.ClientStore.UpsertAsync(client);

        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshToken }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
            Encoding.UTF8.GetBytes(
                $"{AuthagonalTestFactory.TestClientId}:{AuthagonalTestFactory.AdminClientSecret}")));
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var active = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("active").GetBoolean();

        client.RequireClientSecret = false;
        client.ClientSecretHashes = [];
        await _factory.ClientStore.UpsertAsync(client);
        return active;
    }

    private async Task UseRefreshTokensAsync(RefreshTokenUsage usage)
    {
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.RefreshTokenUsage = usage;
        await _factory.ClientStore.UpsertAsync(client);
    }

    private static async Task AssertInvalidGrantAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
    }

    /// <summary>A second sign-in of the same user at the same client, from a browser of its own.</summary>
    private Task<(string RefreshToken, string AccessToken)> SignInElsewhereAsync() =>
        SignInAsync(_factory.CreateClient(new() { AllowAutoRedirect = false }));

    private async Task<(string RefreshToken, string AccessToken)> SignInAsync(HttpClient? browser = null)
    {
        browser ??= _client;
        await browser.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        var authorize = await browser.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            "&response_type=code&scope=openid+offline_access&state=t" +
            $"&code_challenge={challenge}&code_challenge_method=S256");
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"]!;

        return await ReadTokensAsync(await PostFormAsync("/connect/token", new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://app.test/callback",
            ["code_verifier"] = verifier,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private Task<HttpResponseMessage> PostFormAsync(string path, Dictionary<string, string> form) =>
        _client.PostAsync(path, new FormUrlEncodedContent(form));

    private static async Task<(string RefreshToken, string AccessToken)> ReadTokensAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("refresh_token").GetString()!, body.GetProperty("access_token").GetString()!);
    }

    private Task<HttpResponseMessage> PostRefreshAsync(string refreshToken) =>
        PostFormAsync("/connect/token", new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        });

    private async Task<(string RefreshToken, string AccessToken)> RefreshAsync(string refreshToken) =>
        await ReadTokensAsync(await PostRefreshAsync(refreshToken));

    private async Task RevokeAsync(string token, string clientId = AuthagonalTestFactory.TestClientId, string? hint = null)
    {
        var form = new Dictionary<string, string> { ["token"] = token, ["client_id"] = clientId };
        if (hint is not null) form["token_type_hint"] = hint;

        Assert.Equal(HttpStatusCode.OK, (await PostFormAsync("/connect/revocation", form)).StatusCode);
    }

    private Task<HttpResponseMessage> CallUserinfoAsync(string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return _client.SendAsync(request);
    }
}
