using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A retry inside the reuse grace window that finds its grant busy. Told to send the request again, the client
/// waits the <c>Retry-After</c> and presents the same token, which after the window is replay and ends the user's
/// sessions. So that answer is given only while the retry it asks for still falls inside the window.
/// </summary>
/// <remarks>Time is the test's own: it moves only when the service waits, or when the client does.</remarks>
public sealed class GraceRetryBusyGrantTests : IAsyncLifetime
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(2);

    private readonly AuthagonalTestFactory _factory = new();
    private InterleavingGrantStore _grants = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory.GrantStoreDecorator = inner => _grants = new InterleavingGrantStore(inner);
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        // Once: each seed is a new user under the same address, and every sign-in here is the one user's.
        await _factory.SeedTestUserAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>
    /// The first retry is told to send the request again only while there is time for that, and the retry so
    /// asked for is served once the grant is free.
    /// </summary>
    [Theory]
    // window, seconds after the rotation at which the first retry comes, seconds it takes to give up
    [InlineData(8, 0, 2)]
    [InlineData(10, 0, 4)]
    [InlineData(30, 0, 5)]
    [InlineData(30, 21, 3)]
    public async Task ARetryAskedForByA503_ArrivesInsideTheWindow_AndIsServed(int window, int at, int givesUpAfter)
    {
        var (presented, successor, other) = await ARotatedTokenAsync(window);
        var clock = await ClockAsync(presented, at);
        var started = clock.GetUtcNow();
        _grants.ConditionalUpdatesToLose = int.MaxValue;

        await Assert.ThrowsAsync<GrantBusyException>(() => RefreshAsync(clock, presented));

        Assert.InRange((clock.GetUtcNow() - started).TotalSeconds, givesUpAfter - 0.5, givesUpAfter + 0.3);
        clock.Advance(RetryAfter);
        _grants.ConditionalUpdatesToLose = 0;
        var served = await RefreshAsync(clock, presented);
        Assert.Equal(successor, served.RefreshToken);
        await AssertStillSignedInAsync(successor, other);
    }

    /// <summary>
    /// The time left over is for the answer to reach the client and the next request to reach the server, which on a
    /// loaded server take seconds.
    /// </summary>
    [Theory]
    // window, seconds after the rotation at which the first retry comes, seconds the two journeys take together
    [InlineData(8, 0, 1.9)]
    [InlineData(30, 22, 1.9)]
    public async Task ARetryAskedForByA503_IsServed_ThoughItsJourneysTakeSeconds(int window, int at, double journeys)
    {
        var (presented, successor, other) = await ARotatedTokenAsync(window);
        var clock = await ClockAsync(presented, at);
        _grants.ConditionalUpdatesToLose = int.MaxValue;

        await Assert.ThrowsAsync<GrantBusyException>(() => RefreshAsync(clock, presented));

        clock.Advance(RetryAfter + TimeSpan.FromSeconds(journeys));
        _grants.ConditionalUpdatesToLose = 0;
        var served = await RefreshAsync(clock, presented);
        Assert.Equal(successor, served.RefreshToken);
        await AssertStillSignedInAsync(successor, other);
    }

    /// <summary>
    /// Where the grant stays busy through that retry as well, it is not invited to come again: it is refused, and
    /// nothing is revoked.
    /// </summary>
    [Theory]
    [InlineData(5, 0)]
    [InlineData(7, 0)]
    [InlineData(5, 4)]
    [InlineData(7, 6)]
    [InlineData(30, 29)]
    [InlineData(2, 0)]
    public async Task ARetryThatCannotBeInvitedBack_IsRefused_AndEndsNothing(int window, int at)
    {
        var (presented, successor, other) = await ARotatedTokenAsync(window);
        var clock = await ClockAsync(presented, at);
        _grants.ConditionalUpdatesToLose = int.MaxValue;

        // Follow every invitation the server gives, waiting as long as it says.
        var invited = 0;
        Exception answer;
        while (true)
        {
            answer = (await Record.ExceptionAsync(() => RefreshAsync(clock, presented)))!;
            if (answer is not GrantBusyException || ++invited > 10)
                break;
            clock.Advance(RetryAfter);
        }

        Assert.IsType<TokenRefusedException>(answer);
        _grants.ConditionalUpdatesToLose = 0;
        await AssertStillSignedInAsync(successor, other);
    }

    /// <summary>With no time left for another retry, this one keeps trying rather than give up early.</summary>
    [Theory]
    [InlineData(5, 4)]
    [InlineData(7, 6)]
    [InlineData(30, 29)]
    public async Task ARetryNearTheEndOfTheWindow_IsServedOnceTheGrantIsFree(int window, int at)
    {
        var (presented, successor, other) = await ARotatedTokenAsync(window);
        var clock = await ClockAsync(presented, at);
        _grants.ConditionalUpdatesToLose = 25;

        var served = await RefreshAsync(clock, presented);

        Assert.Equal(successor, served.RefreshToken);
        Assert.Equal(0, _grants.ConditionalUpdatesToLose);
        await AssertStillSignedInAsync(successor, other);
    }

    /// <summary>
    /// One write that is slow to report a lost race can use up the time in which another retry could be asked
    /// for. This one then carries on and is served, rather than refused after a single attempt.
    /// </summary>
    [Theory]
    // window, seconds after the rotation at which the retry comes, seconds the lost write takes
    [InlineData(8, 1, 3)]
    [InlineData(8, 0, 4)]
    [InlineData(30, 23, 3)]
    public async Task ARetryWhoseOneLostWriteWasSlow_IsStillServed(int window, int at, double writeTakes)
    {
        var (presented, successor, other) = await ARotatedTokenAsync(window);
        var clock = await ClockAsync(presented, at);
        _grants.ConditionalUpdatesToLose = 1;
        _grants.OnUpdateLost = () => clock.Advance(TimeSpan.FromSeconds(writeTakes));

        var served = await RefreshAsync(clock, presented);

        Assert.Equal(successor, served.RefreshToken);
        await AssertStillSignedInAsync(successor, other);
    }

    /// <summary>
    /// A retry that carries on past the point where it could ask to be sent again writes more than once. The client
    /// may use the successor between those writes; that ends this retry and nothing else.
    /// </summary>
    [Theory]
    [InlineData(8, 1, 3)]
    [InlineData(8, 0, 4)]
    [InlineData(30, 23, 3)]
    public async Task ASuccessorUsedBeforeASlowRetryWritesAgain_RefusesThatRetryOnly(int window, int at, double writeTakes)
    {
        var (presented, successor, other) = await ARotatedTokenAsync(window);
        var clock = await ClockAsync(presented, at);
        string? next = null;
        _grants.ConditionalUpdatesToLose = 1;
        _grants.OnUpdateLost = () =>
        {
            clock.Advance(TimeSpan.FromSeconds(writeTakes));
            _grants.BeforeNextConditionalUpdate = async () => next = await RotateAsync(successor);
        };

        await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAsync(clock, presented));

        Assert.NotNull(next);
        await AssertStillSignedInAsync(next, other);
    }

    private async Task<string> RotateAsync(string refreshToken)
    {
        var response = await PostRefreshAsync(refreshToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;
    }

    /// <summary>A lost write that takes the whole of the time a write is given is where that ends.</summary>
    [Fact]
    public async Task ARetryWhoseLostWriteTookTheWholeWriteTime_IsRefused_AndEndsNothing()
    {
        var (presented, successor, other) = await ARotatedTokenAsync(5);
        var clock = await ClockAsync(presented, 0);
        _grants.ConditionalUpdatesToLose = 1;
        _grants.OnUpdateLost = () => clock.Advance(TimeSpan.FromSeconds(6));

        await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAsync(clock, presented));

        await AssertStillSignedInAsync(successor, other);
    }

    /// <summary>
    /// The window is judged on when the request arrived, so a retry that came inside it is not read as replay
    /// because the server was long over reading its grant.
    /// </summary>
    [Theory]
    // window, seconds after the rotation at which the retry comes, seconds the read of its grant takes
    [InlineData(5, 4, 1.5)]
    [InlineData(30, 29, 5)]
    public async Task ARetryThatArrivedInsideTheWindow_IsServed_HoweverLongTheGrantReadTakes(
        int window, int at, double readTakes)
    {
        var (presented, successor, other) = await ARotatedTokenAsync(window);
        var clock = await ClockAsync(presented, at);
        _grants.AfterNextRead(presented, () =>
        {
            clock.Advance(TimeSpan.FromSeconds(readTakes));
            return Task.CompletedTask;
        });

        var served = await RefreshAsync(clock, presented);

        Assert.Equal(successor, served.RefreshToken);
        await AssertStillSignedInAsync(successor, other);
    }

    /// <summary>A retry that arrives after the window is replay, as before, and ends the user's sign-ins.</summary>
    [Fact]
    public async Task ARetryThatArrivedAfterTheWindow_IsReplay_AndRevokes()
    {
        var (presented, successor, other) = await ARotatedTokenAsync(5);
        var clock = await ClockAsync(presented, 6);

        var refused = await Assert.ThrowsAsync<TokenRefusedException>(() => RefreshAsync(clock, presented));

        Assert.Contains("replay detected", refused.Message);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(successor)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>A rotation that loses the race for its token is judged again on when it arrived.</summary>
    [Fact]
    public async Task ARotationThatLostTheRace_IsJudgedOnWhenItArrived()
    {
        _factory.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>().Value.RefreshTokenReuseGraceSeconds = 5;
        var other = await SignInAsync();
        var presented = await SignInAsync();
        var clock = new SteppingClock(DateTimeOffset.UtcNow);
        string? successor = null;
        _grants.LoseNextClaimTo(async () =>
        {
            successor = await RotateAsync(presented);
            clock.Advance(TimeSpan.FromSeconds(10));
        });

        var served = await RefreshAsync(clock, presented);

        Assert.Equal(successor, served.RefreshToken);
        await AssertStillSignedInAsync(successor!, other);
    }

    /// <summary>The successor of the retried token works, and so does the user's other sign-in at the client.</summary>
    private async Task AssertStillSignedInAsync(string successor, string other)
    {
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(successor)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostRefreshAsync(other)).StatusCode);
    }

    /// <summary>A rotated token, its successor, and a second sign-in of the same user.</summary>
    private async Task<(string Presented, string Successor, string Other)> ARotatedTokenAsync(int window)
    {
        _factory.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>().Value.RefreshTokenReuseGraceSeconds = window;
        var other = await SignInAsync();
        var presented = await SignInAsync();
        var rotated = await PostRefreshAsync(presented);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var successor = (await rotated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;
        return (presented, successor, other);
    }

    private async Task<SteppingClock> ClockAsync(string presented, int secondsAfterRotation) =>
        new((await _factory.GrantStore.GetAsync(presented))!.ConsumedAt!.Value
            + TimeSpan.FromSeconds(secondsAfterRotation) + TimeSpan.FromMilliseconds(100));

    private async Task<TokenResponse> RefreshAsync(TimeProvider clock, string refreshToken)
    {
        using var scope = _factory.Services.CreateScope();
        var service = (ProtocolTokenService)scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();
        service.Clock = clock;
        return await service.HandleRefreshTokenAsync(refreshToken, AuthagonalTestFactory.TestClientId);
    }

    private async Task<string> SignInAsync()
    {
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        var authorize = await _client.GetAsync(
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
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private Task<HttpResponseMessage> PostRefreshAsync(string refreshToken) =>
        _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));

    /// <summary>A clock that a wait moves on by exactly its length, at once.</summary>
    internal sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private long _elapsed;

        public override DateTimeOffset GetUtcNow() => start + TimeSpan.FromTicks(Interlocked.Read(ref _elapsed));
        public override long GetTimestamp() => Interlocked.Read(ref _elapsed);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan by) => Interlocked.Add(ref _elapsed, by.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Advance(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Fired();
        }

        private sealed class Fired : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
