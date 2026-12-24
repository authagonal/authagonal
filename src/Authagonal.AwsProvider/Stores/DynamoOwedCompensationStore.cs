using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AwsProvider.Stores;

/// <summary>
/// DynamoDB <see cref="IOwedCompensationStore"/>, in a table of its own (<c>OwedCompensations</c>).
/// pk = "owed", sk = <see cref="OwedCompensation.KeyFor"/>, so listing is one partition query.
/// The table is created by the first debt recorded, never at registration; until then nothing is owed.
/// </summary>
public sealed class DynamoOwedCompensationStore(DynamoTable table, EnvPartitioner partitioner, IChangeWriter? tombstones = null)
    : IOwedCompensationStore
{
    private const string TableName = "OwedCompensations";

    private Dictionary<string, AttributeValue> ItemFor(OwedCompensation owed)
    {
        var item = Dyn.Item(partitioner.PK(OwedCompensation.Partition), OwedCompensation.KeyFor(owed.UserId, owed.AppId));
        item.PutS("data", JsonSerializer.Serialize(owed, AwsJsonContext.Default.OwedCompensation));
        // Promoted so a conditional delete or replace can name the debt it worked.
        foreach (var (k, v) in Identity(owed)) item.PutS(k, v);
        return item;
    }

    private static Dictionary<string, string> Identity(OwedCompensation owed) => new()
    {
        ["txn"] = owed.TransactionId ?? "-",
        ["since"] = owed.OwedSince.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private volatile bool _ensured;

    // Ensuring twice is harmless (the provisioner is idempotent), so concurrent first debts need no gate.
    private async Task EnsureTableAsync(CancellationToken ct)
    {
        if (_ensured) return;
        await DynamoTableProvisioner.EnsureTableAsync(table.Client, table.Name, expiring: false, ct).ConfigureAwait(false);
        _ensured = true;
    }

    public async Task RecordAsync(OwedCompensation owed, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        await table.PutAsync(ItemFor(owed), ct).ConfigureAwait(false);
        await LogUpsertAsync(owed, ct).ConfigureAwait(false);
    }

    // The change log carries the write, not just deletes, so a restore that applies the tombstones of its
    // window cannot delete a debt recorded after one (last op wins per key).
    private Task LogUpsertAsync(OwedCompensation owed, CancellationToken ct)
        => tombstones?.WriteUpsertAsync(TableName, partitioner.PK(OwedCompensation.Partition),
            OwedCompensation.KeyFor(owed.UserId, owed.AppId), ct) ?? Task.CompletedTask;

    public async Task<bool> ReplaceIfUnchangedAsync(OwedCompensation expected, OwedCompensation replacement, CancellationToken ct = default)
    {
        try
        {
            if (!await table.PutIfAttrsEqualAsync(ItemFor(replacement), Identity(expected), ct).ConfigureAwait(false))
                return false;
        }
        catch (ResourceNotFoundException)
        {
            return false;
        }
        await LogUpsertAsync(replacement, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RemoveIfUnchangedAsync(OwedCompensation expected, CancellationToken ct = default)
    {
        var pk = partitioner.PK(OwedCompensation.Partition);
        var sk = OwedCompensation.KeyFor(expected.UserId, expected.AppId);
        try
        {
            if (!await table.DeleteIfAttrsEqualAsync(pk, sk, Identity(expected), ct).ConfigureAwait(false))
                return false;
        }
        catch (ResourceNotFoundException)
        {
            return false;
        }
        if (tombstones is not null)
            await tombstones.WriteAsync(TableName, pk, sk, ct).ConfigureAwait(false);
        return true;
    }

    /// <remarks>Strongly consistent, so a record the retrier has just removed or rescheduled is not
    /// read back stale and sent again early.</remarks>
    public async Task<IReadOnlyList<OwedCompensation>> ListAsync(CancellationToken ct = default)
    {
        var results = new List<OwedCompensation>();
        try
        {
            await foreach (var item in table.QueryAsync(partitioner.PK(OwedCompensation.Partition), consistentRead: true, ct: ct).ConfigureAwait(false))
                results.Add(JsonSerializer.Deserialize(item.GetStr("data"), AwsJsonContext.Default.OwedCompensation)!);
        }
        catch (ResourceNotFoundException)
        {
            // No table yet, so nothing owed.
        }
        return results;
    }

    public async Task RemoveAsync(string userId, string appId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(OwedCompensation.Partition);
        var sk = OwedCompensation.KeyFor(userId, appId);
        Dictionary<string, AttributeValue>? old;
        try
        {
            old = await table.DeleteIfExistsReturningAsync(pk, sk, ct).ConfigureAwait(false);
        }
        catch (ResourceNotFoundException)
        {
            return;
        }
        if (old is not null && tombstones is not null)
            await tombstones.WriteAsync(TableName, pk, sk, ct).ConfigureAwait(false);
    }
}
