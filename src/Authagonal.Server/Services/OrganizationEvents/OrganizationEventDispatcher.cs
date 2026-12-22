using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services.OrganizationEvents;

/// <summary>
/// Hands committed organisation events to the host's <see cref="IOrganizationEventSink"/> (D-6):
/// in commit order, one at a time, each marked delivered only once the sink returns; an event the sink
/// throws on is offered again after a doubling backoff and every later event waits behind it. It also
/// resolves pending entries older than <see cref="OrganizationEventOptions.PendingTimeout"/> and purges
/// delivered events older than <see cref="OrganizationEventOptions.Retention"/>.
/// </summary>
/// <remarks>
/// When clustering is registered it works on the leader alone, so one node delivers and the order holds
/// cluster-wide. Registered by <c>AddAuthagonalOrganizationEvents</c> and nowhere else.
/// </remarks>
public sealed class OrganizationEventDispatcher : BackgroundService
{
    private const int BatchSize = 100;
    private static readonly TimeSpan MaxPurgeInterval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly OrganizationEventRecorder _recorder;
    private readonly OrganizationEventOptions _options;
    private readonly ILeaderElection? _election;
    private readonly ILogger<OrganizationEventDispatcher> _logger;

    private string? _failingEventId;
    private int _failures;
    private DateTimeOffset _retryNotBefore = DateTimeOffset.MinValue;
    private DateTimeOffset _nextPurge = DateTimeOffset.MinValue;

    internal OrganizationEventDispatcher(
        IServiceScopeFactory scopes,
        OrganizationEventRecorder recorder,
        OrganizationEventOptions options,
        ILeaderElection? election,
        ILogger<OrganizationEventDispatcher> logger)
    {
        _scopes = scopes;
        _recorder = recorder;
        _options = options;
        _election = election;
        _logger = logger;
    }

    private IOrganizationEventStore Store => _recorder.Store;

    private DateTimeOffset Now => _recorder.Time.GetUtcNow();

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Store is InMemoryOrganizationEventStore)
        {
            _logger.LogWarning(
                "Organisation events are recorded in process memory: undelivered events are lost on restart. " +
                "Register a provider's IOrganizationEventStore before AddAuthagonalOrganizationEvents for durable delivery.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Organisation event dispatch failed; will retry on the next interval");
            }

            var wait = _options.PollInterval;
            var untilRetry = _retryNotBefore - Now;
            if (untilRetry > TimeSpan.Zero && untilRetry < wait) wait = untilRetry;
            try
            {
                await _recorder.WaitForSignalAsync(wait, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// One pass, if this node may dispatch: resolve stale pending entries, deliver until the log is drained
    /// or the sink throws, and purge when due.
    /// </summary>
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        if (_election is { IsLeader: false }) return;

        await ResolvePendingAsync(ct).ConfigureAwait(false);
        await DeliverAsync(ct).ConfigureAwait(false);

        var now = Now;
        if (now >= _nextPurge)
        {
            var purged = await Store.PurgeDeliveredAsync(now - _options.Retention, ct).ConfigureAwait(false);
            if (purged > 0) _logger.LogInformation("Purged {Count} delivered organisation events", purged);
            _nextPurge = now + (_options.Retention < MaxPurgeInterval ? _options.Retention : MaxPurgeInterval);
        }
    }

    private async Task ResolvePendingAsync(CancellationToken ct)
    {
        var stale = await Store.ListPendingAsync(Now - _options.PendingTimeout, BatchSize, ct).ConfigureAwait(false);
        if (stale.Count == 0) return;

        await using var scope = _scopes.CreateAsyncScope();
        var orgs = scope.ServiceProvider.GetRequiredService<IOrganizationStore>();
        var members = scope.ServiceProvider.GetRequiredService<IOrganizationMembershipStore>();
        var committed = 0;

        foreach (var entry in stale)
        {
            // A write in this process still holds the subject: its own commit is coming.
            if (!_recorder.TryEnter(entry.OrganizationId, entry.UserId, out var held)) continue;
            try
            {
                Func<CancellationToken, Task<object?>> read = entry.IsMembership
                    ? async c => await members.GetAsync(entry.OrganizationId, entry.UserId!, c).ConfigureAwait(false)
                    : async c => await orgs.GetAsync(entry.OrganizationId, c).ConfigureAwait(false);
                var reserve = entry.IsMembership ? 1 : OrganizationEventDiff.OrganizationReserve(entry.OrganizationBefore, null);
                var n = await _recorder.CompleteAsync(entry, read, reserve, ct).ConfigureAwait(false);
                committed += n;
                _logger.LogInformation(
                    "Resolved pending organisation event entry {EntryId} for {OrganizationId}/{UserId}: {Count} event(s)",
                    entry.Id, entry.OrganizationId, entry.UserId, n);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not resolve pending organisation event entry {EntryId}", entry.Id);
            }
            finally
            {
                held.Release();
            }
        }
    }

    private async Task DeliverAsync(CancellationToken ct)
    {
        // Head-of-line wait: nothing is offered until the event that failed may be tried again.
        if (Now < _retryNotBefore) return;

        var batch = await Store.ListUndeliveredAsync(BatchSize, ct).ConfigureAwait(false);
        if (batch.Count == 0) return;

        await using var scope = _scopes.CreateAsyncScope();
        var sink = scope.ServiceProvider.GetRequiredService<IOrganizationEventSink>();

        while (batch.Count > 0)
        {
            foreach (var committed in batch)
            {
                try
                {
                    await sink.DeliverAsync(OrganizationEventDiff.Clone(committed.Event), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Backoff(committed.Event, ex);
                    return;
                }

                if (_failingEventId == committed.Event.Id)
                {
                    _failingEventId = null;
                    _failures = 0;
                }
                await Store.MarkDeliveredAsync(committed, Now, ct).ConfigureAwait(false);
            }
            batch = await Store.ListUndeliveredAsync(BatchSize, ct).ConfigureAwait(false);
        }
    }

    private void Backoff(OrganizationEvent evt, Exception ex)
    {
        if (_failingEventId == evt.Id) _failures++;
        else
        {
            _failingEventId = evt.Id;
            _failures = 1;
        }

        var delay = _options.RetryInitialDelay;
        for (var i = 1; i < _failures && delay < _options.RetryMaxDelay; i++) delay += delay;
        if (delay > _options.RetryMaxDelay) delay = _options.RetryMaxDelay;
        _retryNotBefore = Now + delay;

        _logger.LogWarning(ex,
            "The organisation event sink threw on {EventType} {EventId} (attempt {Attempt}); offering it again in {Delay}",
            evt.Type, evt.Id, _failures, delay);
    }
}
