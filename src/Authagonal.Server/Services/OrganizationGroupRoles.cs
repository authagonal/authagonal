using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services.Scim;

namespace Authagonal.Server.Services;

/// <summary>
/// Works out the roles an organisation's groups give its members and writes them to
/// <see cref="OrganizationMembership.GroupRoles"/>. Called whenever the answer may have changed: a group was made,
/// renamed or deleted, its members changed, or the settings that say which group gives which role did.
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
    IScimGroupStore groups,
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

    private async Task RunAsync(
        string organizationId, Func<IReadOnlyDictionary<string, List<string>>, bool> concerned, CancellationToken ct)
    {
        for (var pass = 1; pass <= MaxPasses; pass++)
        {
            if (await organizations.GetAsync(organizationId, ct) is not { } organization)
                return;
            var map = ScimRoleSettings.GroupRoles(organization.Scim);
            if (pass == 1 && !concerned(map))
                return;

            var given = await GivenAsync(organizationId, map, ct);
            var wrote = false;
            foreach (var row in await memberships.ListByOrganizationAsync(organizationId, ct))
            {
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

    private async Task<Dictionary<string, SortedSet<string>>> GivenAsync(
        string organizationId, IReadOnlyDictionary<string, List<string>> map, CancellationToken ct)
    {
        var given = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        if (map.Count == 0)
            return given;

        var (owned, _) = await groups.ListAsync(ScimClaims.OwnerKeyOf(organizationId), 1, int.MaxValue, ct);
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
