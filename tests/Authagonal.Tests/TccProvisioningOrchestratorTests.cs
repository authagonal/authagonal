using System.Net;
using System.Reflection;
using System.Text;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Try-Confirm-Cancel provisioning saga. The HTTP side is faked with a recording handler keyed by
/// app host + phase path, so each test asserts the exact callback sequence: all-tries-succeed →
/// confirm fan-out; a failed Try → /cancel to that app and to every app whose Try succeeded; a failed
/// confirm, or a failure after the confirms → /cancel to every app not confirmed and DELETE to every app
/// that may hold an account; a DELETE that is not done twice → owed, in a store of its own.
/// </summary>
public class TccProvisioningOrchestratorTests
{
    // ── Test doubles ─────────────────────────────────────────────────

    /// <summary>One recorded provisioning callback: "app1:/try", "app2:/cancel", …</summary>
    private sealed record Call(string AppId, string Phase, string? Bearer, string Body);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        /// <summary>Optional overrides keyed "appId:/phase"; default is 200 with an empty body (→ approved).</summary>
        public Dictionary<string, Func<HttpResponseMessage>> Responders { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>A /try that is answered only after this long, unless the caller gives up first.</summary>
        public TimeSpan TryDelay { get; set; }

        /// <summary>Takes a request over where it answers non-null: the app, the phase and the body.</summary>
        public Func<string, string, string, Task<HttpResponseMessage?>>? Intercept { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/try" && TryDelay != default)
                await Task.Delay(TryDelay, ct);
            var appId = request.RequestUri!.Host.Split('.')[0]; // https://app1.test/... → app1
            var phase = request.RequestUri.AbsolutePath;         // /try, /confirm, /cancel, /users/{id}
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new Call(appId, phase, request.Headers.Authorization?.Parameter, body));

            if (Intercept is not null && await Intercept(appId, phase, body) is { } taken)
                return taken;

            return Responders.TryGetValue($"{appId}:{phase}", out var respond)
                ? respond()
                : new HttpResponseMessage(HttpStatusCode.OK);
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

    /// <summary>A provision-record store that fails where a test says, over the in-memory one.</summary>
    private sealed class FaultyProvisionStore(IUserProvisionStore inner) : IUserProvisionStore
    {
        public bool FailReads { get; init; }
        /// <summary>1-based number of the StoreAsync call that throws; 0 = none.</summary>
        public int FailStoreCall { get; init; }
        /// <summary>1-based number of the GetByUserAsync call that throws, counted by <see cref="Reads"/>; 0 = none.</summary>
        public int FailReadNumber { get; set; }
        public int Reads { get; private set; }
        public Action? OnStore { get; init; }
        /// <summary>Keeps times no more finely than this, as a host's database may; zero keeps them whole.</summary>
        public TimeSpan Keeps { get; init; }
        private int _stores;

        public Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default)
        {
            Reads++;
            return FailReads || Reads == FailReadNumber
                ? throw new InvalidOperationException("provision store unreachable")
                : inner.GetByUserAsync(userId, ct);
        }

        public Task StoreAsync(UserProvision provision, CancellationToken ct = default)
        {
            OnStore?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (Keeps > TimeSpan.Zero)
            {
                var kept = provision.ProvisionedAt;
                provision = new UserProvision
                {
                    UserId = provision.UserId,
                    AppId = provision.AppId,
                    ProvisionedAt = kept.AddTicks(-(kept.Ticks % Keeps.Ticks)),
                };
            }
            return ++_stores == FailStoreCall
                ? throw new InvalidOperationException("provision store write failed")
                : inner.StoreAsync(provision, ct);
        }

        public Task RemoveAsync(string userId, string appId, CancellationToken ct = default) => inner.RemoveAsync(userId, appId, ct);
        public Task RemoveAllByUserAsync(string userId, CancellationToken ct = default) => inner.RemoveAllByUserAsync(userId, ct);

        public Task HoldAsync(ProvisionHold hold, CancellationToken ct = default) => inner.HoldAsync(hold, ct);
        public Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default) => inner.GetHoldsAsync(userId, ct);
        public Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default) =>
            inner.ReleaseHoldAsync(userId, appId, transactionId, ct);
    }

    /// <summary>An <see cref="IUserStore"/> over the in-memory one whose UpdateAsync fails.</summary>
    public class UpdateFailingUserStore : DispatchProxy
    {
        public IUserStore Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name == nameof(IUserStore.UpdateAsync)
                ? Task.FromException(new InvalidOperationException("user store write failed"))
                : targetMethod.Invoke(Inner, args);
    }

    /// <summary>An <see cref="IUserStore"/> where another request writes the row just before the first UpdateAsync.</summary>
    public class ContendedUserStore : DispatchProxy
    {
        public IUserStore Inner { get; set; } = null!;
        private bool _contended;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != nameof(IUserStore.UpdateAsync) || _contended)
                return targetMethod.Invoke(Inner, args);
            _contended = true;
            var row = Inner.GetAsync(((AuthUser)args![0]!).Id).GetAwaiter().GetResult()!;
            row.CustomAttributes["other"] = "write";
            Inner.UpdateAsync(row).GetAwaiter().GetResult();
            return Task.FromException(new InvalidOperationException("the record changed between read and write"));
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    private static HttpResponseMessage Oversized() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(new byte[Authagonal.Core.Services.SafeOutboundHttp.MaxResponseBytes + 1]),
    };

    private static ProvisioningApp App(string id, string? apiKey = null) => new(id, $"https://{id}.test", apiKey);

    private static AuthUser User() => new()
    {
        Id = "user-1",
        Email = "ada@acme.test",
        NormalizedEmail = "ada@acme.test",
        FirstName = "Ada",
    };

    private readonly RecordingHandler _handler = new();
    private readonly InMemoryUserProvisionStore _provisions = new();
    private readonly InMemoryOwedCompensationStore _owed = new();
    private readonly ListLogger<TccProvisioningOrchestrator> _log = new();

    /// <summary>The provision-record store the request resolves; the in-memory one unless a test swaps it.</summary>
    private IUserProvisionStore _provisionStore;

    /// <summary>The user store the request resolves for the merge; none unless a test sets one.</summary>
    private IUserStore? _userStore;

    public TccProvisioningOrchestratorTests() => _provisionStore = _provisions;

    /// <summary>Set by the tests that exercise the write-back of the /try merge.</summary>
    private InMemoryUserStore? _users;

    /// <summary>The organisations and memberships the request resolves; none unless a test sets them.</summary>
    private WritableOrganizationStore? _organizations;
    private WritableOrganizationMembershipStore? _memberships;

    private TccProvisioningOrchestrator NewOrchestrator(params ProvisioningApp[] apps)
    {
        // The orchestrator resolves its stores from the current request's services.
        var services = new ServiceCollection()
            .AddSingleton<IUserProvisionStore>(_provisionStore)
            .AddSingleton<IOwedCompensationStore>(_owed);
        if (_userStore is not null) services.AddSingleton(_userStore);
        else if (_users is not null) services.AddSingleton<IUserStore>(_users);
        if (_organizations is not null)
            services.AddSingleton(new OrganizationSelector(_organizations, _memberships!, NullLogger<OrganizationSelector>.Instance));
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() }
        };

        return new TccProvisioningOrchestrator(
            new FakeHttpClientFactory(_handler),
            accessor,
            new FakeAppProvider(apps),
            _log);
    }

    private IEnumerable<string> CallSequence => _handler.Calls.Select(c => $"{c.AppId}:{c.Phase}");

    private async Task AssertNothingOwed() => Assert.Empty(await _owed.ListAsync());

    // ── Two admissions of one person at once ─────────────────────────

    [Fact]
    public async Task AFailedAdmission_DeletesNothingFromAnAppAnOverlappingOneWasLetInto()
    {
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));
        var held = new TaskCompletionSource<HttpResponseMessage?>();
        var waiting = new TaskCompletionSource();
        var confirms = 0;
        _handler.Intercept = (app, phase, _) =>
        {
            if (app != "app2" || phase != "/confirm")
                return Task.FromResult<HttpResponseMessage?>(null);
            if (++confirms > 1)
                return Task.FromResult<HttpResponseMessage?>(Status(HttpStatusCode.InternalServerError));
            waiting.SetResult();
            return held.Task;
        };

        var second = orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => Task.CompletedTask);
        await waiting.Task;
        await Assert.ThrowsAsync<ProvisioningException>(() =>
            orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => Task.CompletedTask));
        held.SetResult(null);
        await second;

        Assert.DoesNotContain(_handler.Calls, c => c.Phase.StartsWith("/users/", StringComparison.Ordinal));
        Assert.Equal(2, (await _provisions.GetByUserAsync("user-1")).Count);
    }

    [Fact]
    public async Task AFailedAdmission_DoesNotTakeAnOverlappingOnesRecordsForItsOwn()
    {
        var users = new InMemoryUserStore();
        await users.CreateAsync(User());
        _userStore = users;
        TccProvisioningOrchestrator? orchestrator = null;
        var overlapped = false;
        // The second admission runs whole between the first's look at the records and its writing its own.
        _provisionStore = new FaultyProvisionStore(_provisions)
        {
            OnStore = () =>
            {
                if (overlapped) return;
                overlapped = true;
                orchestrator!.ProvisionOrganizationMemberAsync(User(), "org-1", _ => Task.CompletedTask).GetAwaiter().GetResult();
            },
        };
        orchestrator = NewOrchestrator(App("app1"));
        _handler.Responders["app1:/try"] = () => Json("""{"customAttributes":{"plan":"pro"}}""");

        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ProvisionOrganizationMemberAsync(
            User(), "org-1", _ => Task.FromException(new InvalidOperationException("the membership was not written"))));

        Assert.DoesNotContain(_handler.Calls, c => c.Phase.StartsWith("/users/", StringComparison.Ordinal));
        Assert.Single(await _provisions.GetByUserAsync("user-1"));
        Assert.Equal("pro", (await users.GetAsync("user-1"))!.CustomAttributes["plan"]);
    }

    [Fact]
    public async Task AnAppsAnswer_CannotWriteAMarkOfTheServersOwn()
    {
        var mark = FederatedAdoptionReset.Attribute;
        var user = User();
        var answer = System.Text.Json.JsonSerializer.Serialize(new
        {
            approved = true,
            customAttributes = new Dictionary<string, string> { ["plan"] = "pro", [mark] = "planted" },
        });
        _handler.Responders["app1:/try"] = () => Json(answer);

        await NewOrchestrator(App("app1")).ProvisionAsync(user, ["app1"]);

        Assert.Equal(["plan"], user.CustomAttributes.Keys);
    }

    [Fact]
    public async Task WhenOverlappingAdmissionsBothFail_TheAccountIsStillDeleted()
    {
        var orchestrator = NewOrchestrator(App("app1"));
        await orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => Task.CompletedTask);
        await _provisions.RemoveAllByUserAsync("user-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ProvisionOrganizationMemberAsync(
            User(), "org-1", _ => Task.FromException(new InvalidOperationException("the membership was not written"))));

        // The admission that succeeded earlier holds nothing against this one.
        Assert.Contains(_handler.Calls, c => c.Phase == "/users/user-1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenAnAdmissionBeginsBesideOneThatThenFails_AndFailsToo_TheAccountIsDeleted(bool secondFailsAtConfirm)
    {
        var orchestrator = NewOrchestrator(App("app1"));
        var firstCommit = new TaskCompletionSource();
        var secondConfirm = new TaskCompletionSource<HttpResponseMessage?>();
        var secondCommit = new TaskCompletionSource();
        var confirms = 0;
        _handler.Intercept = (_, phase, _) =>
            phase == "/confirm" && ++confirms == 2 && secondFailsAtConfirm
                ? secondConfirm.Task
                : Task.FromResult<HttpResponseMessage?>(null);

        var first = orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => firstCommit.Task);
        var second = orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => secondCommit.Task);

        firstCommit.SetException(new InvalidOperationException("the membership store is down"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        secondConfirm.SetResult(Status(HttpStatusCode.InternalServerError));
        secondCommit.SetException(new InvalidOperationException("the membership store is down"));
        await Assert.ThrowsAnyAsync<Exception>(() => second);

        Assert.Single(_handler.Calls, c => c.Phase == "/users/user-1");
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
    }

    /// <summary>Sends what is owed now, as the retrier will once it comes due.</summary>
    private async Task RunOwedAsync(params ProvisioningApp[] apps)
    {
        foreach (var debt in await _owed.ListAsync())
        {
            await _owed.RecordAsync(new OwedCompensation
            {
                UserId = debt.UserId, AppId = debt.AppId, TransactionId = debt.TransactionId,
                OwedSince = debt.OwedSince, NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            });
        }
        await NewRetrier(apps).RunOnceAsync(CancellationToken.None);
    }

    /// <summary>
    /// The second is told the app holds the person already, by the account the first has just made, so it will
    /// only ever cancel there. The first stands down because the second holds it, so the DELETE is left owed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfTwoAdmissions_WhereTheSecondIsToldTheAppHoldsThePerson_TheAccountNobodyCompletedIsDeleted(
        bool secondSucceeds)
    {
        var orchestrator = NewOrchestrator(App("app1"));
        var firstCommit = new TaskCompletionSource();
        var secondCommit = new TaskCompletionSource();
        var tries = 0;
        _handler.Intercept = (_, phase, _) => Task.FromResult(
            phase == "/try" && ++tries == 2 ? Json("""{"approved":true,"alreadyExists":true}""") : null);

        var first = orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => firstCommit.Task);
        var second = orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => secondCommit.Task);

        firstCommit.SetException(new InvalidOperationException("the membership store is down"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        if (secondSucceeds)
        {
            secondCommit.SetResult();
            await second;
        }
        else
        {
            secondCommit.SetException(new InvalidOperationException("the membership store is down"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        }
        await RunOwedAsync(App("app1"));

        Assert.Equal(secondSucceeds ? 0 : 1, _handler.Calls.Count(c => c.Phase == "/users/user-1"));
        await AssertNothingOwed();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfTwoSignInsThatOverlapAtConfirm_WhereTheSecondIsToldTheAppHoldsThePerson_TheSameIsSo(
        bool secondSucceeds)
    {
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));
        var firstApp2 = new TaskCompletionSource<HttpResponseMessage?>();
        var secondApp2 = new TaskCompletionSource<HttpResponseMessage?>();
        var tries = 0;
        var confirms = 0;
        _handler.Intercept = (app, phase, _) =>
        {
            if (app == "app1" && phase == "/try" && ++tries == 2)
                return Task.FromResult<HttpResponseMessage?>(Json("""{"approved":true,"alreadyExists":true}"""));
            if (app == "app2" && phase == "/confirm")
                return ++confirms == 1 ? firstApp2.Task : secondApp2.Task;
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var first = orchestrator.ProvisionAsync(User(), ["app1", "app2"]);
        var second = orchestrator.ProvisionAsync(User(), ["app1", "app2"]);

        firstApp2.SetResult(Status(HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<ProvisioningException>(() => first);
        secondApp2.SetResult(secondSucceeds ? null : Status(HttpStatusCode.InternalServerError));
        if (secondSucceeds) await second;
        else await Assert.ThrowsAsync<ProvisioningException>(() => second);
        await RunOwedAsync(App("app1"), App("app2"));

        Assert.Equal(secondSucceeds ? 0 : 1, _handler.Calls.Count(c => c.AppId == "app1" && c.Phase == "/users/user-1"));
        await AssertNothingOwed();
    }

    /// <summary>
    /// The first has read who holds the accounts and is still cancelling when the second, told the app holds the
    /// person, takes its hold. The first stands down without sending the DELETE, so it is left owed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASignInThatTakesAnAccountUpWhileAnotherIsCompensating_LeavesTheDeleteOwed(bool secondSucceeds)
    {
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tries = 0;
        var confirms = 0;
        var cancels = 0;
        _handler.Intercept = (app, phase, _) =>
        {
            if (app == "app1" && phase == "/try" && ++tries == 2)
                return Task.FromResult<HttpResponseMessage?>(Json("""{"approved":true,"alreadyExists":true}"""));
            if (app == "app2" && phase == "/confirm" && (++confirms == 1 || !secondSucceeds))
                return Task.FromResult<HttpResponseMessage?>(Status(HttpStatusCode.InternalServerError));
            if (app == "app2" && phase == "/cancel" && ++cancels == 1)
            {
                cancelling.SetResult();
                return cancelled.Task;
            }
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var first = orchestrator.ProvisionAsync(User(), ["app1", "app2"]);
        await cancelling.Task;
        var second = orchestrator.ProvisionAsync(User(), ["app1", "app2"]);
        cancelled.SetResult(null);

        await Assert.ThrowsAsync<ProvisioningException>(() => first);
        if (secondSucceeds) await second;
        else await Assert.ThrowsAsync<ProvisioningException>(() => second);
        await RunOwedAsync(App("app1"), App("app2"));

        Assert.Equal(secondSucceeds ? 0 : 1, _handler.Calls.Count(c => c.AppId == "app1" && c.Phase == "/users/user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task AWriteToTheUserRowDuringTheMerge_IsReadAgainRatherThanFailingTheSignIn()
    {
        var users = new InMemoryUserStore();
        await users.CreateAsync(User());
        var contended = DispatchProxy.Create<IUserStore, ContendedUserStore>();
        ((ContendedUserStore)(object)contended).Inner = users;
        _userStore = contended;
        _handler.Responders["app1:/try"] = () => Json("""{"customAttributes":{"plan":"pro"}}""");

        await NewOrchestrator(App("app1")).ProvisionAsync(User());

        var stored = (await users.GetAsync("user-1"))!;
        Assert.Equal("pro", stored.CustomAttributes["plan"]);
        Assert.Equal("write", stored.CustomAttributes["other"]);
        Assert.DoesNotContain(_handler.Calls, c => c.Phase.StartsWith("/users/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASecondDelete_IsNotSentToAnAccountAnotherTransactionHasSinceMade()
    {
        var orchestrator = NewOrchestrator(App("app1"));
        var confirms = 0;
        var deletes = 0;
        _handler.Intercept = async (_, phase, _) =>
        {
            if (phase == "/confirm" && ++confirms == 1)
                return Status(HttpStatusCode.InternalServerError);
            if (phase.StartsWith("/users/", StringComparison.Ordinal) && ++deletes == 1)
            {
                await orchestrator.ProvisionAsync(User());
                return Status(HttpStatusCode.InternalServerError);
            }
            return null;
        };

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal(1, deletes);
        // The first DELETE went unanswered and may have been acted on, so the next sign-in asks the app again.
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    /// <summary>
    /// The retrier's DELETE is on its way when the person signs in again. The sign-in must not confirm until the
    /// DELETE has been answered, or the app may act on it last and lose the account the record says is there.
    /// </summary>
    [Fact]
    public async Task ASignInBesideARetriedDelete_ConfirmsOnlyOnceTheDeleteIsAnswered()
    {
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));
        await _owed.RecordAsync(new OwedCompensation
        {
            UserId = "user-1", AppId = "app1", TransactionId = "txn-0",
            OwedSince = DateTimeOffset.UtcNow.AddMinutes(-2), NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        });
        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Intercept = (_, phase, _) =>
        {
            if (!phase.StartsWith("/users/", StringComparison.Ordinal))
                return Task.FromResult<HttpResponseMessage?>(null);
            deleting.TrySetResult();
            return answer.Task;
        };
        var services = new ServiceCollection()
            .AddSingleton<IUserProvisionStore>(_provisions)
            .AddSingleton<IOwedCompensationStore>(_owed)
            .AddSingleton<IProvisioningAppProvider>(new FakeAppProvider(App("app1"), App("app2")))
            .BuildServiceProvider();
        var retrier = new OwedCompensationRetrier(
            services.GetRequiredService<IServiceScopeFactory>(), new FakeHttpClientFactory(_handler),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OwedCompensationRetrier>.Instance);

        var pass = retrier.RunOnceAsync(CancellationToken.None);
        await deleting.Task;
        var signIn = orchestrator.ProvisionAsync(User());
        await Task.WhenAny(signIn, Task.Delay(500));

        Assert.DoesNotContain("app1:/confirm", CallSequence.ToList());
        answer.SetResult(null);
        await pass;
        await signIn;

        Assert.Contains("app1:/confirm", CallSequence);
        Assert.Contains(await _provisions.GetByUserAsync("user-1"), p => p.AppId == "app1");
        Assert.Empty(await _provisionStore.GetHoldsAsync("user-1").ContinueWith(h => h.Result.Where(x => !x.Settled).ToList()));
    }

    /// <summary>A second admission that begins while a failing one's DELETE is on its way waits for it before confirming.</summary>
    [Fact]
    public async Task AnAdmissionBegunWhileAFailingOnesDeleteIsInFlight_ConfirmsOnlyOnceItIsAnswered()
    {
        var orchestrator = NewOrchestrator(App("app1"));
        var confirms = 0;
        var overlapped = false;
        Task? second = null;
        var confirmsAtAnswer = 0;
        _handler.Intercept = async (_, phase, _) =>
        {
            if (phase == "/confirm" && ++confirms == 1)
                return Status(HttpStatusCode.InternalServerError);
            if (phase.StartsWith("/users/", StringComparison.Ordinal) && !overlapped)
            {
                overlapped = true;
                second = orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => Task.CompletedTask);
                await Task.WhenAny(second, Task.Delay(500));
                confirmsAtAnswer = confirms;
            }
            return null;
        };

        await Assert.ThrowsAsync<ProvisioningException>(() =>
            orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => Task.CompletedTask));
        await second!;

        Assert.Equal(1, confirmsAtAnswer);
        Assert.Equal(2, confirms);
        Assert.Single(await _provisions.GetByUserAsync("user-1"));
    }

    [Fact]
    public async Task Deprovisioning_LeavesNoHoldBehind()
    {
        var orchestrator = NewOrchestrator(App("app1"));
        await orchestrator.ProvisionAsync(User());

        await orchestrator.DeprovisionAllAsync("user-1");

        Assert.Empty(await _provisionStore.GetByUserAsync("user-1"));
        Assert.Empty(await _provisionStore.GetHoldsAsync("user-1"));
    }

    [Fact]
    public async Task ASucceededAdmission_DoesNotReleaseTheHoldOfOneThatSucceededAfterIt()
    {
        TccProvisioningOrchestrator orchestrator;
        var commits = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource()).ToArray();
        // Both succeeding admissions write their settled hold before either looks for others' to release.
        var bothSettled = new TaskCompletionSource();
        var settled = 0;
        _provisionStore = new SettlingTogether(_provisions, async () =>
        {
            if (++settled == 2) bothSettled.SetResult();
            await bothSettled.Task;
        });
        orchestrator = NewOrchestrator(App("app1"));

        var admissions = commits
            .Select(commit => orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => commit.Task))
            .ToList();
        commits[0].SetResult();
        commits[1].SetResult();
        await Task.WhenAll(admissions[0], admissions[1]);
        commits[2].SetException(new InvalidOperationException("the membership was not written"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => admissions[2]);

        Assert.DoesNotContain(_handler.Calls, c => c.Phase.StartsWith("/users/", StringComparison.Ordinal));
    }

    /// <summary>The in-memory store, with <paramref name="settled"/> run after each settled hold is written.</summary>
    private sealed class SettlingTogether(IUserProvisionStore inner, Func<Task> settled) : IUserProvisionStore
    {
        public Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default) => inner.GetByUserAsync(userId, ct);
        public Task StoreAsync(UserProvision provision, CancellationToken ct = default) => inner.StoreAsync(provision, ct);
        public Task RemoveAsync(string userId, string appId, CancellationToken ct = default) => inner.RemoveAsync(userId, appId, ct);
        public Task RemoveAllByUserAsync(string userId, CancellationToken ct = default) => inner.RemoveAllByUserAsync(userId, ct);
        public Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default) => inner.GetHoldsAsync(userId, ct);
        public Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default) =>
            inner.ReleaseHoldAsync(userId, appId, transactionId, ct);

        public async Task HoldAsync(ProvisionHold hold, CancellationToken ct = default)
        {
            await inner.HoldAsync(hold, ct);
            if (hold.Settled) await settled();
        }
    }

    // ── Delete marks, records and debts after a failure ──────────────

    [Fact]
    public async Task ACompensationThatDeletesFromTwoApps_LeavesNoDeleteMark()
    {
        _handler.Responders["app2:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Contains("app1:/users/user-1", CallSequence);
        Assert.Contains("app2:/users/user-1", CallSequence);
        Assert.DoesNotContain(await _provisions.GetHoldsAsync("user-1"), DeleteMarks.IsMark);

        _handler.Responders.Clear();
        var again = orchestrator.ProvisionAsync(User());
        Assert.Same(again, await Task.WhenAny(again, Task.Delay(TimeSpan.FromSeconds(10))));
        await again;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedTransaction_KeepsTheRecordOfOneThatSucceededWhileItCompensated(bool asItRemoves)
    {
        var firstCommit = new TaskCompletionSource();
        Task? first = null;
        var finished = false;
        async Task FinishFirstAsync()
        {
            if (finished) return;
            finished = true;
            firstCommit.SetResult();
            await first!;
        }

        if (asItRemoves)
            _provisionStore = new HookedRemove(_provisions, FinishFirstAsync);
        var orchestrator = NewOrchestrator(App("app1"));
        if (!asItRemoves)
            _handler.Intercept = async (_, phase, _) =>
            {
                if (phase == "/cancel") await FinishFirstAsync();
                return null;
            };

        first = orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => firstCommit.Task);
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ProvisionOrganizationMemberAsync(
            User(), "org-1", _ => Task.FromException(new InvalidOperationException("the membership was not written"))));

        Assert.True(finished);
        Assert.Null(Assert.Single(await _provisions.GetByUserAsync("user-1")).TransactionId);
        Assert.DoesNotContain(_handler.Calls, c => c.Phase.StartsWith("/users/", StringComparison.Ordinal));
    }

    /// <summary>The in-memory store, with <paramref name="removing"/> run before a record is removed.</summary>
    private sealed class HookedRemove(IUserProvisionStore inner, Func<Task> removing) : IUserProvisionStore
    {
        public Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default) => inner.GetByUserAsync(userId, ct);
        public Task StoreAsync(UserProvision provision, CancellationToken ct = default) => inner.StoreAsync(provision, ct);
        public async Task RemoveAsync(string userId, string appId, CancellationToken ct = default)
        {
            await removing();
            await inner.RemoveAsync(userId, appId, ct);
        }
        public Task RemoveAllByUserAsync(string userId, CancellationToken ct = default) => inner.RemoveAllByUserAsync(userId, ct);
        public Task HoldAsync(ProvisionHold hold, CancellationToken ct = default) => inner.HoldAsync(hold, ct);
        public Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default) => inner.GetHoldsAsync(userId, ct);
        public Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default) =>
            inner.ReleaseHoldAsync(userId, appId, transactionId, ct);
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("later-app")]
    [InlineData("record")]
    [InlineData("admission")]
    [InlineData("none")]
    public async Task ADebtOwedForAnAppThatAnswersAlreadyExists_IsStillOwedWhenTheTransactionFails(string failure)
    {
        var owedSince = DateTimeOffset.UtcNow.AddMinutes(-2);
        await _owed.RecordAsync(new OwedCompensation
        {
            UserId = "user-1", AppId = "app1", TransactionId = "txn-0",
            OwedSince = owedSince, Attempts = 3, NextAttemptAt = owedSince.AddMinutes(5),
        });
        _handler.Responders["app1:/try"] = () => Json("""{"approved":true,"alreadyExists":true}""");
        if (failure == "confirm")
            _handler.Responders["app1:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        if (failure == "later-app")
            _handler.Responders["app2:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        if (failure == "record")
            _provisionStore = new FaultyProvisionStore(_provisions) { FailStoreCall = 2 };
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        var attempt = failure == "admission"
            ? orchestrator.ProvisionOrganizationMemberAsync(
                User(), "org-1", _ => throw new InvalidOperationException("not admitted"))
            : orchestrator.ProvisionAsync(User());
        if (failure == "none")
        {
            await attempt;
            await AssertNothingOwed();
            return;
        }
        await Assert.ThrowsAnyAsync<Exception>(() => attempt);

        Assert.DoesNotContain("app1:/users/user-1", CallSequence);
        if (failure == "confirm")
            Assert.Contains("app1:/cancel", CallSequence);
        var debt = Assert.Single(await _owed.ListAsync(), d => d.AppId == "app1");
        Assert.Equal(("txn-0", owedSince, 3), (debt.TransactionId, debt.OwedSince, debt.Attempts));
    }

    [Fact]
    public async Task Admission_DoesNotPutBackAttributesChangedWhileTheAppsWereAsked()
    {
        var user = User();
        user.CustomAttributes["team"] = "red";
        user.CustomAttributes["badge"] = "old";
        user.EmailConfirmed = true;
        var users = await StoredAsync(user);
        var held = (await users.GetAsync("user-1"))!;
        _handler.Intercept = async (_, phase, _) =>
        {
            if (phase != "/try") return null;
            var row = (await users.GetAsync("user-1"))!;
            row.CustomAttributes["team"] = "blue";
            row.CustomAttributes.Remove("badge");
            row.EmailConfirmed = false;
            await users.UpdateAsync(row);
            return Json("""{"approved":true,"customAttributes":{"plan":"pro"}}""");
        };

        await NewOrchestrator(App("app1")).ProvisionOrganizationMemberAsync(held, "org-1", _ => Task.CompletedTask);

        var stored = (await users.GetAsync("user-1"))!;
        Assert.Equal("blue", stored.CustomAttributes["team"]);
        Assert.False(stored.CustomAttributes.ContainsKey("badge"));
        Assert.Equal("pro", stored.CustomAttributes["plan"]);
        Assert.False(stored.EmailConfirmed);
    }

    // ── Happy path ───────────────────────────────────────────────────

    [Fact]
    public async Task AllTriesSucceed_ConfirmsAll_AndPersistsProvisionRecords()
    {
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"));

        await orchestrator.ProvisionAsync(User());

        Assert.Equal(
            ["app1:/try", "app2:/try", "app3:/try", "app1:/confirm", "app2:/confirm", "app3:/confirm"],
            CallSequence);

        var records = await _provisions.GetByUserAsync("user-1");
        Assert.Equal(["app1", "app2", "app3"], records.Select(p => p.AppId).Order());
    }

    [Fact]
    public async Task TryPayload_CarriesUserIdentity_AndBearerApiKey()
    {
        var orchestrator = NewOrchestrator(App("app1", apiKey: "sk-secret"));

        await orchestrator.ProvisionAsync(User());

        var tryCall = _handler.Calls.Single(c => c.Phase == "/try");
        Assert.Equal("sk-secret", tryCall.Bearer);
        Assert.Contains("\"userId\":\"user-1\"", tryCall.Body);
        Assert.Contains("\"email\":\"ada@acme.test\"", tryCall.Body);
        // All three phases hit the same app under one transaction id.
        var confirmCall = _handler.Calls.Single(c => c.Phase == "/confirm");
        Assert.Contains("\"transactionId\"", confirmCall.Body);
        Assert.Equal("sk-secret", confirmCall.Bearer);
    }

    [Fact]
    public async Task NoConfiguredApps_MakesNoCalls()
    {
        await NewOrchestrator().ProvisionAsync(User());

        Assert.Empty(_handler.Calls);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
    }

    [Fact]
    public async Task AlreadyProvisionedApps_AreSkipped()
    {
        await _provisions.StoreAsync(new UserProvision
        {
            UserId = "user-1",
            AppId = "app1",
            ProvisionedAt = DateTimeOffset.UtcNow.AddDays(-1),
        });
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await orchestrator.ProvisionAsync(User());

        Assert.Equal(["app2:/try", "app2:/confirm"], CallSequence);
    }

    // ── Try-phase compensation (D-7) ─────────────────────────────────

    [Fact]
    public async Task TryRejected_CancelsPreviouslyTriedApps_AndReportsFailure()
    {
        _handler.Responders["app2:/try"] = () => Json("""{"approved":false,"reason":"quota exceeded"}""");
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("app2", ex.AppId);
        Assert.Equal("quota exceeded", ex.Reason);
        // app1 (the successful try) and app2 (the refusing app) are cancelled; app3 was never reached;
        // nothing confirmed.
        Assert.Equal(["app1:/try", "app2:/try", "app1:/cancel", "app2:/cancel"], CallSequence);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
    }

    [Fact]
    public async Task TryHttpFailure_CancelsPreviouslyTriedApps_AndReportsFailure()
    {
        _handler.Responders["app2:/try"] = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("app2", ex.AppId);
        Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.Equal(["app1:/try", "app2:/try", "app1:/cancel", "app2:/cancel"], CallSequence);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
    }

    [Fact]
    public async Task FirstTryFails_NothingToCompensate()
    {
        _handler.Responders["app1:/try"] = () => Json("""{"approved":false,"reason":"nope"}""");
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        // Nothing confirmed, so nothing to delete and nothing owed — but app1 itself is sent app1:/cancel,
        // since its Try may have done work before it refused. app2 is never reached.
        Assert.Equal(["app1:/try", "app1:/cancel"], CallSequence);
        await AssertNothingOwed();
    }

    [Fact]
    public async Task TryRefused_SendsCancelToTheRefusingApp_AndToEveryAppWhoseTrySucceeded()
    {
        _handler.Responders["app3:/try"] = () => Json("""{"approved":false,"reason":"seat limit"}""");
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"), App("app4"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("app3", ex.AppId);
        Assert.Equal("seat limit", ex.Reason);
        Assert.Equal(
            ["app1:/try", "app2:/try", "app3:/try", "app1:/cancel", "app2:/cancel", "app3:/cancel"],
            CallSequence);
        Assert.DoesNotContain(_handler.Calls, c => c.AppId == "app4");
        Assert.DoesNotContain(_handler.Calls, c => c.Phase.StartsWith("/users/", StringComparison.Ordinal));
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task TryHttpFailure_SendsCancelToTheFailingApp_AndToEveryAppWhoseTrySucceeded()
    {
        _handler.Responders["app3:/try"] = () => Status(HttpStatusCode.BadGateway);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"), App("app4"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("app3", ex.AppId);
        Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.Equal(
            ["app1:/try", "app2:/try", "app3:/try", "app1:/cancel", "app2:/cancel", "app3:/cancel"],
            CallSequence);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task TryTimeout_SendsCancelToTheTimedOutApp_AndToEveryAppWhoseTrySucceeded()
    {
        // What HttpClient throws when its timeout fires, thrown at once: no real wait.
        _handler.Responders["app3:/try"] = () => throw new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 60 seconds elapsing.",
            new TimeoutException());
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"), App("app4"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("app3", ex.AppId);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
        // The timed-out Try may well have finished on app3's side, so app3 is cancelled with the others.
        Assert.Equal(
            ["app1:/try", "app2:/try", "app3:/try", "app1:/cancel", "app2:/cancel", "app3:/cancel"],
            CallSequence);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    // Waits in real time: the deadline is the call's own cancellation, which a faked answer cannot stand in for.
    [Theory]
    [InlineData(null)]
    [InlineData(30)]
    public async Task ATryForNoOrganizationMember_GivesUpAtTenSeconds(int? configured)
    {
        _handler.TryDelay = TimeSpan.FromSeconds(14);
        var orchestrator = NewOrchestrator(App("app1") with { TryTimeoutSeconds = configured });

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task AnOrganizationMembersTry_WaitsForTryTimeoutSeconds()
    {
        _handler.TryDelay = TimeSpan.FromSeconds(11);
        var orchestrator = NewOrchestrator(App("app1") with { TryTimeoutSeconds = 20 });
        var committed = false;

        await orchestrator.ProvisionOrganizationMemberAsync(User(), "org_acme", _ => { committed = true; return Task.CompletedTask; });

        Assert.True(committed);
    }

    [Fact]
    public async Task FirstTryRefused_SendsCancelToThatApp()
    {
        _handler.Responders["app1:/try"] = () => Json("""{"approved":false,"reason":"not invited"}""");
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("app1", ex.AppId);
        Assert.Equal(["app1:/try", "app1:/cancel"], CallSequence);
        await AssertNothingOwed();
    }

    [Fact]
    public async Task AppWithNoConfiguration_FailsBeforeAnyCallIsMade()
    {
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(
            () => orchestrator.ProvisionAsync(User(), ["app1", "ghost", "app2"]));

        Assert.Equal("ghost", ex.AppId);
        Assert.Empty(_handler.Calls); // app1 is configured and comes first, and is still never called
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    // ── Confirm-phase compensation (D-8) ─────────────────────────────

    [Fact]
    public async Task ConfirmFailure_CancelsUnconfirmedSubset_AndPersistsOnlyConfirmed()
    {
        _handler.Responders["app2:/confirm"] = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("app2", ex.AppId);

        // The unconfirmed subset is the failing app and every app after it: app2 and app3 are cancelled.
        // app2 is also deleted, because its confirm may have landed before the failure reached us and
        // /cancel is a no-op for an app past confirm. app1 confirmed before the failure, so it is deleted.
        //
        // This test once asserted that app1 "keeps its provision", and later that the failing app was
        // left alone to expire. Both left the user in an app while every caller rolled the user back.
        Assert.Equal(
            ["app1:/try", "app2:/try", "app3:/try", "app1:/confirm", "app2:/confirm",
             "app2:/cancel", "app3:/cancel", "app2:/users/user-1", "app1:/users/user-1"],
            CallSequence);

        // …and no provision record is persisted at all: the confirmed app was compensated, so none
        // would describe an account.
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task ConfirmFailure_CancelsUnconfirmedApps_CancelsAndDeletesTheFailingApp_AndDeletesConfirmedApps()
    {
        _handler.Responders["app3:/confirm"] = () => Status(HttpStatusCode.ServiceUnavailable);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"), App("app4"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("app3", ex.AppId);
        Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.Equal(
            ["app1:/try", "app2:/try", "app3:/try", "app4:/try",
             "app1:/confirm", "app2:/confirm", "app3:/confirm",
             // not yet confirmed: the failing app and the app after it
             "app3:/cancel", "app4:/cancel",
             // may hold an account: the failing app, then the confirmed apps newest first
             "app3:/users/user-1", "app2:/users/user-1", "app1:/users/user-1"],
            CallSequence);

        // Confirmed apps are deleted, never cancelled; the unconfirmed app is cancelled, never deleted.
        Assert.DoesNotContain("app1:/cancel", CallSequence);
        Assert.DoesNotContain("app2:/cancel", CallSequence);
        Assert.DoesNotContain("app4:/users/user-1", CallSequence);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task ConfirmFailure_ADeleteAnsweringNotFound_CountsAsDone()
    {
        _handler.Responders["app2:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        _handler.Responders["app1:/users/user-1"] = () => Status(HttpStatusCode.NotFound);
        _handler.Responders["app2:/users/user-1"] = () => Status(HttpStatusCode.NotFound);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        // Each DELETE is sent once: a 404 means the app holds no account for the user, which is what the
        // delete was for, so it is neither retried nor owed.
        Assert.Equal(1, CallSequence.Count(c => c == "app1:/users/user-1"));
        Assert.Equal(1, CallSequence.Count(c => c == "app2:/users/user-1"));
        await AssertNothingOwed();
    }

    /// <summary>
    /// Compensation undoes THIS transaction, not everything the user was ever provisioned into.
    /// </summary>
    /// <remarks>
    /// The confirm-failure path called <c>DeprovisionAllAsync</c>, which is not scoped to a transaction: it
    /// reads every provision row the user has, from every earlier transaction, issues
    /// <c>DELETE {CallbackUrl}/users/{userId}</c> against each, and removes each row whether or not the delete
    /// succeeded. So the ordinary incremental case — a user already live in app0, apps app1 and app2 now being
    /// added, app2's confirm fails — deleted the user's app0 account downstream too, and every
    /// <c>ReprovisionAsync</c> ran the same risk. The comment above the call says the compensation is for the
    /// apps that confirmed "in this transaction"; the code deprovisioned the user everywhere.
    /// </remarks>
    [Fact]
    public async Task ConfirmFailure_DoesNotDeprovisionAppsFromEarlierTransactions()
    {
        // Provisioned into app0 by an earlier transaction, and still live.
        await _provisions.StoreAsync(new UserProvision
        {
            UserId = "user-1",
            AppId = "app0",
            ProvisionedAt = DateTimeOffset.UtcNow.AddDays(-7),
        });

        _handler.Responders["app2:/confirm"] = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var orchestrator = NewOrchestrator(App("app0"), App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        // app0 was never part of this transaction, so it is neither called nor deleted.
        Assert.DoesNotContain("app0:/users/user-1", CallSequence);
        Assert.DoesNotContain("app0:/try", CallSequence);

        // ...and its provision row survives, because the user still has that account.
        var remaining = await _provisions.GetByUserAsync("user-1");
        Assert.Equal("app0", Assert.Single(remaining).AppId);

        // app1 confirmed in THIS transaction, so it is compensated.
        Assert.Contains("app1:/users/user-1", CallSequence);
    }

    // ── An app that says it already held the person ──────────────────

    [Theory]
    [InlineData("confirm", true)]
    [InlineData("record", true)]
    [InlineData("admission", true)]
    [InlineData("confirm", false)]
    [InlineData("record", false)]
    [InlineData("admission", false)]
    public async Task AnAppAnsweringAlreadyExists_IsCancelledAndNeverDeleted(string failure, bool alreadyExists)
    {
        if (alreadyExists)
            _handler.Responders["app1:/try"] = () => Json("""{"approved":true,"alreadyExists":true}""");
        // A DELETE that was sent would not be done, and so would be owed.
        _handler.Responders["app1:/users/user-1"] = () => Status(HttpStatusCode.InternalServerError);
        if (failure == "confirm")
            _handler.Responders["app2:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        if (failure == "record")
            _provisionStore = new FaultyProvisionStore(_provisions) { FailStoreCall = 2 };
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAnyAsync<Exception>(() => failure == "admission"
            ? orchestrator.ProvisionOrganizationMemberAsync(
                User(), "org-1", _ => throw new InvalidOperationException("not admitted"))
            : orchestrator.ProvisionAsync(User()));

        Assert.Contains("app2:/users/user-1", CallSequence);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        if (alreadyExists)
        {
            Assert.Contains("app1:/cancel", CallSequence);
            Assert.DoesNotContain("app1:/users/user-1", CallSequence);
            await AssertNothingOwed();
        }
        else
        {
            Assert.Contains("app1:/users/user-1", CallSequence);
            Assert.Equal("app1", Assert.Single(await _owed.ListAsync()).AppId);
        }
    }

    // ── Failures after the confirms (D-8) ────────────────────────────

    [Fact]
    public async Task ProvisionRecordStoreFailure_AfterTheConfirms_DeletesEveryConfirmedApp_AndThrowsProvisioningException()
    {
        // The first record lands, the second write fails.
        var store = new FaultyProvisionStore(_provisions) { FailStoreCall = 2 };
        _provisionStore = store;
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("provision store write failed", ex.InnerException?.Message);
        Assert.Equal(
            ["app1:/try", "app2:/try", "app3:/try", "app1:/confirm", "app2:/confirm", "app3:/confirm",
             "app3:/users/user-1", "app2:/users/user-1", "app1:/users/user-1"],
            CallSequence);
        Assert.DoesNotContain(_handler.Calls, c => c.Phase == "/cancel"); // all confirmed: nothing to cancel

        // The record that did land describes an account that is now deleted, so it is removed too.
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task MergeFailure_AfterTheConfirms_DeletesEveryConfirmedApp_AndThrowsProvisioningException()
    {
        var users = new InMemoryUserStore();
        await users.CreateAsync(User());
        var failing = DispatchProxy.Create<IUserStore, UpdateFailingUserStore>();
        ((UpdateFailingUserStore)(object)failing).Inner = users;
        _userStore = failing;

        // A Try answer that changes the user, so there is a merge to persist.
        _handler.Responders["app1:/try"] = () => Json("""{"approved":true,"customAttributes":{"org_role":"admin"}}""");
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal("user store write failed", ex.InnerException?.Message);
        Assert.Equal(
            ["app1:/try", "app2:/try", "app1:/confirm", "app2:/confirm",
             "app2:/users/user-1", "app1:/users/user-1"],
            CallSequence);

        // The records were written before the merge failed, and are removed with the accounts.
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        Assert.False((await users.GetAsync("user-1"))!.CustomAttributes.ContainsKey("org_role"));
        await AssertNothingOwed();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task MergeFailure_WhereTheStoreKeepsTimesLessFinely_StillDeletesEveryConfirmedApp(int keptToMilliseconds)
    {
        var users = new InMemoryUserStore();
        await users.CreateAsync(User());
        var failing = DispatchProxy.Create<IUserStore, UpdateFailingUserStore>();
        ((UpdateFailingUserStore)(object)failing).Inner = users;
        _userStore = failing;
        _provisionStore = new FaultyProvisionStore(_provisions) { Keeps = TimeSpan.FromMilliseconds(keptToMilliseconds) };

        _handler.Responders["app1:/try"] = () => Json("""{"approved":true,"customAttributes":{"org_role":"admin"}}""");
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal(
            ["app1:/try", "app2:/try", "app1:/confirm", "app2:/confirm",
             "app2:/users/user-1", "app1:/users/user-1"],
            CallSequence);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task StoreReadFailureBeforeTheFirstTry_ThrowsProvisioningException()
    {
        _provisionStore = new FaultyProvisionStore(_provisions) { FailReads = true };
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));
        Assert.Equal("provision store unreachable", ex.InnerException?.Message);

        // The forced and the per-client paths read the same records first, and fail the same way.
        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ReprovisionAsync(User()));
        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User(), ["app1"]));

        Assert.Empty(_handler.Calls);
        await AssertNothingOwed();
    }

    // ── Owed deletes and cancels (D-9) ───────────────────────────────

    [Fact]
    public async Task CompensatingDeleteFailure_IsRetriedOnce_AndSucceedsTheSecondTime_OwesNothing()
    {
        _handler.Responders["app2:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        var deletes = 0;
        _handler.Responders["app1:/users/user-1"] = () =>
            ++deletes == 1 ? Status(HttpStatusCode.ServiceUnavailable) : Status(HttpStatusCode.NoContent);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal(2, CallSequence.Count(c => c == "app1:/users/user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task CompensatingDeleteFailingTwice_IsRecordedAsOwed_AndIsNeverReadAsProvisioned()
    {
        _handler.Responders["app2:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        _handler.Responders["app1:/users/user-1"] = () => Status(HttpStatusCode.ServiceUnavailable);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        var before = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal(2, CallSequence.Count(c => c == "app1:/users/user-1"));
        var owed = Assert.Single(await _owed.ListAsync());
        Assert.Equal("user-1", owed.UserId);
        Assert.Equal("app1", owed.AppId);
        Assert.False(string.IsNullOrEmpty(owed.TransactionId));
        Assert.Equal(0, owed.Attempts);
        Assert.InRange(owed.OwedSince, before, DateTimeOffset.UtcNow);
        Assert.Equal(owed.OwedSince + OwedCompensationRetrier.InitialDelay, owed.NextAttemptAt);
        Assert.Equal("HTTP 503", owed.LastError);

        // Never read as provisioned: there is no provision record for app1 …
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));

        // … and the next provisioning of this user tries app1 again like any app the user is not in.
        _handler.Responders.Remove("app2:/confirm");
        _handler.Calls.Clear();
        await NewOrchestrator(App("app1"), App("app2")).ProvisionAsync(User());
        Assert.Equal(["app1:/try", "app2:/try", "app1:/confirm", "app2:/confirm"], CallSequence);
    }

    private OwedCompensationRetrier NewRetrier(params ProvisioningApp[] apps)
    {
        var scopes = new ServiceCollection()
            .AddSingleton<IUserProvisionStore>(_provisions)
            .AddSingleton<IOwedCompensationStore>(_owed)
            .AddSingleton<IProvisioningAppProvider>(new FakeAppProvider(apps))
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new OwedCompensationRetrier(
            scopes, new FakeHttpClientFactory(_handler),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OwedCompensationRetrier>.Instance);
    }

    private Task OweDue(string appId) => _owed.RecordAsync(new OwedCompensation
    {
        UserId = "user-1", AppId = appId, TransactionId = "earlier-txn",
        OwedSince = DateTimeOffset.UtcNow.AddMinutes(-5), NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        LastError = "HTTP 503",
    });

    [Fact]
    public async Task ADebtOwedFromAnEarlierTransaction_ComesDueBetweenTheConfirmAndTheRecordWrite_AndDeletesNothing()
    {
        // T1 left a DELETE owed to app1 for this user. T2 has no app1 record, so it tries and confirms app1,
        // then waits on app2's confirm before it writes its records. The debt comes due in that gap.
        await OweDue("app1");
        using var app2Confirming = new ManualResetEventSlim();
        using var releaseApp2 = new ManualResetEventSlim();
        _handler.Responders["app2:/confirm"] = () =>
        {
            app2Confirming.Set();
            releaseApp2.Wait(TimeSpan.FromSeconds(30));
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        var t2 = Task.Run(() => orchestrator.ProvisionAsync(User()));
        Assert.True(app2Confirming.Wait(TimeSpan.FromSeconds(30)));

        // The retrier's pass runs now: app1 is confirmed, its record is not yet written.
        await NewRetrier(App("app1"), App("app2")).RunOnceAsync(CancellationToken.None);
        releaseApp2.Set();
        await t2;

        Assert.DoesNotContain(CallSequence, c => c == "app1:/users/user-1");
        Assert.Equal(["app1", "app2"], (await _provisions.GetByUserAsync("user-1")).Select(p => p.AppId).Order());
        await AssertNothingOwed();
    }

    [Fact]
    public async Task ADebtOwedFromAnEarlierTransaction_IsSupersededByATransactionThatConfirmsTheApp()
    {
        await OweDue("app1");

        await NewOrchestrator(App("app1")).ProvisionAsync(User());

        await AssertNothingOwed();
        Assert.Single(await _provisions.GetByUserAsync("user-1"));
    }

    [Fact]
    public async Task TheOwedDebt_IsStampedBeforeTheDeleteAttempts_SoARecordWrittenDuringThemIsLater()
    {
        // A record written while the two compensating DELETEs are failing must read as later than the debt.
        DateTimeOffset? attemptedAt = null;
        _handler.Responders["app2:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        _handler.Responders["app1:/users/user-1"] = () =>
        {
            if (attemptedAt is null)
            {
                Thread.Sleep(20);
                attemptedAt = DateTimeOffset.UtcNow;
            }
            return Status(HttpStatusCode.ServiceUnavailable);
        };

        await Assert.ThrowsAsync<ProvisioningException>(() => NewOrchestrator(App("app1"), App("app2")).ProvisionAsync(User()));

        var owed = Assert.Single(await _owed.ListAsync(), debt => debt.AppId == "app1");
        Assert.True(owed.OwedSince < attemptedAt, "the debt must be stamped no later than the first failed attempt");
    }

    [Fact]
    public async Task CancelFailure_IsRetriedOnceThenLogged_AndOwesNothing()
    {
        _handler.Responders["app2:/try"] = () => Json("""{"approved":false,"reason":"nope"}""");
        _handler.Responders["app1:/cancel"] = () => Status(HttpStatusCode.InternalServerError);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal(["app1:/try", "app2:/try", "app1:/cancel", "app1:/cancel", "app2:/cancel"], CallSequence);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error
            && e.Message.Contains("Cancel failed twice for app app1", StringComparison.Ordinal));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task Reprovision_FailureNeverDeletesFromAppsTheUserAlreadyHad_OnlyCancels()
    {
        // The user has app1 today; app2 and app3 come with the reprovision.
        var had = DateTimeOffset.UtcNow.AddDays(-30);
        await _provisions.StoreAsync(new UserProvision { UserId = "user-1", AppId = "app1", ProvisionedAt = had });
        _handler.Responders["app3:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        var orchestrator = NewOrchestrator(App("app1"), App("app2"), App("app3"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ReprovisionAsync(User()));

        Assert.Equal(
            ["app1:/try", "app2:/try", "app3:/try", "app1:/confirm", "app2:/confirm", "app3:/confirm",
             "app3:/cancel", "app1:/cancel", "app3:/users/user-1", "app2:/users/user-1"],
            CallSequence);
        Assert.DoesNotContain("app1:/users/user-1", CallSequence);

        // The account and the record the user had are both still there, untouched.
        var record = Assert.Single(await _provisions.GetByUserAsync("user-1"));
        Assert.Equal("app1", record.AppId);
        Assert.Equal(had, record.ProvisionedAt);
        await AssertNothingOwed();

        // The same holds when the failure comes after the confirms.
        _handler.Responders.Remove("app3:/confirm");
        _handler.Calls.Clear();
        _provisionStore = new FaultyProvisionStore(_provisions) { FailStoreCall = 3 };
        await Assert.ThrowsAsync<ProvisioningException>(() => NewOrchestrator(App("app1"), App("app2"), App("app3")).ReprovisionAsync(User()));
        Assert.Contains("app1:/cancel", CallSequence);
        Assert.DoesNotContain("app1:/users/user-1", CallSequence);
        Assert.Contains("app2:/users/user-1", CallSequence);
        Assert.Contains("app3:/users/user-1", CallSequence);
        Assert.Equal("app1", Assert.Single(await _provisions.GetByUserAsync("user-1")).AppId);
        await AssertNothingOwed();
    }

    // ── Admission to an organisation ─────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task AFailedWrite_FollowedByAFailedRecordRead_StillSendsTheDelete(int failingRead)
    {
        var store = new FaultyProvisionStore(_provisions);
        _provisionStore = store;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NewOrchestrator(App("app1")).ProvisionOrganizationMemberAsync(User(), "org-1", _ =>
            {
                store.FailReadNumber = store.Reads + failingRead;
                throw new InvalidOperationException("membership write failed");
            }));

        Assert.Contains("app1:/users/user-1", CallSequence);
    }

    private Task Had(string appId) => _provisions.StoreAsync(
        new UserProvision { UserId = "user-1", AppId = appId, ProvisionedAt = DateTimeOffset.UtcNow.AddDays(-30) });

    private async Task<InMemoryUserStore> StoredAsync(AuthUser user)
    {
        var users = new InMemoryUserStore();
        await users.CreateAsync(user);
        _userStore = users;
        return users;
    }

    [Fact]
    public async Task Admission_AsksEveryAppAboutThatOrganisation_AndCommitsLast()
    {
        // app1 has the person already, and they carry another organisation: it is asked all the same, about this one.
        await Had("app1");
        var user = User();
        user.OrganizationId = "org-other";
        var records = 0;

        await NewOrchestrator(App("app1"), App("app2")).ProvisionOrganizationMemberAsync(user, "org-1", async _ =>
        {
            _handler.Calls.Add(new Call("commit", "", null, ""));
            records = (await _provisions.GetByUserAsync("user-1")).Count;
        });

        Assert.Equal(["app1:/try", "app2:/try", "app1:/confirm", "app2:/confirm", "commit:"], CallSequence);
        Assert.All(_handler.Calls.Take(2), c => Assert.Contains("\"organizationId\":\"org-1\"", c.Body));
        Assert.Equal("org-other", user.OrganizationId);
        Assert.Equal(2, records);
    }

    [Fact]
    public async Task Admission_WithNoApps_OnlyCommits()
    {
        _provisionStore = new FaultyProvisionStore(_provisions) { FailReads = true };
        using var caller = new CancellationTokenSource();
        CancellationToken? committed = null;

        await NewOrchestrator().ProvisionOrganizationMemberAsync(
            User(), "org-1", ct => { committed = ct; return Task.CompletedTask; }, caller.Token);

        Assert.Equal(caller.Token, committed);
        Assert.Empty(_handler.Calls);
    }

    [Fact]
    public async Task OnlyAnAppThatAnswersNo_IsARefusal()
    {
        async Task<ProvisioningException> FailsAsync()
        {
            var orchestrator = NewOrchestrator(App("app1"));
            var admission = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionOrganizationMemberAsync(
                User(), "org-1", _ => throw new InvalidOperationException("committed all the same")));
            var plain = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));
            Assert.Equal(plain.Refused, admission.Refused);
            return admission;
        }

        _handler.Responders["app1:/try"] = () => Json("""{"approved":false,"reason":"no places left"}""");
        var refused = await FailsAsync();
        Assert.True(refused.Refused);
        Assert.Equal("no places left", refused.Reason);

        // The same words from an app that fails, and an app that agrees and then does not confirm.
        _handler.Responders["app1:/try"] = () => Json("""{"approved":false,"reason":"no places left"}""", HttpStatusCode.InternalServerError);
        Assert.False((await FailsAsync()).Refused);
        _handler.Responders.Remove("app1:/try");
        _handler.Responders["app1:/confirm"] = () => Status(HttpStatusCode.InternalServerError);
        Assert.False((await FailsAsync()).Refused);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
    }

    [Fact]
    public async Task AnAnswerThatCannotBeRead_IsNoAgreementToAnAdmission_AndStaysOneElsewhere()
    {
        _handler.Responders["app1:/try"] = () => Json("<html>Signed out</html>");
        var orchestrator = NewOrchestrator(App("app1"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionOrganizationMemberAsync(
            User(), "org-1", _ => throw new InvalidOperationException("committed all the same")));

        Assert.False(ex.Refused);
        Assert.Equal(["app1:/try", "app1:/cancel"], CallSequence);

        await orchestrator.ProvisionAsync(User());
        Assert.Equal("app1", Assert.Single(await _provisions.GetByUserAsync("user-1")).AppId);
    }

    [Fact]
    public async Task Admission_MergesWhatTheAppsAnswer_ExceptAnOrganisation()
    {
        // An app that repeats the organisation it was asked about must not make the account that organisation's.
        var users = await StoredAsync(User());
        _handler.Responders["app1:/try"] = () => Json(
            """{"approved":true,"organizationId":"org-1","emailVerified":true,"customAttributes":{"plan":"basic"}}""");
        var user = User();

        await NewOrchestrator(App("app1")).ProvisionOrganizationMemberAsync(user, "org-1", _ => Task.CompletedTask);

        var stored = (await users.GetAsync("user-1"))!;
        Assert.Null(stored.OrganizationId);
        Assert.Null(user.OrganizationId);
        Assert.True(stored.EmailConfirmed);
        Assert.Equal("basic", stored.CustomAttributes["plan"]);
    }

    [Fact]
    public async Task ACommitThatFails_IsUndoneInTheApps_AndTheAccountIsAsItWas()
    {
        await Had("app1");
        var held = User();
        held.CustomAttributes["plan"] = "free";
        var users = await StoredAsync(held);
        _handler.Responders["app1:/try"] = () => Json("""{"emailVerified":true,"customAttributes":{"plan":"basic","team":"red"}}""");
        var failure = new IOException("the store is down");
        AuthUser? during = null;

        var thrown = await Assert.ThrowsAsync<IOException>(() => NewOrchestrator(App("app1"), App("app2"))
            .ProvisionOrganizationMemberAsync(User(), "org-1", async _ =>
            {
                during = await users.GetAsync("user-1");
                throw failure;
            }));

        Assert.Same(failure, thrown);
        // app1 had the person before and is told to let go of this admission alone; app2 has them from it.
        Assert.Equal(
            ["app1:/try", "app2:/try", "app1:/confirm", "app2:/confirm", "app1:/cancel", "app2:/users/user-1"], CallSequence);
        Assert.Equal("app1", Assert.Single(await _provisions.GetByUserAsync("user-1")).AppId);
        Assert.Equal((true, "basic"), (during!.EmailConfirmed, during.CustomAttributes["plan"]));
        var after = (await users.GetAsync("user-1"))!;
        Assert.False(after.EmailConfirmed);
        Assert.Equal(new Dictionary<string, string> { ["plan"] = "free" }, after.CustomAttributes);
        await AssertNothingOwed();
    }

    [Theory]
    [InlineData("app1:/try")]
    [InlineData("app2:/try")]
    [InlineData("app1:/confirm")]
    public async Task ACallerThatGoesAway_BeforeEveryAppHasConfirmed_LeavesNothing(string during)
    {
        using var caller = new CancellationTokenSource();
        _handler.Responders[during] = () =>
        {
            caller.Cancel();
            return Status(HttpStatusCode.OK);
        };
        var committed = false;

        await Assert.ThrowsAsync<ProvisioningException>(() => NewOrchestrator(App("app1"), App("app2")).ProvisionOrganizationMemberAsync(
            User(), "org-1", _ => { committed = true; return Task.CompletedTask; }, caller.Token));

        Assert.False(committed);
        // Every app that may hold something is told: a cancel before its confirm, a delete after it.
        foreach (var app in _handler.Calls.Select(c => c.AppId).Distinct().ToList())
            Assert.Contains(CallSequence, c => c == $"{app}:/cancel" || c == $"{app}:/users/user-1");
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
        await AssertNothingOwed();
    }

    [Fact]
    public async Task ACallerThatGoesAway_AfterTheLastConfirm_IsAdmittedAllTheSame()
    {
        using var caller = new CancellationTokenSource();
        _provisionStore = new FaultyProvisionStore(_provisions) { OnStore = caller.Cancel };
        CancellationToken? committed = null;

        await NewOrchestrator(App("app1")).ProvisionOrganizationMemberAsync(
            User(), "org-1", ct => { committed = ct; return Task.CompletedTask; }, caller.Token);

        Assert.False(committed!.Value.CanBeCanceled);
        Assert.Equal(["app1:/try", "app1:/confirm"], CallSequence);
        Assert.Single(await _provisions.GetByUserAsync("user-1"));
    }

    /// <summary>An orchestrator written before there were admissions.</summary>
    private sealed class OlderOrchestrator(List<string> calls) : IProvisioningOrchestrator
    {
        public Task ProvisionAsync(AuthUser user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ProvisionAsync(AuthUser user, IReadOnlyList<string> requiredAppIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeprovisionAllAsync(string userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReprovisionAsync(AuthUser user, CancellationToken ct = default) { calls.Add("reprovision"); return Task.CompletedTask; }
    }

    [Fact]
    public async Task AnOrchestratorWithoutAdmissions_Reprovisions_ThenCommits()
    {
        var calls = new List<string>();
        IProvisioningOrchestrator orchestrator = new OlderOrchestrator(calls);

        await orchestrator.ProvisionOrganizationMemberAsync(User(), "org-1", _ => { calls.Add("commit"); return Task.CompletedTask; });

        Assert.Equal(["reprovision", "commit"], calls);
    }

    [Fact]
    public async Task NoProvisioningAppsConfigured_OwesNothingAndMakesNoCalls()
    {
        // A store that fails every read proves nothing is even read.
        var store = new FaultyProvisionStore(_provisions) { FailReads = true };
        _provisionStore = store;
        var orchestrator = NewOrchestrator();

        await orchestrator.ProvisionAsync(User());
        await orchestrator.ReprovisionAsync(User());
        await orchestrator.ProvisionAsync(User(), []);

        Assert.Empty(_handler.Calls);
        Assert.Equal(0, store.Reads);
        await AssertNothingOwed();
    }

    // ── Try-response merge semantics ─────────────────────────────────

    [Fact]
    public async Task TryResponses_MergeOrganizationIdFirstWriterWins_AndUnionCustomAttributes()
    {
        _handler.Responders["app1:/try"] = () =>
            Json("""{"approved":true,"organizationId":"org-1","customAttributes":{"org_role":"admin"}}""");
        _handler.Responders["app2:/try"] = () =>
            Json("""{"approved":true,"organizationId":"org-2","customAttributes":{"team":"engineering"}}""");
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));
        var user = User();

        await orchestrator.ProvisionAsync(user);

        Assert.Equal("org-1", user.OrganizationId); // app2 sees app1's assignment and can't overwrite
        Assert.Equal("admin", user.CustomAttributes["org_role"]);
        Assert.Equal("engineering", user.CustomAttributes["team"]);
    }

    // ── Per-client required-app overload ─────────────────────────────

    // ── Writing the merge back ───────────────────────────────────────

    private async Task<AuthUser> StoredUserAsync(string? organizationId)
    {
        _users = new InMemoryUserStore();
        var user = User();
        user.OrganizationId = organizationId;
        await _users.CreateAsync(user);
        return (await _users.GetAsync(user.Id))!;
    }

    [Fact]
    public async Task AMembershipRemovedWhileTryIsInFlight_LeavesTheTagCleared()
    {
        var user = await StoredUserAsync("org-acme");
        var organizations = new WritableOrganizationStore().With("org-acme", "acme", "Acme");
        var memberships = new WritableOrganizationMembershipStore().With("org-acme", user.Id);
        var operations = new OrganizationOperations(organizations, memberships, _users!, new RecordingAuditLogger(),
            new FakeTxtResolver(), NullLogger<OrganizationOperations>.Instance);
        _handler.Responders["app1:/try"] = () =>
        {
            operations.RemoveMemberAsync("org-acme", user.Id, "admin", CancellationToken.None).GetAwaiter().GetResult();
            return Json("""{"customAttributes":{"plan":"pro"}}""");
        };

        await NewOrchestrator(App("app1")).ProvisionAsync(user);

        var stored = (await _users!.GetAsync(user.Id))!;
        Assert.Null(stored.OrganizationId);
        Assert.Equal("pro", stored.CustomAttributes["plan"]);
    }

    [Fact]
    public async Task AnOrganizationSuppliedByTry_IsStoredOnAUserThatHadNone()
    {
        var user = await StoredUserAsync(null);
        _handler.Responders["app1:/try"] = () => Json("""{"organizationId":"org-new"}""");

        await NewOrchestrator(App("app1")).ProvisionAsync(user);

        Assert.Equal("org-new", (await _users!.GetAsync(user.Id))!.OrganizationId);
    }

    [Fact]
    public async Task AnOrganizationSuppliedByTry_DoesNotReplaceOneStoredMeanwhile()
    {
        var user = await StoredUserAsync(null);
        _handler.Responders["app1:/try"] = () =>
        {
            var current = _users!.GetAsync(user.Id).GetAwaiter().GetResult()!;
            current.OrganizationId = "org-admin";
            _users.UpdateAsync(current).GetAwaiter().GetResult();
            return Json("""{"organizationId":"org-new"}""");
        };

        await NewOrchestrator(App("app1")).ProvisionAsync(user);

        Assert.Equal("org-admin", (await _users!.GetAsync(user.Id))!.OrganizationId);
    }

    [Fact]
    public async Task RequiredAppId_NotConfigured_Throws()
    {
        var orchestrator = NewOrchestrator(App("app1"));

        var ex = await Assert.ThrowsAsync<ProvisioningException>(
            () => orchestrator.ProvisionAsync(User(), ["ghost"]));

        Assert.Equal("ghost", ex.AppId);
        Assert.Empty(_handler.Calls); // fails during config resolution, before any Try
    }

    [Fact]
    public async Task RequiredAppIds_ResolveThroughProvider_AndProvision()
    {
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await orchestrator.ProvisionAsync(User(), ["app2"]);

        Assert.Equal(["app2:/try", "app2:/confirm"], CallSequence);
        Assert.Equal("app2", Assert.Single(await _provisions.GetByUserAsync("user-1")).AppId);
    }

    // ── Deprovision ──────────────────────────────────────────────────

    [Fact]
    public async Task DeprovisionAll_DeletesDownstream_AndRemovesRecords()
    {
        await _provisions.StoreAsync(new UserProvision { UserId = "user-1", AppId = "app1", ProvisionedAt = DateTimeOffset.UtcNow });
        await _provisions.StoreAsync(new UserProvision { UserId = "user-1", AppId = "app2", ProvisionedAt = DateTimeOffset.UtcNow });
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await orchestrator.DeprovisionAllAsync("user-1");

        Assert.Equal(2, _handler.Calls.Count(c => c.Phase == "/users/user-1"));
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
    }

    [Fact]
    public async Task DeprovisionAll_DownstreamFailure_StillRemovesRecord()
    {
        await _provisions.StoreAsync(new UserProvision { UserId = "user-1", AppId = "app1", ProvisionedAt = DateTimeOffset.UtcNow });
        _handler.Responders["app1:/users/user-1"] = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var orchestrator = NewOrchestrator(App("app1"));

        await orchestrator.DeprovisionAllAsync("user-1"); // does not throw

        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
    }

    // ── The SSRF guard, applied where the request is actually made ────
    //
    // The admin endpoint validates a callbackUrl on the way in, which covers only the values that
    // arrive that way. A restore, a storage migration, a hand-edited row or a ProvisioningApps:*
    // configuration entry all reach IProvisioningAppProvider without passing it — and these calls fire
    // on the signup path, unattended, against an address chosen by whatever wrote that value.

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data")]  // cloud instance metadata
    [InlineData("http://127.0.0.1:8080/provisioning")]       // loopback
    [InlineData("http://10.1.2.3/provisioning")]             // RFC1918
    [InlineData("file:///etc/passwd")]                       // not http(s)
    public async Task Try_AgainstAnInternalCallbackUrl_MakesNoRequest(string callbackUrl)
    {
        var orchestrator = NewOrchestrator(new ProvisioningApp("evil", callbackUrl, ApiKey: null));

        await Assert.ThrowsAnyAsync<Exception>(() => orchestrator.ProvisionAsync(User()));

        Assert.Empty(_handler.Calls);
        Assert.Empty(await _provisions.GetByUserAsync("user-1"));
    }

    [Fact]
    public async Task Deprovision_AgainstAnInternalCallbackUrl_MakesNoRequest()
    {
        await _provisions.StoreAsync(new UserProvision
        {
            UserId = "user-1",
            AppId = "evil",
            ProvisionedAt = DateTimeOffset.UtcNow,
        });
        var orchestrator = NewOrchestrator(
            new ProvisioningApp("evil", "http://169.254.169.254/latest/meta-data", ApiKey: null));

        await orchestrator.DeprovisionAllAsync("user-1");

        Assert.Empty(_handler.Calls);
    }

    /// <summary>A legitimate external callback is untouched, so the guard costs nothing normal.</summary>
    [Fact]
    public async Task Try_AgainstAPublicCallbackUrl_IsUnaffected()
    {
        var orchestrator = NewOrchestrator(App("app1"));

        await orchestrator.ProvisionAsync(User());

        Assert.Equal(["app1:/try", "app1:/confirm"], CallSequence);
    }

    // ── Answers the caller cannot use ────────────────────────────────

    /// <summary>A confirm is judged by its status alone, so the size of what follows changes nothing.</summary>
    [Fact]
    public async Task AConfirmAnsweredWithAnOversizedBody_IsASuccess()
    {
        _handler.Responders["app2:/confirm"] = Oversized;

        await NewOrchestrator(App("app1"), App("app2")).ProvisionAsync(User());

        Assert.Equal(["app1:/try", "app2:/try", "app1:/confirm", "app2:/confirm"], CallSequence);
        Assert.Equal(["app1", "app2"], (await _provisions.GetByUserAsync("user-1")).Select(p => p.AppId).Order());
    }

    /// <summary>The app may hold a reservation that nothing here can see, so it is told to drop it.</summary>
    [Fact]
    public async Task ATryAnsweredWithAnOversizedBody_CancelsThatAppToo()
    {
        _handler.Responders["app2:/try"] = Oversized;
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal(["app1:/try", "app2:/try", "app1:/cancel", "app2:/cancel"], CallSequence);
    }

    [Fact]
    public async Task ATryThatGetsNoAnswer_CancelsThatAppToo()
    {
        _handler.Responders["app2:/try"] = () => throw new HttpRequestException("connection reset");
        var orchestrator = NewOrchestrator(App("app1"), App("app2"));

        await Assert.ThrowsAsync<ProvisioningException>(() => orchestrator.ProvisionAsync(User()));

        Assert.Equal(["app1:/try", "app2:/try", "app1:/cancel", "app2:/cancel"], CallSequence);
    }

    // ── The organisation an app is told ──────────────────────────────

    private async Task<string> TriedWithAsync(string tag, string? status)
    {
        _organizations = new WritableOrganizationStore().With("org-1", "acme", "Acme Corp");
        _memberships = new WritableOrganizationMembershipStore();
        if (status is not null)
            _memberships.With("org-1", "user-1", status);
        var user = User();
        user.OrganizationId = tag;

        await NewOrchestrator(App("app1")).ProvisionAsync(user);

        Assert.Equal(tag, user.OrganizationId);
        return Assert.Single(_handler.Calls, c => c.Phase == "/try").Body;
    }

    [Theory]
    [InlineData("org-1", MembershipStatus.Suspended)]
    [InlineData("org-1", MembershipStatus.Removed)]
    [InlineData("Acme Corp", MembershipStatus.Suspended)]
    [InlineData("Acme Corp", MembershipStatus.Removed)]
    public async Task AnAppIsNotSentAnOrganisationThePersonIsSuspendedInOrRemovedFrom(string tag, string status)
    {
        var body = await TriedWithAsync(tag, status);

        Assert.DoesNotContain(tag, body);
        using var sent = System.Text.Json.JsonDocument.Parse(body);
        Assert.True(!sent.RootElement.TryGetProperty("organizationId", out var organization)
                    || organization.ValueKind == System.Text.Json.JsonValueKind.Null, body);
    }

    [Theory]
    [InlineData("org-1", MembershipStatus.Active)]
    [InlineData("org-1", null)]
    [InlineData("Acme Corp", MembershipStatus.Active)]
    [InlineData("somewhere-else", MembershipStatus.Suspended)]
    public async Task OtherwiseTheAccountsOrganisationIsSentAsBefore(string tag, string? status)
    {
        var body = await TriedWithAsync(tag, status);

        using var sent = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal(tag, sent.RootElement.GetProperty("organizationId").GetString());
    }
}
