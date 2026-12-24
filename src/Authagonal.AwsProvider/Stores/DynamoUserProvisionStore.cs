using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AwsProvider.Stores;

/// <summary>DynamoDB <see cref="IUserProvisionStore"/>. pk = userId, sk = appId.</summary>
public sealed class DynamoUserProvisionStore(DynamoTable table, EnvPartitioner partitioner, IChangeWriter? tombstones = null) : IUserProvisionStore
{
    public async Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default)
    {
        var results = new List<UserProvision>();
        await foreach (var item in table.QueryAsync(partitioner.PK(userId), consistentRead: true, ct: ct).ConfigureAwait(false))
        {
            results.Add(Read(item));
        }
        return results;
    }

    public Task StoreAsync(UserProvision provision, CancellationToken ct = default)
    {
        var item = Dyn.Item(partitioner.PK(provision.UserId), provision.AppId);
        item.PutS("data", JsonSerializer.Serialize(provision, AwsJsonContext.Default.UserProvision));
        return table.PutAsync(item, ct);
    }

    public Task RemoveAsync(string userId, string appId, CancellationToken ct = default) =>
        DeleteRowAsync(partitioner.PK(userId), appId, ct);

    private async Task DeleteRowAsync(string pk, string appId, CancellationToken ct)
    {
        var old = await table.DeleteIfExistsReturningAsync(pk, appId, ct).ConfigureAwait(false);
        if (old is not null && tombstones is not null) await tombstones.WriteAsync("UserProvisions", pk, appId, ct).ConfigureAwait(false);
    }

    public async Task RemoveAllByUserAsync(string userId, CancellationToken ct = default)
    {
        var keys = new List<(string, string)>();
        foreach (var pk in new[] { partitioner.PK(userId), HoldPartition(userId) })
        {
            await foreach (var item in table.QueryAsync(pk, consistentRead: true, ct: ct).ConfigureAwait(false))
            {
                var sk = item.GetStr(Dyn.Sk);
                await table.DeleteAsync(pk, sk, ct).ConfigureAwait(false);
                keys.Add((pk, sk));
            }
        }
        if (tombstones is not null && keys.Count > 0) await tombstones.WriteBatchAsync("UserProvisions", keys, ct).ConfigureAwait(false);
    }

    public Task HoldAsync(ProvisionHold hold, CancellationToken ct = default)
    {
        var item = Dyn.Item(HoldPartition(hold.UserId), HoldKey(hold.AppId, hold.TransactionId));
        item.PutS("data", JsonSerializer.Serialize(hold, AwsJsonContext.Default.ProvisionHold));
        return table.PutAsync(item, ct);
    }

    public async Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default)
    {
        var results = new List<ProvisionHold>();
        await foreach (var item in table.QueryAsync(HoldPartition(userId), consistentRead: true, ct: ct).ConfigureAwait(false))
        {
            results.Add(JsonSerializer.Deserialize(item.GetStr("data"), AwsJsonContext.Default.ProvisionHold)!);
        }
        return results;
    }

    public Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default) =>
        DeleteRowAsync(HoldPartition(userId), HoldKey(appId, transactionId), ct);

    // Holds have a partition of their own per user. A server that knows no holds reads every row of the user's
    // partition as a provision record, and would skip the app a hold names.
    private string HoldPartition(string userId) => partitioner.PK("~hold|" + userId);

    private static string HoldKey(string appId, string transactionId) => $"{appId}|{transactionId}";

    private static UserProvision Read(Dictionary<string, AttributeValue> item)
        => JsonSerializer.Deserialize(item.GetStr("data"), AwsJsonContext.Default.UserProvision)!;
}
