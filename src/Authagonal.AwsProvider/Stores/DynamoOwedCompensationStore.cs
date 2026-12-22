using System.Text.Json;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AwsProvider.Stores;

/// <summary>
/// DynamoDB <see cref="IOwedCompensationStore"/>, in a table of its own (<c>OwedCompensations</c>).
/// pk = "owed", sk = <see cref="OwedCompensation.KeyFor"/>, so listing is one partition query.
/// </summary>
public sealed class DynamoOwedCompensationStore(DynamoTable table, EnvPartitioner partitioner, IChangeWriter? tombstones = null)
    : IOwedCompensationStore
{
    private const string TableName = "OwedCompensations";

    public Task RecordAsync(OwedCompensation owed, CancellationToken ct = default)
    {
        var item = Dyn.Item(partitioner.PK(OwedCompensation.Partition), OwedCompensation.KeyFor(owed.UserId, owed.AppId));
        item.PutS("data", JsonSerializer.Serialize(owed, AwsJsonContext.Default.OwedCompensation));
        return table.PutAsync(item, ct);
    }

    /// <remarks>Strongly consistent, so a record the retrier has just removed or rescheduled is not
    /// read back stale and sent again early.</remarks>
    public async Task<IReadOnlyList<OwedCompensation>> ListAsync(CancellationToken ct = default)
    {
        var results = new List<OwedCompensation>();
        await foreach (var item in table.QueryAsync(partitioner.PK(OwedCompensation.Partition), consistentRead: true, ct: ct).ConfigureAwait(false))
            results.Add(JsonSerializer.Deserialize(item.GetStr("data"), AwsJsonContext.Default.OwedCompensation)!);
        return results;
    }

    public async Task RemoveAsync(string userId, string appId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(OwedCompensation.Partition);
        var sk = OwedCompensation.KeyFor(userId, appId);
        var old = await table.DeleteIfExistsReturningAsync(pk, sk, ct).ConfigureAwait(false);
        if (old is not null && tombstones is not null)
            await tombstones.WriteAsync(TableName, pk, sk, ct).ConfigureAwait(false);
    }
}
