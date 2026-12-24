using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AwsProvider.Stores;

/// <summary>DynamoDB <see cref="IOrganizationMembershipStore"/>. Dual index: a forward row
/// (pk = "org|{orgId}", sk = userId) answers the point-read <see cref="GetAsync"/> and the
/// <see cref="ListByOrganizationAsync"/> query; a reverse row (pk = "user|{userId}", sk = orgId)
/// answers <see cref="ListByUserAsync"/>. Both rows carry the full membership document and are kept
/// in sync. <see cref="DeleteAsync"/> attempts both sides independently and unconditionally — it does
/// not check either row's existence first and bail out, so a membership left inconsistent by an
/// earlier partial write (one row present, the other missing) is still fully cleaned up rather than
/// left half-orphaned forever — but it tombstones only the row that actually existed, so deleting
/// something already gone (on one side or both) does not fabricate change-log entries for rows that
/// were never there.</summary>
public sealed class DynamoOrganizationMembershipStore(
    DynamoTable orgMembers,
    DynamoTable userMemberships,
    EnvPartitioner partitioner,
    IChangeWriter? tombstones = null) : IOrganizationMembershipStore
{
    private string OrgPk(string organizationId) => partitioner.PK($"org|{organizationId}");
    private string UserPk(string userId) => partitioner.PK($"user|{userId}");

    public async Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default)
    {
        var item = await orgMembers.GetAsync(OrgPk(organizationId), userId, ct).ConfigureAwait(false);
        return item is null ? null : Read(item);
    }

    public async Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default)
    {
        var results = new List<OrganizationMembership>();
        // Consistently: an empty answer deletes the account of a failed SCIM create.
        await foreach (var item in userMemberships.QueryAsync(UserPk(userId), consistentRead: true, ct: ct).ConfigureAwait(false))
            results.Add(Read(item));
        return results;
    }

    public async Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default)
    {
        var results = new List<OrganizationMembership>();
        // Consistently: group roles are compared with these rows straight after members are written.
        await foreach (var item in orgMembers.QueryAsync(OrgPk(organizationId), consistentRead: true, ct: ct).ConfigureAwait(false))
            results.Add(Read(item));
        return results;
    }

    public async Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(membership, AwsJsonContext.Default.OrganizationMembership);
        var orgPk = OrgPk(membership.OrganizationId);
        var userPk = UserPk(membership.UserId);

        var forward = Dyn.Item(orgPk, membership.UserId);
        forward.PutS("data", json);
        var reverse = Dyn.Item(userPk, membership.OrganizationId);
        reverse.PutS("data", json);

        await orgMembers.PutAsync(forward, ct).ConfigureAwait(false);
        await userMemberships.PutAsync(reverse, ct).ConfigureAwait(false);

        if (tombstones is not null)
        {
            await tombstones.WriteUpsertAsync("OrganizationMembers", orgPk, membership.UserId, ct).ConfigureAwait(false);
            await tombstones.WriteUpsertAsync("UserMemberships", userPk, membership.OrganizationId, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> ReplaceIfUnchangedAsync(
        OrganizationMembership? expected, OrganizationMembership membership, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(membership, AwsJsonContext.Default.OrganizationMembership);
        var orgPk = OrgPk(membership.OrganizationId);
        var userPk = UserPk(membership.UserId);
        var forward = Dyn.Item(orgPk, membership.UserId);
        forward.PutS("data", json);

        // The forward row is the membership, so it carries the condition; the other follows it.
        var written = expected is null
            ? await orgMembers.PutIfAbsentAsync(forward, ct).ConfigureAwait(false)
            : await orgMembers.GetAsync(orgPk, membership.UserId, ct).ConfigureAwait(false) is { } stored
                && Read(stored).IsSameRowAs(expected)
                && await orgMembers.PutIfAttrsEqualAsync(
                    forward, new Dictionary<string, string> { ["data"] = stored.GetStr("data") }, ct).ConfigureAwait(false);
        // The SDK makes a write whose answer it lost again, and that one finds the row the first one wrote, which
        // the other row and the change log have still to follow.
        if (!written && (await GetAsync(membership.OrganizationId, membership.UserId, ct).ConfigureAwait(false))?.IsSameRowAs(membership) != true)
            return false;

        var reverse = Dyn.Item(userPk, membership.OrganizationId);
        reverse.PutS("data", json);
        await userMemberships.PutAsync(reverse, ct).ConfigureAwait(false);

        if (tombstones is not null)
        {
            await tombstones.WriteUpsertAsync("OrganizationMembers", orgPk, membership.UserId, ct).ConfigureAwait(false);
            await tombstones.WriteUpsertAsync("UserMemberships", userPk, membership.OrganizationId, ct).ConfigureAwait(false);
        }
        return true;
    }

    public async Task<bool> SetGroupRolesAsync(
        string organizationId, string userId, IReadOnlyList<string> groupRoles, DateTimeOffset updatedAt,
        CancellationToken ct = default)
    {
        // The forward row is the membership, and what a refresh compares: written last, so that one sent again after
        // half a write still finds it wrong and repairs both. Each row is changed from what it holds itself.
        await SetAsync(userMemberships, "UserMemberships", UserPk(userId), organizationId).ConfigureAwait(false);
        return await SetAsync(orgMembers, "OrganizationMembers", OrgPk(organizationId), userId).ConfigureAwait(false);

        async Task<bool> SetAsync(DynamoTable table, string logicalTable, string pk, string sk)
        {
            // These rows carry no version, and need none: the document itself is what the write must find
            // unchanged. Losing it is another write landing, so going round again follows somebody's progress.
            while (await table.GetAsync(pk, sk, ct).ConfigureAwait(false) is { } stored)
            {
                var membership = Read(stored);
                membership.GroupRoles = [.. groupRoles];
                membership.UpdatedAt = updatedAt;
                var next = Dyn.Item(pk, sk);
                next.PutS("data", JsonSerializer.Serialize(membership, AwsJsonContext.Default.OrganizationMembership));
                if (!await table.PutIfAttrsEqualAsync(
                        next, new Dictionary<string, string> { ["data"] = stored.GetStr("data") }, ct).ConfigureAwait(false))
                    continue;

                if (tombstones is not null)
                    await tombstones.WriteUpsertAsync(logicalTable, pk, sk, ct).ConfigureAwait(false);
                return true;
            }
            return false;
        }
    }

    public async Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default)
    {
        var orgPk = OrgPk(organizationId);
        var userPk = UserPk(userId);

        // Conditional delete-returning on each side independently — no existence check that bails out
        // early (checking the forward row first, as the dual-index token store does, would leave a
        // reverse row stranded forever if the two ever fell out of sync), but also no tombstone for a
        // row that was never there: ALL_OLD comes back null when nothing was removed, and that is
        // exactly when this store should stay silent about that row in the change log.
        var forwardRemoved = await orgMembers.DeleteIfExistsReturningAsync(orgPk, userId, ct).ConfigureAwait(false);
        var reverseRemoved = await userMemberships.DeleteIfExistsReturningAsync(userPk, organizationId, ct).ConfigureAwait(false);

        if (tombstones is not null)
        {
            if (forwardRemoved is not null)
                await tombstones.WriteAsync("OrganizationMembers", orgPk, userId, ct).ConfigureAwait(false);
            if (reverseRemoved is not null)
                await tombstones.WriteAsync("UserMemberships", userPk, organizationId, ct).ConfigureAwait(false);
        }
    }

    private static OrganizationMembership Read(Dictionary<string, AttributeValue> item)
        => JsonSerializer.Deserialize(item.GetStr("data"), AwsJsonContext.Default.OrganizationMembership)!;
}
