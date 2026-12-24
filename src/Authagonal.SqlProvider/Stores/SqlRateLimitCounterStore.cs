using Authagonal.Core.Services;
using Authagonal.SqlProvider.Sql;

namespace Authagonal.SqlProvider.Stores;

/// <summary>
/// <see cref="IRateLimitCounterStore"/> over the generic SQL table, using the single-statement
/// <c>INSERT … ON CONFLICT … RETURNING</c> increment.
/// </summary>
/// <remarks>
/// Rows carry their expiry, so <see cref="SqlExpiryReaper"/> collects them with everything else — a
/// rate-limit bucket is short-lived by construction and there is nothing to reclaim once its window has
/// passed.
/// <para>
/// On SQLite the counts are made one at a time, and a locked WAL database, which the provider sets, is given up on
/// in under two seconds:
/// Microsoft.Data.Sqlite runs its "async" calls on the calling thread and retries a locked database until the
/// command times out (30 seconds by default), so a burst of checks would otherwise hold a thread each, and with
/// them the threads their answers are written on. A check waiting its turn holds no thread, and stops waiting
/// when its token fires. A rollback-journal database under an exclusive lock can hold one count for 15 to 30
/// seconds, since opening the connection sets <c>journal_mode</c> first, outside those bounds; it keeps the turn
/// meanwhile. A wait for a turn counts against the limiter's time, so with another writer on the database a burst
/// can fall partly to the per-instance count.
/// </para>
/// </remarks>
public sealed class SqlRateLimitCounterStore(SqlTable table, EnvPartitioner partitioner) : IRateLimitCounterStore
{
    /// <summary>Every bucket shares one sort key; the bucket identity is the partition key.</summary>
    private const string CounterSk = "counter";

    /// <summary>SQLite's one writer at a time, waited for here rather than on a blocked thread.</summary>
    private readonly SemaphoreSlim? _turn = table.IsSqlite ? new SemaphoreSlim(1, 1) : null;

    public async Task<long> IncrementAsync(string bucketKey, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        var pk = partitioner.PK(bucketKey);
        if (_turn is null)
            return await table.IncrementAsync(pk, CounterSk, expiresAt, ct).ConfigureAwait(false);

        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await table.IncrementBrieflyAsync(pk, CounterSk, expiresAt, ct).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }
}
