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
        var entity = EntityFor(owed);
        await tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
        await LogUpsertAsync(entity, ct).ConfigureAwait(false);
    }

    // The change log carries the write, not just deletes: a restore applies the tombstones of its window
    // unconditionally, and only a later upsert row for the same key (last op wins) keeps a debt recorded
    // after a clear of that key.
    private Task LogUpsertAsync(TableEntity entity, CancellationToken ct)
        => tombstoneWriter?.WriteUpsertAsync(TableName, entity.PartitionKey, entity.RowKey, ct) ?? Task.CompletedTask;

    private TableEntity EntityFor(OwedCompensation owed)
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
        return entity;
    }

    private async Task<TableEntity?> ReadIfUnchangedAsync(OwedCompensation expected, CancellationToken ct)
    {
        var response = await tableClient.GetEntityIfExistsAsync<TableEntity>(
            partitioner.PK(OwedCompensation.Partition), OwedCompensation.KeyFor(expected.UserId, expected.AppId),
            cancellationToken: ct).ConfigureAwait(false);
        if (!response.HasValue) return null;
        var e = response.Value!;
        var since = e.GetDateTimeOffset(nameof(OwedCompensation.OwedSince)) ?? default;
        return e.GetString(nameof(OwedCompensation.TransactionId)) == expected.TransactionId && since == expected.OwedSince
            ? e : null;
    }

    /// <remarks>Compares and writes under the row's ETag: a debt recorded between the read and the write
    /// fails the write.</remarks>
    public async Task<bool> ReplaceIfUnchangedAsync(OwedCompensation expected, OwedCompensation replacement, CancellationToken ct = default)
    {
        var current = await ReadIfUnchangedAsync(expected, ct).ConfigureAwait(false);
        if (current is null) return false;
        try
        {
            var entity = EntityFor(replacement);
            await tableClient.UpdateEntityAsync(entity, current.ETag, TableUpdateMode.Replace, ct).ConfigureAwait(false);
            await LogUpsertAsync(entity, ct).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return false;
        }
    }

    /// <remarks>Compares and deletes under the row's ETag: a debt recorded between the read and the delete
    /// fails the delete.</remarks>
    public async Task<bool> RemoveIfUnchangedAsync(OwedCompensation expected, CancellationToken ct = default)
    {
        var current = await ReadIfUnchangedAsync(expected, ct).ConfigureAwait(false);
        if (current is null) return false;
        try
        {
            var response = await tableClient.DeleteEntityAsync(current.PartitionKey, current.RowKey, current.ETag, ct)
                .ConfigureAwait(false);
            // The client does not throw for a row that is not there.
            if (response.Status == 404) return false;
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return false;
        }

        // Logged after the delete, the reverse of an unconditional delete, so that a delete that does not happen
        // never hides a newer debt in the log. A stop between the two brings an old debt back in a restore,
        // which the retrier checks against the provision record before it acts; the other order loses a debt for
        // good. The row is gone, so none of this is on the caller's token.
        if (tombstoneWriter is not null)
        {
            await tombstoneWriter.WriteAsync(TableName, current.PartitionKey, current.RowKey, CancellationToken.None)
                .ConfigureAwait(false);
            // A debt recorded since the delete may have logged itself before the tombstone, which replaced its
            // entry (the log keeps one for a key): logged as written again, or a restore would delete it.
            var newer = await tableClient.GetEntityIfExistsAsync<TableEntity>(
                current.PartitionKey, current.RowKey, select: ["RowKey"], cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            if (newer.HasValue)
                await LogUpsertAsync(current, CancellationToken.None).ConfigureAwait(false);
        }
        return true;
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
        // by the next incremental restore. Only a row that exists is tombstoned: the orchestrator clears the
        // key before every confirm, and a tombstone for a debt that was never there would, in a restore, delete
        // a debt recorded just after it.
        var pk = partitioner.PK(OwedCompensation.Partition);
        var rk = OwedCompensation.KeyFor(userId, appId);
        var existing = await tableClient.GetEntityIfExistsAsync<TableEntity>(pk, rk, select: ["RowKey"], cancellationToken: ct)
            .ConfigureAwait(false);
        if (!existing.HasValue)
            return;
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
