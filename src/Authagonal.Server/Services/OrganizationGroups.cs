using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// Which of a user's SCIM groups may be read where. A group made in organisation scope is that organisation's:
/// it gives roles within it (<see cref="OrganizationMembership.GroupRoles"/>) and nothing anywhere else. One
/// place, because the token resolver, userinfo and the authorize and device gates each read a user's groups themselves.
/// </summary>
internal static class OrganizationGroups
{
    /// <summary>The groups the tenant's own <see cref="ScimGroupRoleMapping"/> may read: those of no organisation.</summary>
    internal static IEnumerable<ScimGroup> TenantWide(IReadOnlyList<ScimGroup> groups) =>
        groups.Where(group => !ScimClaims.IsOrganizationKey(group.OrganizationId));

    /// <summary>
    /// The roles the tenant's mapping gives <paramref name="userId"/>'s groups, which a token carries in
    /// <c>roles</c> beside the account's own, for the role gates at authorize and device approval.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> MappedRolesAsync(
        string userId, IScimGroupRoleMappingStore mappingStore, IScimGroupStore groupStore, CancellationToken ct)
    {
        var mappings = await mappingStore.GetAllAsync(ct);
        if (mappings.Count == 0)
            return [];

        var memberGroupIds = TenantWide(await groupStore.GetGroupsByUserIdAsync(userId, ct))
            .Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        return [.. mappings.Where(m => memberGroupIds.Contains(m.GroupId)).Select(m => m.Role)];
    }

    /// <summary>
    /// The groups a <c>groups</c> claim may name in a token issued for <paramref name="organizationId"/>: those
    /// of no organisation, and that organisation's own while the user is an active member of it.
    /// </summary>
    /// <remarks>
    /// A suspended person keeps their places in the groups, so the membership is asked, and only when there is
    /// such a group to name.
    /// </remarks>
    internal static async Task<IReadOnlyList<ScimGroup>> ForTokenAsync(
        IReadOnlyList<ScimGroup> groups, string userId, string? organizationId,
        IOrganizationMembershipStore? memberships, CancellationToken ct)
    {
        groups = [.. groups.Where(group => !group.IsBeingDeleted)];
        if (!groups.Any(group => ScimClaims.IsOrganizationKey(group.OrganizationId)))
            return groups;

        var own = string.IsNullOrEmpty(organizationId) ? null : ScimClaims.OwnerKeyOf(organizationId);
        if (own is not null
            && (!groups.Any(group => group.OrganizationId == own)
                || (memberships is not null
                    && (await memberships.GetAsync(organizationId!, userId, ct))?.Status != MembershipStatus.Active)))
            own = null;

        return [.. groups.Where(group => !ScimClaims.IsOrganizationKey(group.OrganizationId) || group.OrganizationId == own)];
    }
}
