using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;

namespace Authagonal.SqlProvider.Stores;

/// <summary>
/// SQL <see cref="IOwedCompensationStore"/>, in a table of its own (<c>OwedCompensations</c>).
/// pk = "owed", sk = <see cref="OwedCompensation.KeyFor"/>.
/// </summary>
public sealed class SqlOwedCompensationStore(SqlTable table, EnvPartitioner partitioner, IChangeWriter? tombstones = null)
    : IOwedCompensationStore
{
    private const string TableName = "OwedCompensations";

    public Task RecordAsync(OwedCompensation owed, CancellationToken ct = default)
    {
        var row = new SqlRow(partitioner.PK(OwedCompensation.Partition), OwedCompensation.KeyFor(owed.UserId, owed.AppId))
        {
            Data = JsonSerializer.Serialize(owed, SqlJsonContext.Default.OwedCompensation),
        };
        return table.PutAsync(row, ct);
    }

    public async Task<IReadOnlyList<OwedCompensation>> ListAsync(CancellationToken ct = default)
    {
        var results = new List<OwedCompensation>();
        await foreach (var row in table.QueryPartitionAsync(partitioner.PK(OwedCompensation.Partition), ct).ConfigureAwait(false))
            results.Add(JsonSerializer.Deserialize(row.DataOrEmpty, SqlJsonContext.Default.OwedCompensation)!);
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
