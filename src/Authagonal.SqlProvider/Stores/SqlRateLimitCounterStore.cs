using System.Collections.Concurrent;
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
/// SQLite has one writer, and Microsoft.Data.Sqlite runs its "async" calls on the calling thread, so there the
/// checks are queued and one writer serves them: once it holds the write lock it takes all that are waiting and
/// writes them in one transaction, telling each the count its own turn came to. A queue therefore costs little
/// more than one write, however long it is. A check holds no thread while it waits, and one that stops waiting
/// before the lock is held is not written. A locked WAL database, which the provider sets, is given up on in under
/// two seconds (the command timeout is 30 by default). A rollback-journal database under an exclusive lock can
/// hold the writer for 15 to 30 seconds, since opening the connection sets <c>journal_mode</c> first, outside
/// those bounds.
/// </para>
/// </remarks>
public sealed class SqlRateLimitCounterStore(SqlTable table, EnvPartitioner partitioner) : IRateLimitCounterStore
{
    /// <summary>Every bucket shares one sort key; the bucket identity is the partition key.</summary>
    private const string CounterSk = "counter";

    /// <summary>SQLite's checks not yet written; null on an engine that takes writers side by side.</summary>
    private readonly ConcurrentQueue<Check>? _waiting = table.IsSqlite ? new ConcurrentQueue<Check>() : null;

    /// <summary>1 while something is writing them.</summary>
    private int _writing;

    public async Task<long> IncrementAsync(string bucketKey, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        var pk = partitioner.PK(bucketKey);
        if (_waiting is null)
            return await table.IncrementAsync(pk, CounterSk, expiresAt, ct).ConfigureAwait(false);

        var check = new Check(pk, expiresAt);
        using var leaving = ct.UnsafeRegister(static (state, token) =>
        {
            var left = (Check)state!;
            if (left.Claim())
                left.Count.TrySetCanceled(token);
        }, check);

        _waiting.Enqueue(check);
        if (Interlocked.Exchange(ref _writing, 1) == 0)
            _ = Task.Run(WriteWaitingAsync, CancellationToken.None);

        return await check.Count.Task.ConfigureAwait(false);
    }

    private async Task WriteWaitingAsync()
    {
        do
        {
            while (!_waiting!.IsEmpty)
                await WriteOnceAsync().ConfigureAwait(false);
            Interlocked.Exchange(ref _writing, 0);
        }
        // One queued between the last look and the flag going down saw it still up, and started no writer.
        while (!_waiting.IsEmpty && Interlocked.Exchange(ref _writing, 1) == 0);
    }

    /// <summary>Writes the checks waiting. Throws nothing: what fails is told to the checks it failed.</summary>
    private async Task WriteOnceAsync()
    {
        var waiting = _waiting!.Count;
        var taken = new List<Check>();
        try
        {
            List<(string Pk, string Sk, DateTimeOffset ExpiresAt, long By)> rows = [];
            var totals = await table.IncrementAllBrieflyAsync(() =>
            {
                Take(int.MaxValue, taken);
                rows = [.. taken.GroupBy(c => c.Pk).Select(g => (g.Key, CounterSk, g.Last().ExpiresAt, (long)g.Count()))];
                return rows;
            }).ConfigureAwait(false);

            // The count before this write, then one more for each check in the order they came.
            var counts = new Dictionary<string, long>(rows.Count);
            for (var i = 0; i < rows.Count; i++)
                counts[rows[i].Pk] = totals[i] - rows[i].By;
            foreach (var check in taken)
                check.Count.TrySetResult(++counts[check.Pk]);
        }
        catch (Exception ex)
        {
            // Failed before the lock was held: the attempt was for those waiting when it began. Any that came
            // since get one of their own.
            if (taken.Count == 0)
                Take(waiting, taken);
            foreach (var check in taken)
                check.Count.TrySetException(ex);
        }
    }

    /// <summary>Takes up to <paramref name="most"/> checks off the queue, leaving out those that stopped waiting.</summary>
    private void Take(int most, List<Check> into)
    {
        while (most-- > 0 && _waiting!.TryDequeue(out var check))
        {
            if (check.Claim())
                into.Add(check);
        }
    }

    private sealed class Check(string pk, DateTimeOffset expiresAt)
    {
        private int _claimed;

        public string Pk => pk;
        public DateTimeOffset ExpiresAt => expiresAt;
        public TaskCompletionSource<long> Count { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>True for whichever comes first, the writer or the caller giving up.</summary>
        public bool Claim() => Interlocked.Exchange(ref _claimed, 1) == 0;
    }
}
