using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;

namespace Authagonal.Server.Services.OrganizationEvents;

/// <summary>
/// The event types one write fires, worked out from the subject's state before and after it (D-4), and
/// the deep copies the decorators hand out and keep.
/// </summary>
/// <remarks>
/// The organisation comparison is generic: it compares the whole serialised organisation with the fields
/// D-4 ignores blanked out, so a field added to <see cref="Organization"/> later is compared without a
/// change here.
/// </remarks>
internal static class OrganizationEventDiff
{
    private static OrganizationEventJsonContext Json => OrganizationEventJsonContext.Default;

    public static Organization? Clone(Organization? o) =>
        o is null ? null : JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(o, Json.Organization), Json.Organization);

    public static OrganizationMembership? Clone(OrganizationMembership? m) =>
        m is null ? null : JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(m, Json.OrganizationMembership), Json.OrganizationMembership);

    public static OrganizationEvent Clone(OrganizationEvent e) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(e, Json.OrganizationEvent), Json.OrganizationEvent)!;

    public static PendingOrganizationEvent Clone(PendingOrganizationEvent p) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(p, Json.PendingOrganizationEvent), Json.PendingOrganizationEvent)!;

    public static IReadOnlyList<Organization> Clone(IReadOnlyList<Organization> list) =>
        list.Select(o => Clone(o)!).ToList();

    public static IReadOnlyList<OrganizationMembership> Clone(IReadOnlyList<OrganizationMembership> list) =>
        list.Select(m => Clone(m)!).ToList();

    /// <summary>The membership event of one write, or none (D-4).</summary>
    public static List<OrganizationEvent> Membership(
        string entryId, string organizationId, OrganizationMembership? before, OrganizationMembership? after,
        DateTimeOffset observedAt)
    {
        var events = new List<OrganizationEvent>(1);
        string? type;
        // A removed row is no membership: writing one over a member removes them, and deleting it later, or
        // replacing it, is judged as if there had been none.
        (before, after) = (Member(before), Member(after));
        OrganizationMembership? carried = after;

        if (after is null)
        {
            type = before is null ? null : OrganizationEventTypes.MemberRemoved;
            carried = before;
        }
        else
        {
            var statusChanged = before is null || !string.Equals(before.Status, after.Status, StringComparison.Ordinal);
            type = statusChanged ? StatusEvent(after.Status) : null;
            // A status change with a roles change fires the status event alone. A change to a status D-4
            // names no event for still reports a roles change, so it is not lost.
            if (type is null && before is not null && !SameRoles(before.EffectiveRoles(), after.EffectiveRoles()))
                type = OrganizationEventTypes.MemberRolesChanged;
        }

        if (type is not null)
        {
            events.Add(new OrganizationEvent
            {
                Id = EventId(entryId, "membership"),
                Type = type,
                OrganizationId = organizationId,
                OccurredAt = observedAt,
                Membership = carried,
            });
        }
        return events;
    }

    /// <summary>
    /// The event that announces the subject as it stands, for a commit whose own before and after do not
    /// differ but which must still supersede another writer's event.
    /// </summary>
    public static OrganizationEvent Current(PendingOrganizationEvent entry, object? after, DateTimeOffset observedAt)
    {
        if (entry.IsMembership)
        {
            var membership = Member(Clone((OrganizationMembership?)after));
            return new OrganizationEvent
            {
                Id = EventId(entry.Id, "membership"),
                Type = membership is null
                    ? OrganizationEventTypes.MemberRemoved
                    : StatusEvent(membership.Status) ?? OrganizationEventTypes.MemberRolesChanged,
                OrganizationId = entry.OrganizationId,
                OccurredAt = observedAt,
                Membership = membership ?? new OrganizationMembership
                {
                    OrganizationId = entry.OrganizationId,
                    UserId = entry.UserId!,
                },
            };
        }

        var organization = Clone((Organization?)after);
        return OrgEvent(
            entry.Id,
            organization is null ? OrganizationEventTypes.Deleted : OrganizationEventTypes.Updated,
            entry.OrganizationId,
            organization ?? new Organization { Id = entry.OrganizationId, Slug = "", DisplayName = "" },
            observedAt);
    }

    private static OrganizationMembership? Member(OrganizationMembership? row) =>
        row?.Status == MembershipStatus.Removed ? null : row;

    private static string? StatusEvent(string? status) => status switch
    {
        MembershipStatus.Invited => OrganizationEventTypes.MemberInvited,
        MembershipStatus.Active => OrganizationEventTypes.MemberJoined,
        MembershipStatus.Suspended => OrganizationEventTypes.MemberSuspended,
        _ => null,
    };

    /// <summary>Role sets compared as sets of ordinal strings: order and repeats do not matter.</summary>
    public static bool SameRoles(IEnumerable<string>? a, IEnumerable<string>? b) =>
        new HashSet<string>(a ?? [], StringComparer.Ordinal).SetEquals(b ?? []);

    /// <summary>The organisation and domain events of one write, the organisation event first (D-4).</summary>
    public static List<OrganizationEvent> Organization(
        string entryId, string organizationId, Organization? before, Organization? after, DateTimeOffset observedAt)
    {
        var events = new List<OrganizationEvent>();
        if (before is null && after is null) return events;

        if (before is null)
        {
            events.Add(OrgEvent(entryId, OrganizationEventTypes.Created, organizationId, after, observedAt));
            return events;
        }
        if (after is null)
        {
            events.Add(OrgEvent(entryId, OrganizationEventTypes.Deleted, organizationId, before, observedAt));
            return events;
        }

        var updated = !CanonicalOrganization(before).AsSpan().SequenceEqual(CanonicalOrganization(after));
        var domainEvents = new List<OrganizationEvent>();

        var beforeDomains = ByName(before.Domains);
        var afterDomains = ByName(after.Domains);

        foreach (var (name, now) in afterDomains)
        {
            if (!beforeDomains.TryGetValue(name, out var was))
            {
                // A domain added is an update; one added already verified is also announced as verified.
                updated = true;
                if (now.VerifiedAt is not null)
                    domainEvents.Add(DomainEvent(entryId, OrganizationEventTypes.DomainVerified, organizationId, after, now, observedAt));
                continue;
            }

            if (!CanonicalDomain(was).AsSpan().SequenceEqual(CanonicalDomain(now)))
                updated = true;

            if (was.VerifiedAt is null && now.VerifiedAt is not null)
                domainEvents.Add(DomainEvent(entryId, OrganizationEventTypes.DomainVerified, organizationId, after, now, observedAt));
            else if (was.VerifiedAt is not null && now.VerifiedAt != was.VerifiedAt)
                updated = true; // un-verified, or re-stamped: a change, but not a verification
        }

        foreach (var (name, was) in beforeDomains)
        {
            if (!afterDomains.ContainsKey(name))
                domainEvents.Add(DomainEvent(entryId, OrganizationEventTypes.DomainRemoved, organizationId, after, was, observedAt));
        }

        if (updated) events.Add(OrgEvent(entryId, OrganizationEventTypes.Updated, organizationId, after, observedAt));
        events.AddRange(domainEvents);
        return events;
    }

    /// <summary>
    /// An upper bound on how many events one organisation write can fire, used to reserve versions before
    /// the state after is known: one organisation event and one per domain on either side.
    /// </summary>
    public static int OrganizationReserve(Organization? before, Organization? written) =>
        1 + (before?.Domains.Count ?? 0) + (written?.Domains.Count ?? 0);

    private static OrganizationEvent OrgEvent(
        string entryId, string type, string organizationId, Organization? org, DateTimeOffset observedAt) => new()
    {
        Id = EventId(entryId, "organization"),
        Type = type,
        OrganizationId = organizationId,
        OccurredAt = observedAt,
        Organization = org,
    };

    private static OrganizationEvent DomainEvent(
        string entryId, string type, string organizationId, Organization org, OrganizationDomain domain,
        DateTimeOffset observedAt) => new()
    {
        Id = EventId(entryId, "domain", domain.Domain),
        Type = type,
        OrganizationId = organizationId,
        OccurredAt = observedAt,
        Organization = org,
        Domain = domain,
    };

    private static Dictionary<string, OrganizationDomain> ByName(IEnumerable<OrganizationDomain> domains)
    {
        var map = new Dictionary<string, OrganizationDomain>(StringComparer.Ordinal);
        foreach (var d in domains)
            if (d is not null) map.TryAdd(d.Domain, d);
        return map;
    }

    /// <summary>
    /// The organisation serialised with the fields D-4 ignores or compares separately blanked: its
    /// timestamps (when the re-check last looked its domains up among them), its domains (matched by name instead), and the order of its metadata keys.
    /// </summary>
    private static byte[] CanonicalOrganization(Organization o)
    {
        var c = Clone(o)!;
        c.CreatedAt = default;
        c.UpdatedAt = null;
        c.DomainsCheckedAt = null;
        c.Domains = [];
        var sorted = new Dictionary<string, string>(StringComparer.Ordinal);
        if (o.Metadata is not null)
            foreach (var (k, v) in o.Metadata.OrderBy(p => p.Key, StringComparer.Ordinal)) sorted[k] = v;
        c.Metadata = sorted;
        return JsonSerializer.SerializeToUtf8Bytes(c, Json.Organization);
    }

    /// <summary>
    /// A domain serialised without the fields D-4 ignores (CreatedAt, and when the re-check last found or missed the
    /// record) or rules on separately (VerifiedAt). <see cref="OrganizationDomain.LapsedAt"/> is compared: it changes
    /// what the domain admits.
    /// </summary>
    private static byte[] CanonicalDomain(OrganizationDomain d)
    {
        var c = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(d, Json.OrganizationDomain), Json.OrganizationDomain)!;
        c.CreatedAt = default;
        c.VerifiedAt = null;
        c.LastConfirmedAt = null;
        c.FirstMissedAt = null;
        c.LastMissedAt = null;
        c.MissedChecks = 0;
        return JsonSerializer.SerializeToUtf8Bytes(c, Json.OrganizationDomain);
    }

    /// <summary>
    /// An event id fixed by the pending entry and what the event is about, so a pending entry resolved
    /// twice (by its writer and by the dispatcher, or by two dispatchers) commits the same ids, which the
    /// store keeps once.
    /// </summary>
    public static string EventId(string entryId, string kind, string? name = null)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(entryId + "\n" + kind + "\n" + name));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}
