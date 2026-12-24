using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Server;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// What the recording sink is handed, shared by every sink instance of one host (the sink is scoped, so
/// the dispatcher makes a new one per pass).
/// </summary>
public sealed class OrganizationEventLog
{
    private readonly object _gate = new();
    private readonly List<OrganizationEvent> _delivered = [];
    private readonly List<(string Id, int Attempt)> _attempts = [];
    private readonly Dictionary<string, int> _attemptsById = new(StringComparer.Ordinal);
    private int _inFlight;

    /// <summary>
    /// Called before each attempt with the event and its attempt number (1-based). Throw to refuse the
    /// event; the dispatcher offers it again later.
    /// </summary>
    public Action<OrganizationEvent, int>? OnAttempt { get; set; }

    /// <summary>The most sink calls seen running at once.</summary>
    public int MaxConcurrentCalls { get; private set; }

    /// <summary>Events the sink took, in the order it took them.</summary>
    public IReadOnlyList<OrganizationEvent> Delivered
    {
        get { lock (_gate) return _delivered.ToList(); }
    }

    /// <summary>Every attempt, taken or refused, in order.</summary>
    public IReadOnlyList<(string Id, int Attempt)> Attempts
    {
        get { lock (_gate) return _attempts.ToList(); }
    }

    /// <summary>Delivered events of one organisation, in delivery order.</summary>
    public IReadOnlyList<OrganizationEvent> For(string organizationId) =>
        Delivered.Where(e => e.OrganizationId == organizationId).ToList();

    internal void Deliver(OrganizationEvent evt)
    {
        int attempt;
        lock (_gate)
        {
            _inFlight++;
            if (_inFlight > MaxConcurrentCalls) MaxConcurrentCalls = _inFlight;
            attempt = _attemptsById[evt.Id] = _attemptsById.GetValueOrDefault(evt.Id) + 1;
            _attempts.Add((evt.Id, attempt));
        }
        try
        {
            OnAttempt?.Invoke(evt, attempt);
            lock (_gate) _delivered.Add(evt);
        }
        finally
        {
            lock (_gate) _inFlight--;
        }
    }

    /// <summary>Wait until <paramref name="done"/> holds for the delivered events of the organisation.</summary>
    public async Task<IReadOnlyList<OrganizationEvent>> WaitForAsync(
        string organizationId, Func<IReadOnlyList<OrganizationEvent>, bool> done, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (true)
        {
            var got = For(organizationId);
            if (done(got)) return got;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(
                    $"organisation {organizationId}: delivered [{string.Join(", ", got.Select(e => $"{e.Type}@{e.Version}"))}]");
            await Task.Delay(25);
        }
    }

    /// <summary>Wait until the organisation has at least <paramref name="count"/> delivered events.</summary>
    public Task<IReadOnlyList<OrganizationEvent>> WaitForCountAsync(string organizationId, int count, TimeSpan? timeout = null) =>
        WaitForAsync(organizationId, got => got.Count >= count, timeout);

    /// <summary>
    /// Wait for the organisation's delivered event types to be exactly <paramref name="types"/> (in any
    /// order), then for a quiet spell to show nothing else follows.
    /// </summary>
    public async Task<IReadOnlyList<OrganizationEvent>> ExpectTypesAsync(string organizationId, params string[] types)
    {
        await WaitForCountAsync(organizationId, types.Length);
        await Task.Delay(300);
        var got = For(organizationId);
        Assert.Equal(types.Order(StringComparer.Ordinal), got.Select(e => e.Type).Order(StringComparer.Ordinal));
        return got;
    }
}

/// <summary>The sink the event tests register: records into the host's <see cref="OrganizationEventLog"/>.</summary>
public sealed class RecordingOrganizationEventSink(OrganizationEventLog log) : IOrganizationEventSink
{
    public Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
    {
        log.Deliver(evt);
        return Task.CompletedTask;
    }
}

/// <summary>A clock a test moves by hand.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public ManualTimeProvider() : this(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero)) { }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Turning organisation events on in a test host.</summary>
public static class OrganizationEventTesting
{
    /// <summary>Settings that make a test host deliver and retry within milliseconds.</summary>
    public static void Fast(OrganizationEventOptions o)
    {
        o.PollInterval = TimeSpan.FromMilliseconds(50);
        o.RetryInitialDelay = TimeSpan.FromMilliseconds(50);
        o.RetryMaxDelay = TimeSpan.FromMilliseconds(400);
        o.PendingTimeout = TimeSpan.FromSeconds(1);
    }

    /// <summary>
    /// Turn organisation events on in the factory's host (through
    /// <see cref="AuthagonalTestFactory.AfterAuthagonalCore"/>), recording what the sink is handed into
    /// the returned log. Call before the host starts.
    /// </summary>
    public static OrganizationEventLog EnableOrganizationEvents(
        this AuthagonalTestFactory factory, Action<OrganizationEventOptions>? configure = null)
    {
        var log = new OrganizationEventLog();
        factory.AfterAuthagonalCore = services =>
        {
            services.AddSingleton(log);
            services.AddAuthagonalOrganizationEvents<RecordingOrganizationEventSink>(o =>
            {
                Fast(o);
                configure?.Invoke(o);
            });
        };
        return log;
    }
}
