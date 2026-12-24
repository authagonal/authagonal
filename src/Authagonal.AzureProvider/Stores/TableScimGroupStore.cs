using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Core.Services;
using Authagonal.AzureProvider.Entities;

namespace Authagonal.AzureProvider.Stores;

public sealed class TableScimGroupStore(
    TableClient scimGroupsTable,
    TableClient scimGroupExternalIdsTable,
    EnvPartitioner partitioner,
    IChangeWriter? tombstoneWriter = null,
    ILogger<TableScimGroupStore>? logger = null) : IScimGroupStore
{
    public async Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default)
    {
        try
        {
            var response = await scimGroupsTable.GetEntityAsync<TableEntity>(
                partitioner.PK(groupId), ScimGroupEntity.GroupRowKey, cancellationToken: ct);
            return await ReadAsync(ScimGroupEntity.FromTableEntity(response.Value), ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private static StoreItemTooLargeException TooLarge(RequestFailedException ex) => new(
        "Azure Table Storage holds at most 64 KiB in one property and 1 MiB in one group.", ex);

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
            var found = ScimGroupEntity.FromTableEntity(entity);
            if (found.ToModel(partitioner).MemberUserIds.Contains(userId) && await ReadAsync(found, ct) is { } group)
            {
                groups.Add(group);
            }
        }

        return groups;
    }

    public async Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(
        string? organizationId, int startIndex, int count, CancellationToken ct = default)
    {
        var allGroups = new List<(ScimGroupEntity Entity, ScimGroup Group)>();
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
            var found = ScimGroupEntity.FromTableEntity(entity);
            var group = found.ToModel(partitioner);
            if (organizationId is null || string.Equals(group.OrganizationId, organizationId, StringComparison.Ordinal))
            {
                allGroups.Add((found, group));
            }
        }

        var totalCount = allGroups.Count;
        // Only those on the page need what they keep in other rows.
        var paged = new List<ScimGroup>();
        foreach (var (entity, _) in allGroups.OrderBy(g => g.Group.CreatedAt).Skip(startIndex - 1).Take(count))
            if (await ReadAsync(entity, ct) is { } group)
                paged.Add(group);

        return (paged, totalCount);
    }

    public async Task CreateAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        var entity = ToEntity(group);
        await PutMarkAsync(entity.MoveMarkOut(), ct);
        try
        {
            await scimGroupsTable.AddEntityAsync(entity.ToTableEntity(), ct);
        }
        catch (RequestFailedException ex) when (TableErrors.IsTooLarge(ex))
        {
            await DeleteMarkAsync(entity, ct);
            throw TooLarge(ex);
        }

        if (!string.IsNullOrEmpty(group.ExternalId) && !string.IsNullOrEmpty(group.OrganizationId))
        {
            var indexEntity = ScimGroupEntity.CreateExternalIdIndex(group.OrganizationId, group.ExternalId, group.Id);
            indexEntity.PartitionKey = partitioner.PK(indexEntity.PartitionKey);
            await scimGroupExternalIdsTable.UpsertEntityAsync(indexEntity, TableUpdateMode.Replace, ct);
        }
    }

    public async Task UpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        if (!await TryReplaceAsync(group, ct))
            await CreateAsync(group, ct);
    }

    public async Task<bool> TryReplaceAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        // The last writer wins here, but only over a group that is still there: written only while the row is
        // the one just read, so a delete in between leaves nothing to write over. Losing that is another write
        // landing, so going round again follows somebody's progress.
        while (await FindEntityAsync(group.Id, ct) is { } existing)
        {
            if (await PutOverAsync(group, existing, ct))
                return true;
        }

        return false;
    }

    public async Task<bool> TryUpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        return await FindEntityAsync(group.Id, ct) is { } existing
            && existing.ETag.ToString() == group.ConcurrencyToken
            && await PutOverAsync(group, existing, ct);
    }

    /// <summary>Replaces the row just read, and nothing else: false when it has changed or gone since.</summary>
    private async Task<bool> PutOverAsync(ScimGroup group, ScimGroupEntity existing, CancellationToken ct)
    {
        var entity = ToEntity(group);
        // Every mark row there is before this write adds its own: the one being replaced, and any left behind.
        var earlier = await MarkRowKeysAsync(entity.PartitionKey, ct);
        await PutMarkAsync(entity.MoveMarkOut(), ct);
        try
        {
            var response = await scimGroupsTable.UpdateEntityAsync(entity.ToTableEntity(), existing.ETag, TableUpdateMode.Replace, ct);
            group.ConcurrencyToken = response.Headers.ETag?.ToString();
        }
        catch (RequestFailedException ex) when (TableErrors.IsTooLarge(ex))
        {
            await DeleteMarkAsync(entity, ct);
            throw TooLarge(ex);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            // The SDK makes a write whose answer it lost again, and that one finds the row the first one wrote.
            // A mark's name is new with each write, so a row that names this one's is this write, whatever it says.
            if (await FindEntityAsync(group.Id, ct) is not { } now
                || !(entity.MarkName is not null && now.MarkName == entity.MarkName
                    || now.ToModel(partitioner).IsSameWriteAs(group)))
            {
                // Refused, so no row names these. A write that threw otherwise keeps them: it may have landed.
                await DeleteMarkAsync(entity, ct);
                return false;
            }
            group.ConcurrencyToken = now.ETag.ToString();
        }

        // This write replaced the row it read, so none of those is named now, and a write still under way that
        // put one of them there was made over an older row and will be refused.
        await DeleteMarkRowsAsync(entity.PartitionKey, earlier, ct);
        await ReindexAsync(existing, group, ct);
        return true;
    }

    private async Task<ScimGroupEntity?> FindEntityAsync(string groupId, CancellationToken ct)
    {
        var found = await scimGroupsTable.GetEntityIfExistsAsync<TableEntity>(
            partitioner.PK(groupId), ScimGroupEntity.GroupRowKey, cancellationToken: ct);
        return found.HasValue ? ScimGroupEntity.FromTableEntity(found.Value!) : null;
    }

    private async Task PutMarkAsync(IReadOnlyList<TableEntity> rows, CancellationToken ct)
    {
        foreach (var row in rows)
            await scimGroupsTable.UpsertEntityAsync(row, TableUpdateMode.Replace, ct);
    }

    /// <summary>Removes the rows a row's mark was in. One left behind is named by nothing.</summary>
    private Task DeleteMarkAsync(ScimGroupEntity entity, CancellationToken ct)
        => DeleteMarkRowsAsync(
            entity.PartitionKey,
            Enumerable.Range(0, entity.MarkRows).Select(i => ScimGroupEntity.MarkRowKey(entity.MarkName!, i)),
            ct);

    /// <summary>The row keys of every mark row in a group's partition, named or not.</summary>
    private async Task<List<string>> MarkRowKeysAsync(string partitionKey, CancellationToken ct)
    {
        var keys = new List<string>();
        // '}' follows '|', so this is every row key that begins "mark|".
        await foreach (var row in scimGroupsTable.QueryAsync<TableEntity>(
                           e => e.PartitionKey == partitionKey
                                && e.RowKey.CompareTo("mark|") >= 0 && e.RowKey.CompareTo("mark}") < 0,
                           select: ["PartitionKey", "RowKey"], cancellationToken: ct))
            keys.Add(row.RowKey);
        return keys;
    }

    private async Task DeleteMarkRowsAsync(string partitionKey, IEnumerable<string> rowKeys, CancellationToken ct)
    {
        foreach (var rowKey in rowKeys)
        {
            if (tombstoneWriter is not null)
                await tombstoneWriter.WriteAsync("ScimGroups", partitionKey, rowKey, ct);
            // The SDK answers a row already gone with a 404 response rather than an exception.
            await scimGroupsTable.DeleteEntityAsync(partitionKey, rowKey, cancellationToken: ct);
        }
    }

    /// <summary>The group a row holds, with the mark it keeps in other rows.</summary>
    private async Task<ScimGroup?> ReadAsync(ScimGroupEntity entity, CancellationToken ct)
    {
        while (true)
        {
            if (entity.MarkName is not { } name)
                return entity.ToModel(partitioner);

            var json = new System.Text.StringBuilder();
            var whole = true;
            for (var i = 0; whole && i < entity.MarkRows; i++)
            {
                var row = await scimGroupsTable.GetEntityIfExistsAsync<TableEntity>(
                    entity.PartitionKey, ScimGroupEntity.MarkRowKey(name, i), cancellationToken: ct);
                if (row.HasValue)
                    json.Append(ScimGroupEntity.ReadMarkRow(row.Value!));
                else
                    whole = false;
            }

            if (whole)
            {
                entity.UnconfirmedJson = json.ToString();
                return entity.ToModel(partitioner);
            }

            // Somebody has written or deleted the group since this row was read, and removed what it names.
            var now = await scimGroupsTable.GetEntityIfExistsAsync<TableEntity>(
                entity.PartitionKey, ScimGroupEntity.GroupRowKey, cancellationToken: ct);
            if (!now.HasValue)
                return null;
            entity = ScimGroupEntity.FromTableEntity(now.Value!);
            // Still named, so nobody removed them: they are gone, as from a live backup that copied this row and
            // not its mark's. The group is read with no unconfirmed change, and its next write replaces the row.
            if (entity.MarkName == name)
            {
                logger?.LogWarning("SCIM group {GroupId} has lost part of its unconfirmed change and is read without it",
                    partitioner.Strip(entity.PartitionKey));
                return entity.ToModel(partitioner);
            }
        }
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
            await DeleteMarkRowsAsync(groupPk, await MarkRowKeysAsync(groupPk, ct), ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }
    }
}
