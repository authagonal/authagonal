using System.Data.Common;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;

namespace Authagonal.SqlProvider.Stores;

/// <summary>
/// SQL <see cref="IOrganizationMembershipStore"/>. Dual index, the same shape as
/// <see cref="SqlScimTokenStore"/>'s forward/reverse rows: <c>OrganizationMembers</c>
/// (pk = "org|{organizationId}", sk = userId) answers "who is in this organization" and backs the
/// single-row <see cref="GetAsync"/>; <c>UserMemberships</c> (pk = "user|{userId}", sk = organizationId)
/// answers "which organizations may this person authenticate as". Both rows carry the full membership
/// document and are kept in sync on every write. <see cref="DeleteAsync"/> checks and removes each row
/// independently — it does not let one row's absence short-circuit the other, so a membership left
/// inconsistent by an earlier partial write (one row present, the other missing) is still fully
/// cleaned up, with a tombstone for whichever row actually existed, rather than left half-orphaned
/// forever.
/// </summary>
public sealed class SqlOrganizationMembershipStore(
    SqlTable members, SqlTable userMemberships, EnvPartitioner partitioner, IChangeWriter? tombstones = null)
    : IOrganizationMembershipStore
{
    private static string OrgPk(EnvPartitioner p, string organizationId) => p.PK($"org|{organizationId}");
    private static string UserPk(EnvPartitioner p, string userId) => p.PK($"user|{userId}");

    public async Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default)
    {
        var row = await members.GetAsync(OrgPk(partitioner, organizationId), userId, ct: ct).ConfigureAwait(false);
        return row is null ? null : Read(row);
    }

    public async Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default)
    {
        var results = new List<OrganizationMembership>();
        await foreach (var row in userMemberships.QueryPartitionAsync(UserPk(partitioner, userId), ct).ConfigureAwait(false))
            results.Add(Read(row));
        return results;
    }

    public async Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default)
    {
        var results = new List<OrganizationMembership>();
        await foreach (var row in members.QueryPartitionAsync(OrgPk(partitioner, organizationId), ct).ConfigureAwait(false))
            results.Add(Read(row));
        return results;
    }

    public async Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(membership, SqlJsonContext.Default.OrganizationMembership);

        var memberRow = new SqlRow(OrgPk(partitioner, membership.OrganizationId), membership.UserId) { Data = json };
        var userRow = new SqlRow(UserPk(partitioner, membership.UserId), membership.OrganizationId) { Data = json };

        await members.WriteBothAsync(cmd => members.Put(cmd, memberRow), userMemberships, userRow, ct).ConfigureAwait(false);

        if (tombstones is not null)
        {
            await tombstones.WriteUpsertAsync("OrganizationMembers", memberRow.Pk, memberRow.Sk, ct).ConfigureAwait(false);
            await tombstones.WriteUpsertAsync("UserMemberships", userRow.Pk, userRow.Sk, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> ReplaceIfUnchangedAsync(
        OrganizationMembership? expected, OrganizationMembership membership, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(membership, SqlJsonContext.Default.OrganizationMembership);
        var memberRow = new SqlRow(OrgPk(partitioner, membership.OrganizationId), membership.UserId) { Data = json };

        var userRow = new SqlRow(UserPk(partitioner, membership.UserId), membership.OrganizationId) { Data = json };

        // The forward row is the membership, so it carries the condition; the other is written with it.
        Action<DbCommand> write;
        if (expected is null)
        {
            write = cmd => members.PutIfAbsent(cmd, memberRow, 0);
        }
        else
        {
            if (await members.GetAsync(memberRow.Pk, memberRow.Sk, ct: ct).ConfigureAwait(false) is not { } stored
                || !Read(stored).IsSameRowAs(expected))
                return false;
            write = cmd => members.UpdateIfVersion(cmd, memberRow, stored.Version);
        }

        if (!await members.WriteBothAsync(write, userMemberships, userRow, ct).ConfigureAwait(false))
            return false;

        if (tombstones is not null)
        {
            await tombstones.WriteUpsertAsync("OrganizationMembers", memberRow.Pk, memberRow.Sk, ct).ConfigureAwait(false);
            await tombstones.WriteUpsertAsync("UserMemberships", userRow.Pk, userRow.Sk, ct).ConfigureAwait(false);
        }
        return true;
    }

    public async Task<bool> SetGroupRolesAsync(
        string organizationId, string userId, IReadOnlyList<string> groupRoles, DateTimeOffset updatedAt,
        CancellationToken ct = default)
    {
        // The forward row is the membership, and what a refresh compares: written last, so that one sent again after
        // half a write still finds it wrong and repairs both. Each row is changed from what it holds itself.
        await SetAsync(userMemberships, "UserMemberships", UserPk(partitioner, userId), organizationId).ConfigureAwait(false);
        return await SetAsync(members, "OrganizationMembers", OrgPk(partitioner, organizationId), userId).ConfigureAwait(false);

        async Task<bool> SetAsync(SqlTable table, string logicalTable, string pk, string sk)
        {
            // Losing the version is another write landing, so going round again always follows somebody's progress.
            while (await table.GetAsync(pk, sk, ct: ct).ConfigureAwait(false) is { } row)
            {
                var membership = Read(row);
                membership.GroupRoles = [.. groupRoles];
                membership.UpdatedAt = updatedAt;
                var next = new SqlRow(pk, sk)
                {
                    Data = JsonSerializer.Serialize(membership, SqlJsonContext.Default.OrganizationMembership),
                };
                if (!await table.UpdateIfVersionAsync(next, row.Version, ct).ConfigureAwait(false))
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
        var orgPk = OrgPk(partitioner, organizationId);
        var userPk = UserPk(partitioner, userId);

        // Each side is checked-and-removed independently, on purpose: the forward row being absent
        // must not stop the reverse row from being deleted (and tombstoned), or a membership left
        // inconsistent by an earlier partial write — one row present, the other missing — would stay
        // half-orphaned forever the next time someone tried to clean it up.
        var removedMember = await members.DeleteIfExistsReturningAsync(orgPk, userId, ct).ConfigureAwait(false);
        var removedUserMembership = await userMemberships.DeleteIfExistsReturningAsync(userPk, organizationId, ct).ConfigureAwait(false);

        if (tombstones is not null)
        {
            if (removedMember is not null)
                await tombstones.WriteAsync("OrganizationMembers", orgPk, userId, ct).ConfigureAwait(false);
            if (removedUserMembership is not null)
                await tombstones.WriteAsync("UserMemberships", userPk, organizationId, ct).ConfigureAwait(false);
        }
    }

    private static OrganizationMembership Read(SqlRow row)
        => JsonSerializer.Deserialize(row.DataOrEmpty, SqlJsonContext.Default.OrganizationMembership)!;
}
