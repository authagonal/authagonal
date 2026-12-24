using System.Net;
using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// The hosted retrier that works through owed compensating DELETEs (D-9): with backoff up to a ceiling,
/// forever, removing each once its app answers 2xx or 404. Time is virtual: every delay the retrier asks
/// its <see cref="TimeProvider"/> for fires at once and moves the clock on by exactly that much, so the
/// times the DELETEs were sent at are the schedule itself.
/// </summary>
public class OwedCompensationRetrierTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryOwedCompensationStore _owed = new();
    private readonly InMemoryUserProvisionStore _provisions = new();

    /// <summary>
    /// A clock whose timers fire at once, moving now on by their due time, up to a number of them or until
    /// <see cref="ParkWhen"/> holds; the next one asked for never fires and signals <see cref="Exhausted"/>,
    /// which leaves the retrier parked in its delay until it is stopped.
    /// </summary>
    private sealed class SteppingClock(DateTimeOffset start, int timersToFire) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<TimeSpan> _waits = [];
        private DateTimeOffset _now = start;

        public TaskCompletionSource Exhausted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<bool>? ParkWhen { get; set; }

        public IReadOnlyList<TimeSpan> Waits { get { lock (_gate) return _waits.ToList(); } }

        public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var park = ParkWhen?.Invoke() == true; // outside the lock: it reads the handler's
            lock (_gate)
            {
                if (park || _waits.Count >= timersToFire)
                {
                    Exhausted.TrySetResult();
                    return new ParkedTimer();
                }
                _waits.Add(dueTime);
                _now += dueTime;
            }
            ThreadPool.UnsafeQueueUserWorkItem(_ => callback(state), null);
            return new ParkedTimer();
        }

        private sealed class ParkedTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Answers every request from <paramref name="respond"/>, given the 1-based request number.</summary>
    private sealed class DeleteHandler(TimeProvider clock, Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private readonly List<(DateTimeOffset At, HttpMethod Method, string Url)> _sent = [];

        public IReadOnlyList<(DateTimeOffset At, HttpMethod Method, string Url)> Sent { get { lock (_sent) return _sent.ToList(); } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int n;
            var at = clock.GetUtcNow();
            lock (_sent)
            {
                _sent.Add((at, request.Method, request.RequestUri!.ToString()));
                n = _sent.Count;
            }
            return Task.FromResult(respond(n));
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeAppProvider(params ProvisioningApp[] apps) : IProvisioningAppProvider
    {
        public Task<IReadOnlyList<ProvisioningApp>> GetAppsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ProvisioningApp>>(apps);
    }

    private sealed class Follower : ILeaderElection
    {
        public bool IsLeader => false;
        public string NodeId => "follower";
        public string? LeaderId => "another-node";
    }

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code);

    private static ProvisioningApp App(string id) => new(id, $"https://{id}.test", "key-" + id);

    private OwedCompensationRetrier NewRetrier(
        TimeProvider clock, HttpMessageHandler handler, ILeaderElection? election = null, bool registerOwedStore = true)
    {
        var services = new ServiceCollection()
            .AddSingleton<IUserProvisionStore>(_provisions)
            .AddSingleton<IProvisioningAppProvider>(new FakeAppProvider(App("app1"), App("app2")));
        if (registerOwedStore)
            services.AddSingleton<IOwedCompensationStore>(_owed);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new OwedCompensationRetrier(
            scopes, new FakeHttpClientFactory(handler), NullLogger<OwedCompensationRetrier>.Instance,
            allowlist: null, timeProvider: clock, election: election);
    }

    private Task Owe(string appId, DateTimeOffset nextAttemptAt, DateTimeOffset? owedSince = null) =>
        _owed.RecordAsync(new OwedCompensation
        {
            UserId = "user-1",
            AppId = appId,
            TransactionId = "txn-1",
            OwedSince = owedSince ?? T0,
            Attempts = 0,
            NextAttemptAt = nextAttemptAt,
            LastError = "HTTP 503",
        });

    /// <summary>Runs the retrier until its clock has fired every timer it allows, then stops it.</summary>
    private static async Task RunUntilExhausted(OwedCompensationRetrier retrier, SteppingClock clock)
    {
        await retrier.StartAsync(CancellationToken.None);
        try
        {
            await clock.Exhausted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            await retrier.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetriesWithBackoffUntilTheAppAnswers2xx_ThenRemovesTheOwedRecord()
    {
        // Owed at T0 by a transaction whose own two DELETEs failed; first retry due a minute later.
        await Owe("app1", nextAttemptAt: T0 + OwedCompensationRetrier.InitialDelay);
        var clock = new SteppingClock(T0, timersToFire: 6);
        var handler = new DeleteHandler(clock, n => Status(n <= 3 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent));

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        // 503 three times, the backoff doubling after each, then 204; nothing more once the record is gone.
        var sent = handler.Sent;
        Assert.Equal(
            [T0.AddMinutes(1), T0.AddMinutes(3), T0.AddMinutes(7), T0.AddMinutes(15)],
            sent.Select(s => s.At));
        Assert.All(sent, s =>
        {
            Assert.Equal(HttpMethod.Delete, s.Method);
            Assert.Equal("https://app1.test/users/user-1", s.Url);
        });
        Assert.Empty(await _owed.ListAsync());

        // It never sleeps past the idle poll, so a DELETE owed meanwhile is picked up: the 8-minute backoff
        // is a 5-minute pass that finds nothing due and a 3-minute one that sends. Then an idle pass.
        Assert.Equal(
            [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4),
             OwedCompensationRetrier.IdlePoll, TimeSpan.FromMinutes(3), OwedCompensationRetrier.IdlePoll],
            clock.Waits);
    }

    // A DELETE is judged by its status: what a 2xx carries, however much, does not leave the delete owed.
    [Fact]
    public async Task ADeleteAnswered2xxWithABodyOverTheCap_IsPaid()
    {
        await Owe("app1", nextAttemptAt: T0);
        var clock = new SteppingClock(T0, timersToFire: 2);
        var handler = new DeleteHandler(clock, _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[Authagonal.Core.Services.SafeOutboundHttp.MaxResponseBytes + 1]),
        });

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        Assert.Single(handler.Sent);
        Assert.Empty(await _owed.ListAsync());
    }

    [Fact]
    public async Task ANewerDebtRecordedWhileTheDeleteIsInFlight_IsNotRemovedWithTheOldOne()
    {
        await Owe("app1", nextAttemptAt: T0);
        var clock = new SteppingClock(T0, timersToFire: 2);
        var handler = new DeleteHandler(clock, n =>
        {
            // Another transaction's rollback owes the same user and app while this DELETE is in flight.
            if (n == 1)
                _owed.RecordAsync(new OwedCompensation
                {
                    UserId = "user-1", AppId = "app1", TransactionId = "txn-2",
                    OwedSince = T0.AddSeconds(30), NextAttemptAt = T0.AddDays(10),
                }).GetAwaiter().GetResult();
            return Status(HttpStatusCode.NoContent);
        });

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        var kept = Assert.Single(await _owed.ListAsync());
        Assert.Equal("txn-2", kept.TransactionId);
    }

    [Fact]
    public async Task ANewerDebtRecordedWhileTheDeleteIsInFlight_IsNotOverwrittenByTheOldOnesReschedule()
    {
        await Owe("app1", nextAttemptAt: T0);
        var clock = new SteppingClock(T0, timersToFire: 1);
        var handler = new DeleteHandler(clock, _ =>
        {
            _owed.RecordAsync(new OwedCompensation
            {
                UserId = "user-1", AppId = "app1", TransactionId = "txn-2",
                OwedSince = T0.AddSeconds(30), NextAttemptAt = T0.AddDays(10),
            }).GetAwaiter().GetResult();
            return Status(HttpStatusCode.ServiceUnavailable);
        });

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        var kept = Assert.Single(await _owed.ListAsync());
        Assert.Equal("txn-2", kept.TransactionId);
        Assert.Equal(0, kept.Attempts);
    }

    /// <summary>
    /// A sign-in clears the debt and confirms while the DELETE is on its way, and the app acts on the DELETE last.
    /// The account is gone, so the record saying it is there goes too, and the next sign-in makes it again.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ADeleteThatCrossedANewSignIn_LeavesNoProvisionRecord(HttpStatusCode answer)
    {
        await Owe("app1", nextAttemptAt: T0);
        var clock = new SteppingClock(T0, timersToFire: 1);
        var handler = new DeleteHandler(clock, _ =>
        {
            _owed.RemoveAsync("user-1", "app1").GetAwaiter().GetResult();
            foreach (var app in new[] { "app1", "app2" })
                _provisions.StoreAsync(new UserProvision { UserId = "user-1", AppId = app, ProvisionedAt = T0.AddSeconds(5) })
                    .GetAwaiter().GetResult();
            return Status(answer);
        });

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        Assert.Equal("app2", Assert.Single(await _provisions.GetByUserAsync("user-1")).AppId);
        Assert.Empty(await _owed.ListAsync());
    }

    [Fact]
    public async Task ADebtClearedAfterThePassListedIt_IsNotSent()
    {
        await Owe("app1", nextAttemptAt: T0);
        await Owe("app2", nextAttemptAt: T0);
        var clock = new SteppingClock(T0, timersToFire: 1);
        // The first DELETE happens while the other app's debt is cleared by a transaction confirming that app.
        DeleteHandler handler = null!;
        handler = new DeleteHandler(clock, n =>
        {
            if (n == 1)
            {
                var other = handler.Sent[0].Url.Contains("app1") ? "app2" : "app1";
                _owed.RemoveAsync("user-1", other).GetAwaiter().GetResult();
            }
            return Status(HttpStatusCode.NoContent);
        });

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        Assert.Single(handler.Sent);
    }

    [Fact]
    public async Task ANotFoundAnswer_CountsAsDone_AndRemovesTheOwedRecord()
    {
        await Owe("app1", nextAttemptAt: T0);
        var clock = new SteppingClock(T0, timersToFire: 2);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.NotFound));

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        var sent = Assert.Single(handler.Sent);
        Assert.Equal(T0, sent.At);
        Assert.Equal("https://app1.test/users/user-1", sent.Url);
        Assert.Empty(await _owed.ListAsync());
    }

    [Fact]
    public async Task AnAppThatNeverAnswers_IsRetriedForever_WithABackoffThatReachesACeiling_AndTheRecordStays()
    {
        await Owe("app1", nextAttemptAt: T0);
        const int deletes = 40; // past the backoff's exponent clamp (30), some 34 hours of virtual time
        var clock = new SteppingClock(T0, timersToFire: int.MaxValue);
        var handler = new DeleteHandler(clock,
            _ => throw new TaskCanceledException("no answer", new TimeoutException()));
        clock.ParkWhen = () => handler.Sent.Count >= deletes;

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        // It never gives up: every DELETE failed, and it went on to the next.
        var sent = handler.Sent;
        Assert.Equal(deletes, sent.Count);

        // The gaps double from the second attempt on and stop at the ceiling, however long it goes on.
        var gaps = sent.Zip(sent.Skip(1), (a, b) => b.At - a.At).ToList();
        var expected = new List<TimeSpan>();
        for (var attempt = 1; attempt < deletes; attempt++)
            expected.Add(OwedCompensationRetrier.BackoffAfter(attempt));
        Assert.Equal(expected, gaps);
        Assert.All(clock.Waits, w => Assert.InRange(w, TimeSpan.Zero, OwedCompensationRetrier.IdlePoll));
        Assert.Equal(
            [2, 4, 8, 16, 32, 60, 60],
            gaps.Take(7).Select(g => g.TotalMinutes));
        Assert.All(gaps.Skip(5), g => Assert.Equal(OwedCompensationRetrier.Ceiling, g));

        // The record is still owed, carrying how far it got.
        var owed = Assert.Single(await _owed.ListAsync());
        Assert.Equal("app1", owed.AppId);
        Assert.Equal(deletes, owed.Attempts);
        Assert.Equal(sent[^1].At + OwedCompensationRetrier.Ceiling, owed.NextAttemptAt);
        Assert.StartsWith("TaskCanceledException", owed.LastError);
        Assert.Equal(T0, owed.OwedSince);
    }

    [Fact]
    public async Task AnOwedDeleteForAnAppNoLongerConfigured_StaysOwed_AndSendsNothing()
    {
        await Owe("removed-app", nextAttemptAt: T0);
        var clock = new SteppingClock(T0, timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.NoContent));

        var wait = await NewRetrier(clock, handler).RunOnceAsync(CancellationToken.None);

        Assert.Empty(handler.Sent);
        var owed = Assert.Single(await _owed.ListAsync());
        Assert.Equal(1, owed.Attempts);
        Assert.Equal("the app is not configured", owed.LastError);
        Assert.Equal(T0 + OwedCompensationRetrier.BackoffAfter(1), owed.NextAttemptAt);
        Assert.Equal(OwedCompensationRetrier.BackoffAfter(1), wait);
    }

    [Fact]
    public async Task AUserProvisionedIntoTheAppAgainAfterTheDeleteWasOwed_IsNotDeleted_AndTheDebtIsDropped()
    {
        await Owe("app1", nextAttemptAt: T0, owedSince: T0.AddMinutes(-10));
        await _provisions.StoreAsync(new UserProvision { UserId = "user-1", AppId = "app1", ProvisionedAt = T0.AddMinutes(-5) });
        var clock = new SteppingClock(T0, timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.NoContent));

        await NewRetrier(clock, handler).RunOnceAsync(CancellationToken.None);

        Assert.Empty(handler.Sent);
        Assert.Empty(await _owed.ListAsync());
        Assert.Single(await _provisions.GetByUserAsync("user-1"));
    }

    /// <summary>A provision store that runs an action on its first read: a transaction landing mid-pass.</summary>
    private sealed class HookedProvisions(IUserProvisionStore inner, Action onFirstRead) : IUserProvisionStore
    {
        private int _reads;
        public Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _reads) == 1) onFirstRead();
            return inner.GetByUserAsync(userId, ct);
        }
        public Task StoreAsync(UserProvision provision, CancellationToken ct = default) => inner.StoreAsync(provision, ct);
        public Task RemoveAsync(string userId, string appId, CancellationToken ct = default) => inner.RemoveAsync(userId, appId, ct);
        public Task RemoveAllByUserAsync(string userId, CancellationToken ct = default) => inner.RemoveAllByUserAsync(userId, ct);

        public Task HoldAsync(ProvisionHold hold, CancellationToken ct = default) => inner.HoldAsync(hold, ct);
        public Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default) => inner.GetHoldsAsync(userId, ct);
        public Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default) =>
            inner.ReleaseHoldAsync(userId, appId, transactionId, ct);
    }

    [Fact]
    public async Task ARecordFromASignInStillUnderWay_DefersTheOwedDelete_AndDropsItOnceThatSignInSucceeds()
    {
        await _provisions.StoreAsync(new UserProvision
        {
            UserId = "user-1", AppId = "app1", ProvisionedAt = T0.AddSeconds(30), TransactionId = "txn-2",
        });
        var hold = new ProvisionHold
        {
            UserId = "user-1", AppId = "app1", TransactionId = "txn-2", HeldAt = T0.AddSeconds(30), Settled = false,
        };
        await _provisions.HoldAsync(hold);
        await Owe("app1", nextAttemptAt: T0.AddMinutes(1));
        var clock = new SteppingClock(T0.AddMinutes(1), timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.OK));

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        Assert.Empty(handler.Sent);
        Assert.NotNull(await ((IOwedCompensationStore)_owed).GetAsync("user-1", "app1"));

        await _provisions.HoldAsync(new ProvisionHold
        {
            UserId = "user-1", AppId = "app1", TransactionId = "txn-2", HeldAt = T0.AddSeconds(30), Settled = true,
        });
        var later = new SteppingClock(T0.AddMinutes(3), timersToFire: 0);
        await RunUntilExhausted(NewRetrier(later, handler), later);

        Assert.Empty(handler.Sent);
        Assert.Null(await ((IOwedCompensationStore)_owed).GetAsync("user-1", "app1"));
    }

    [Fact]
    public async Task ARecordWhoseSignInHasReleasedItsHold_DefersTheOwedDelete_UntilTheRecordGoes()
    {
        // A sign-in that failed lets go of its hold, tells the apps, and only then removes its record.
        await _provisions.StoreAsync(new UserProvision
        {
            UserId = "user-1", AppId = "app1", ProvisionedAt = T0.AddSeconds(30), TransactionId = "txn-2",
        });
        await Owe("app1", nextAttemptAt: T0.AddMinutes(1));
        var clock = new SteppingClock(T0.AddMinutes(1), timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.OK));

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        Assert.Empty(handler.Sent);
        Assert.NotNull(await ((IOwedCompensationStore)_owed).GetAsync("user-1", "app1"));

        await _provisions.RemoveAsync("user-1", "app1");
        var later = new SteppingClock(T0.AddMinutes(3), timersToFire: 0);
        await RunUntilExhausted(NewRetrier(later, handler), later);

        Assert.Single(handler.Sent);
        Assert.Null(await ((IOwedCompensationStore)_owed).GetAsync("user-1", "app1"));
    }

    [Fact]
    public async Task AClaimRecordLeftBehindByASignInLongOver_DoesNotKeepTheOwedDeleteBack()
    {
        await _provisions.StoreAsync(new UserProvision
        {
            UserId = "user-1", AppId = "app1", ProvisionedAt = T0.AddSeconds(30), TransactionId = "txn-2",
        });
        await Owe("app1", nextAttemptAt: T0.AddMinutes(1));
        var clock = new SteppingClock(T0.AddMinutes(30), timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.OK));

        await RunUntilExhausted(NewRetrier(clock, handler), clock);

        Assert.Single(handler.Sent);
        Assert.Null(await ((IOwedCompensationStore)_owed).GetAsync("user-1", "app1"));
    }

    [Fact]
    public async Task ANewerDebtRecordedAfterThePassListedIt_IsNotDroppedWithTheProvisionedAgainOne()
    {
        await Owe("app1", nextAttemptAt: T0, owedSince: T0.AddMinutes(-10));
        await _provisions.StoreAsync(new UserProvision { UserId = "user-1", AppId = "app1", ProvisionedAt = T0.AddMinutes(-5) });
        var clock = new SteppingClock(T0, timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.NoContent));
        var hooked = new HookedProvisions(_provisions, () => _owed.RecordAsync(new OwedCompensation
        {
            UserId = "user-1", AppId = "app1", TransactionId = "txn-2",
            OwedSince = T0.AddSeconds(-1), NextAttemptAt = T0.AddDays(10),
        }).GetAwaiter().GetResult());
        var services = new ServiceCollection()
            .AddSingleton<IUserProvisionStore>(hooked)
            .AddSingleton<IProvisioningAppProvider>(new FakeAppProvider(App("app1"), App("app2")))
            .AddSingleton<IOwedCompensationStore>(_owed);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var retrier = new OwedCompensationRetrier(
            scopes, new FakeHttpClientFactory(handler), NullLogger<OwedCompensationRetrier>.Instance,
            allowlist: null, timeProvider: clock, election: null);

        await retrier.RunOnceAsync(CancellationToken.None);

        Assert.Equal("txn-2", Assert.Single(await _owed.ListAsync()).TransactionId);
    }

    [Fact]
    public async Task AFollowerNode_SendsNothing()
    {
        await Owe("app1", nextAttemptAt: T0);
        var clock = new SteppingClock(T0, timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.NoContent));

        var wait = await NewRetrier(clock, handler, new Follower()).RunOnceAsync(CancellationToken.None);

        Assert.Equal(OwedCompensationRetrier.IdlePoll, wait);
        Assert.Empty(handler.Sent);
        Assert.Single(await _owed.ListAsync());
    }

    /// <summary>An owed store that records every call made to it, over the in-memory one.</summary>
    public class CallRecordingOwedStore : System.Reflection.DispatchProxy
    {
        public IOwedCompensationStore Inner { get; set; } = null!;
        public List<string> Calls { get; } = [];

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            return targetMethod.Invoke(Inner, args);
        }
    }

    private sealed class ChangingAppProvider : IProvisioningAppProvider
    {
        public IReadOnlyList<ProvisioningApp> Apps { get; set; } = [];

        public Task<IReadOnlyList<ProvisioningApp>> GetAppsAsync(CancellationToken ct = default)
            => Task.FromResult(Apps);
    }

    [Fact]
    public async Task WithNoAppConfigured_TheOwedStoreIsNeverCalled_AndTheDebtWaitsForOne()
    {
        await Owe("app1", nextAttemptAt: T0);
        var store = System.Reflection.DispatchProxy.Create<IOwedCompensationStore, CallRecordingOwedStore>();
        var recording = (CallRecordingOwedStore)(object)store;
        recording.Inner = _owed;
        var apps = new ChangingAppProvider();
        var clock = new SteppingClock(T0, timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.NoContent));
        var scopes = new ServiceCollection()
            .AddSingleton<IUserProvisionStore>(_provisions)
            .AddSingleton<IProvisioningAppProvider>(apps)
            .AddSingleton(store)
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var retrier = new OwedCompensationRetrier(
            scopes, new FakeHttpClientFactory(handler), NullLogger<OwedCompensationRetrier>.Instance,
            timeProvider: clock);

        var wait = await retrier.RunOnceAsync(CancellationToken.None);

        Assert.Equal(OwedCompensationRetrier.IdlePoll, wait);
        Assert.Empty(recording.Calls);
        Assert.Empty(handler.Sent);
        Assert.Equal(0, Assert.Single(await _owed.ListAsync()).Attempts);

        apps.Apps = [App("app1")];
        await retrier.RunOnceAsync(CancellationToken.None);

        Assert.Single(handler.Sent);
        Assert.Empty(await _owed.ListAsync());
    }

    [Fact]
    public async Task WithNoOwedStoreRegistered_TheRetrierStopsAtOnce()
    {
        var clock = new SteppingClock(T0, timersToFire: 0);
        var handler = new DeleteHandler(clock, _ => Status(HttpStatusCode.NoContent));
        var retrier = NewRetrier(clock, handler, registerOwedStore: false);

        await retrier.StartAsync(CancellationToken.None);
        await retrier.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(handler.Sent);
        Assert.Empty(clock.Waits);
        await retrier.StopAsync(CancellationToken.None);
    }
}
