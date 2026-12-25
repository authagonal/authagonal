using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// A grant store that runs a second writer between a read and whatever its caller does next, which
/// sequential HTTP calls cannot produce.
/// </summary>
public sealed class InterleavingGrantStore(IGrantStore inner) : IGrantStore
{
    private (string Key, Func<Task> Writer)? _pending;

    /// <summary>
    /// How many of the next conditional data writes report a lost race without writing, as a store does when
    /// another writer of the same row got in first.
    /// </summary>
    public int ConditionalUpdatesToLose { get; set; }

    /// <summary>Runs before a write lost that way is reported.</summary>
    public Func<Task>? WhenWriteLost { get; set; }

    /// <summary>Runs as each of those writes is lost, as for a store that takes time to report it.</summary>
    public Action? OnUpdateLost { get; set; }

    /// <summary>Runs once, before the next conditional data write that reaches the store.</summary>
    public Func<Task>? BeforeNextConditionalUpdate { get; set; }

    /// <summary>How many of the next claims of a grant report a lost race without writing.</summary>
    public int ClaimsToLose { get; set; }

    /// <summary>Runs <paramref name="writer"/> once, straight after the next read of <paramref name="key"/>.</summary>
    public void AfterNextRead(string key, Func<Task> writer) => _pending = (key, writer);

    private (string Key, ReadGate Gate)? _gathering;

    /// <summary>
    /// Holds each of the next <paramref name="readers"/> reads of <paramref name="key"/> until all of them have
    /// read, so that all of their callers work from the same state of the row.
    /// </summary>
    public void GatherReads(string key, int readers) => _gathering = (key, new ReadGate(readers));

    private sealed class ReadGate(int readers)
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _left = readers;

        public Task ArriveAsync()
        {
            var left = Interlocked.Decrement(ref _left);
            if (left == 0) _all.SetResult();
            // A later read, such as one made again after a lost write, is not held.
            return left < 0 ? Task.CompletedTask : _all.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private Func<Task>? _afterConsume;

    /// <summary>Runs <paramref name="writer"/> once, straight after the next grant is marked consumed.</summary>
    public void AfterNextConsume(Func<Task> writer) => _afterConsume = writer;

    private bool _failRemove;

    /// <summary>The next removal by key fails and removes nothing, as when the store stops answering.</summary>
    public void FailNextRemove() => _failRemove = true;

    private Func<Task>? _beforeRemove;

    /// <summary>Runs <paramref name="writer"/> once, straight before the next removal by key.</summary>
    public void BeforeNextRemove(Func<Task> writer) => _beforeRemove = writer;

    private Func<Task>? _beforeClaim;

    /// <summary>
    /// The next claim of a grant runs <paramref name="writer"/> and then reports a lost race without writing, as a
    /// store does when that writer changed the row between its read and its conditional write.
    /// </summary>
    public void LoseNextClaimTo(Func<Task> writer) => _beforeClaim = writer;

    public async Task<PersistedGrant?> GetAsync(string key, CancellationToken ct = default)
    {
        var grant = await inner.GetAsync(key, ct);
        if (_pending is { } pending && pending.Key == key)
        {
            // Cleared first: the writer reads the same row.
            _pending = null;
            await pending.Writer();
        }

        if (_gathering is { } gathering && gathering.Key == key)
            await gathering.Gate.ArriveAsync();

        return grant;
    }

    public Task StoreAsync(PersistedGrant grant, CancellationToken ct = default) => inner.StoreAsync(grant, ct);
    public Task ConsumeAsync(string key, CancellationToken ct = default) => inner.ConsumeAsync(key, ct);
    public Task<bool> TryConsumeAsync(string key, CancellationToken ct = default) => inner.TryConsumeAsync(key, ct);
    public async Task<bool> TryUpdateDataIfUnconsumedAsync(PersistedGrant grant, CancellationToken ct = default)
    {
        if (ConditionalUpdatesToLose <= 0)
        {
            if (BeforeNextConditionalUpdate is { } earlier)
            {
                BeforeNextConditionalUpdate = null;
                await earlier();
            }

            return await inner.TryUpdateDataIfUnconsumedAsync(grant, ct);
        }

        ConditionalUpdatesToLose--;
        OnUpdateLost?.Invoke();
        if (WhenWriteLost is { } writer)
            await writer();
        return false;
    }

    /// <summary>Leaves the grant live with data that deserialises to nothing.</summary>
    public async Task SpoilDataAsync(string key)
    {
        var grant = (await inner.GetAsync(key))!;
        grant.Key = key;
        grant.Data = "null";
        await inner.StoreAsync(grant);
    }
    public async Task<bool> TryMarkConsumedAsync(PersistedGrant grant, CancellationToken ct = default)
    {
        if (ClaimsToLose > 0)
        {
            ClaimsToLose--;
            return false;
        }

        if (_beforeClaim is { } earlier)
        {
            _beforeClaim = null;
            await earlier();
            return false;
        }

        var marked = await inner.TryMarkConsumedAsync(grant, ct);
        if (marked && _afterConsume is { } writer)
        {
            _afterConsume = null;
            await writer();
        }

        return marked;
    }
    public async Task RemoveAsync(string key, CancellationToken ct = default)
    {
        if (_beforeRemove is { } writer)
        {
            _beforeRemove = null;
            await writer();
        }

        if (_failRemove)
        {
            _failRemove = false;
            throw new IOException("The store stopped answering.");
        }

        await inner.RemoveAsync(key, ct);
    }
    public Task RemoveAllBySubjectAsync(string subjectId, CancellationToken ct = default)
        => inner.RemoveAllBySubjectAsync(subjectId, ct);
    public Task RemoveAllBySubjectAndClientAsync(string subjectId, string clientId, CancellationToken ct = default)
        => inner.RemoveAllBySubjectAndClientAsync(subjectId, clientId, ct);
    public Task RemoveBySubjectAsync(string subjectId, IReadOnlyCollection<string> types, string? clientId = null, CancellationToken ct = default)
        => inner.RemoveBySubjectAsync(subjectId, types, clientId, ct);
    public Task<int> RemoveBySessionAsync(string subjectId, IReadOnlyCollection<string> types, string sessionId, bool invert = false, CancellationToken ct = default)
        => inner.RemoveBySessionAsync(subjectId, types, sessionId, invert, ct);
    public Task<int> RemoveWithinSessionAsync(string subjectId, IReadOnlyCollection<string> types, string sessionId, Func<PersistedGrant, bool> match, CancellationToken ct = default)
        => inner.RemoveWithinSessionAsync(subjectId, types, sessionId, match, ct);
    public Task<IReadOnlyList<PersistedGrant>> GetBySubjectAsync(string subjectId, CancellationToken ct = default)
        => inner.GetBySubjectAsync(subjectId, ct);
    public Task RemoveExpiredAsync(DateTimeOffset cutoff, CancellationToken ct = default)
        => inner.RemoveExpiredAsync(cutoff, ct);
}
