using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AwsProvider.Stores;

/// <summary>
/// DynamoDB <see cref="IBrandingSetStore"/>. All sets share one partition ("brandingset"), sk = set name.
/// The table is created by the first set written, never at registration; until then a read finds no set.
/// </summary>
public sealed class DynamoBrandingSetStore(DynamoTable table, EnvPartitioner partitioner, IChangeWriter? tombstones = null) : IBrandingSetStore
{
    private const string Partition = "brandingset";

    public async Task<BrandingSet?> GetAsync(string name, CancellationToken ct = default)
    {
        if (!BrandingSet.IsValidName(name)) return null;

        try
        {
            var item = await table.GetAsync(partitioner.PK(Partition), name, ct).ConfigureAwait(false);
            return item is null ? null : Read(item);
        }
        catch (ResourceNotFoundException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<BrandingSet>> ListAsync(CancellationToken ct = default)
    {
        var sets = new List<BrandingSet>();
        try
        {
            await foreach (var item in table.QueryAsync(partitioner.PK(Partition), ct: ct).ConfigureAwait(false))
                sets.Add(Read(item));
        }
        catch (ResourceNotFoundException)
        {
            // No table yet, so no sets.
        }
        return sets;
    }

    public async Task<bool> CreateAsync(BrandingSet set, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        return await table.PutIfAbsentAsync(ItemOf(set), ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(BrandingSet set, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        await table.PutAsync(ItemOf(set), ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string name, CancellationToken ct = default)
    {
        if (!BrandingSet.IsValidName(name)) return;

        var pk = partitioner.PK(Partition);
        Dictionary<string, AttributeValue>? old;
        try
        {
            old = await table.DeleteIfExistsReturningAsync(pk, name, ct).ConfigureAwait(false);
        }
        catch (ResourceNotFoundException)
        {
            return;
        }
        if (old is not null && tombstones is not null) await tombstones.WriteAsync("BrandingSets", pk, name, ct).ConfigureAwait(false);
    }

    private volatile bool _ensured;

    // Ensuring twice is harmless (the provisioner is idempotent), so concurrent first writes need no gate.
    private async Task EnsureTableAsync(CancellationToken ct)
    {
        if (_ensured) return;
        await DynamoTableProvisioner.EnsureTableAsync(table.Client, table.Name, expiring: false, ct).ConfigureAwait(false);
        _ensured = true;
    }

    private Dictionary<string, AttributeValue> ItemOf(BrandingSet set)
    {
        var item = Dyn.Item(partitioner.PK(Partition), set.Name);
        item.PutS("data", JsonSerializer.Serialize(set, AwsJsonContext.Default.BrandingSet));
        return item;
    }

    private static BrandingSet Read(Dictionary<string, AttributeValue> item)
        => JsonSerializer.Deserialize(item.GetStr("data"), AwsJsonContext.Default.BrandingSet)!;
}
