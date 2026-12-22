using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;

namespace Authagonal.SqlProvider.Stores;

/// <summary>SQL <see cref="IBrandingSetStore"/>. All sets share one partition ("brandingset"), sk = set name.</summary>
public sealed class SqlBrandingSetStore(SqlTable table, EnvPartitioner partitioner, IChangeWriter? tombstones = null) : IBrandingSetStore
{
    private const string Partition = "brandingset";

    public async Task<BrandingSet?> GetAsync(string name, CancellationToken ct = default)
    {
        if (!BrandingSet.IsValidName(name)) return null;

        var row = await table.GetAsync(partitioner.PK(Partition), name, ct: ct).ConfigureAwait(false);
        return row is null ? null : Read(row);
    }

    public async Task<IReadOnlyList<BrandingSet>> ListAsync(CancellationToken ct = default)
    {
        var sets = new List<BrandingSet>();
        await foreach (var row in table.QueryPartitionAsync(partitioner.PK(Partition), ct).ConfigureAwait(false))
            sets.Add(Read(row));
        return sets;
    }

    public Task CreateAsync(BrandingSet set, CancellationToken ct = default) => Write(set, ct);
    public Task UpdateAsync(BrandingSet set, CancellationToken ct = default) => Write(set, ct);

    public async Task DeleteAsync(string name, CancellationToken ct = default)
    {
        if (!BrandingSet.IsValidName(name)) return;

        var pk = partitioner.PK(Partition);
        var old = await table.DeleteIfExistsReturningAsync(pk, name, ct).ConfigureAwait(false);
        if (old is not null && tombstones is not null)
            await tombstones.WriteAsync("BrandingSets", pk, name, ct).ConfigureAwait(false);
    }

    private Task Write(BrandingSet set, CancellationToken ct)
    {
        var row = new SqlRow(partitioner.PK(Partition), set.Name)
        {
            Data = JsonSerializer.Serialize(set, SqlJsonContext.Default.BrandingSet),
        };
        return table.PutAsync(row, ct);
    }

    private static BrandingSet Read(SqlRow row)
        => JsonSerializer.Deserialize(row.DataOrEmpty, SqlJsonContext.Default.BrandingSet)!;
}
