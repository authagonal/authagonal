using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AzureProvider.Stores;

/// <summary>
/// Azure Table <see cref="IOwedCompensationStore"/>, in a table of its own (<c>OwedCompensations</c>).
/// PartitionKey = "owed", RowKey = <see cref="OwedCompensation.KeyFor"/>, so listing is one partition query.
/// </summary>
public sealed class TableOwedCompensationStore(TableClient tableClient, EnvPartitioner partitioner, IChangeWriter? tombstoneWriter = null)
    : IOwedCompensationStore
{
    private const string TableName = "OwedCompensations";

    public async Task RecordAsync(OwedCompensation owed, CancellationToken ct = default)
    {
        var entity = new TableEntity(partitioner.PK(OwedCompensation.Partition), OwedCompensation.KeyFor(owed.UserId, owed.AppId))
        {
            [nameof(OwedCompensation.UserId)] = owed.UserId,
            [nameof(OwedCompensation.AppId)] = owed.AppId,
            [nameof(OwedCompensation.OwedSince)] = owed.OwedSince,
            [nameof(OwedCompensation.Attempts)] = owed.Attempts,
            [nameof(OwedCompensation.NextAttemptAt)] = owed.NextAttemptAt,
        };
        // Optional fields are written only when set: a property that is absent reads back as null.
        if (owed.TransactionId is not null) entity[nameof(OwedCompensation.TransactionId)] = owed.TransactionId;
        if (owed.LastError is not null) entity[nameof(OwedCompensation.LastError)] = owed.LastError;
        await tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OwedCompensation>> ListAsync(CancellationToken ct = default)
    {
        var pk = partitioner.PK(OwedCompensation.Partition);
        var results = new List<OwedCompensation>();
        await foreach (var e in tableClient.QueryAsync<TableEntity>(
            e => e.PartitionKey == pk, cancellationToken: ct).ConfigureAwait(false))
        {
            results.Add(new OwedCompensation
            {
                UserId = e.GetString(nameof(OwedCompensation.UserId)) ?? string.Empty,
                AppId = e.GetString(nameof(OwedCompensation.AppId)) ?? string.Empty,
                TransactionId = e.GetString(nameof(OwedCompensation.TransactionId)),
                OwedSince = e.GetDateTimeOffset(nameof(OwedCompensation.OwedSince)) ?? default,
                Attempts = e.GetInt32(nameof(OwedCompensation.Attempts)) ?? 0,
                NextAttemptAt = e.GetDateTimeOffset(nameof(OwedCompensation.NextAttemptAt)) ?? default,
                LastError = e.GetString(nameof(OwedCompensation.LastError)),
            });
        }
        return results;
    }

    public async Task RemoveAsync(string userId, string appId, CancellationToken ct = default)
    {
        // Tombstone first, as TableUserProvisionStore does: a delete the change log never saw is resurrected
        // by the next incremental restore.
        var pk = partitioner.PK(OwedCompensation.Partition);
        var rk = OwedCompensation.KeyFor(userId, appId);
        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync(TableName, pk, rk, ct).ConfigureAwait(false);
        try
        {
            await tableClient.DeleteEntityAsync(pk, rk, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone.
        }
    }
}
