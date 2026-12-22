using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Core.Services;
using Authagonal.AzureProvider.Entities;

namespace Authagonal.AzureProvider.Stores;

public sealed class TableScimGroupStore(
    TableClient scimGroupsTable,
    TableClient scimGroupExternalIdsTable,
    EnvPartitioner partitioner,
    IChangeWriter? tombstoneWriter = null) : IScimGroupStore
{
    public async Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default)
    {
        try
        {
            var response = await scimGroupsTable.GetEntityAsync<TableEntity>(
                partitioner.PK(groupId), ScimGroupEntity.GroupRowKey, cancellationToken: ct);
            return ScimGroupEntity.FromTableEntity(response.Value).ToModel(partitioner);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<ScimGroup?> FindByExternalIdAsync(string organizationId, string externalId, CancellationToken ct = default)
    {
        try
        {
            var indexEntity = await scimGroupExternalIdsTable.GetEntityAsync<ScimGroupExternalIdEntity>(
                partitioner.PK($"{organizationId}|{externalId}"), ScimGroupEntity.GroupLookupRowKey, cancellationToken: ct);
            return await GetAsync(indexEntity.Value.GroupId, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<ScimGroup>> GetGroupsByUserIdAsync(string userId, CancellationToken ct = default)
    {
        var groups = new List<ScimGroup>();
        var range = partitioner.RangeForEnv();
        var query = range is null
            ? scimGroupsTable.QueryAsync<TableEntity>(
                e => e.RowKey == ScimGroupEntity.GroupRowKey, cancellationToken: ct)
            : scimGroupsTable.QueryAsync<TableEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == ScimGroupEntity.GroupRowKey,
                cancellationToken: ct);

        await foreach (var entity in query)
        {
            var group = ScimGroupEntity.FromTableEntity(entity).ToModel(partitioner);
            if (group.MemberUserIds.Contains(userId))
            {
                groups.Add(group);
            }
        }

        return groups;
    }

    public async Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(
        string? organizationId, int startIndex, int count, CancellationToken ct = default)
    {
        var allGroups = new List<ScimGroup>();
        var range = partitioner.RangeForEnv();
        var query = range is null
            ? scimGroupsTable.QueryAsync<TableEntity>(
                e => e.RowKey == ScimGroupEntity.GroupRowKey, cancellationToken: ct)
            : scimGroupsTable.QueryAsync<TableEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == ScimGroupEntity.GroupRowKey,
                cancellationToken: ct);

        await foreach (var entity in query)
        {
            var group = ScimGroupEntity.FromTableEntity(entity).ToModel(partitioner);
            if (organizationId is null || string.Equals(group.OrganizationId, organizationId, StringComparison.Ordinal))
            {
                allGroups.Add(group);
            }
        }

        var totalCount = allGroups.Count;
        var paged = allGroups
            .OrderBy(g => g.CreatedAt)
            .Skip(startIndex - 1)
            .Take(count)
            .ToList();

        return (paged, totalCount);
    }

    public async Task CreateAsync(ScimGroup group, CancellationToken ct = default)
    {
        var entity = ScimGroupEntity.FromModel(group);
        entity.PartitionKey = partitioner.PK(entity.PartitionKey);
        await scimGroupsTable.AddEntityAsync(entity.ToTableEntity(), ct);

        if (!string.IsNullOrEmpty(group.ExternalId) && !string.IsNullOrEmpty(group.OrganizationId))
        {
            var indexEntity = ScimGroupEntity.CreateExternalIdIndex(group.OrganizationId, group.ExternalId, group.Id);
            indexEntity.PartitionKey = partitioner.PK(indexEntity.PartitionKey);
            await scimGroupExternalIdsTable.UpsertEntityAsync(indexEntity, TableUpdateMode.Replace, ct);
        }
    }

    public async Task UpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        // Fetch existing to check if externalId changed
        if (await FindEntityAsync(group.Id, ct) is not { } existing)
        {
            await CreateAsync(group, ct);
            return;
        }

        await scimGroupsTable.UpsertEntityAsync(ToEntity(group).ToTableEntity(), TableUpdateMode.Replace, ct);
        await ReindexAsync(existing, group, ct);
    }

    public async Task<bool> TryUpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        if (await FindEntityAsync(group.Id, ct) is not { } existing || existing.ETag.ToString() != group.ConcurrencyToken)
            return false;

        try
        {
            var response = await scimGroupsTable.UpdateEntityAsync(ToEntity(group).ToTableEntity(), existing.ETag, TableUpdateMode.Replace, ct);
            group.ConcurrencyToken = response.Headers.ETag?.ToString();
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            // The SDK makes a write whose answer it lost again, and that one finds the row the first one wrote.
            if (await FindEntityAsync(group.Id, ct) is not { } now || !now.ToModel(partitioner).IsSameWriteAs(group))
                return false;
            group.ConcurrencyToken = now.ETag.ToString();
        }

        await ReindexAsync(existing, group, ct);
        return true;
    }

    private async Task<ScimGroupEntity?> FindEntityAsync(string groupId, CancellationToken ct)
    {
        var found = await scimGroupsTable.GetEntityIfExistsAsync<TableEntity>(
            partitioner.PK(groupId), ScimGroupEntity.GroupRowKey, cancellationToken: ct);
        return found.HasValue ? ScimGroupEntity.FromTableEntity(found.Value!) : null;
    }

    private ScimGroupEntity ToEntity(ScimGroup group)
    {
        var entity = ScimGroupEntity.FromModel(group);
        entity.PartitionKey = partitioner.PK(entity.PartitionKey);
        return entity;
    }

    private async Task ReindexAsync(ScimGroupEntity old, ScimGroup group, CancellationToken ct)
    {
        // Update external ID index if changed
        if (!string.IsNullOrEmpty(old.ExternalId) && !string.IsNullOrEmpty(old.OrganizationId))
        {
            if (!string.Equals(old.ExternalId, group.ExternalId, StringComparison.Ordinal) ||
                !string.Equals(old.OrganizationId, group.OrganizationId, StringComparison.Ordinal))
            {
                var oldIndexPk = partitioner.PK($"{old.OrganizationId}|{old.ExternalId}");
                if (tombstoneWriter is not null)
                    await tombstoneWriter.WriteAsync("ScimGroupExternalIds", oldIndexPk, ScimGroupEntity.GroupLookupRowKey, ct);
                try
                {
                    await scimGroupExternalIdsTable.DeleteEntityAsync(
                        oldIndexPk, ScimGroupEntity.GroupLookupRowKey, cancellationToken: ct);
                }
                catch (RequestFailedException ex) when (ex.Status == 404) { }
            }
        }

        if (!string.IsNullOrEmpty(group.ExternalId) && !string.IsNullOrEmpty(group.OrganizationId))
        {
            var indexEntity = ScimGroupEntity.CreateExternalIdIndex(group.OrganizationId, group.ExternalId, group.Id);
            indexEntity.PartitionKey = partitioner.PK(indexEntity.PartitionKey);
            await scimGroupExternalIdsTable.UpsertEntityAsync(indexEntity, TableUpdateMode.Replace, ct);
        }
    }

    public async Task DeleteAsync(string groupId, CancellationToken ct = default)
    {
        var groupPk = partitioner.PK(groupId);
        try
        {
            var existing = await scimGroupsTable.GetEntityAsync<TableEntity>(
                groupPk, ScimGroupEntity.GroupRowKey, cancellationToken: ct);

            var group = ScimGroupEntity.FromTableEntity(existing.Value).ToModel(partitioner);

            // Tombstone-first (F24e): record both deletes before removing anything.
            if (tombstoneWriter is not null)
                await tombstoneWriter.WriteAsync("ScimGroups", groupPk, ScimGroupEntity.GroupRowKey, ct);

            // Remove external ID index
            if (!string.IsNullOrEmpty(group.ExternalId) && !string.IsNullOrEmpty(group.OrganizationId))
            {
                var indexPk = partitioner.PK($"{group.OrganizationId}|{group.ExternalId}");
                if (tombstoneWriter is not null)
                    await tombstoneWriter.WriteAsync("ScimGroupExternalIds", indexPk, ScimGroupEntity.GroupLookupRowKey, ct);
                try
                {
                    await scimGroupExternalIdsTable.DeleteEntityAsync(
                        indexPk, ScimGroupEntity.GroupLookupRowKey, cancellationToken: ct);
                }
                catch (RequestFailedException ex) when (ex.Status == 404) { }
            }

            // Delete the group
            await scimGroupsTable.DeleteEntityAsync(groupPk, ScimGroupEntity.GroupRowKey, cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }
    }
}
