using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

/// <summary>
/// Durable record of organisation events: pending entries, per-subject versions, the committed event log
/// with its delivery marks. Written only by the organisation event decorators and the dispatcher that
/// <c>AddAuthagonalOrganizationEvents&lt;TSink&gt;()</c> registers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Tables are created on first use, never at registration.</b> A provider registers its implementation
/// beside its organisation stores unconditionally, but a host that never turns events on must get no new
/// table, so the implementation ensures its tables lazily (once per process) on the first call of any
/// member, and never from its constructor or from the provider's registration.
/// </para>
/// <para>
/// <b>Registration.</b> Register it as a singleton (the event decorators and the dispatcher hold it for
/// the life of the host) before the host calls <c>AddAuthagonalOrganizationEvents</c>, which adds the
/// in-memory default only when no implementation is registered.
/// </para>
/// <para>
/// <b>Subjects.</b> A subject is the organisation (<c>userId</c> null) or one membership
/// (<c>organizationId</c>, <c>userId</c>). Each subject has its own version counter starting at 0.
/// </para>
/// <para>
/// <b>Concurrency.</b> Every member may be called concurrently from several processes. The only
/// read-modify-write a provider must make atomic is <see cref="IncrementVersionAsync"/> (an ETag-checked
/// update retried on 412 on Azure Table, <c>UpdateItem ADD</c> with <c>ReturnValues=UPDATED_NEW</c> on
/// DynamoDB, a single <c>UPDATE ... RETURNING</c>/<c>OUTPUT</c> (after inserting the row if absent) on SQL)
/// and the id check of <see cref="CommitAsync"/>.
/// </para>
/// <para>
/// Every member returns copies: a caller may mutate what it gets back without affecting the store, and
/// the store must not keep a reference to an object it was handed.
/// </para>
/// </remarks>
public interface IOrganizationEventStore
{
    /// <summary>
    /// Record a pending entry before the write it announces. Must be durable when the task completes. An
    /// entry with the same <see cref="PendingOrganizationEvent.Id"/> already present is overwritten.
    /// </summary>
    Task RecordPendingAsync(PendingOrganizationEvent entry, CancellationToken ct = default);

    /// <summary>
    /// Pending entries whose <see cref="PendingOrganizationEvent.RecordedAt"/> is strictly before
    /// <paramref name="recordedBefore"/>, oldest first, at most <paramref name="limit"/> of them.
    /// </summary>
    Task<IReadOnlyList<PendingOrganizationEvent>> ListPendingAsync(
        DateTimeOffset recordedBefore, int limit, CancellationToken ct = default);

    /// <summary>Remove a pending entry. Removing an entry that is not there is not an error.</summary>
    Task RemovePendingAsync(string entryId, CancellationToken ct = default);

    /// <summary>
    /// The subject's current version: the last value <see cref="IncrementVersionAsync"/> returned for it, or 0
    /// when it was never called.
    /// </summary>
    /// <param name="organizationId">The organisation.</param>
    /// <param name="userId">The member for a membership subject; null for the organisation itself.</param>
    /// <param name="ct">Cancellation.</param>
    Task<long> GetVersionAsync(string organizationId, string? userId, CancellationToken ct = default);

    /// <summary>
    /// Atomically add <paramref name="count"/> (at least 1) to the subject's version and return the new
    /// value. The subject's counter starts at 0, so the first call with count 1 returns 1. Two concurrent
    /// calls on one subject never return overlapping ranges: a call returning <c>v</c> owns versions
    /// <c>v - count + 1</c> to <c>v</c>.
    /// </summary>
    /// <param name="organizationId">The organisation.</param>
    /// <param name="userId">The member for a membership subject; null for the organisation itself.</param>
    /// <param name="count">How many versions to reserve.</param>
    /// <param name="ct">Cancellation.</param>
    Task<long> IncrementVersionAsync(string organizationId, string? userId, int count = 1, CancellationToken ct = default);

    /// <summary>
    /// Commit an event to the log, idempotently by <see cref="OrganizationEvent.Id"/>: returns true when it
    /// was added, false when an event with that id is already committed (and leaves the log unchanged). An
    /// added event is undelivered and gets the next value of a store-wide commit sequence, strictly greater
    /// than that of every event committed before this call began; gaps are allowed. On a table store the
    /// id check and the event row are written in one atomic batch (one partition) after the sequence value
    /// has been taken, so a lost race leaves only a gap.
    /// </summary>
    Task<bool> CommitAsync(OrganizationEvent evt, CancellationToken ct = default);

    /// <summary>
    /// Undelivered committed events in ascending commit sequence, at most <paramref name="limit"/> of
    /// them.
    /// </summary>
    Task<IReadOnlyList<CommittedOrganizationEvent>> ListUndeliveredAsync(int limit, CancellationToken ct = default);

    /// <summary>
    /// Mark one committed event delivered. Marking an event already delivered, or one since purged, is not
    /// an error.
    /// </summary>
    Task MarkDeliveredAsync(CommittedOrganizationEvent committed, DateTimeOffset deliveredAt, CancellationToken ct = default);

    /// <summary>
    /// The organisation's committed events, delivered or not, newest first (descending commit sequence,
    /// never <see cref="OrganizationEvent.OccurredAt"/> or <see cref="OrganizationEvent.Version"/>).
    /// </summary>
    /// <param name="organizationId">The organisation.</param>
    /// <param name="cursor">Null for the first page, else a <see cref="OrganizationEventPage.NextCursor"/>
    /// this store returned; the page after it holds events with a commit sequence strictly below the one
    /// the cursor names (<see cref="OrganizationEventPage.DecodeCursor"/>).</param>
    /// <param name="limit">Page size, clamped by <see cref="KeysetCursor.ClampLimit"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="ArgumentException">The cursor is malformed.</exception>
    Task<OrganizationEventPage> ListByOrganizationAsync(
        string organizationId, string? cursor, int limit, CancellationToken ct = default);

    /// <summary>
    /// Delete delivered events whose <see cref="OrganizationEvent.OccurredAt"/> is strictly before
    /// <paramref name="occurredBefore"/>, and return how many were deleted. Undelivered events are never
    /// purged.
    /// </summary>
    Task<int> PurgeDeliveredAsync(DateTimeOffset occurredBefore, CancellationToken ct = default);
}
