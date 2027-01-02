using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Authagonal.Bff;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Authagonal.Tests;

/// <summary>A sign-out always ends the session here, whatever the identity provider does.</summary>
public sealed class BffLogoutOutageTests
{
    /// <summary>Only to stop a hang; nothing asserted depends on how long anything takes.</summary>
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    [Theory]
    [InlineData(Discovery.Unreachable)]
    [InlineData(Discovery.Unavailable)]
    [InlineData(Discovery.Hangs)]
    public async Task DiscoveryDownWithNothingCached_SignsOut_AsForAProviderWithoutEndSession(Discovery discovery)
    {
        await using var idp = Idp.Start(discovery);
        await using var host = await Host.StartAsync(idp.Authority);

        var response = await host.LogoutAsync();

        AssertCookieCleared(response);
        Assert.Null(await host.Store.GetAsync("s1"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DiscoveryDown_StillRedirectsToThePostLogoutUri()
    {
        await using var idp = Idp.Start(Discovery.Unavailable);
        await using var host = await Host.StartAsync(idp.Authority, "https://app.test/bye");

        var response = await host.LogoutAsync();

        AssertCookieCleared(response);
        Assert.Equal("https://app.test/bye", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task ARevocationThatNeverAnswers_IsGivenUpOn()
    {
        var clock = new RevocationClock();
        await using var idp = Idp.Start(Discovery.Works);
        await using var host = await Host.StartAsync(idp.Authority, clock: clock);
        var logout = host.LogoutAsync();

        // The first attempt's limit and the sign-out's own.
        await clock.StartedAsync(Limit, 2);
        await idp.RevocationReceived.WaitAsync(Hang);
        clock.Advance(Limit - Tick);
        Assert.False(logout.IsCompleted);
        clock.Advance(Tick);
        var response = await logout.WaitAsync(Hang);

        // Answered with the second attempt still to come.
        Assert.Equal(1, idp.Revocations);
        Assert.Empty(host.Warnings);
        AssertCookieCleared(response);
        Assert.Null(await host.Store.GetAsync("s1"));
        Assert.StartsWith($"{idp.Authority}/end?", response.Headers.Location!.ToString());

        await clock.StartedAsync(Pause);
        clock.Advance(Pause);
        await clock.StartedAsync(Limit, 3);
        await UntilAsync(() => idp.Revocations == 2);
        clock.Advance(Limit);
        await UntilAsync(() => host.Warnings.Count == 1);
        Assert.DoesNotContain("refresh-1", host.Warnings.Single());
    }

    [Theory]
    [InlineData(200, 200, 1, 0)]
    [InlineData(503, 200, 2, 0)]
    [InlineData(500, 503, 2, 1)]
    public async Task ARevocationAnswered5xx_IsTriedOnceMore(int first, int second, int requests, int warnings)
    {
        var clock = new RevocationClock();
        await using var idp = Idp.Start(Discovery.Works, first, second);
        await using var host = await Host.StartAsync(idp.Authority, clock: clock);

        var logout = host.LogoutAsync();
        if (requests == 2)
        {
            await clock.StartedAsync(Pause);
            clock.Advance(Pause);
        }
        var response = await logout.WaitAsync(Hang);

        AssertCookieCleared(response);
        Assert.Null(await host.Store.GetAsync("s1"));
        Assert.Equal(requests, idp.Revocations);
        Assert.Equal(warnings, host.Warnings.Count);
        Assert.DoesNotContain(host.Warnings, w => w.Contains("refresh-1", StringComparison.Ordinal));
    }

    private static async Task UntilAsync(Func<bool> met)
    {
        for (var i = 0; i < 300 && !met(); i++)
            await Task.Delay(100);
        Assert.True(met());
    }

    [Fact]
    public async Task ABrowserThatGivesUpDuringTheRevocation_IsStillSignedOut()
    {
        await using var idp = Idp.Start(Discovery.Works);
        await using var host = await Host.StartAsync(idp.Authority);

        using var request = new CancellationTokenSource();
        var logout = host.LogoutAsync(request.Token);
        await idp.RevocationReceived.WaitAsync(Hang);
        request.Cancel();
        await Record.ExceptionAsync(() => logout);
        for (var i = 0; i < 300 && await host.Store.GetAsync("s1") is not null; i++)
            await Task.Delay(100);

        Assert.Null(await host.Store.GetAsync("s1"));
    }

    private static void AssertCookieCleared(HttpResponseMessage response) =>
        Assert.Contains(response.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith("__Host-agbff=;", StringComparison.Ordinal) && c.Contains("1970", StringComparison.Ordinal));

    public enum Discovery { Works, Unreachable, Unavailable, Hangs }

    /// <summary>Its revocation endpoint answers with the statuses given, in turn, and then never.</summary>
    private sealed class Idp : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly ConcurrentQueue<HttpListenerContext> _unanswered = new();
        private readonly Task _loop;
        private int _revocations;
        private readonly TaskCompletionSource _revocationReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task RevocationReceived => _revocationReceived.Task;
        public string Authority { get; }
        public int Revocations => Volatile.Read(ref _revocations);

        private Idp(Discovery discovery, int[] revocationStatuses)
        {
            var free = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            free.Start();
            var port = ((IPEndPoint)free.LocalEndpoint).Port;
            free.Stop();
            Authority = $"http://127.0.0.1:{port}";
            if (discovery == Discovery.Unreachable)
            {
                _loop = Task.CompletedTask;
                return;
            }

            _listener.Prefixes.Add(Authority + "/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); } catch { return; }
                    if (context.Request.Url!.AbsolutePath == "/revoke")
                    {
                        var attempt = Interlocked.Increment(ref _revocations);
                        if (attempt <= revocationStatuses.Length)
                        {
                            context.Response.StatusCode = revocationStatuses[attempt - 1];
                            context.Response.Close();
                        }
                        else
                        {
                            _unanswered.Enqueue(context);
                        }
                        _revocationReceived.TrySetResult();
                    }
                    else if (discovery == Discovery.Hangs)
                    {
                        _unanswered.Enqueue(context);
                    }
                    else
                    {
                        context.Response.StatusCode = discovery == Discovery.Works ? 200 : 503;
                        context.Response.ContentType = "application/json";
                        await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                            $$"""{"issuer":"{{Authority}}","revocation_endpoint":"{{Authority}}/revoke","end_session_endpoint":"{{Authority}}/end"}"""));
                        context.Response.Close();
                    }
                }
            });
        }

        public static Idp Start(Discovery discovery, params int[] revocationStatuses) => new(discovery, revocationStatuses);

        public async ValueTask DisposeAsync()
        {
            foreach (var context in _unanswered)
                context.Response.Abort();
            if (_listener.IsListening)
                _listener.Stop();
            _listener.Close();
            await _loop;
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        public IBffSessionStore Store { get; }

        public ConcurrentQueue<string> Warnings { get; }

        private Host(WebApplication app, ConcurrentQueue<string> warnings)
        {
            Warnings = warnings;
            _app = app;
            _client = app.GetTestClient();
            Store = app.Services.GetRequiredService<IBffSessionStore>();
        }

        public static async Task<Host> StartAsync(
            string authority, string? postLogoutRedirectUri = null, TimeProvider? clock = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            var warnings = new ConcurrentQueue<string>();
            builder.Logging.AddProvider(new RevocationWarnings(warnings));
            builder.Services.AddSingleton<IBffSessionStore, CancellableStore>();
            if (clock is not null)
                builder.Services.AddSingleton(clock);
            builder.Services.AddAuthagonalBff(o =>
            {
                o.Authority = authority;
                o.ClientId = "bff";
                o.ClientSecret = "secret";
                o.PostLogoutRedirectUri = postLogoutRedirectUri;
            });
            var app = builder.Build();
            app.MapAuthagonalBff();
            await app.StartAsync();
            var host = new Host(app, warnings);
            await host.Store.SetAsync(new BffSession
            {
                SessionId = "s1", Subject = "u", IdToken = "i", AccessToken = "access-1", RefreshToken = "refresh-1",
                AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1), ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
            });
            return host;
        }

        public Task<HttpResponseMessage> LogoutAsync(CancellationToken ct = default)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/bff/logout");
            request.Headers.Add("X-Authagonal-Bff", "1");
            request.Headers.Add("Cookie", "__Host-agbff=s1");
            return _client.SendAsync(request, ct);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    /// <summary>Honours cancellation, as a networked store does.</summary>
    private sealed class CancellableStore : IBffSessionStore
    {
        private readonly ConcurrentDictionary<string, BffSession> _sessions = new();

        public Task<BffSession?> GetAsync(string sessionId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_sessions.GetValueOrDefault(sessionId));
        }

        public Task SetAsync(BffSession session, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _sessions[session.SessionId] = session;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string sessionId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _sessions.TryRemove(sessionId, out _);
            return Task.CompletedTask;
        }

        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
    }

    /// <summary>The warnings about revocation, message and exception together.</summary>
    private sealed class RevocationWarnings(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (logLevel == LogLevel.Warning && message.Contains("revocation failed", StringComparison.Ordinal))
                lines.Enqueue($"{message}\n{exception}");
        }

        public void Dispose() { }
    }
}

/// <summary>A clock that moves only when told to, and says which waits have been started on it.</summary>
internal sealed class RevocationClock : TimeProvider
{
    private readonly FakeTimeProvider _clock = new();
    private readonly ConcurrentQueue<TimeSpan> _waits = new();

    public override long TimestampFrequency => _clock.TimestampFrequency;
    public override long GetTimestamp() => _clock.GetTimestamp();
    public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
    public void Advance(TimeSpan by) => _clock.Advance(by);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = _clock.CreateTimer(callback, state, dueTime, period);
        _waits.Enqueue(dueTime);
        return timer;
    }

    /// <summary>Returns once <paramref name="count"/> waits of this length have been started, so that an advance
    /// cannot come before the wait it is meant to end.</summary>
    public async Task StartedAsync(TimeSpan length, int count = 1)
    {
        for (var i = 0; i < 3000 && _waits.Count(w => w == length) < count; i++)
            await Task.Delay(10);
        var started = _waits.Count(w => w == length);
        Assert.True(started >= count, $"{started} of {count} waits of {length} were started");
    }
}
