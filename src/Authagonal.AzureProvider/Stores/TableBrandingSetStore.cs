using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.AzureProvider.Entities;

namespace Authagonal.AzureProvider.Stores;

public sealed class TableBrandingSetStore(TableClient brandingSetsTable, EnvPartitioner partitioner, IChangeWriter? tombstoneWriter = null) : IBrandingSetStore
{
    public async Task<BrandingSet?> GetAsync(string name, CancellationToken ct = default)
    {
        if (!BrandingSet.IsValidName(name)) return null;

        try
        {
            var response = await brandingSetsTable.GetEntityAsync<BrandingSetEntity>(
                partitioner.PK(BrandingSetEntity.BrandingSetPartition), name, cancellationToken: ct);
            return response.Value.ToModel();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<BrandingSet>> ListAsync(CancellationToken ct = default)
    {
        var pk = partitioner.PK(BrandingSetEntity.BrandingSetPartition);
        var sets = new List<BrandingSet>();
        await foreach (var entity in brandingSetsTable.QueryAsync<BrandingSetEntity>(
            e => e.PartitionKey == pk,
            cancellationToken: ct))
        {
            sets.Add(entity.ToModel());
        }
        return sets;
    }

    public async Task<bool> CreateAsync(BrandingSet set, CancellationToken ct = default)
    {
        var entity = BrandingSetEntity.FromModel(set);
        entity.PartitionKey = partitioner.PK(entity.PartitionKey);
        try
        {
            await brandingSetsTable.AddEntityAsync(entity, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            return false;
        }
        await LogUpsertAsync(entity, ct);
        return true;
    }

    public async Task UpdateAsync(BrandingSet set, CancellationToken ct = default)
    {
        var entity = BrandingSetEntity.FromModel(set);
        entity.PartitionKey = partitioner.PK(entity.PartitionKey);
        await brandingSetsTable.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
        await LogUpsertAsync(entity, ct);
    }

    // Writes over the delete the change log holds for a name that is made again. Restore applies deletes last.
    private async Task LogUpsertAsync(BrandingSetEntity entity, CancellationToken ct)
    {
        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteUpsertAsync("BrandingSets", entity.PartitionKey, entity.RowKey, ct);
    }

    public async Task DeleteAsync(string name, CancellationToken ct = default)
    {
        if (!BrandingSet.IsValidName(name)) return;

        var pk = partitioner.PK(BrandingSetEntity.BrandingSetPartition);
        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync("BrandingSets", pk, name, ct);
        try
        {
            await brandingSetsTable.DeleteEntityAsync(pk, name, cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }
}
