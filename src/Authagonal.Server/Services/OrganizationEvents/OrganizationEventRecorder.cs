using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services.OrganizationEvents;

/// <summary>
/// The write path of D-6, shared by both decorators and the dispatcher: state before, pending entry,
/// inner write, version increment, state after, committed events.
/// </summary>
/// <remarks>
/// <para>
/// Writes to one subject are serialised in this process (a striped lock keyed by subject), so within a
/// process one subject's events are committed in version order and the highest version carries the state
/// the last write left. Writers in other processes are ordered by the store's atomic version increment,
/// which happens after the inner write and before the state after is read: whichever write increments
/// last reads a state at least as new as every write before it, so the highest version still carries the
/// latest state, and consumers that apply by version converge. A write whose state after matches its state
/// before still commits it when another writer took a version meanwhile: that writer's event may carry what
/// this write has just undone.
/// </para>
/// <para>
/// A write whose commit never comes (the process died, or the inner store stored and then threw) leaves
/// its pending entry, which the dispatcher resolves by <see cref="CompleteAsync"/> once it is older than
/// <see cref="OrganizationEventOptions.PendingTimeout"/>.
/// </para>
/// </remarks>
internal sealed class OrganizationEventRecorder(
    IOrganizationEventStore store,
    TimeProvider time,
    ILogger<OrganizationEventRecorder> logger)
{
    /// <summary>Older than any write can last, the stores' retries and timeouts together.</summary>
    internal static readonly TimeSpan LongestWrite = TimeSpan.FromHours(1);

    private const int Stripes = 256;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, Stripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim _signal = new(0, 1);

    public IOrganizationEventStore Store => store;

    public TimeProvider Time => time;

    /// <summary>Wake the dispatcher: events were committed.</summary>
    public void Notify()
    {
        try { if (_signal.CurrentCount == 0) _signal.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Wait until <see cref="Notify"/> or the timeout, whichever is first.</summary>
    public Task WaitForSignalAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);

    private SemaphoreSlim LockFor(string organizationId, string? userId)
    {
        var key = userId is null ? organizationId : organizationId + "\u001f" + userId;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(key), hash);
        return _locks[hash[0]];
    }

    /// <summary>
    /// Take the subject's lock without waiting. False when a write in this process holds it (its own
    /// commit is still to come, so the dispatcher leaves the entry alone).
    /// </summary>
    public bool TryEnter(string organizationId, string? userId, out SemaphoreSlim held)
    {
        held = LockFor(organizationId, userId);
        return held.Wait(0);
    }

    /// <summary>One membership write: upsert or delete, given as <paramref name="write"/>.</summary>
    public async Task WriteMembershipAsync(
        string organizationId, string userId,
        Func<CancellationToken, Task<OrganizationMembership?>> read,
        Func<CancellationToken, Task> write,
        CancellationToken ct)
    {
        var gate = LockFor(organizationId, userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Before the read: a writer elsewhere that takes a version after this may not be in "before".
            var version = await store.GetVersionAsync(organizationId, userId, ct).ConfigureAwait(false);
            var before = OrganizationEventDiff.Clone(await read(ct).ConfigureAwait(false));
            var entry = new PendingOrganizationEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                OrganizationId = organizationId,
                UserId = userId,
                RecordedAt = time.GetUtcNow(),
                MembershipBefore = before,
                VersionBefore = version,
            };
            await store.RecordPendingAsync(entry, ct).ConfigureAwait(false);

            // If this throws, the pending entry stays: the write may have been stored before it threw, and
            // only the state the dispatcher reads later can tell.
            await write(ct).ConfigureAwait(false);

            await CommitAfterWriteAsync(entry, read, 1).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
        Notify();
    }

    /// <summary>One organisation write: upsert or delete, given as <paramref name="write"/>.</summary>
    /// <param name="organizationId">The organisation.</param>
    /// <param name="written">The organisation being written, or null for a delete: bounds the domain events.</param>
    /// <param name="read">Reads the organisation from the inner store.</param>
    /// <param name="write">The inner write.</param>
    /// <param name="ct">Cancellation of the write; the commit after it is not cancelled.</param>
    public async Task WriteOrganizationAsync(
        string organizationId, Organization? written,
        Func<CancellationToken, Task<Organization?>> read,
        Func<CancellationToken, Task> write,
        CancellationToken ct)
    {
        var gate = LockFor(organizationId, null);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var version = await store.GetVersionAsync(organizationId, null, ct).ConfigureAwait(false);
            var before = OrganizationEventDiff.Clone(await read(ct).ConfigureAwait(false));
            var entry = new PendingOrganizationEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                OrganizationId = organizationId,
                RecordedAt = time.GetUtcNow(),
                OrganizationBefore = before,
                VersionBefore = version,
            };
            await store.RecordPendingAsync(entry, ct).ConfigureAwait(false);

            await write(ct).ConfigureAwait(false);

            await CommitAfterWriteAsync(entry, read, OrganizationEventDiff.OrganizationReserve(before, written))
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
        Notify();
    }

    /// <summary>
    /// The commit after a write that has been stored. Not cancellable, and never throws: the write has
    /// happened and its caller must hear so; a failure here leaves the pending entry for the dispatcher.
    /// </summary>
    private async Task CommitAfterWriteAsync<T>(
        PendingOrganizationEvent entry, Func<CancellationToken, Task<T?>> read, int reserve) where T : class
    {
        try
        {
            await CompleteAsync(entry, ct => ReadAsObject(read, ct), reserve, CancellationToken.None, afterOwnWrite: true)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Organisation event commit failed for {OrganizationId}/{UserId}; the pending entry {EntryId} will be resolved by the dispatcher",
                entry.OrganizationId, entry.UserId, entry.Id);
        }
    }

    private static async Task<object?> ReadAsObject<T>(Func<CancellationToken, Task<T?>> read, CancellationToken ct) where T : class =>
        await read(ct).ConfigureAwait(false);

    /// <summary>
    /// Increment the subject's version, read the state after, and commit the events that state differs
    /// from the entry's state before by, then remove the entry. Commits nothing (and drops the entry) when
    /// the state did not change and no one else took a version since the entry was recorded; if someone did,
    /// their event may announce a state the write has since undone, so the current state is committed.
    /// Someone who is not the writer, resolving a young entry, cannot tell that the write has landed: it leaves
    /// a new entry behind, whose state before is the one just announced, so a write landing later is announced.
    /// Returns the number of events committed or already present, or -1 where the entry is kept: nothing has
    /// changed, another node's write may still be under way, and the entry is young.
    /// </summary>
    /// <param name="entry">The pending entry.</param>
    /// <param name="readAfter">Reads the subject's current state from the organisation store.</param>
    /// <param name="reserve">How many versions to take before the state after is known; taken again,
    /// larger, if the state after fires more events than that.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="afterOwnWrite">True for the writer's own commit. An event id already committed then means
    /// another node resolved this entry while the write was in flight, from a state that may predate it, so
    /// the event is committed again under a second id.</param>
    /// <param name="keep">False where a newer entry for the same subject is resolved after this one: the
    /// entry that one leaves behind covers this one's write too, and two of them would each read the other's
    /// version as another writer's and announce the state again on every pass.</param>
    public async Task<int> CompleteAsync(
        PendingOrganizationEvent entry, Func<CancellationToken, Task<object?>> readAfter, int reserve, CancellationToken ct,
        bool afterOwnWrite = false, bool keep = true)
    {
        var current = await store.GetVersionAsync(entry.OrganizationId, entry.UserId, ct).ConfigureAwait(false);

        // Someone resolving an entry late does not announce again what a later write (the caller's retry,
        // say) has committed since it was recorded.
        var since = !afterOwnWrite && current > entry.VersionBefore
            ? await CommittedSinceAsync(entry, ct).ConfigureAwait(false)
            : null;

        // Nothing to announce takes no version: a version taken reads to the next entry as another writer's
        // announcement. A writer that takes one from here on reads a state that already holds this write.
        if (current == entry.VersionBefore || since is not null)
        {
            var state = await readAfter(ct).ConfigureAwait(false);
            if (Unannounced(entry, state, time.GetUtcNow(), since).Count == 0
                && (since is null || Differences(StartingAt(entry, since.Latest), state, time.GetUtcNow()).Count == 0))
            {
                // Another node's write may not have landed yet: its entry is what announces it if that node
                // then fails, so it stays until no write could still be under way.
                if (!afterOwnWrite && time.GetUtcNow() - entry.RecordedAt < LongestWrite) return -1;

                await store.RemovePendingAsync(entry.Id, ct).ConfigureAwait(false);
                return 0;
            }
        }

        reserve = Math.Max(1, reserve);
        var taken = 0L;
        while (true)
        {
            // Increment first, then read: a write that increments after another reads a state at least
            // as new as the other's, so the higher version always carries the newer state.
            var top = await store.IncrementVersionAsync(entry.OrganizationId, entry.UserId, reserve, ct).ConfigureAwait(false);
            taken += reserve;
            var after = await readAfter(ct).ConfigureAwait(false);
            var observedAt = time.GetUtcNow();

            var events = Unannounced(entry, after, observedAt, since);

            if (events.Count == 0 && top - taken != entry.VersionBefore)
                events.Add(OrganizationEventDiff.Current(entry, after, observedAt));

            if (events.Count > reserve)
            {
                // The state after holds more domains than the bound foresaw (another writer added them).
                // Take a range large enough; the first is left as a gap, which is allowed.
                reserve = events.Count;
                continue;
            }

            var version = top - events.Count + 1;
            foreach (var evt in events)
            {
                evt.Version = version++;
                if (!await store.CommitAsync(evt, ct).ConfigureAwait(false) && afterOwnWrite)
                {
                    evt.Id = OrganizationEventDiff.EventId(entry.Id, "after-write", evt.Id);
                    await store.CommitAsync(evt, ct).ConfigureAwait(false);
                }
            }
            // A new id, because event ids come from it; the original time, so it is kept no longer than the
            // write could still be under way. Recorded before the old one goes, so a crash loses neither.
            if (keep && !afterOwnWrite && observedAt - entry.RecordedAt < LongestWrite)
                await store.RecordPendingAsync(Replacement(entry, after, top), ct).ConfigureAwait(false);
            await store.RemovePendingAsync(entry.Id, ct).ConfigureAwait(false);
            return events.Count;
        }
    }

    /// <summary>
    /// The changes committed for a subject since an entry was recorded, by type and domain name, and the
    /// event of the highest version among them, which carries the state consumers hold.
    /// </summary>
    private sealed record Committed(HashSet<(string Type, string? Domain)> Changes, OrganizationEvent Latest);

    /// <summary>Null when nothing above the entry's version is committed (yet, or it was purged).</summary>
    private async Task<Committed?> CommittedSinceAsync(PendingOrganizationEvent entry, CancellationToken ct)
    {
        var changes = new HashSet<(string, string?)>();
        OrganizationEvent? latest = null;
        string? cursor = null;
        do
        {
            var page = await store.ListByOrganizationAsync(entry.OrganizationId, cursor, KeysetCursor.MaxLimit, ct)
                .ConfigureAwait(false);
            // Newest first: nothing committed this long before the entry can be above its version. Commit order
            // need not be version order across nodes, so an older version does not end the search.
            var recent = page.Items.TakeWhile(e => e.OccurredAt >= entry.RecordedAt - LongestWrite).ToList();
            foreach (var evt in recent)
            {
                if (evt.Membership?.UserId != entry.UserId || evt.Version <= entry.VersionBefore) continue;
                changes.Add((evt.Type, evt.Domain?.Domain));
                if (latest is null || evt.Version > latest.Version) latest = evt;
            }
            cursor = recent.Count == page.Items.Count ? page.NextCursor : null;
        }
        while (cursor is not null);
        return latest is null ? null : new Committed(changes, latest);
    }

    /// <summary>
    /// What the entry's write changed, less what has been committed since. A status event carries the roles
    /// too, so a roles change the latest one carried is not announced again; a status change is announced by
    /// its own type, so it is not dropped that way.
    /// </summary>
    private static List<OrganizationEvent> Unannounced(
        PendingOrganizationEvent entry, object? after, DateTimeOffset observedAt, Committed? since)
    {
        var events = Differences(entry, after, observedAt);
        if (since is null) return events;
        events.RemoveAll(e => since.Changes.Contains((e.Type, e.Domain?.Domain)));
        if (entry.IsMembership && Differences(StartingAt(entry, since.Latest), after, observedAt).Count == 0)
            events.RemoveAll(e => e.Type == OrganizationEventTypes.MemberRolesChanged);
        return events;
    }

    /// <summary>A copy of the entry whose state before is the one <paramref name="last"/> announced.</summary>
    private static PendingOrganizationEvent StartingAt(PendingOrganizationEvent entry, OrganizationEvent last)
    {
        var copy = OrganizationEventDiff.Clone(entry);
        // A removal carries the subject as it was: there is no state after.
        if (entry.IsMembership)
            copy.MembershipBefore = last.Type == OrganizationEventTypes.MemberRemoved ? null : last.Membership;
        else
            copy.OrganizationBefore = last.Type == OrganizationEventTypes.Deleted ? null : last.Organization;
        return copy;
    }

    private static PendingOrganizationEvent Replacement(PendingOrganizationEvent entry, object? seen, long version) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        OrganizationId = entry.OrganizationId,
        UserId = entry.UserId,
        RecordedAt = entry.RecordedAt,
        OrganizationBefore = entry.IsMembership ? null : OrganizationEventDiff.Clone((Organization?)seen),
        MembershipBefore = entry.IsMembership ? OrganizationEventDiff.Clone((OrganizationMembership?)seen) : null,
        VersionBefore = version,
    };

    private static List<OrganizationEvent> Differences(PendingOrganizationEvent entry, object? after, DateTimeOffset observedAt) =>
        entry.IsMembership
            ? OrganizationEventDiff.Membership(entry.Id, entry.OrganizationId, entry.MembershipBefore,
                OrganizationEventDiff.Clone((OrganizationMembership?)after), observedAt)
            : OrganizationEventDiff.Organization(entry.Id, entry.OrganizationId, entry.OrganizationBefore,
                OrganizationEventDiff.Clone((Organization?)after), observedAt);
}
