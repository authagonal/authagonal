using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services.OrganizationEvents;

/// <summary>
/// The <see cref="IOrganizationEventStore"/> <c>AddAuthagonalOrganizationEvents</c> registers when no
/// provider registered one. Process memory only: pending entries, versions and undelivered events are lost
/// on restart, so it suits a single node in development or test, not production.
/// </summary>
public sealed class InMemoryOrganizationEventStore : IOrganizationEventStore
{
    private sealed class Entry(long sequence, OrganizationEvent evt)
    {
        public long Sequence { get; } = sequence;
        public OrganizationEvent Event { get; } = evt;
        public DateTimeOffset? DeliveredAt { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, PendingOrganizationEvent> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _versions = new(StringComparer.Ordinal);
    private readonly SortedDictionary<long, Entry> _log = new();
    private readonly Dictionary<string, long> _sequenceById = new(StringComparer.Ordinal);
    private readonly SortedSet<long> _undelivered = [];
    private readonly Dictionary<string, SortedSet<long>> _byOrganization = new(StringComparer.Ordinal);
    private long _lastSequence;

    /// <inheritdoc />
    public Task RecordPendingAsync(PendingOrganizationEvent entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var copy = OrganizationEventDiff.Clone(entry);
        lock (_gate) _pending[copy.Id] = copy;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PendingOrganizationEvent>> ListPendingAsync(
        DateTimeOffset recordedBefore, int limit, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IReadOnlyList<PendingOrganizationEvent> list = _pending.Values
                .Where(p => p.RecordedAt < recordedBefore)
                .OrderBy(p => p.RecordedAt)
                .Take(Math.Max(0, limit))
                .Select(p => OrganizationEventDiff.Clone(p))
                .ToList();
            return Task.FromResult(list);
        }
    }

    /// <inheritdoc />
    public Task RemovePendingAsync(string entryId, CancellationToken ct = default)
    {
        lock (_gate) _pending.Remove(entryId);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<long> GetVersionAsync(string organizationId, string? userId, CancellationToken ct = default)
    {
        var key = userId is null ? organizationId : organizationId + "\u001f" + userId;
        lock (_gate) return Task.FromResult(_versions.GetValueOrDefault(key));
    }

    /// <inheritdoc />
    public Task<long> IncrementVersionAsync(string organizationId, string? userId, int count = 1, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        var key = userId is null ? organizationId : organizationId + "\u001f" + userId;
        lock (_gate)
        {
            var next = (_versions.TryGetValue(key, out var v) ? v : 0) + count;
            _versions[key] = next;
            return Task.FromResult(next);
        }
    }

    /// <inheritdoc />
    public Task<bool> CommitAsync(OrganizationEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var copy = OrganizationEventDiff.Clone(evt);
        lock (_gate)
        {
            if (_sequenceById.ContainsKey(copy.Id)) return Task.FromResult(false);
            var sequence = ++_lastSequence;
            _log[sequence] = new Entry(sequence, copy);
            _sequenceById[copy.Id] = sequence;
            _undelivered.Add(sequence);
            if (!_byOrganization.TryGetValue(copy.OrganizationId, out var set))
                _byOrganization[copy.OrganizationId] = set = [];
            set.Add(sequence);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<CommittedOrganizationEvent>> ListUndeliveredAsync(int limit, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IReadOnlyList<CommittedOrganizationEvent> list = _undelivered
                .Take(Math.Max(0, limit))
                .Select(s => new CommittedOrganizationEvent(s, OrganizationEventDiff.Clone(_log[s].Event)))
                .ToList();
            return Task.FromResult(list);
        }
    }

    /// <inheritdoc />
    public Task MarkDeliveredAsync(CommittedOrganizationEvent committed, DateTimeOffset deliveredAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(committed);
        lock (_gate)
        {
            if (_log.TryGetValue(committed.Sequence, out var entry) && entry.DeliveredAt is null)
            {
                entry.DeliveredAt = deliveredAt;
                _undelivered.Remove(committed.Sequence);
            }
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<OrganizationEventPage> ListByOrganizationAsync(
        string organizationId, string? cursor, int limit, CancellationToken ct = default)
    {
        var after = OrganizationEventPage.DecodeCursor(cursor);
        limit = KeysetCursor.ClampLimit(limit);
        lock (_gate)
        {
            if (!_byOrganization.TryGetValue(organizationId, out var set))
                return Task.FromResult(new OrganizationEventPage([], null));

            var sequences = (after is { } below ? set.GetViewBetween(long.MinValue, below - 1) : set)
                .Reverse()
                .Take(limit + 1)
                .ToList();
            var more = sequences.Count > limit;
            if (more) sequences.RemoveAt(sequences.Count - 1);
            var items = sequences.Select(s => OrganizationEventDiff.Clone(_log[s].Event)).ToList();
            var next = more ? OrganizationEventPage.EncodeCursor(sequences[^1]) : null;
            return Task.FromResult(new OrganizationEventPage(items, next));
        }
    }

    /// <inheritdoc />
    public Task<int> PurgeDeliveredAsync(DateTimeOffset occurredBefore, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var doomed = _log.Values
                .Where(e => e.DeliveredAt is not null && e.Event.OccurredAt < occurredBefore)
                .ToList();
            foreach (var e in doomed)
            {
                _log.Remove(e.Sequence);
                _sequenceById.Remove(e.Event.Id);
                if (_byOrganization.TryGetValue(e.Event.OrganizationId, out var set))
                {
                    set.Remove(e.Sequence);
                    if (set.Count == 0) _byOrganization.Remove(e.Event.OrganizationId);
                }
            }
            return Task.FromResult(doomed.Count);
        }
    }
}
