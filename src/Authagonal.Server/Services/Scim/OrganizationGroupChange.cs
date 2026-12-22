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
    internal OrganizationGroupChange(ScimGroup? before, ScimGroup? after)
    {
        (Before, After) = (before, after);
        var (had, has) = (Members(before), Members(after));
        Added = [.. (after?.MemberUserIds ?? []).Where(id => !had.Contains(id))];
        Removed = [.. (before?.MemberUserIds ?? []).Where(id => !has.Contains(id))];
    }

    /// <summary>The group as it was read, or null when the change makes it.</summary>
    internal ScimGroup? Before { get; }

    /// <summary>The group as it is to be, or null when the change deletes it.</summary>
    internal ScimGroup? After { get; }

    /// <summary>The group the change is about.</summary>
    internal ScimGroup Group => After ?? Before!;

    internal IReadOnlyList<string> Added { get; }

    internal IReadOnlyList<string> Removed { get; }

    /// <summary>Whether the group already is what it is to be.</summary>
    internal bool IsEmpty =>
        Before is not null && After is not null && Added.Count == 0 && Removed.Count == 0 && SameNames(Before, After);

    /// <summary>The change with <paramref name="refused"/> left where they are, in the group or out of it.</summary>
    internal OrganizationGroupChange Without(IReadOnlyCollection<RefusedMember> refused)
    {
        if (After is null || refused.Count == 0)
            return this;

        var left = refused.Select(member => member.UserId).ToHashSet(StringComparer.Ordinal);
        var after = Copy(After);
        after.MemberUserIds.RemoveAll(left.Contains);
        after.MemberUserIds.AddRange((Before?.MemberUserIds ?? []).Where(left.Contains));
        return new OrganizationGroupChange(Before, after);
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
    };

    private static HashSet<string> Members(ScimGroup? group) => new(group?.MemberUserIds ?? [], StringComparer.Ordinal);

    private static bool SameNames(ScimGroup one, ScimGroup other) =>
        one.DisplayName == other.DisplayName && (one.ExternalId ?? "") == (other.ExternalId ?? "");
}
