using System.Text.Json.Serialization;

namespace Authagonal.Core.Models;

/// <summary>
/// One change to an organisation, one of its memberships or one of its domains, as handed to the host's
/// <see cref="Services.IOrganizationEventSink"/> once it has been recorded durably.
/// </summary>
/// <remarks>
/// <para>
/// Delivery is at least once: a sink that throws, or a process that dies after the sink took the event and
/// before it was marked delivered, is handed the same event again, with the same <see cref="Id"/>. A
/// consumer applies an event idempotently by <see cref="Id"/>.
/// </para>
/// <para>
/// Events about one subject (an organisation, or one user's membership of it) carry increasing
/// <see cref="Version"/> numbers, and the one with the highest version carries the subject's latest state.
/// Versions may have gaps. A consumer that may see events out of order keeps, per subject, the state from
/// the highest version it has applied and ignores anything older.
/// </para>
/// </remarks>
public sealed class OrganizationEvent
{
    /// <summary>Unique, and stable across redelivery of the same event.</summary>
    public required string Id { get; set; }

    /// <summary>One of the <see cref="OrganizationEventTypes"/> values.</summary>
    public required string Type { get; set; }

    /// <summary>The organisation the change belongs to. Always set.</summary>
    public required string OrganizationId { get; set; }

    /// <summary>
    /// The subject's version after the change. The subject is the organisation for
    /// <c>organization.*</c> and <c>organization.domain.*</c> events, and the one membership
    /// (<see cref="OrganizationId"/>, <see cref="OrganizationMembership.UserId"/>) for
    /// <c>organization.member.*</c> events. Strictly increasing per subject; gaps are allowed.
    /// </summary>
    public long Version { get; set; }

    /// <summary>When the state this event carries was observed in the store after the write.</summary>
    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>
    /// The organisation after the change, on <c>organization.created</c>, <c>organization.updated</c> and
    /// the <c>organization.domain.*</c> events; the organisation as it was, on <c>organization.deleted</c>.
    /// Null on <c>organization.member.*</c> events.
    /// </summary>
    public Organization? Organization { get; set; }

    /// <summary>
    /// The membership after the change on <c>organization.member.*</c> events, or as it was on
    /// <c>organization.member.removed</c>. Null on every other type.
    /// </summary>
    public OrganizationMembership? Membership { get; set; }

    /// <summary>
    /// The domain the event is about on <c>organization.domain.*</c> events: as verified on
    /// <c>organization.domain.verified</c>, as it was on <c>organization.domain.removed</c>. Null on every
    /// other type.
    /// </summary>
    public OrganizationDomain? Domain { get; set; }
}

/// <summary>The ten <see cref="OrganizationEvent.Type"/> values.</summary>
public static class OrganizationEventTypes
{
    /// <summary>An organisation that did not exist now does.</summary>
    public const string Created = "organization.created";

    /// <summary>A field of the organisation changed, or a domain was added to it.</summary>
    public const string Updated = "organization.updated";

    /// <summary>The organisation was deleted. Carries the organisation as it was.</summary>
    public const string Deleted = "organization.deleted";

    /// <summary>A membership became <c>invited</c> from absent, <c>active</c> or <c>suspended</c>.</summary>
    public const string MemberInvited = "organization.member.invited";

    /// <summary>A membership became <c>active</c> from absent, <c>invited</c> or <c>suspended</c>.</summary>
    public const string MemberJoined = "organization.member.joined";

    /// <summary>A membership became <c>suspended</c>.</summary>
    public const string MemberSuspended = "organization.member.suspended";

    /// <summary>A membership was deleted. Carries the membership as it was.</summary>
    public const string MemberRemoved = "organization.member.removed";

    /// <summary>A membership's role set changed and its status did not.</summary>
    public const string MemberRolesChanged = "organization.member.roles_changed";

    /// <summary>A domain claim's <see cref="OrganizationDomain.VerifiedAt"/> went from null to set.</summary>
    public const string DomainVerified = "organization.domain.verified";

    /// <summary>A domain claim was removed from the organisation. Carries the domain as it was.</summary>
    public const string DomainRemoved = "organization.domain.removed";

    /// <summary>All ten, in the order above.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Created, Updated, Deleted,
        MemberInvited, MemberJoined, MemberSuspended, MemberRemoved, MemberRolesChanged,
        DomainVerified, DomainRemoved,
    ];
}

/// <summary>
/// A write that has been announced but whose events are not yet committed: the subject and its state
/// before the write. Recorded before the write reaches the organisation store, removed once the events
/// are committed, and never delivered. An entry still present after
/// <see cref="Services.OrganizationEventOptions.PendingTimeout"/> means the writer died or failed between
/// the two, and the dispatcher resolves it from the store's current state.
/// </summary>
public sealed class PendingOrganizationEvent
{
    /// <summary>Unique id of this entry. The events it commits derive their ids from it, so resolving the
    /// same entry twice commits the same event ids.</summary>
    public required string Id { get; set; }

    /// <summary>The organisation the write is about.</summary>
    public required string OrganizationId { get; set; }

    /// <summary>The user whose membership the write is about, or null when the subject is the organisation.</summary>
    public string? UserId { get; set; }

    /// <summary>When the entry was recorded.</summary>
    public DateTimeOffset RecordedAt { get; set; }

    /// <summary>The organisation before the write (organisation subject only); null when it did not exist.</summary>
    public Organization? OrganizationBefore { get; set; }

    /// <summary>The membership before the write (membership subject only); null when it did not exist.</summary>
    public OrganizationMembership? MembershipBefore { get; set; }

    /// <summary>The subject's version when the entry was recorded, before "before" was read. A higher one at
    /// commit time means another writer was at work on the subject.</summary>
    public long VersionBefore { get; set; }

    /// <summary>True when the subject is a membership rather than the organisation.</summary>
    [JsonIgnore]
    public bool IsMembership => UserId is not null;
}

/// <summary>A committed event and its place in the store-wide commit sequence.</summary>
/// <param name="Sequence">The store-wide commit sequence the store assigned on commit. Strictly
/// increasing in commit order; gaps are allowed.</param>
/// <param name="Event">The event.</param>
public sealed record CommittedOrganizationEvent(long Sequence, OrganizationEvent Event);

/// <summary>One page of an organisation's events, newest first (descending commit sequence).</summary>
/// <param name="Items">The events on this page.</param>
/// <param name="NextCursor">Opaque cursor for the page after this one, or null when there is none. Pass it
/// back verbatim.</param>
public sealed record OrganizationEventPage(IReadOnlyList<OrganizationEvent> Items, string? NextCursor)
{
    /// <summary>
    /// The cursor naming the last commit sequence a page returned. Shared so every store's cursor decodes
    /// in every other and the shape matches <see cref="Stores.KeysetCursor"/>'s.
    /// </summary>
    public static string EncodeCursor(long lastSequence) =>
        Stores.KeysetCursor.Encode(lastSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>The commit sequence a cursor names, or null for a null or empty cursor (the first page).</summary>
    /// <exception cref="ArgumentException">The cursor is not one this library issued.</exception>
    public static long? DecodeCursor(string? cursor)
    {
        var key = Stores.KeysetCursor.Decode(cursor);
        if (key is null) return null;
        if (!long.TryParse(key, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var sequence))
            throw new ArgumentException("The paging cursor is malformed.", nameof(cursor));
        return sequence;
    }
}
