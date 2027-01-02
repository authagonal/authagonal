using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Core.Services;
using Authagonal.AzureProvider.Entities;

namespace Authagonal.AzureProvider.Stores;

public sealed class TableOrganizationMembershipStore(
    TableClient organizationMembersTable,
    TableClient userMembershipsTable,
    EnvPartitioner partitioner,
    IChangeWriter? changeWriter = null) : IOrganizationMembershipStore
{
    public async Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default)
    {
        try
        {
            var response = await organizationMembersTable.GetEntityAsync<OrganizationMembershipEntity>(
                partitioner.PK(OrganizationMembershipEntity.OrgPartition(organizationId)), TableKey.ForUserId(userId), cancellationToken: ct);
            return response.Value.ToModel();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(OrganizationMembershipEntity.UserPartition(userId));
        var results = new List<OrganizationMembership>();
        await foreach (var entity in userMembershipsTable.QueryAsync<OrganizationMembershipEntity>(
            e => e.PartitionKey == pk, cancellationToken: ct))
        {
            results.Add(entity.ToModel());
        }
        return results;
    }

    public async Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(OrganizationMembershipEntity.OrgPartition(organizationId));
        var results = new List<OrganizationMembership>();
        await foreach (var entity in organizationMembersTable.QueryAsync<OrganizationMembershipEntity>(
            e => e.PartitionKey == pk, cancellationToken: ct))
        {
            results.Add(entity.ToModel());
        }
        return results;
    }

    /// <summary>
    /// Server-side keyset page over the org-partitioned table: <c>PartitionKey eq pk and RowKey gt
    /// after</c> (RowKey = user id), reading at most one row past the page.
    /// </summary>
    public async Task<OrganizationMembershipPage> ListByOrganizationPageAsync(
        string organizationId, string? cursor, int limit, CancellationToken ct = default)
    {
        var after = KeysetCursor.Decode(cursor);
        var afterKey = after is null ? null : TableKey.ForUserId(after);
        // A user id is a row key here, as TableKey writes it, so this listing never issued a cursor whose key is longer
        // than one.
        if (afterKey is { Length: > TableOrganizationStore.MaxKeyLength })
            throw new ArgumentException(KeysetCursor.MalformedMessage, nameof(cursor));
        var take = KeysetCursor.ClampLimit(limit);
        var pk = partitioner.PK(OrganizationMembershipEntity.OrgPartition(organizationId));

        var filter = afterKey is null
            ? TableClient.CreateQueryFilter($"PartitionKey eq {pk}")
            : TableClient.CreateQueryFilter($"PartitionKey eq {pk} and RowKey gt {afterKey}");

        var window = new List<OrganizationMembership>(take + 1);
        await foreach (var entity in organizationMembersTable.QueryAsync<OrganizationMembershipEntity>(
            filter, maxPerPage: take + 1, cancellationToken: ct))
        {
            window.Add(entity.ToModel());
            if (window.Count > take) break;
        }

        var (items, next) = KeysetCursor.Page(window, m => m.UserId, take);
        return new OrganizationMembershipPage(items, next);
    }

    public async Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
    {
        var orgRow = OrganizationMembershipEntity.FromModelForOrganization(membership);
        orgRow.PartitionKey = partitioner.PK(orgRow.PartitionKey);
        await organizationMembersTable.UpsertEntityAsync(orgRow, TableUpdateMode.Replace, ct);
        if (changeWriter is not null)
            await changeWriter.WriteUpsertAsync("OrganizationMembers", orgRow.PartitionKey, orgRow.RowKey, ct);

        await WriteUserRowAsync(membership, ct);
    }

    public async Task<bool> ReplaceIfUnchangedAsync(
        OrganizationMembership? expected, OrganizationMembership membership, CancellationToken ct = default)
    {
        var orgRow = OrganizationMembershipEntity.FromModelForOrganization(membership);
        orgRow.PartitionKey = partitioner.PK(orgRow.PartitionKey);

        // The forward row is the membership, so it carries the condition; the other follows it.
        var refused = false;
        try
        {
            if (expected is null)
            {
                await organizationMembersTable.AddEntityAsync(orgRow, ct);
            }
            else
            {
                OrganizationMembershipEntity stored = await organizationMembersTable
                    .GetEntityAsync<OrganizationMembershipEntity>(orgRow.PartitionKey, orgRow.RowKey, cancellationToken: ct);
                if (stored.ToModel().IsSameRowAs(expected))
                    await organizationMembersTable.UpdateEntityAsync(orgRow, stored.ETag, TableUpdateMode.Replace, ct);
                else
                    refused = true;
            }
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
        {
            refused = true;
        }
        // The SDK makes a write whose answer it lost again, and that one finds the row the first one wrote, which
        // the other row and the change log have still to follow.
        if (refused && (await GetAsync(membership.OrganizationId, membership.UserId, ct))?.IsSameRowAs(membership) != true)
            return false;
        if (changeWriter is not null)
            await changeWriter.WriteUpsertAsync("OrganizationMembers", orgRow.PartitionKey, orgRow.RowKey, ct);

        return await WriteUserRowAsync(membership, ct);
    }

    /// <summary>
    /// Writes the row under the person, after the forward row. The two are not one write, and the forward row is the
    /// membership: where a delete has taken it in between, the row just written is taken back and this answers false.
    /// </summary>
    private async Task<bool> WriteUserRowAsync(OrganizationMembership membership, CancellationToken ct)
    {
        var userRow = OrganizationMembershipEntity.FromModelForUser(membership);
        userRow.PartitionKey = partitioner.PK(userRow.PartitionKey);
        await userMembershipsTable.UpsertEntityAsync(userRow, TableUpdateMode.Replace, ct);
        if (changeWriter is not null)
            await changeWriter.WriteUpsertAsync("UserMemberships", userRow.PartitionKey, userRow.RowKey, ct);

        // Not on the caller's token: the row is written, and nothing else would take it back.
        if (await GetAsync(membership.OrganizationId, membership.UserId, CancellationToken.None) is not null)
            return true;

        await DeleteRowIfPresentAsync(
            userMembershipsTable, "UserMemberships", userRow.PartitionKey, userRow.RowKey, CancellationToken.None,
            membership);
        return false;
    }

    public async Task<bool> SetGroupRolesAsync(
        string organizationId, string userId, IReadOnlyList<string> groupRoles, DateTimeOffset updatedAt,
        CancellationToken ct = default)
    {
        var packed = OrganizationMembershipEntity.Pack([.. groupRoles]);
        var orgPk = partitioner.PK(OrganizationMembershipEntity.OrgPartition(organizationId));
        var userPk = partitioner.PK(OrganizationMembershipEntity.UserPartition(userId));

        // The forward row is the membership, and what a refresh compares: written last, so that one sent again after
        // half a write still finds it wrong and repairs both. Each row is changed from what it holds itself.
        await SetAsync(userMembershipsTable, "UserMemberships", userPk, organizationId);
        return await SetAsync(organizationMembersTable, "OrganizationMembers", orgPk, TableKey.ForUserId(userId));

        async Task<bool> SetAsync(TableClient table, string logicalTable, string pk, string rk)
        {
            while (true)
            {
                try
                {
                    // Replaced rather than merged, because a merge cannot take a value away.
                    OrganizationMembershipEntity row = await table.GetEntityAsync<OrganizationMembershipEntity>(pk, rk, cancellationToken: ct);
                    row.GroupRolesJson = packed;
                    row.UpdatedAt = updatedAt;
                    await table.UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace, ct);
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    return false;
                }
                catch (RequestFailedException ex) when (ex.Status == 412)
                {
                    // Another write landed, so going round again always follows somebody's progress.
                    continue;
                }

                if (changeWriter is not null)
                    await changeWriter.WriteUpsertAsync(logicalTable, pk, rk, ct);
                return true;
            }
        }
    }

    public async Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default)
    {
        var orgPk = partitioner.PK(OrganizationMembershipEntity.OrgPartition(organizationId));
        var userPk = partitioner.PK(OrganizationMembershipEntity.UserPartition(userId));

        // Each row is handled independently of the other's presence (F18) — an orphan left by an
        // earlier partial write must still be cleaned up on its own side — but R9: a row that never
        // existed gets neither a delete attempt nor a tombstone. That decision has to be made from an
        // existence check made BEFORE the tombstone, not from the delete's own 404, or a row that
        // does exist would have its data removed before the crash-safe (F24e) tombstone-first record
        // of that removal.
        await DeleteRowIfPresentAsync(organizationMembersTable, "OrganizationMembers", orgPk, TableKey.ForUserId(userId), ct);
        await DeleteRowIfPresentAsync(userMembershipsTable, "UserMemberships", userPk, organizationId, ct);
    }

    // How often a take-back goes round while other writes keep moving the row's ETag.
    private const int TakeBackAttempts = 5;

    /// <param name="takenBack">
    /// Where given, the caller wrote this membership's row under the person, recorded that, and then found the
    /// membership gone. The row goes only while it is still that membership's and the membership is still gone, so
    /// somebody added again in between keeps their row. Another write can move its ETag meanwhile, as
    /// <see cref="SetGroupRolesAsync"/> does, and it is then read again. A row already gone is recorded as deleted again.
    /// </param>
    private async Task DeleteRowIfPresentAsync(
        TableClient table, string logicalTable, string pk, string rk, CancellationToken ct,
        OrganizationMembership? takenBack = null)
    {
        for (var attempt = 1; attempt <= TakeBackAttempts; attempt++)
        {
            ETag only = default;
            try
            {
                OrganizationMembershipEntity row =
                    await table.GetEntityAsync<OrganizationMembershipEntity>(pk, rk, cancellationToken: ct);
                if (takenBack is not null)
                {
                    if (row.JoinedAt != takenBack.JoinedAt
                        || await GetAsync(takenBack.OrganizationId, takenBack.UserId, ct) is not null)
                        return;
                    only = row.ETag;
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // The delete that took a row written here may have recorded itself before the write was recorded.
                if (takenBack is not null && changeWriter is not null)
                {
                    await changeWriter.WriteAsync(logicalTable, pk, rk, ct);
                    // An add since that read may have recorded itself first, and the last record for a key is the one
                    // that counts.
                    if (await RowExistsAsync())
                        await changeWriter.WriteUpsertAsync(logicalTable, pk, rk, ct);
                }
                return; // Nothing there — nothing to delete.
            }

            // Tombstone-first (F24e): record the delete before removing the row.
            if (changeWriter is not null)
                await changeWriter.WriteAsync(logicalTable, pk, rk, ct);

            try
            {
                await table.DeleteEntityAsync(pk, rk, only, ct);
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 412)
            {
                // Written since it was read: the record has to say what is there now. A row already gone keeps the
                // delete recorded above, and going round again records it after any upsert that came between.
                if (changeWriter is not null && await RowExistsAsync())
                    await changeWriter.WriteUpsertAsync(logicalTable, pk, rk, ct);
            }
        }

        async Task<bool> RowExistsAsync() =>
            (await table.GetEntityIfExistsAsync<TableEntity>(pk, rk, select: ["PartitionKey"], cancellationToken: ct)).HasValue;
    }
}
