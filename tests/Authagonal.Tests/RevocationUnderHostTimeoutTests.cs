using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A revocation that the host's own request timeout ends is answered as the host configured its timeouts, whether
/// <c>UseRequestTimeouts</c> runs before <c>UseAuthagonal</c> or after it.
/// </summary>
public sealed class RevocationUnderHostTimeoutTests : IAsyncLifetime
{
    private const string Body = "the host's timeout answer";

    private readonly AuthagonalTestFactory _factory = new();
    private HoldingRevokedTokenStore _revoked = null!;
    private HttpClient _client = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData("before", "access", null)]
    [InlineData("before", "access", "access_token")]
    [InlineData("before", "access", "refresh_token")]
    [InlineData("before", "refresh", null)]
    [InlineData("after", "access", null)]
    [InlineData("after", "access", "access_token")]
    [InlineData("after", "access", "refresh_token")]
    [InlineData("after", "refresh", null)]
    public async Task ARevocationTheHostTimedOut_GetsTheHostsAnswer(string timeouts, string revoke, string? hint)
    {
        await StartAsync(timeouts);
        var (accessToken, refreshToken) = await SignInAsync();
        _revoked.Hold = true;
        SetTimeout(TimeSpan.FromSeconds(1));

        var response = await RevokeAsync(revoke == "access" ? accessToken : refreshToken, hint);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(Body, await response.Content.ReadAsStringAsync());
        Assert.Equal(TimeSpan.FromSeconds(7), response.Headers.RetryAfter?.Delta);
        Assert.DoesNotContain(_factory.LogSink.Messages,
            m => m.StartsWith("Unhandled exception", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public async Task ACallerThatHangsUpBeforeTheTimeout_IsNotLoggedAsAnError(string timeouts)
    {
        await StartAsync(timeouts);
        var (accessToken, _) = await SignInAsync();
        _revoked.Hold = true;
        SetTimeout(TimeSpan.FromMinutes(5));
        using var caller = new CancellationTokenSource();

        var sent = RevokeAsync(accessToken, hint: null, caller.Token);
        await _revoked.Holding.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sent);
        await _revoked.GivenUp.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromSeconds(1)); // the server finishes after its caller has gone

        Assert.DoesNotContain(_factory.LogSink.Messages,
            m => m.StartsWith("Unhandled exception", StringComparison.Ordinal));
    }

    private async Task StartAsync(string timeouts)
    {
        _revoked = new HoldingRevokedTokenStore(_factory.RevokedTokenStore);
        _factory.ConfigureServices = services =>
        {
            services.AddSingleton<IRevokedTokenStore>(_revoked);
            services.AddRequestTimeouts();
            if (timeouts == "before")
                services.AddSingleton<IStartupFilter, TimeoutsBeforeThePipeline>();
        };
        if (timeouts == "after")
            _factory.MapHostEndpoints = routes => ((WebApplication)routes).UseRequestTimeouts();
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
    }

    /// <summary>Set once the sign-in is done, so that only the revocation is timed. Read on every request.</summary>
    private void SetTimeout(TimeSpan timeout) =>
        _factory.Services.GetRequiredService<IOptionsMonitor<RequestTimeoutOptions>>().CurrentValue.DefaultPolicy =
            new RequestTimeoutPolicy
            {
                Timeout = timeout,
                TimeoutStatusCode = StatusCodes.Status503ServiceUnavailable,
                WriteTimeoutResponse = async context =>
                {
                    context.Response.Headers.RetryAfter = "7";
                    await context.Response.WriteAsync(Body);
                },
            };

    private Task<HttpResponseMessage> RevokeAsync(string token, string? hint, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["token"] = token,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        };
        if (hint is not null)
            form["token_type_hint"] = hint;
        return _client.PostAsync("/connect/revocation", new FormUrlEncodedContent(form), ct);
    }

    private async Task<(string AccessToken, string RefreshToken)> SignInAsync()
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
        return (body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class TimeoutsBeforeThePipeline : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseRequestTimeouts();
            next(app);
        };
    }

    /// <summary>A store whose write, once held, ends only when its caller's token is cancelled.</summary>
    private sealed class HoldingRevokedTokenStore(IRevokedTokenStore inner) : IRevokedTokenStore
    {
        public bool Hold { get; set; }

        /// <summary>Completed once a write is held.</summary>
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completed once a held write has seen its token cancelled.</summary>
        public TaskCompletionSource GivenUp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task AddAsync(string jti, DateTimeOffset expiresAt, string? clientId = null, CancellationToken ct = default)
        {
            if (Hold)
            {
                Holding.TrySetResult();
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
