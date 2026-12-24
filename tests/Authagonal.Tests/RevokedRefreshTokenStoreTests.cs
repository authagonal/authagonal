using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.SqlProvider.Sql;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// What revoking a refresh token leaves behind, over each <see cref="IGrantStore"/> implementation: the user's
/// other sessions go on refreshing, replay detection and sign-out still end what they are meant to, and the
/// record of a revoked token goes when it expires. A grace window of 0 is the Server host's default.
/// </summary>
public abstract class RevokedRefreshTokenTestsBase : IAsyncLifetime
{
    private const string Revoked = "Refresh token has been revoked";
    private const string Replay = "Refresh token has been revoked (replay detected)";
    private const string Unknown = "Invalid refresh token";

    private AuthagonalTestFactory _factory = null!;
    private InterleavingGrantStore _grants = null!;
    private HttpClient _client = null!;
    private string _user = null!;

    private IGrantStore Store { get; set; } = null!;

    protected abstract Task<IGrantStore> CreateStoreAsync();

    public async Task InitializeAsync()
    {
        Store = await CreateStoreAsync();
        _factory = new AuthagonalTestFactory { GrantStoreDecorator = _ => _grants = new InterleavingGrantStore(Store) };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _user = (await _factory.SeedTestUserAsync()).Id;
    }

    public virtual async Task DisposeAsync() => await _factory.DisposeAsync();

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task RevokingARotatedToken_LeavesTheOtherSessionRefreshing(int grace)
    {
        var (first, second, other) = await RotatedChainAndOtherSessionAsync(grace);

        await RevokeAsync(first);

        Assert.Equal(Revoked, await RefreshOutcomeAsync(second));
        Assert.Equal(Unknown, await RefreshOutcomeAsync(first));
        await AssertRefreshesAsync(other);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task ARefreshOfTheLiveTokenDuringTheRevocation_LeavesTheOtherSessionRefreshing(int grace)
    {
        var (first, second, other) = await RotatedChainAndOtherSessionAsync(grace);
        var during = "not run";
        _grants.BeforeNextRemove(async () => during = await RefreshOutcomeAsync(second));

        await RevokeAsync(first);

        Assert.Equal(Revoked, during);
        await AssertRefreshesAsync(other);
    }

    [Fact]
    public async Task WithAGraceWindow_ARetryBeforeTheRevocationsRemove_LeavesTheOtherSessionRefreshing()
    {
        var (first, _, other) = await RotatedChainAndOtherSessionAsync(30);
        var during = "not run";
        _grants.BeforeNextRemove(async () => during = await RefreshOutcomeAsync(first));

        await RevokeAsync(first);

        Assert.Equal(Revoked, during);
        await AssertRefreshesAsync(other);
    }

    [Fact]
    public async Task WithAGraceWindow_ARetryOvertakenByTheWholeRevocation_LeavesTheOtherSessionRefreshing()
    {
        var (first, _, other) = await RotatedChainAndOtherSessionAsync(30);
        _grants.AfterNextRead(first, () => RevokeAsync(first));

        Assert.Equal(Revoked, await RefreshOutcomeAsync(first));

        await AssertRefreshesAsync(other);
    }

    /// <summary>With no window a rotated token presented for a refresh is replay, revocation or not.</summary>
    [Fact]
    public async Task WithNoGraceWindow_ARefreshOfTheRotatedTokenBeforeItIsRemoved_IsReplay()
    {
        var (first, _, other) = await RotatedChainAndOtherSessionAsync(0);
        var during = "not run";
        _grants.BeforeNextRemove(async () => during = await RefreshOutcomeAsync(first));

        await RevokeAsync(first);

        Assert.Equal(Replay, during);
        Assert.Equal(Unknown, await RefreshOutcomeAsync(other));
    }

    [Theory]
    [InlineData("claim")]
    [InlineData("remove")]
    public async Task WithAGraceWindow_AFailedRevocation_LeavesTheOtherSessionRefreshing(string failsAt)
    {
        var (first, second, other) = await RotatedChainAndOtherSessionAsync(30);
        await FailRevocationAsync(first, failsAt);

        Assert.Equal(Revoked, await RefreshOutcomeAsync(first));
        Assert.Equal(Revoked, await RefreshOutcomeAsync(second));
        other = await AssertRefreshesAsync(other);

        await RevokeAsync(first);

        Assert.Equal(Unknown, await RefreshOutcomeAsync(first));
        await AssertRefreshesAsync(other);
    }

    /// <summary>With no window the rotated token is not presented here: that is replay, revocation or not.</summary>
    [Theory]
    [InlineData("claim")]
    [InlineData("remove")]
    public async Task WithNoGraceWindow_AFailedRevocation_LeavesTheOtherSessionRefreshing(string failsAt)
    {
        var (first, second, other) = await RotatedChainAndOtherSessionAsync(0);
        await FailRevocationAsync(first, failsAt);

        Assert.Equal(Revoked, await RefreshOutcomeAsync(second));
        other = await AssertRefreshesAsync(other);

        await RevokeAsync(first);

        Assert.Equal(Unknown, await RefreshOutcomeAsync(first));
        await AssertRefreshesAsync(other);
    }

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(30, 2, 0)]   // inside the window, but the successor has itself been rotated
    [InlineData(1, 1, 1500)] // after the window has closed
    public async Task AReplayedRotatedToken_EndsItsSessionsRefresh(int grace, int rotations, int waitMilliseconds)
    {
        SetGraceWindow(grace);
        var first = (await SignInAsync()).RefreshToken;
        var live = first;
        for (var i = 0; i < rotations; i++)
            live = await AssertRefreshesAsync(live);
        await Task.Delay(waitMilliseconds);

        Assert.Equal(Replay, await RefreshOutcomeAsync(first));

        Assert.Equal(Unknown, await RefreshOutcomeAsync(live));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task SigningOut_LeavesNoUsableRefreshGrant(int grace)
    {
        var (rotated, claimed, live) = await RotatedChainAndOtherSessionAsync(grace);
        await RevokeAsync(rotated);
        var predecessor = (await SignInElsewhereAsync()).RefreshToken;
        var revokedLive = await AssertRefreshesAsync(predecessor);
        await RevokeAsync(revokedLive);
        var earlier = (await SignInElsewhereAsync()).RefreshToken;
        var current = await AssertRefreshesAsync(earlier);

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/api/auth/logout", null)).StatusCode);

        foreach (var handle in new[] { rotated, claimed, live, predecessor, revokedLive, earlier, current })
        {
            Assert.Null(await Store.GetAsync(handle));
            Assert.Equal(Unknown, await RefreshOutcomeAsync(handle));
        }

        Assert.DoesNotContain(await Store.GetBySubjectAsync(_user), g => g.Type == PersistedGrantTypes.RefreshToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRecordOfARevokedToken_IsCleanedUpOnceExpired(bool nameTheRotatedToken)
    {
        var (first, second, _) = await RotatedChainAndOtherSessionAsync(0);
        await RevokeAsync(nameTheRotatedToken ? first : second);
        var record = await Store.GetAsync(second);
        Assert.NotNull(record?.ConsumedAt);

        // Control: the sweep leaves it until it has expired.
        await Store.RemoveExpiredAsync(DateTimeOffset.UtcNow);
        Assert.NotNull(await Store.GetAsync(second));

        await Store.RemoveExpiredAsync(record.ExpiresAt.AddMinutes(1));

        Assert.Null(await Store.GetAsync(second));
        Assert.DoesNotContain(await Store.GetBySubjectAsync(_user), g => g.Type == PersistedGrantTypes.RefreshToken);
    }

    // first has been rotated to second; other is a second sign-in of the same user at the same client.
    private async Task<(string First, string Second, string Other)> RotatedChainAndOtherSessionAsync(int grace)
    {
        SetGraceWindow(grace);
        var first = (await SignInAsync()).RefreshToken;
        var other = (await SignInElsewhereAsync()).RefreshToken;
        return (first, await AssertRefreshesAsync(first), other);
    }

    private void SetGraceWindow(int seconds) =>
        _factory.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>().Value
            .RefreshTokenReuseGraceSeconds = seconds;

    private async Task FailRevocationAsync(string token, string failsAt)
    {
        if (failsAt == "claim")
            _grants.AfterNextConsume(() => throw new IOException("The store stopped answering."));
        else
            _grants.FailNextRemove();

        Assert.Equal(HttpStatusCode.InternalServerError, (await PostRevocationAsync(token)).StatusCode);
    }

    private Task<HttpResponseMessage> PostRevocationAsync(string token) =>
        _client.PostAsync("/connect/revocation", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));

    private async Task RevokeAsync(string token) =>
        Assert.Equal(HttpStatusCode.OK, (await PostRevocationAsync(token)).StatusCode);

    private Task<HttpResponseMessage> PostRefreshAsync(string refreshToken) =>
        _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));

    /// <summary>"200", or the description of the invalid_grant the refresh was answered with.</summary>
    private async Task<string> RefreshOutcomeAsync(string refreshToken)
    {
        var response = await PostRefreshAsync(refreshToken);
        if (response.StatusCode == HttpStatusCode.OK)
            return "200";

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
        return body.GetProperty("error_description").GetString()!;
    }

    private async Task<string> AssertRefreshesAsync(string refreshToken)
    {
        var response = await PostRefreshAsync(refreshToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("refresh_token").GetString()!;
    }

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

        var response = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://app.test/callback",
            ["code_verifier"] = verifier,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("refresh_token").GetString()!, body.GetProperty("access_token").GetString()!);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class InMemoryRevokedRefreshTokenTests : RevokedRefreshTokenTestsBase
{
    protected override Task<IGrantStore> CreateStoreAsync() => Task.FromResult<IGrantStore>(new InMemoryGrantStore());
}

public sealed class SqliteRevokedRefreshTokenTests : RevokedRefreshTokenTestsBase
{
    private readonly SqlDataSource _source = SqlTestSource.Sqlite();

    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.SqlAsync(_source);

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
    }
}

[Collection("Dynamo")]
public sealed class DynamoRevokedRefreshTokenTests(DynamoFixture dynamo) : RevokedRefreshTokenTestsBase
{
    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.DynamoAsync(dynamo);
}

[Collection("Azurite")]
public sealed class TableRevokedRefreshTokenTests(AzuriteFixture azurite) : RevokedRefreshTokenTestsBase
{
    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.TableAsync(azurite);
}
