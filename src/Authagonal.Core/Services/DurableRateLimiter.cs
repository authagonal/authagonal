using Microsoft.Extensions.Logging;

namespace Authagonal.Core.Services;

/// <summary>
/// <see cref="IRateLimiter"/> whose counters live in the deployment's own store, so one budget is shared
/// by every replica instead of each node keeping its own.
/// </summary>
/// <remarks>
/// <see cref="InProcessRateLimiter"/> is per-node by construction, so on N replicas every budget is
/// really N times what it says. For most limits that is an acceptable backstop — the authoritative bound
/// is at the edge. For the ones guarding a guessable secret it is not: a device <c>user_code</c> is a
/// short string from a small alphabet, and the attempt budget is the only thing between an attacker and a
/// code that grants a live session. A bound that scales with replica count is the wrong shape there.
///
/// <para>
/// <b>Fixed window, not sliding.</b> Time is cut into buckets of the window's length and the bucket index
/// goes in the key, so a window never has to be reset — a new window is simply a key nothing has written
/// to yet. That is what lets the whole thing rest on one atomic increment, which every backend can do
/// correctly; a sliding window needs either a row per hit or a read-modify-write, and the second one is
/// the undercounting-under-load bug this class exists to avoid. The cost is boundary burst: a caller who
/// times a run across a bucket edge can spend two budgets back to back, so treat a budget of N as "N per
/// window, up to 2N across a boundary". Sizes here have that headroom.
/// </para>
///
/// <para>
/// <b>Degrades to per-instance limiting.</b> A store that is unreachable must not take authentication down
/// with it — the limiter is a guard on the login path, not the login path itself, and refusing everything on
/// a storage blip would lock every user out of a working system. So a request the store cannot count, because
/// it threw or ran out of time, is counted in this process against a budget of the same size. Meanwhile each
/// instance bounds only what it sees, so the cluster-wide figure is the budget times the instance count. The
/// two counts are kept apart, so an instance whose store fails only some calls can allow two to three times the
/// budget in a window. The outage is logged once, not once per request.
/// </para>
/// </remarks>
public sealed class DurableRateLimiter(
    IRateLimitCounterStore store,
    ILogger<DurableRateLimiter> logger) : IRateLimiter
{
    /// <summary>
    /// How long past its end a bucket row is kept. One extra window, so a row is collectable well after
    /// the last request that could legitimately increment it, without keeping garbage around.
    /// </summary>
    private const int RetainedWindows = 2;

    /// <summary>
    /// Floor on how long past its end a bucket is retained, whatever the window length.
    /// </summary>
    /// <remarks>
    /// Two windows is a generous margin for a one-minute budget and almost none for a short one. The poll
    /// limiters use a five-second window, so retention was bucket_end + 5s — and the sweep that collects
    /// these rows runs on the LEADER, whose clock is a different clock. A leader running more than five
    /// seconds ahead, which is ordinary drift for pods without tight NTP, deleted buckets that were still
    /// being incremented, and the budget restarted from zero with no error and no log line. The reset was
    /// silent by construction and its tolerance scaled with the window, so the same drift against a
    /// one-minute budget needed a minute of skew and against a five-second one needed five seconds.
    /// <para>
    /// A floor decouples the margin from the window. Retention costs one dead row for slightly longer, and
    /// the sweep exists to collect them.
    /// </para>
    /// </remarks>
    private static readonly TimeSpan MinimumRetention = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Longest a single counter round trip may take before it is treated as a store failure.
    /// </summary>
    /// <remarks>
    /// Deliberately short. This sits on the login and token hot paths, twice per login, and the value it
    /// protects is a bound that per-node limiting and the edge also enforce — so waiting is worth less than
    /// answering. Exceeding it counts the request in process: the cluster-wide bound is unavailable for that
    /// call, which is the same situation as an unreachable store and gets the same answer. That includes a
    /// counter other callers are still writing to when the time runs out; only a backend that has spent its
    /// whole retry budget reports <see cref="RateLimitContentionException"/>.
    /// </remarks>
    private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long after the last store fault an answering store ends the outage. Without it a store failing
    /// only some calls would open and close an outage, and log both, on nearly every request.
    /// </summary>
    internal TimeSpan OutageQuietPeriod { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Counts what the store cannot.</summary>
    private readonly InProcessRateLimiter _fallback = new();

    private int _outage;
    private int _abandonedReported;
    private long _lastFaultTicks;

    public async Task<bool> IsRateLimitedAsync(
        string key, int maxAttempts, TimeSpan window, CancellationToken ct = default)
    {
        if (window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window), "A rate-limit window must be positive.");

        var now = DateTimeOffset.UtcNow;
        var windowTicks = window.Ticks;

        // The bucket index, and with it the key, is derived from absolute time rather than from when this
        // key was first seen. Every replica therefore computes the same bucket for the same instant with
        // no coordination — which is the whole point, and is also why no node ever has to reset a counter.
        var bucket = now.UtcTicks / windowTicks;
        var bucketKey = RateLimitKey.Bounded($"{key}|{window.Ticks}|{bucket}");
        var bucketEnd = new DateTimeOffset((bucket + 1) * windowTicks, TimeSpan.Zero);
        var retention = TimeSpan.FromTicks(Math.Max((RetainedWindows - 1) * windowTicks, MinimumRetention.Ticks));
        var expiresAt = bucketEnd + retention;

        // Bounded, because a store failure must not take authentication down with it, and a store that is
        // merely slow does not throw. The login handler makes two of these checks on the hot path, each a
        // synchronous round trip, so multi-second store latency (an Azure hot-partition slowdown, a
        // connection-pool stall, a Dynamo throttle with SDK-internal retries) would be added to every login
        // twice. A timeout is what turns "slow" into "failed", so the in-process fallback applies to it.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StoreTimeout);

        // Waited on rather than only cancelled, because not every store returns when its token fires. Task.Run
        // takes the call off this request's path, and one given up on is left to finish on its own.
        var call = Task.Run(
            () => store.IncrementAsync(bucketKey, expiresAt, timeout.Token), CancellationToken.None);
        long count;
        try
        {
            count = await call.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The CALLER went away. Distinguished from our own timeout by whose token fired: the linked
            // source cancels for either reason, so testing `ct` rather than the linked token is what keeps a
            // timeout on the in-process path instead of surfacing as a cancelled request.
            throw;
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // The same, where the store failed or gave up as the caller left: there is nobody to answer.
            throw new OperationCanceledException("The rate-limit check was cancelled.", ex, ct);
        }
        catch (RateLimitContentionException ex)
        {
            // Fails CLOSED, and this is the one case that does.
            //
            // Losing every compare-and-set on one counter does not mean the store is unwell; it means many
            // callers are hitting THIS budget at this instant, which is the condition being measured. The
            // backend used to report it as an ordinary store failure and land in the branch below, so the
            // guarantee inverted under load: more concurrency meant more contention meant the bound was
            // lifted rather than enforced, and an attacker with enough parallel connections against a device
            // user_code or a client secret had the excess waved through un-counted.
            //
            // Warning rather than Error: refusing the request is the limiter working, not failing. The count
            // is unknown, so this is not recorded against the budget — the caller is simply told to slow
            // down, which is also what relieves the contention.
            logger.LogWarning(ex,
                "Durable rate limiter could not settle a counter under contention; refusing the request. " +
                "Many callers are competing for one budget, which is what this limit exists to bound.");
            return true;
        }
        catch (Exception ex)
        {
            StoreFaulted(ex);
            return await _fallback.IsRateLimitedAsync(key, maxAttempts, window, ct);
        }
        finally
        {
            if (timeout.IsCancellationRequested && !call.IsCompletedSuccessfully)
                ObserveAbandoned(call);
        }

        StoreAnswered();
        return count > maxAttempts;
    }

    private void StoreFaulted(Exception ex)
    {
        Interlocked.Exchange(ref _lastFaultTicks, Environment.TickCount64);
        if (Interlocked.Exchange(ref _outage, 1) != 0) return;

        // Error, not Warning: a cluster-wide bound that is not being applied is the kind of thing that is
        // otherwise discovered during the incident it failed to prevent.
        logger.LogError(ex,
            "Durable rate limiter could not reach its store; limiting per instance until it answers again. " +
            "The cluster-wide bound is NOT in effect meanwhile.");
    }

    /// <summary>
    /// Logs why a call that was given up on failed, which the timeout that gave up on it does not say. Once per
    /// outage, and observed every time.
    /// </summary>
    private void ObserveAbandoned(Task<long> call) => _ = call.ContinueWith(
        failed =>
        {
            var error = failed.Exception!.GetBaseException();
            if (error is OperationCanceledException || Interlocked.Exchange(ref _abandonedReported, 1) != 0)
                return;

            logger.LogWarning(error,
                "Durable rate limiter: a store call it had stopped waiting for has failed since.");
        },
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    private void StoreAnswered()
    {
        if (Volatile.Read(ref _outage) == 0
            || Environment.TickCount64 - Interlocked.Read(ref _lastFaultTicks) < OutageQuietPeriod.TotalMilliseconds
            || Interlocked.Exchange(ref _outage, 0) == 0)
            return;

        Interlocked.Exchange(ref _abandonedReported, 0);
        logger.LogWarning("Durable rate limiter store is answering again; budgets are cluster-wide.");
    }
}
