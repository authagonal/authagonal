using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Core.Services;
using Authagonal.AzureProvider.Entities;

namespace Authagonal.AzureProvider.Stores;

public sealed class TableUserProvisionStore(TableClient tableClient, EnvPartitioner partitioner, IChangeWriter? tombstoneWriter = null) : IUserProvisionStore
{
    public async Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(TableKey.ForUserId(userId));
        var results = new List<UserProvision>();
        await foreach (var entity in tableClient.QueryAsync<UserProvisionEntity>(
            e => e.PartitionKey == pk, cancellationToken: ct))
        {
            results.Add(entity.ToModel(partitioner));
        }
        return results;
    }

    public async Task StoreAsync(UserProvision provision, CancellationToken ct = default)
    {
        var entity = UserProvisionEntity.FromModel(provision);
        entity.PartitionKey = partitioner.PK(entity.PartitionKey);
        await tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
    }

    public Task RemoveAsync(string userId, string appId, CancellationToken ct = default) =>
        DeleteRowAsync(partitioner.PK(TableKey.ForUserId(userId)), appId, ct);

    private async Task DeleteRowAsync(string pk, string appId, CancellationToken ct)
    {
        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync("UserProvisions", pk, appId, ct);
        try
        {
            await tableClient.DeleteEntityAsync(pk, appId, cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone
        }
    }

    public async Task RemoveAllByUserAsync(string userId, CancellationToken ct = default)
    {
        // Tombstone-first (F24e): record the batch before deleting anything.
        var keys = new List<(string, string)>();
        foreach (var pk in new[] { partitioner.PK(TableKey.ForUserId(userId)), HoldPartition(userId) })
        {
            await foreach (var entity in tableClient.QueryAsync<UserProvisionEntity>(
                e => e.PartitionKey == pk, cancellationToken: ct))
            {
                keys.Add((entity.PartitionKey, entity.RowKey));
            }
        }

        if (tombstoneWriter is not null && keys.Count > 0)
            await tombstoneWriter.WriteBatchAsync("UserProvisions", keys, ct);

        foreach (var (kpk, krk) in keys)
        {
            try
            {
                await tableClient.DeleteEntityAsync(kpk, krk, cancellationToken: ct);
            }
            catch (RequestFailedException ex) when (ex.Status == 404) { }
        }
    }

    public async Task HoldAsync(ProvisionHold hold, CancellationToken ct = default)
    {
        var entity = new UserProvisionEntity
        {
            PartitionKey = HoldPartition(hold.UserId),
            RowKey = HoldKey(hold.AppId, hold.TransactionId),
            ProvisionedAt = hold.HeldAt,
            Settled = hold.Settled,
        };
        await tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
    }

    public async Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default)
    {
        var pk = HoldPartition(userId);
        var results = new List<ProvisionHold>();
        await foreach (var entity in tableClient.QueryAsync<UserProvisionEntity>(
            e => e.PartitionKey == pk, cancellationToken: ct))
        {
            var key = entity.RowKey;
            var at = key.LastIndexOf('|');
            results.Add(new ProvisionHold
            {
                UserId = userId,
                AppId = key[..at],
                TransactionId = key[(at + 1)..],
                HeldAt = entity.ProvisionedAt,
                Settled = entity.Settled == true,
            });
        }
        return results;
    }

    public Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default) =>
        DeleteRowAsync(HoldPartition(userId), HoldKey(appId, transactionId), ct);

    // Holds have a partition of their own per user. A server that knows no holds reads every row of the user's
    // partition as a provision record, and would skip the app a hold names.
    private string HoldPartition(string userId) => partitioner.PK("~hold|" + TableKey.ForUserId(userId));

    private static string HoldKey(string appId, string transactionId) => $"{appId}|{transactionId}";
}
