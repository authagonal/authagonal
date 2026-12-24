using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;

namespace Authagonal.SqlProvider.Stores;

/// <summary>SQL <see cref="IUserProvisionStore"/>. pk = userId, sk = appId.</summary>
public sealed class SqlUserProvisionStore(SqlTable table, EnvPartitioner partitioner, IChangeWriter? tombstones = null) : IUserProvisionStore
{
    public async Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default)
    {
        var results = new List<UserProvision>();
        await foreach (var row in table.QueryPartitionAsync(partitioner.PK(userId), ct).ConfigureAwait(false))
        {
            results.Add(Read(row));
        }
        return results;
    }

    public Task StoreAsync(UserProvision provision, CancellationToken ct = default)
    {
        var row = new SqlRow(partitioner.PK(provision.UserId), provision.AppId)
        {
            Data = JsonSerializer.Serialize(provision, SqlJsonContext.Default.UserProvision),
        };
        return table.PutAsync(row, ct);
    }

    public Task RemoveAsync(string userId, string appId, CancellationToken ct = default) =>
        DeleteRowAsync(partitioner.PK(userId), appId, ct);

    private async Task DeleteRowAsync(string pk, string appId, CancellationToken ct)
    {
        var old = await table.DeleteIfExistsReturningAsync(pk, appId, ct).ConfigureAwait(false);
        if (old is not null && tombstones is not null)
            await tombstones.WriteAsync("UserProvisions", pk, appId, ct).ConfigureAwait(false);
    }

    public async Task RemoveAllByUserAsync(string userId, CancellationToken ct = default)
    {
        var keys = new List<(string, string)>();
        foreach (var pk in new[] { partitioner.PK(userId), HoldPartition(userId) })
        {
            await foreach (var row in table.QueryPartitionAsync(pk, ct).ConfigureAwait(false))
            {
                await table.DeleteAsync(pk, row.Sk, ct).ConfigureAwait(false);
                keys.Add((pk, row.Sk));
            }
        }
        if (tombstones is not null && keys.Count > 0)
            await tombstones.WriteBatchAsync("UserProvisions", keys, ct).ConfigureAwait(false);
    }

    public Task HoldAsync(ProvisionHold hold, CancellationToken ct = default)
    {
        var row = new SqlRow(HoldPartition(hold.UserId), HoldKey(hold.AppId, hold.TransactionId))
        {
            Data = JsonSerializer.Serialize(hold, SqlJsonContext.Default.ProvisionHold),
        };
        return table.PutAsync(row, ct);
    }

    public async Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default)
    {
        var results = new List<ProvisionHold>();
        await foreach (var row in table.QueryPartitionAsync(HoldPartition(userId), ct).ConfigureAwait(false))
        {
            results.Add(JsonSerializer.Deserialize(row.DataOrEmpty, SqlJsonContext.Default.ProvisionHold)!);
        }
        return results;
    }

    public Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default) =>
        DeleteRowAsync(HoldPartition(userId), HoldKey(appId, transactionId), ct);

    // Holds have a partition of their own per user. A server that knows no holds reads every row of the user's
    // partition as a provision record, and would skip the app a hold names.
    private string HoldPartition(string userId) => partitioner.PK("~hold|" + userId);

    private static string HoldKey(string appId, string transactionId) => $"{appId}|{transactionId}";

    private static UserProvision Read(SqlRow row)
        => JsonSerializer.Deserialize(row.DataOrEmpty, SqlJsonContext.Default.UserProvision)!;
}
