using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// The pooled list of client origins is cached per node. These pin how long a node may go on honouring an
/// origin after the client that registered it has been disabled.
/// </summary>
public sealed class CorsCacheFreshnessTests : IAsyncDisposable
{
    private const string Origin = "https://spa.example";
    private const string SecondOrigin = "https://second.example";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly AuthagonalTestFactory _factory = new();
    private readonly FlakyBus _bus = new();
    private readonly ScanControlledClientStore _store;
    private readonly ManualClock _clock = new();
    private readonly CapturedLog _log = new();

    public CorsCacheFreshnessTests()
    {
        _store = new ScanControlledClientStore(_factory.ClientStore);
        _factory.ConfigureServices = services =>
        {
            services.AddSingleton<IClusterEventBus>(_bus);
            services.AddSingleton<IClientStore>(_store);
            services.AddSingleton<ILoggerProvider>(_log);
        };
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<HttpClient> StartAsync()
    {
        await _factory.SeedTestDataAsync();
        var spa = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        spa.AllowedCorsOrigins = [Origin];
        await _factory.ClientStore.UpsertAsync(spa);

        var client = _factory.CreateClient();
        ((DynamicCorsPolicyProvider)_factory.Services.GetRequiredService<ICorsPolicyProvider>()).Clock = _clock;
        return client;
    }

    private static async Task<bool> IsAllowedAsync(HttpClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/connect/token");
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        var response = await client.SendAsync(request);
        return response.Headers.Contains("Access-Control-Allow-Origin");
    }

    private async Task DisableThroughAdminApiAsync(HttpClient client)
    {
        var token = await _factory.GetAdminTokenAsync(client);
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/clients/{AuthagonalTestFactory.TestClientId}")
        {
            Content = JsonContent.Create(new { enabled = false }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
    }

    /// <summary>Disables the client by a write that announces nothing, as another process's write would.</summary>
    private async Task DisableInStoreOnlyAsync()
    {
        var spa = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        spa.Enabled = false;
        await _factory.ClientStore.UpsertAsync(spa);
    }

    [Fact]
    public async Task DisablingAClient_StopsItsOriginAtOnce_WhenTheInvalidationIsDelivered()
    {
        var client = await StartAsync();
        Assert.True(await IsAllowedAsync(client));

        await DisableThroughAdminApiAsync(client);

        Assert.False(await IsAllowedAsync(client));
    }

    [Fact]
    public async Task AFailedInvalidation_IsLoggedAndSentAgain()
    {
        var client = await StartAsync();
        Assert.True(await IsAllowedAsync(client));

        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _bus.Subscribe(DynamicCorsPolicyProvider.InvalidationTopic, (_, _) =>
        {
            delivered.TrySetResult();
            return Task.CompletedTask;
        });
        _bus.FailuresRemaining = 2;
        await DisableThroughAdminApiAsync(client);

        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(_log.Entries, e => e.Level >= LogLevel.Warning && e.Message.Contains("CORS"));
    }

    [Fact]
    public async Task WhenTheAnnouncementCannotBeSent_TheNodeThatTookTheWriteStillDropsItsAnswer()
    {
        var client = await StartAsync();
        Assert.True(await IsAllowedAsync(client));

        _bus.FailuresRemaining = int.MaxValue;
        await DisableThroughAdminApiAsync(client);

        Assert.False(await IsAllowedAsync(client));
    }

    [Fact]
    public async Task AListBeingReadDuringAWriteThatCannotBeAnnounced_IsNotKept()
    {
        var client = await StartAsync();
        var release = new TaskCompletionSource();
        _store.HoldNextScan = release.Task;

        var during = IsAllowedAsync(client);
        await _store.ScanHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _bus.FailuresRemaining = int.MaxValue;
        await DisableThroughAdminApiAsync(client);
        release.SetResult();
        await during;

        Assert.False(await IsAllowedAsync(client));
    }

    [Fact]
    public async Task WhileTheListIsBeingReadAgain_OtherRequestsServeTheAnswerTheyHave()
    {
        var client = await StartAsync();
        Assert.True(await IsAllowedAsync(client));
        _clock.Advance(TimeSpan.FromMinutes(4.2));
        var release = new TaskCompletionSource();
        _store.HoldNextScan = release.Task;
        var refreshing = IsAllowedAsync(client);
        await _store.ScanHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var other = IsAllowedAsync(client);
        var first = await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(10)));
        release.SetResult();
        await refreshing;

        Assert.Same(other, first);
        Assert.True(await other);
    }

    [Fact]
    public async Task AFailedRead_IsNotRepeatedForAFewSeconds()
    {
        var client = await StartAsync();
        Assert.True(await IsAllowedAsync(client));
        _clock.Advance(TimeSpan.FromMinutes(4.2));
        _store.ScansFail = true;
        var before = _store.Scans;

        Assert.True(await IsAllowedAsync(client));
        Assert.True(await IsAllowedAsync(client));
        Assert.Equal(before + 1, _store.Scans);

        _clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(await IsAllowedAsync(client));
        Assert.Equal(before + 2, _store.Scans);
    }

    [Fact]
    public async Task PastTheMaximumAge_RequestsThatWaitShareOneFailedRead()
    {
        var client = await StartAsync();
        Assert.True(await IsAllowedAsync(client));
        await DisableInStoreOnlyAsync();
        _clock.Advance(TimeSpan.FromMinutes(5.1));
        var release = new TaskCompletionSource();
        _store.HoldNextScan = release.Task;
        var reading = IsAllowedAsync(client);
        await _store.ScanHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var waiting = Enumerable.Range(0, 3).Select(_ => IsAllowedAsync(client)).ToArray();
        await Task.Delay(TimeSpan.FromSeconds(1));
        var before = _store.Scans;
        _store.ScansFail = true;
        release.SetResult();

        Assert.All(await Task.WhenAll(waiting.Append(reading)), allowed => Assert.False(allowed));
        Assert.Equal(before, _store.Scans);
    }

    [Theory]
    [InlineData(5.1)]
    [InlineData(120)]
    public async Task WithoutAnyInvalidation_ADisabledClientsOriginLastsAtMostFiveMinutes(double minutesLater)
    {
        var client = await StartAsync();
        Assert.True(await IsAllowedAsync(client));
        await DisableInStoreOnlyAsync();

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await IsAllowedAsync(client), "control: the answer is still cached");

        _clock.Advance(TimeSpan.FromMinutes(minutesLater - 1));
        Assert.False(await IsAllowedAsync(client));
    }

    [Theory]
    [InlineData(5.1)]
    [InlineData(120)]
    public async Task WhenTheClientListCannotBeRead_AnOldAnswerLastsAtMostFiveMinutes(double minutesLater)
    {
        var client = await StartAsync();
        Assert.True(await IsAllowedAsync(client));
        await DisableInStoreOnlyAsync();
        _store.ScansFail = true;

        // A short store fault does not drop every relying party's origin.
        _clock.Advance(TimeSpan.FromMinutes(4.5));
        Assert.True(await IsAllowedAsync(client), "control: a recent answer is served through a store fault");

        _clock.Advance(TimeSpan.FromMinutes(minutesLater - 4.5));
        Assert.False(await IsAllowedAsync(client));
    }

    [Fact]
    public async Task AnInvalidationThatArrivesWhileTheListIsBeingRead_IsNotOverwrittenByThatRead()
    {
        var client = await StartAsync();
        var release = new TaskCompletionSource();
        _store.HoldNextScan = release.Task;

        var during = IsAllowedAsync(client);
        await _store.ScanHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await DisableThroughAdminApiAsync(client);
        release.SetResult();
        await during;

        Assert.False(await IsAllowedAsync(client));
    }

    [Fact]
    public async Task InvalidatedDuringEveryRead_RequestsAlreadyWaitingShareOneRead()
    {
        await StartAsync();
        var before = _store.Scans;
        var release = new TaskCompletionSource();
        _store.HoldNextScan = release.Task;
        var reading = ResolveAsync();
        await _store.ScanHeld.Task.WaitAsync(Bound);
        var waiting = Enumerable.Range(0, 5).Select(_ => ResolveAsync()).ToArray();

        _store.OnScan = () => AnnounceAsync();
        await AnnounceAsync();
        release.SetResult();
        var answers = await Task.WhenAll(waiting.Append(reading)).WaitAsync(Bound);

        Assert.Equal(1, _store.Scans - before);
        Assert.All(answers, allowed => Assert.True(allowed));
    }

    [Fact]
    public async Task InvalidatedDuringEveryFailedRead_RequestsAlreadyWaitingShareTheFailure()
    {
        await StartAsync();
        var before = _store.Scans;
        var release = new TaskCompletionSource();
        _store.HoldNextScan = release.Task;
        var reading = ResolveAsync();
        await _store.ScanHeld.Task.WaitAsync(Bound);
        var waiting = Enumerable.Range(0, 5).Select(_ => ResolveAsync()).ToArray();

        _store.ScansFail = true;
        _store.OnScan = () => AnnounceAsync();
        await AnnounceAsync();
        release.SetResult();
        var answers = await Task.WhenAll(waiting.Append(reading)).WaitAsync(Bound);

        Assert.Equal(1, _store.Scans - before);
        Assert.All(answers, allowed => Assert.False(allowed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestThatArrivesAfterAnInvalidation_IsNotGivenAListReadBeforeIt(bool everyTenant)
    {
        await StartAsync();
        await SetOriginsAsync(Origin, SecondOrigin);
        var before = _store.Scans;
        var releaseFirst = new TaskCompletionSource();
        _store.HoldNextScan = releaseFirst.Task;
        var reading = ResolveAsync();
        await _store.ScanHeld.Task.WaitAsync(Bound);
        var arrivedBeforeBoth = ResolveAsync();

        await SetOriginsAsync(SecondOrigin);
        await AnnounceAsync(everyTenant);
        var arrivedBetween = ResolveAsync();
        var alsoArrivedBetween = ResolveAsync(SecondOrigin);

        // The second read is held too, and is itself overtaken by a write.
        var releaseSecond = new TaskCompletionSource();
        _store.ScanHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.HoldNextScan = releaseSecond.Task;
        releaseFirst.SetResult();
        await Task.WhenAny(_store.ScanHeld.Task, arrivedBetween).WaitAsync(Bound);
        Assert.False(arrivedBetween.IsCompleted, "it must not get the list read before the first write");
        await _store.ScanHeld.Task.WaitAsync(Bound);
        await SetOriginsAsync();
        await AnnounceAsync(everyTenant);
        var arrivedAfterBoth = ResolveAsync(SecondOrigin);
        releaseSecond.SetResult();

        Assert.True(await reading.WaitAsync(Bound));
        Assert.True(await arrivedBeforeBoth.WaitAsync(Bound), "it was waiting when the first write came");
        Assert.False(await arrivedBetween.WaitAsync(Bound), "it must not get the list read before the first write");
        Assert.True(await alsoArrivedBetween.WaitAsync(Bound));
        Assert.False(await arrivedAfterBoth.WaitAsync(Bound), "it must not get the list read before the second write");
        Assert.Equal(3, _store.Scans - before);
    }

    /// <summary>
    /// Asks the provider directly: when this returns its task, the request is waiting for the read in progress,
    /// so what the test does next happens while it waits.
    /// </summary>
    private async Task<bool> ResolveAsync(string origin = Origin)
    {
        using var scope = _factory.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Path = "/connect/token";
        context.Request.Headers.Origin = origin;
        var provider = _factory.Services.GetRequiredService<ICorsPolicyProvider>();
        return await provider.GetPolicyAsync(context, null) is not null;
    }

    private Task AnnounceAsync(bool everyTenant = false) => everyTenant
        ? _bus.PublishAsync(DynamicCorsPolicyProvider.InvalidationTopic, ReadOnlyMemory<byte>.Empty)
        : DynamicCorsPolicyProvider.InvalidateAsync(_bus, _factory.Services.GetService<ITenantContext>());

    private async Task SetOriginsAsync(params string[] origins)
    {
        var spa = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        spa.AllowedCorsOrigins = [.. origins];
        await _factory.ClientStore.UpsertAsync(spa);
    }

    private sealed class ManualClock : TimeProvider
    {
        private TimeSpan _offset;

        public void Advance(TimeSpan by) => _offset += by;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public override long GetTimestamp() =>
            base.GetTimestamp() + (long)(_offset.TotalSeconds * TimestampFrequency);
    }

    /// <summary>The in-process bus, refusing the next <see cref="FailuresRemaining"/> publishes.</summary>
    private sealed class FlakyBus : IClusterEventBus
    {
        private readonly InProcessClusterEventBus _inner = new();

        public int FailuresRemaining;

        public Task PublishAsync(string topic, ReadOnlyMemory<byte> payload, CancellationToken ct = default) =>
            Interlocked.Decrement(ref FailuresRemaining) >= 0
                ? throw new InvalidOperationException("the event log is unavailable")
                : _inner.PublishAsync(topic, payload, ct);

        public IDisposable Subscribe(string topic, Func<ReadOnlyMemory<byte>, CancellationToken, Task> handler) =>
            _inner.Subscribe(topic, handler);
    }

    private sealed class ScanControlledClientStore(IClientStore inner) : IClientStore
    {
        public volatile bool ScansFail;
        public int Scans;
        public Task? HoldNextScan;
        public Func<Task>? OnScan;
        public TaskCompletionSource ScanHeld { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<OAuthClient>> GetAllAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Scans);
            if (OnScan is { } during) await during();
            if (ScansFail) throw new InvalidOperationException("the client table is unavailable");

            if (Interlocked.Exchange(ref HoldNextScan, null) is not { } hold)
                return await inner.GetAllAsync(ct);

            // A copy, so what is returned afterwards is the list as it was before the write.
            var before = JsonSerializer.Deserialize<List<OAuthClient>>(
                JsonSerializer.Serialize(await inner.GetAllAsync(ct)))!;
            ScanHeld.SetResult();
            await hold;
            if (ScansFail) throw new InvalidOperationException("the client table is unavailable");
            return before;
        }

        public Task<OAuthClient?> GetAsync(string clientId, CancellationToken ct = default) => inner.GetAsync(clientId, ct);
        public Task UpsertAsync(OAuthClient client, CancellationToken ct = default) => inner.UpsertAsync(client, ct);
        public Task DeleteAsync(string clientId, CancellationToken ct = default) => inner.DeleteAsync(clientId, ct);
        public Task<bool> TryUpgradeSecretHashAsync(
            string clientId, int index, string expectedHash, string newHash, CancellationToken ct = default) =>
            inner.TryUpgradeSecretHashAsync(clientId, index, expectedHash, newHash, ct);
    }

    private sealed class CapturedLog : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CapturedLog log) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                log.Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
