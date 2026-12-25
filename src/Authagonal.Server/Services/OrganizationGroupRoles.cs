using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services.Scim;

namespace Authagonal.Server.Services;

/// <summary>
/// Works out the roles an organisation's groups give its members and writes them to
/// <see cref="OrganizationMembership.GroupRoles"/>. Called whenever the answer may have changed: a group was made,
/// renamed or deleted, its members changed, or the settings that say which group gives which role did; and after a
/// membership read earlier was saved back, with what it held then.
/// </summary>
/// <remarks>
/// The answer is always worked out whole, from the settings and the groups as they are, and never from what one
/// request changed. So a request that failed half way is made good by the next one, and it does not matter in
/// which order two of them arrive. Only a member whose roles differ is written, and a write that changes the
/// roles that count fires its event.
/// </remarks>
public sealed class OrganizationGroupRoles(
    IOrganizationStore organizations,
    IOrganizationMembershipStore memberships,
    IScimGroupStore? groups = null,
    TimeProvider? timeProvider = null)
{
    // One pass writes and the next finds nothing left to write. More are needed only while others are changing
    // the same organisation's groups, and each of those works the roles out as well.
    private const int MaxPasses = 10;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Works the roles out for every member, whatever changed.</summary>
    /// <exception cref="InvalidOperationException">The organisation's groups kept changing while this read them.</exception>
    public Task RefreshAsync(string organizationId, CancellationToken ct = default) =>
        RunAsync(organizationId, _ => true, ct);

    /// <summary>
    /// The same after a change to groups of these display names, or to some group when none is named. Without a
    /// setting that gives such a group a role there is nothing to work out, and only the organisation is read.
    /// </summary>
    internal Task RefreshAfterGroupChangeAsync(
        string organizationId, IReadOnlyCollection<string> displayNames, CancellationToken ct) =>
        RunAsync(organizationId, map => displayNames.Count == 0 ? map.Count > 0 : displayNames.Any(map.ContainsKey), ct);

    /// <summary>
    /// The same for one member, after their membership was saved back from an earlier read: a group may have given
    /// them a role or taken one since, and what was saved does not know it. Where the organisation maps no group,
    /// the member holds none from groups, and a row saved with some is emptied: the mapping may have been taken
    /// away since it was read. No groups are read then, only the organisation and the membership.
    /// </summary>
    /// <returns>
    /// The group roles the member holds, as just worked out, and none where the organisation maps no group; or null
    /// where there is no such organisation or no store of groups, so that nothing was looked at and the row's own
    /// stand.
    /// </returns>
    /// <exception cref="InvalidOperationException">The organisation's groups kept changing while this read them.</exception>
    public async Task<IReadOnlyList<string>?> RefreshMemberAsync(
        string organizationId, string userId, CancellationToken ct = default)
    {
        if (groups is null)
            return null;

        IReadOnlyList<string>? held = null;
        await RunAsync(
            organizationId,
            _ => true,
            async map =>
            {
                var ownerKey = ScimClaims.OwnerKeyOf(organizationId);
                var given = Given(
                    map.Count == 0
                        ? []
                        : (await groups.GetGroupsByUserIdAsync(userId, ct)).Where(group => group.OrganizationId == ownerKey && !group.IsBeingDeleted),
                    map);
                held = given.TryGetValue(userId, out var some) ? [.. some] : [];
                return given;
            },
            async () => await memberships.GetAsync(organizationId, userId, ct) is { } row ? [row] : [],
            ct);
        return held;
    }

    private Task RunAsync(
        string organizationId, Func<IReadOnlyDictionary<string, List<string>>, bool> concerned, CancellationToken ct) =>
        groups is null
            // With no store of groups there are none to give anything, and no roles to take back either.
            ? Task.CompletedTask
            : RunAsync(
                organizationId,
                concerned,
                async map => Given(
                    map.Count == 0
                        ? []
                        : (await groups.ListAsync(ScimClaims.OwnerKeyOf(organizationId), 1, int.MaxValue, ct)).Groups.Where(group => !group.IsBeingDeleted),
                    map),
                () => memberships.ListByOrganizationAsync(organizationId, ct),
                ct);

    /// <summary>Writes what the groups give to each of <paramref name="rows"/> that holds something else.</summary>
    private async Task RunAsync(
        string organizationId,
        Func<IReadOnlyDictionary<string, List<string>>, bool> concerned,
        Func<IReadOnlyDictionary<string, List<string>>, Task<Dictionary<string, SortedSet<string>>>> givenBy,
        Func<Task<IReadOnlyList<OrganizationMembership>>> rows,
        CancellationToken ct)
    {
        for (var pass = 1; pass <= MaxPasses; pass++)
        {
            if (await organizations.GetAsync(organizationId, ct) is not { } organization)
                return;
            var map = ScimRoleSettings.GroupRoles(organization.Scim);
            if (pass == 1 && !concerned(map))
                return;

            var given = await givenBy(map);
            var wrote = false;
            foreach (var row in await rows())
            {
                if (row.Status == MembershipStatus.Removed)
                    continue;
                IReadOnlyCollection<string> roles = given.TryGetValue(row.UserId, out var some) ? some : [];
                if (roles.Count == row.GroupRoles.Count && roles.All(row.GroupRoles.Contains))
                    continue;
                wrote |= await memberships.SetGroupRolesAsync(organizationId, row.UserId, [.. roles], _time.GetUtcNow(), ct);
            }

            // Somebody else may have changed a group after it was read here and worked the roles out before they
            // were written here, and what was written is then the older answer. So whoever wrote looks again.
            if (!wrote)
                return;
        }

        throw new InvalidOperationException($"The groups of organization {organizationId} kept changing while their roles were worked out.");
    }

    /// <summary>The roles these groups give, by member. The caller passes one organisation's groups and no other's.</summary>
    private static Dictionary<string, SortedSet<string>> Given(
        IEnumerable<ScimGroup> owned, IReadOnlyDictionary<string, List<string>> map)
    {
        var given = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var group in owned)
        {
            if (!map.TryGetValue(group.DisplayName, out var roles) || roles.Count == 0)
                continue;
            foreach (var userId in group.MemberUserIds)
            {
                if (!given.TryGetValue(userId, out var held))
                    given[userId] = held = new SortedSet<string>(StringComparer.Ordinal);
                held.UnionWith(roles);
            }
        }

        return given;
    }
}
