using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AwsProvider.Stores;

/// <summary>DynamoDB <see cref="IBrandingSetStore"/>. All sets share one partition ("brandingset"), sk = set name.</summary>
public sealed class DynamoBrandingSetStore(DynamoTable table, EnvPartitioner partitioner, IChangeWriter? tombstones = null) : IBrandingSetStore
{
    private const string Partition = "brandingset";

    public async Task<BrandingSet?> GetAsync(string name, CancellationToken ct = default)
    {
        if (!BrandingSet.IsValidName(name)) return null;

        var item = await table.GetAsync(partitioner.PK(Partition), name, ct).ConfigureAwait(false);
        return item is null ? null : Read(item);
    }

    public async Task<IReadOnlyList<BrandingSet>> ListAsync(CancellationToken ct = default)
    {
        var sets = new List<BrandingSet>();
        await foreach (var item in table.QueryAsync(partitioner.PK(Partition), ct: ct).ConfigureAwait(false))
            sets.Add(Read(item));
        return sets;
    }

    public Task<bool> CreateAsync(BrandingSet set, CancellationToken ct = default) => table.PutIfAbsentAsync(ItemOf(set), ct);
    public Task UpdateAsync(BrandingSet set, CancellationToken ct = default) => table.PutAsync(ItemOf(set), ct);

    public async Task DeleteAsync(string name, CancellationToken ct = default)
    {
        if (!BrandingSet.IsValidName(name)) return;

        var pk = partitioner.PK(Partition);
        var old = await table.DeleteIfExistsReturningAsync(pk, name, ct).ConfigureAwait(false);
        if (old is not null && tombstones is not null) await tombstones.WriteAsync("BrandingSets", pk, name, ct).ConfigureAwait(false);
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
