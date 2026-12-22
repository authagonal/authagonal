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
/// latest state, and consumers that apply by version converge.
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
            var before = OrganizationEventDiff.Clone(await read(ct).ConfigureAwait(false));
            var entry = new PendingOrganizationEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                OrganizationId = organizationId,
                UserId = userId,
                RecordedAt = time.GetUtcNow(),
                MembershipBefore = before,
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
            var before = OrganizationEventDiff.Clone(await read(ct).ConfigureAwait(false));
            var entry = new PendingOrganizationEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                OrganizationId = organizationId,
                RecordedAt = time.GetUtcNow(),
                OrganizationBefore = before,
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
            await CompleteAsync(entry, ct => ReadAsObject(read, ct), reserve, CancellationToken.None).ConfigureAwait(false);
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
    /// the state did not change. Returns the number of events committed or already present.
    /// </summary>
    /// <param name="entry">The pending entry.</param>
    /// <param name="readAfter">Reads the subject's current state from the organisation store.</param>
    /// <param name="reserve">How many versions to take before the state after is known; taken again,
    /// larger, if the state after fires more events than that.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<int> CompleteAsync(
        PendingOrganizationEvent entry, Func<CancellationToken, Task<object?>> readAfter, int reserve, CancellationToken ct)
    {
        reserve = Math.Max(1, reserve);
        while (true)
        {
            // Increment first, then read: a write that increments after another reads a state at least
            // as new as the other's, so the higher version always carries the newer state.
            var top = await store.IncrementVersionAsync(entry.OrganizationId, entry.UserId, reserve, ct).ConfigureAwait(false);
            var after = await readAfter(ct).ConfigureAwait(false);
            var observedAt = time.GetUtcNow();

            var events = entry.IsMembership
                ? OrganizationEventDiff.Membership(entry.Id, entry.OrganizationId, entry.MembershipBefore,
                    OrganizationEventDiff.Clone((OrganizationMembership?)after), observedAt)
                : OrganizationEventDiff.Organization(entry.Id, entry.OrganizationId, entry.OrganizationBefore,
                    OrganizationEventDiff.Clone((Organization?)after), observedAt);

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
                await store.CommitAsync(evt, ct).ConfigureAwait(false);
            }
            await store.RemovePendingAsync(entry.Id, ct).ConfigureAwait(false);
            return events.Count;
        }
    }
}
