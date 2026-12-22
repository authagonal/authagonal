using Authagonal.Core.Models;

namespace Authagonal.Server.Services.Scim;

/// <summary>A person a request may not put in a group, or take out of it, and why.</summary>
internal readonly record struct RefusedMember(string UserId, string Reason);

/// <summary>
/// One change to one of an organisation's groups: the group as it was read and as it is to be. What the host's
/// apps are asked, what is written and what is taken back are all read off the same two.
/// </summary>
internal sealed class OrganizationGroupChange
{
    internal OrganizationGroupChange(ScimGroup? before, ScimGroup? after, ScimGroupUnconfirmed? resumed = null)
    {
        (Before, After, Resumed) = (before, after, resumed);
        var (had, has) = (Members(before), Members(after));
        Added =
        [
            .. (after?.MemberUserIds ?? []).Where(id => !had.Contains(id)),
            .. (resumed?.AddedUserIds ?? []).Where(id => had.Contains(id) && has.Contains(id)),
        ];
        Removed =
        [
            .. (before?.MemberUserIds ?? []).Where(id => !has.Contains(id)),
            .. (resumed?.RemovedUserIds ?? []).Where(id => !had.Contains(id) && !has.Contains(id)),
        ];
    }

    /// <summary>What an earlier request wrote and never confirmed, which this one tells the apps of.</summary>
    internal ScimGroupUnconfirmed? Resumed { get; }

    /// <summary>The group as it was read, or null when the change makes it.</summary>
    internal ScimGroup? Before { get; }

    /// <summary>The group as it is to be, or null when the change deletes it.</summary>
    internal ScimGroup? After { get; }

    /// <summary>The group the change is about.</summary>
    internal ScimGroup Group => After ?? Before!;

    internal IReadOnlyList<string> Added { get; }

    internal IReadOnlyList<string> Removed { get; }

    /// <summary>Whether the group already is what it is to be, and the apps have nothing left to hear.</summary>
    internal bool IsEmpty =>
        Before is not null && After is not null && Added.Count == 0 && Removed.Count == 0 && SameNames(Before, After)
        && Resumed is not { Renamed: true };

    /// <summary>
    /// Whether the request itself changes nothing in the group, so that all the apps are asked is what was never
    /// confirmed.
    /// </summary>
    internal bool OnlyTellsAgain =>
        Before is not null && After is not null && SameNames(Before, After) && Members(Before).SetEquals(Members(After));

    /// <summary>
    /// This change, together with the telling of whatever of the group was never confirmed: a request that changes
    /// something else is the apps' only other chance to hear of it.
    /// </summary>
    internal OrganizationGroupChange Resuming() =>
        Before?.Unconfirmed is { } pending ? new OrganizationGroupChange(Before, After, pending) : this;

    /// <summary>What the group has yet to have confirmed once this change is written.</summary>
    internal ScimGroupUnconfirmed Unconfirmed()
    {
        var earlier = Before?.Unconfirmed;
        var touched = Added.Concat(Removed).ToHashSet(StringComparer.Ordinal);
        return new ScimGroupUnconfirmed
        {
            AddedUserIds = [.. (earlier?.AddedUserIds ?? []).Where(id => !touched.Contains(id)), .. Added],
            RemovedUserIds = [.. (earlier?.RemovedUserIds ?? []).Where(id => !touched.Contains(id)), .. Removed],
            Renamed = earlier is { Renamed: true } || Before is null || After is null || !SameNames(Before, After),
        };
    }

    /// <summary>The change with <paramref name="refused"/> left where they are, in the group or out of it.</summary>
    internal OrganizationGroupChange Without(IReadOnlyCollection<RefusedMember> refused)
    {
        if (After is null || refused.Count == 0)
            return this;

        var left = refused.Select(member => member.UserId).ToHashSet(StringComparer.Ordinal);
        var after = Copy(After);
        after.MemberUserIds.RemoveAll(left.Contains);
        after.MemberUserIds.AddRange((Before?.MemberUserIds ?? []).Where(left.Contains));
        var resumed = Resumed is null ? null : new ScimGroupUnconfirmed
        {
            AddedUserIds = [.. Resumed.AddedUserIds.Where(id => !left.Contains(id))],
            RemovedUserIds = [.. Resumed.RemovedUserIds.Where(id => !left.Contains(id))],
            Renamed = Resumed.Renamed,
        };
        return new OrganizationGroupChange(Before, after, resumed);
    }

    /// <summary>
    /// Whether everything <paramref name="other"/> does was in this change too, so that an answer to this one
    /// also answers that one.
    /// </summary>
    internal bool Covers(OrganizationGroupChange other) =>
        SameNames(Group, other.Group)
        && other.Added.All(Added.ToHashSet(StringComparer.Ordinal).Contains)
        && other.Removed.All(Removed.ToHashSet(StringComparer.Ordinal).Contains);

    internal static ScimGroup Copy(ScimGroup group) => new()
    {
        Id = group.Id,
        DisplayName = group.DisplayName,
        ExternalId = group.ExternalId,
        OrganizationId = group.OrganizationId,
        MemberUserIds = [.. group.MemberUserIds],
        CreatedAt = group.CreatedAt,
        UpdatedAt = group.UpdatedAt,
        ConcurrencyToken = group.ConcurrencyToken,
        Unconfirmed = group.Unconfirmed is not { } pending ? null : new ScimGroupUnconfirmed
        {
            AddedUserIds = [.. pending.AddedUserIds],
            RemovedUserIds = [.. pending.RemovedUserIds],
            Renamed = pending.Renamed,
            Owner = pending.Owner,
            Deleted = pending.Deleted,
            ExternalId = pending.ExternalId,
        },
    };

    private static HashSet<string> Members(ScimGroup? group) => new(group?.MemberUserIds ?? [], StringComparer.Ordinal);

    internal static bool SameNames(ScimGroup one, ScimGroup other) =>
        one.DisplayName == other.DisplayName && (one.ExternalId ?? "") == (other.ExternalId ?? "");
}
