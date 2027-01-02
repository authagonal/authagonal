using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Clustering;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Authagonal.Bff;

/// <summary>
/// Keeps a session's access token fresh, collapsing concurrent refreshes for one session into a
/// single redemption of the rotating refresh token.
/// </summary>
/// <remarks>
/// The in-process mechanism is a dictionary of shared refreshes, which holds no mutual exclusion across
/// replicas — and AddAuthagonalBff explicitly supports multi-instance deployment (that is why it asks
/// for a shared IDistributedCache, which is where the session and its refresh token live). Two
/// replicas could therefore read the same session, both see it needs refreshing, and both redeem the
/// same token. That is indistinguishable from a stolen-token replay, and the IdP's response to replay
/// is to revoke the whole grant family — so the documented multi-instance deployment could sign a user
/// out everywhere as a matter of routine.
/// <para>
/// So the gate extends across replicas when the host supplies a cross-process lock, by EITHER route: an
/// <see cref="ILeaseProvider"/> registered in the container, or an <see cref="IBffRefreshLockStore"/>
/// implemented on the session store. The redemption happens under a lock named for the session, and a
/// replica that cannot take it waits for the holder's result and uses the session IT stored instead of
/// redeeming anything. Any backend works — the Azure/AWS/SQL providers each ship a lease provider
/// (AddAuthagonalClustering), and a store over Redis implements the other in about as many lines as
/// <c>SET NX PX</c> takes — because all this needs is "at most one holder for a short time".
/// </para>
/// <para>
/// The lease provider is preferred when both are present. Not because it is better — either satisfies
/// the requirement — but because it is the route that already existed, so a host that registered one
/// keeps the behaviour it has been running rather than silently moving onto a different backend.
/// </para>
/// <para>
/// With NEITHER supplied the single-flight is process-local, exactly as before. A multi-instance BFF in
/// that configuration still needs the IdP's refresh-reuse grace window
/// (<c>Auth:RefreshTokenReuseGraceSeconds</c>, 30 in the protocol layer, 0 — strict — in the Server
/// host's own default) to absorb the double redemption, or it will sign users out under ordinary
/// concurrent load. <see cref="BffRefreshGateWarning"/> reports that configuration at startup.
/// </para>
/// <para>
/// A redemption spends the token it presents, so from the moment it is sent the result has to reach the store:
/// the work runs on timeouts of its own rather than on any request's cancellation, a failed write is retried, and
/// a result that still could not be written is held in memory for the next request on this process. Another
/// replica cannot see what is held here.
/// </para>
/// </remarks>
internal sealed class BffRefreshCoordinator(
    ITokenClient tokens,
    IBffSessionStore store,
    IBffTenantResolver tenants,
    IOptions<AuthagonalBffOptions> options,
    ILogger<BffRefreshCoordinator> logger,
    ILeaseProvider? leases = null,
    IBffIdTokenReader? idTokens = null,
    TimeProvider? time = null)
{
    private readonly AuthagonalBffOptions _o = options.Value;

    /// <summary>What times the waits of a revocation. Nothing else here goes by it.</summary>
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The refresh under way for each session, shared by the requests waiting for it.</summary>
    private readonly ConcurrentDictionary<string, Lazy<Flight>> _inflight = new();

    /// <summary>Redeemed sessions the store would not take, by id. Per process.</summary>
    private readonly ConcurrentDictionary<string, Held> _held = new();

    /// <summary>Sessions signed out here, which a refresh still running must not write back. By id, until.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _ended = new();

    /// <summary>The session store's own lock, when it offers one. See <see cref="IBffRefreshLockStore"/>.</summary>
    private readonly IBffRefreshLockStore? _lockStore = store as IBffRefreshLockStore;

    /// <summary>Whether anything can serialise a session's refresh ACROSS replicas.</summary>
    private bool HasCrossReplicaGate => leases is not null || _lockStore is not null;

    /// <summary>
    /// Names this coordinator to the lease provider. Every holder name starts with it: each refresh and each sign-out
    /// adds a part of its own, so that a release or a renewal which answers late cannot touch a lease taken later.
    /// </summary>
    private readonly string _nodeId = $"bff-{Environment.MachineName}-{Guid.NewGuid():N}";

    /// <summary>
    /// What an <see cref="ILeaseProvider"/> lease is taken for, and renewed to every third of while a refresh
    /// runs. A replica killed mid-refresh parks the session for up to this long. (Azure blob leases clamp to
    /// 15-60s.) A sign-out, which redeems nothing, holds either kind of lock for no more than this.
    /// </summary>
    internal TimeSpan LeaseTtl { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// What an <see cref="IBffRefreshLockStore"/> is asked for. It cannot be extended, so
    /// <see cref="WorstCaseUnderLock"/> must stay below it, or a second replica can redeem a token the first is
    /// still redeeming. A replica killed mid-refresh parks the session for this long.
    /// </summary>
    internal TimeSpan LockStoreTtl { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>The longest the lease may already have been held when the redemption is sent.</summary>
    private static readonly TimeSpan PrepareTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long callers wait for a redemption. It carries on without them: abandoning it could lose the
    /// token it has already spent.</summary>
    internal TimeSpan CallerWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>When the redemption itself is given up, whatever the HTTP client's own timeout.</summary>
    internal TimeSpan RedemptionTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ClaimsTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RevokeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RevokeRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>The waits between attempts to write a redeemed session.</summary>
    private static readonly TimeSpan[] SaveBackoff = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400)];

    /// <summary>Everything done while the lock is held, each step at its own limit.</summary>
    internal TimeSpan WorstCaseUnderLock =>
        PrepareTimeout + RedemptionTimeout + ClaimsTimeout + SaveTimeout * (SaveBackoff.Length + 1)
        + SaveBackoff.Aggregate(TimeSpan.Zero, (total, wait) => total + wait) + RevokeTimeout;

    /// <summary>How many unsaved sessions are held at once; the one nearest expiry makes room.</summary>
    internal int MaxHeld { get; init; } = 1_000;

    /// <summary>How long an unsaved session is held, and never past the session's own expiry.</summary>
    internal TimeSpan HeldLifetime { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a sign-out is remembered: longer than any refresh can still be running.</summary>
    private static readonly TimeSpan EndedRetention = TimeSpan.FromMinutes(2);

    private const int MaxEnded = 10_000;

    /// <summary>How long to wait for the holder's result before giving up on the lease.</summary>
    private static readonly TimeSpan LeaseWait = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan LeasePollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>How long a session waits after a refresh failed without ending it, so that an identity
    /// provider which is down is not asked again by every request.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>The shortest wait after a 503, whatever shorter its <c>Retry-After</c> names.</summary>
    private static readonly TimeSpan MinRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>The longest a <c>Retry-After</c> is taken at its word.</summary>
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    private const int MaxDeferredSessions = 10_000;

    /// <summary>Sessions waiting before their next attempt, by id. Per process.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _notBefore = new();

    /// <summary>Returns the session with a valid access token, refreshing if it's near expiry. Returns null
    /// when the session can no longer be kept valid (the grant was rejected / already expired with no refresh
    /// token); callers should treat null as "logged out".</summary>
    /// <remarks>Cancelling <paramref name="ct"/> stops this caller waiting; it does not stop a refresh. Nor does
    /// <see cref="CallerWait"/> running out: the session is then returned as it was, while its access token is
    /// still valid, and the redemption's answer is stored when it comes.</remarks>
    /// <exception cref="BffRefreshUnavailableException">The access token has expired and cannot be renewed
    /// for now. The session is kept.</exception>
    public async Task<BffSession?> EnsureFreshAsync(BffSession session, CancellationToken ct = default)
    {
        if (!NeedsRefresh(session))
            return session;

        if (session.RefreshToken is null)
            return session.AccessTokenExpiresAt > DateTimeOffset.UtcNow ? session : null;

        ct.ThrowIfCancellationRequested();

        Lazy<Flight>? mine = null;
        mine = new Lazy<Flight>(() => Start(session, mine!));
        var flight = _inflight.GetOrAdd(session.SessionId, mine).Value;

        await Task.WhenAny(flight.Done, flight.Overdue.Task).WaitAsync(ct);
        if (flight.Done.IsCompleted)
            return await flight.Done;

        return IsEnded(session.SessionId) ? null : Unrefreshed(await flight.Overdue.Task, RetryDelay);
    }

    private Flight Start(BffSession session, Lazy<Flight> self)
    {
        var flight = new Flight();
        flight.Done = Task.Run(() => RunSharedAsync(session, flight, self));
        // Every caller may have stopped waiting by the time it fails, so the failure is taken here too.
        _ = flight.Done.ContinueWith(
            t => logger.LogDebug(
                BffSessionRef.Scrub(t.Exception!.GetBaseException(), session.SessionId),
                "BFF refresh for session {SessionRef} did not complete.", BffSessionRef.Of(session.SessionId)),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return flight;
    }

    private async Task<BffSession?> RunSharedAsync(BffSession session, Flight flight, Lazy<Flight> self)
    {
        try
        {
            return await RefreshAsync(session, flight);
        }
        finally
        {
            _inflight.TryRemove(new KeyValuePair<string, Lazy<Flight>>(session.SessionId, self));
        }
    }

    /// <summary>One refresh, start to finish. Outlives the request that began it, so nothing here may depend on
    /// that request.</summary>
    private async Task<BffSession?> RefreshAsync(BffSession session, Flight flight)
    {
        var sessionId = session.SessionId;
        var leaseKey = LeaseKey(session);
        var holder = $"{_nodeId}-{Guid.NewGuid():N}";
        var leaseTaken = Stopwatch.GetTimestamp();
        var holdsLease = false;
        using var stopRenewing = new CancellationTokenSource();
        var renewing = Task.CompletedTask;
        try
        {
            if (HasCrossReplicaGate)
            {
                var (acquired, takenAt, peerResult) = await AcquireOrFollowAsync(session, leaseKey, holder);
                if (!acquired)
                    return peerResult;
                holdsLease = true;
                leaseTaken = takenAt;
                if (leases is not null)
                    renewing = RenewLeaseAsync(leaseKey, sessionId, holder, stopRenewing.Token);
            }

            // Re-read: a concurrent request holding the lease may have already refreshed.
            var current = await BoundedAsync(
                PrepareTimeout, t => BffSessionRef.CallAsync(sessionId, () => store.GetAsync(sessionId, t)));
            if (current is null || IsEnded(sessionId))
            {
                // Signed out here: the sign-out waiting for the lock still has to revoke what is held.
                if (!IsEnded(sessionId))
                    _held.TryRemove(sessionId, out _);
                return null; // logged out underneath us
            }

            // What the store may hold, which a write is checked against: what was just read, and, once a write of a
            // held session has been reported as failed, that session's token too, since the write may have landed.
            string?[] storedTokens = [current.RefreshToken];
            if (HeldFor(current) is { } held)
            {
                var (written, result) = await TrySaveAsync(held, storedTokens);
                if (written)
                {
                    // Signed out during the write: left held, for the sign-out to revoke.
                    if (result is null && IsEnded(sessionId))
                        return null;
                    _held.TryRemove(sessionId, out _);
                    if (result is null)
                        return null;
                    current = result;
                    storedTokens = [current.RefreshToken];
                }
                else
                {
                    // Signed out during the last attempt: what is held is for the sign-out to revoke, not to be used.
                    if (IsEnded(sessionId))
                        return null;
                    current = held;
                    storedTokens = [.. storedTokens, held.RefreshToken];
                }
            }

            if (!NeedsRefresh(current))
                return current;
            if (current.RefreshToken is null)
                return current.AccessTokenExpiresAt > DateTimeOffset.UtcNow ? current : null;

            if (_notBefore.TryGetValue(sessionId, out var notBefore) && notBefore > DateTimeOffset.UtcNow)
                return Unrefreshed(current, notBefore - DateTimeOffset.UtcNow);

            var tenant = await BoundedAsync(PrepareTimeout, t => tenants.ResolveAsync(current.TenantKey, t));
            if (tenant is null)
            {
                // The tenant is no longer resolvable (deprovisioned / config changed); the session can't be
                // kept valid without its client credentials — treat as logged out.
                logger.LogWarning(
                    "BFF refresh: tenant '{TenantKey}' no longer resolvable for session {SessionRef}.",
                    current.TenantKey, BffSessionRef.Of(sessionId));
                await RemoveDeadAsync(sessionId);
                return null;
            }

            if (holdsLease && Stopwatch.GetElapsedTime(leaseTaken) > PrepareTimeout)
            {
                logger.LogWarning(
                    "BFF refresh: too little of the refresh lease is left for session {SessionRef}; not redeeming.",
                    BffSessionRef.Of(sessionId));
                return Unrefreshed(current, RetryDelay);
            }

            TokenResult tokenResult;
            try
            {
                var asItWas = current;
                using var callersWait = new CancellationTokenSource(CallerWait);
                using var overdue = callersWait.Token.Register(() => flight.Overdue.TrySetResult(asItWas));
                tokenResult = await BoundedAsync(RedemptionTimeout, t => tokens.RefreshAsync(tenant, asItWas.RefreshToken!, t));
            }
            catch (BffTokenException ex) when (ex.RejectsGrant)
            {
                logger.LogWarning(
                    ex, "BFF refresh failed for session {SessionRef}; treating as logged out.", BffSessionRef.Of(sessionId));
                await RemoveDeadAsync(sessionId);
                return null;
            }
            catch (Exception ex)
            {
                // A refusal is named by its status and OAuth code, so that a wrong client secret is easy to find.
                if (ex is BffTokenException { StatusCode: < 500, Error: not null } refused)
                    logger.LogWarning(
                        ex, "BFF refresh was refused with {Status} {Error} for session {SessionRef}; the session is kept.",
                        refused.StatusCode, refused.Error, BffSessionRef.Of(sessionId));
                else
                    logger.LogWarning(
                        ex, "BFF refresh could not be completed for session {SessionRef}; the session is kept.",
                        BffSessionRef.Of(sessionId));
                return Unrefreshed(current, DeferRetry(sessionId, ex as BffTokenException));
            }

            // The token presented is spent from here on: nothing may fail on the way to the write.
            _notBefore.TryRemove(sessionId, out _);
            var redeemed = Copy(current);
            redeemed.AccessToken = tokenResult.AccessToken;
            redeemed.RefreshToken = tokenResult.RefreshToken ?? current.RefreshToken;
            redeemed.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(tokenResult.ExpiresIn);
            if (tokenResult.IdToken is not null)
            {
                redeemed.IdToken = tokenResult.IdToken;
                await TryRefreshClaimsAsync(tenant, redeemed, tokenResult.IdToken);
            }

            var (saved, outcome) = await TrySaveAsync(redeemed, storedTokens);
            if (!saved)
            {
                // Held first and the sign-out looked for after: one that comes later than this finds it held. One
                // that came during the last attempt is no different from one during a write that succeeds.
                Hold(redeemed, storedTokens);
                if (!IsEnded(sessionId))
                {
                    // Room is made only now, so that a signed-out session does not take another's place.
                    while (_held.Count > MaxHeld)
                        _held.TryRemove(_held.MinBy(e => e.Value.Until).Key, out _);
                    return redeemed;
                }
            }

            _held.TryRemove(sessionId, out _);
            if (outcome is null)
            {
                // Signed out while the redemption was in the air: nobody else knows the token it returned.
                await RevokeQuietlyAsync(tenant, redeemed.RefreshToken!);
            }
            return outcome;
        }
        finally
        {
            // Stopped first: a renewal after the release would take the lease again.
            await stopRenewing.CancelAsync();
            await renewing;

            // A lease left behind would park every other replica on this session until the TTL ran out.
            if (holdsLease)
                await ReleaseGateAsync(leaseKey, sessionId, holder, leases is null ? LockStoreTtl : LeaseTtl);
        }
    }

    /// <summary>Keeps the lease for as long as the redemption and its save run. A renewal that fails is logged and
    /// tried again; the redemption goes on regardless, since its token is already spent.</summary>
    private async Task RenewLeaseAsync(string leaseKey, string sessionId, string holder, CancellationToken stop)
    {
        while (true)
        {
            await Task.Delay(LeaseTtl / 3, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stop.IsCancellationRequested)
                return;

            try
            {
                using var cts = new CancellationTokenSource(PrepareTimeout);
                // A renewal answered after the release would take the lease again, so it is given back.
                if (!await WaitForTakeAsync(
                        leases!.TryAcquireOrRenewAsync(leaseKey, holder, LeaseTtl, cts.Token), t => t.WaitAsync(cts.Token),
                        () => stop.IsCancellationRequested
                            ? ReleaseGateAsync(leaseKey, sessionId, holder, LeaseTtl)
                            : Task.CompletedTask))
                    logger.LogWarning(
                        "BFF refresh: the lease for session {SessionRef} is held elsewhere and was not renewed.",
                        BffSessionRef.Of(sessionId));
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    BffSessionRef.Scrub(ex, sessionId), "BFF refresh: the lease for session {SessionRef} could not be renewed.",
                    BffSessionRef.Of(sessionId));
            }
        }
    }

    /// <summary>Signs a session out: revokes its refresh token and removes it, without letting a refresh that is
    /// still running, or a result held in memory, write it back. Takes no cancellation: a browser that gives up
    /// while the identity provider is slow must still end up signed out.</summary>
    public async Task EndSessionAsync(BffSession session, BffTenantConfig? tenant)
    {
        var sessionId = session.SessionId;
        MarkEnded(sessionId);
        // Noted before the waits below: while they last, another session's failed write can take its place.
        _held.TryGetValue(sessionId, out var heldAtStart);

        // Another replica's refresh is waited for, so that its write lands before the removal and not after.
        // Under its own holder name: renewing the lease a refresh here holds, and releasing it, would not do.
        var leaseKey = LeaseKey(session);
        var holder = $"{_nodeId}-signout-{Guid.NewGuid():N}";
        var locked = HasCrossReplicaGate && await TryWaitForGateAsync(leaseKey, sessionId, holder, CancellationToken.None);
        void Failed(Exception error) => logger.LogWarning(
            error, "BFF logout: session {SessionRef} could not be signed out.", BffSessionRef.Of(sessionId));
        try
        {
            var stored = await BffSessionRef.CallAsync(sessionId, () => store.GetAsync(sessionId), Failed);
            var held = _held.TryGetValue(sessionId, out var heldNow) ? heldNow : heldAtStart;
            var refreshToken = held is not null && (stored is null || held.StoredTokens.Contains(stored.RefreshToken))
                ? held.Session.RefreshToken
                : stored?.RefreshToken ?? session.RefreshToken;
            if (tenant is not null && refreshToken is not null)
                await RevokeQuietlyAsync(tenant, refreshToken);
            await BffSessionRef.CallAsync(sessionId, () => store.RemoveAsync(sessionId), Failed);
            // Forgotten only once the session is removed: a sign-out that fails is tried again, and must find it.
            _held.TryRemove(sessionId, out _);
        }
        finally
        {
            if (locked)
                await ReleaseGateAsync(leaseKey, sessionId, holder, LeaseTtl);
        }
    }

    /// <summary>Writes a redeemed session, retrying. <c>Written</c> false means the store would not take it;
    /// otherwise <c>Session</c> is what the session now is, or null if it was signed out or removed meanwhile.</summary>
    private async Task<(bool Written, BffSession? Session)> TrySaveAsync(BffSession redeemed, string?[] storedTokens)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return (true, await BoundedAsync(SaveTimeout, t => SaveAsync(redeemed, storedTokens, attempt > 0, t)));
            }
            catch (Exception ex) when (attempt < SaveBackoff.Length)
            {
                logger.LogDebug(
                    BffSessionRef.Scrub(ex, redeemed.SessionId), "BFF refresh: writing session {SessionRef} failed; retrying.",
                    BffSessionRef.Of(redeemed.SessionId));
                await Task.Delay(SaveBackoff[attempt]);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    BffSessionRef.Scrub(ex, redeemed.SessionId), "BFF refresh: session {SessionRef} could not be written. The " +
                    "refreshed tokens are held in this instance's memory until it can be.",
                    BffSessionRef.Of(redeemed.SessionId));
                return (false, null);
            }
        }
    }

    private async Task<BffSession?> SaveAsync(BffSession redeemed, string?[] storedTokens, bool retrying, CancellationToken ct)
    {
        var sessionId = redeemed.SessionId;
        if (IsEnded(sessionId))
        {
            // A write reported as failed may have landed all the same.
            if (retrying)
                await store.RemoveAsync(sessionId, ct);
            return null;
        }

        // SetAsync creates as well as replaces, so a session that has gone must not be written.
        var stored = await store.GetAsync(sessionId, ct);
        // A read answered past the time limit may be older than what has been stored since, so nothing is written on
        // it, whether or not the store watches the token.
        ct.ThrowIfCancellationRequested();
        if (stored is null)
            return null;
        if (!storedTokens.Contains(stored.RefreshToken))
            return stored; // moved on since it was read; what is there is newer than this

        try
        {
            await store.SetAsync(redeemed, ct);
        }
        finally
        {
            // Checked again after the write, reported as failed or not: a sign-out marks the session before
            // removing it, so either this sees the mark or the removal comes after the write. Not under ct, which
            // may be why the write was reported as failed.
            if (IsEnded(sessionId))
                await store.RemoveAsync(sessionId, CancellationToken.None);
        }

        return IsEnded(sessionId) ? null : redeemed;
    }

    private async Task TryRefreshClaimsAsync(BffTenantConfig tenant, BffSession session, string idToken)
    {
        if (idTokens is null)
            return;

        // The refreshed id_token carries the user's CURRENT claims — a role granted since login arrives here,
        // not at the next login. Validated like the login token, and it must be the session's own subject; on
        // any failure the claims held stand.
        try
        {
            if (await BoundedAsync(ClaimsTimeout, t => idTokens.TryReadAsync(tenant, idToken, t)) is not { } refreshed)
                return;
            if (string.Equals(refreshed.Subject, session.Subject, StringComparison.Ordinal))
                session.Claims = BffClaims.Extract(refreshed);
            else
                logger.LogWarning(
                    "BFF refresh: id_token subject differs from session {SessionRef}; claims kept.",
                    BffSessionRef.Of(session.SessionId));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "BFF refresh: the id_token could not be read for session {SessionRef}; claims kept.",
                BffSessionRef.Of(session.SessionId));
        }
    }

    /// <summary>Revocation is best-effort and tried twice. The caller waits for it at most
    /// <see cref="RevokeTimeout"/>, whatever the token client or the discovery fetch in front of it does; what is
    /// still outstanding then carries on without it.</summary>
    private async Task RevokeQuietlyAsync(BffTenantConfig tenant, string refreshToken) =>
        await Task.WhenAny(RevokeWithRetryAsync(tenant, refreshToken), Task.Delay(RevokeTimeout, _time));

    /// <summary>Never faults. A <c>Retry-After</c> longer than what is left of <see cref="RevokeTimeout"/> ends it
    /// after the first attempt.</summary>
    private async Task RevokeWithRetryAsync(BffTenantConfig tenant, string refreshToken)
    {
        var started = _time.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var cts = new CancellationTokenSource(RevokeTimeout, _time);
                await tokens.RevokeAsync(tenant, refreshToken, cts.Token).WaitAsync(cts.Token);
                return;
            }
            catch (Exception ex) when (
                attempt == 1 && !((ex as BffTokenException)?.RetryAfter > RevokeTimeout - _time.GetElapsedTime(started)))
            {
                var asked = (ex as BffTokenException)?.RetryAfter;
                await Task.Delay(asked > RevokeRetryDelay ? asked.Value : RevokeRetryDelay, _time);
            }
            catch (Exception ex)
            {
                logger.LogWarning(BffSessionRef.Scrub(ex, refreshToken), "BFF refresh-token revocation failed on logout.");
                return;
            }
        }
    }

    private async Task RemoveDeadAsync(string sessionId)
    {
        _held.TryRemove(sessionId, out _);
        // The session is dead whether or not the store can remove it, so the request is answered as signed out.
        try
        {
            using var cts = new CancellationTokenSource(SaveTimeout);
            await store.RemoveAsync(sessionId, cts.Token).WaitAsync(cts.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                BffSessionRef.Scrub(ex, sessionId), "BFF refresh: session {SessionRef} has ended but could not be removed.",
                BffSessionRef.Of(sessionId));
        }
    }

    private BffSession? HeldFor(BffSession stored)
    {
        PurgeHeld();
        if (!_held.TryGetValue(stored.SessionId, out var held))
            return null;
        if (held.StoredTokens.Contains(stored.RefreshToken))
            return held.Session;

        // The store has moved on, so what is held is older than what it has.
        _held.TryRemove(stored.SessionId, out _);
        return null;
    }

    private void Hold(BffSession redeemed, string?[] storedTokens)
    {
        PurgeHeld();
        var until = DateTimeOffset.UtcNow + HeldLifetime;
        _held[redeemed.SessionId] = new Held(redeemed, storedTokens, until < redeemed.ExpiresAt ? until : redeemed.ExpiresAt);
    }

    private void PurgeHeld()
    {
        if (_held.IsEmpty)
            return;
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, held) in _held)
            if (held.Until <= now)
                _held.TryRemove(id, out _);
    }

    /// <summary>How many sessions have a refresh under way.</summary>
    internal int InFlightCount => _inflight.Count;

    /// <summary>How many redeemed sessions are waiting to be written.</summary>
    internal int HeldCount
    {
        get
        {
            PurgeHeld();
            return _held.Count;
        }
    }

    private void MarkEnded(string sessionId)
    {
        var now = DateTimeOffset.UtcNow;
        if (_ended.Count >= MaxEnded)
        {
            foreach (var (id, until) in _ended)
                if (until <= now)
                    _ended.TryRemove(id, out _);
            if (_ended.Count >= MaxEnded)
                _ended.TryRemove(_ended.MinBy(e => e.Value).Key, out _);
        }
        _ended[sessionId] = now + EndedRetention;
    }

    private bool IsEnded(string sessionId) => _ended.TryGetValue(sessionId, out var until) && until > DateTimeOffset.UtcNow;

    /// <summary>A copy to put redeemed tokens on: the object a store handed out may be the one it holds, and
    /// changing that one would pass for a write that had not happened.</summary>
    private static BffSession Copy(BffSession s) => new()
    {
        SessionId = s.SessionId,
        TenantKey = s.TenantKey,
        Sid = s.Sid,
        Subject = s.Subject,
        IdToken = s.IdToken,
        AccessToken = s.AccessToken,
        RefreshToken = s.RefreshToken,
        AccessTokenExpiresAt = s.AccessTokenExpiresAt,
        ExpiresAt = s.ExpiresAt,
        CreatedAt = s.CreatedAt,
        Claims = new Dictionary<string, string>(s.Claims),
    };

    private static async Task<T> BoundedAsync<T>(TimeSpan timeout, Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(timeout);
        return await call(cts.Token).WaitAsync(cts.Token); // bounded even if the callee ignores the token
    }

    /// <summary>The lease's name, which its store keeps and may log. The session id is the session cookie's value,
    /// so only its SHA-256 goes into it.</summary>
    private static string LeaseKey(BffSession session) =>
        $"bff-refresh:{session.TenantKey}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session.SessionId))).ToLowerInvariant()}";

    /// <summary>A redeemed session the store would not take, and the refresh tokens the store may have held at the
    /// time.</summary>
    private sealed record Held(BffSession Session, string?[] StoredTokens, DateTimeOffset Until);

    private sealed class Flight
    {
        public Task<BffSession?> Done { get; set; } = null!;

        /// <summary>Completes, with the session as it was, once the redemption has been out longer than callers
        /// wait.</summary>
        public TaskCompletionSource<BffSession> Overdue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Takes the session's refresh lock, or — if another replica holds it — waits for that replica's
    /// result and returns the session IT stored. Acquired is true when this node may redeem, and TakenAt is then
    /// when the lock was asked for.
    /// </summary>
    /// <remarks>
    /// The waiting side must never fall through to its own redemption: redeeming the same rotating
    /// token the holder is redeeming is precisely the "replay" the IdP answers by revoking the whole
    /// grant family. So when the wait runs out (a holder that is alive but stuck — a dead one's lock
    /// expires and we acquire) the answer is the session as it stands, not a second redemption. The
    /// token is normally still valid at that point, because the refresh threshold fires well before
    /// expiry; if it is not, the refresh is reported as unavailable and the session is kept.
    /// </remarks>
    private async Task<(bool Acquired, long TakenAt, BffSession? PeerResult)> AcquireOrFollowAsync(
        BffSession session, string leaseKey, string holder)
    {
        var deadline = DateTimeOffset.UtcNow + LeaseWait;

        while (true)
        {
            var askedAt = Stopwatch.GetTimestamp();
            using (var cts = new CancellationTokenSource(PrepareTimeout))
            {
                var taking = BffSessionRef.CallAsync(
                    session.SessionId, () => TryTakeGateAsync(leaseKey, session.SessionId, holder, LockStoreTtl, cts.Token));
                if (await WaitForTakeAsync(taking, t => t.WaitAsync(cts.Token),
                        () => ReleaseLateAsync(leaseKey, session.SessionId, holder, askedAt, LockStoreTtl)))
                    return (true, askedAt, null);
            }

            var peer = await BoundedAsync(
                PrepareTimeout, t => BffSessionRef.CallAsync(session.SessionId, () => store.GetAsync(session.SessionId, t)));
            if (peer is null)
                return (false, 0, null); // logged out underneath us
            if (!NeedsRefresh(peer))
                return (false, 0, peer); // the holder refreshed it — use its tokens, don't mint more

            // What this instance holds could not be written, and the lock in the way may be one it could not
            // release: served without the lock, and written by the request that next takes it.
            if (HeldFor(peer) is { } held && held.AccessTokenExpiresAt > DateTimeOffset.UtcNow)
                return (false, 0, IsEnded(session.SessionId) ? null : held);

            if (DateTimeOffset.UtcNow >= deadline)
            {
                logger.LogWarning(
                    "BFF refresh: another instance has held the refresh lock for session {SessionRef} " +
                    "longer than {Seconds}s. Serving the session unrefreshed rather than redeeming the " +
                    "same refresh token, which the IdP would read as replay.",
                    BffSessionRef.Of(session.SessionId), LeaseWait.TotalSeconds);
                return (false, 0, Unrefreshed(peer, RetryDelay));
            }

            await Task.Delay(LeasePollInterval);
        }
    }

    /// <summary>Takes the lock within <see cref="LeaseWait"/>, or says no. Never fails a sign-out.</summary>
    private async Task<bool> TryWaitForGateAsync(string leaseKey, string sessionId, string holder, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + LeaseWait;
        try
        {
            while (true)
            {
                var askedAt = Stopwatch.GetTimestamp();
                if (await WaitForTakeAsync(
                        TryTakeGateAsync(leaseKey, sessionId, holder, LeaseTtl, ct), t => t.WaitAsync(LeaseWait, ct),
                        () => ReleaseLateAsync(leaseKey, sessionId, holder, askedAt, LeaseTtl)))
                    return true;
                if (DateTimeOffset.UtcNow >= deadline)
                    return false;
                await Task.Delay(LeasePollInterval, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                BffSessionRef.Scrub(ex, sessionId), "BFF logout: the refresh lock for session {SessionRef} could not be taken.",
                BffSessionRef.Of(sessionId));
            return false;
        }
    }

    /// <summary>The answer when a refresh could not be done but the session stands: carry on with an access
    /// token that has not expired, otherwise report the refresh as unavailable.</summary>
    private static BffSession Unrefreshed(BffSession session, TimeSpan retryAfter) =>
        session.AccessTokenExpiresAt > DateTimeOffset.UtcNow
            ? session
            : throw new BffRefreshUnavailableException(retryAfter);

    /// <summary>Puts off the session's next attempt, by longer if the provider asked for it, and returns by how
    /// long.</summary>
    private TimeSpan DeferRetry(string sessionId, BffTokenException? failure)
    {
        // A 503 naming a shorter wait is taken at its word: the provider may be holding the refresh token open
        // to a retry for only a few more seconds.
        var floor = failure is { StatusCode: 503, RetryAfter: not null } ? MinRetryDelay : RetryDelay;
        var delay = failure?.RetryAfter is not { } wait ? RetryDelay
            : wait < floor ? floor : wait > MaxRetryDelay ? MaxRetryDelay : wait;
        var now = DateTimeOffset.UtcNow;
        if (_notBefore.Count >= MaxDeferredSessions)
        {
            foreach (var (id, until) in _notBefore)
                if (until <= now)
                    _notBefore.TryRemove(id, out _);
        }

        if (_notBefore.Count < MaxDeferredSessions)
            _notBefore[sessionId] = now + delay;
        return delay;
    }

    /// <summary>Takes whichever cross-replica lock the host supplied. Only called when one exists.</summary>
    private Task<bool> TryTakeGateAsync(
        string leaseKey, string sessionId, string holder, TimeSpan lockStoreTtl, CancellationToken ct) =>
        leases is not null
            ? leases.TryAcquireOrRenewAsync(leaseKey, holder, LeaseTtl, ct)
            : _lockStore!.TryAcquireRefreshLockAsync(sessionId, lockStoreTtl, ct);

    /// <summary>Waits for a lock request. One given up on may still be granted, and a lock nobody knows it holds
    /// would stand until it ran out: <paramref name="release"/> is run if it turns out to have been.</summary>
    private static async Task<bool> WaitForTakeAsync(
        Task<bool> taking, Func<Task<bool>, Task<bool>> wait, Func<Task> release)
    {
        try
        {
            return await wait(taking);
        }
        catch
        {
            _ = ReleaseIfGrantedAsync(taking, release);
            throw;
        }
    }

    private static async Task ReleaseIfGrantedAsync(Task<bool> taking, Func<Task> release)
    {
        try
        {
            if (!await taking)
                return;
        }
        catch (Exception)
        {
            return; // the caller has been told that the request failed
        }
        await release();
    }

    /// <summary>A lock store's release names no holder: once the time asked for is up, the lock may be
    /// another's.</summary>
    private Task ReleaseLateAsync(
        string leaseKey, string sessionId, string holder, long askedAt, TimeSpan lockStoreTtl) =>
        leases is null && Stopwatch.GetElapsedTime(askedAt) >= lockStoreTtl
            ? Task.CompletedTask
            : ReleaseGateAsync(leaseKey, sessionId, holder, leases is null ? lockStoreTtl : LeaseTtl);

    /// <summary>
    /// Hands the lock back, and never lets that failure reach the caller.
    /// </summary>
    /// <remarks>
    /// The refresh has already succeeded by the time this runs, so throwing here would replace a good
    /// session with an error over bookkeeping. Both locks carry a TTL precisely so an unreleased one
    /// costs this session one <paramref name="ttl"/> and nothing more — <c>ILeaseProvider.ReleaseAsync</c>
    /// documents itself as never throwing, but <see cref="IBffRefreshLockStore"/> is implemented by hosts,
    /// and a store whose backend is momentarily unreachable must not be able to fail a refresh that is
    /// already done.
    /// </remarks>
    private async Task ReleaseGateAsync(string leaseKey, string sessionId, string holder, TimeSpan ttl)
    {
        try
        {
            var release = leases is not null
                ? leases.ReleaseAsync(leaseKey, holder, CancellationToken.None)
                : _lockStore!.ReleaseRefreshLockAsync(sessionId, CancellationToken.None);
            // Bounded: the caller is waiting. Not cancelled, so that a release which is only slow still happens.
            await release.WaitAsync(SaveTimeout);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                BffSessionRef.Scrub(ex, sessionId), "BFF refresh: releasing the refresh lock for session {SessionRef} failed; " +
                "it expires on its own in {Seconds}s.", BffSessionRef.Of(sessionId), ttl.TotalSeconds);
        }
    }

    private bool NeedsRefresh(BffSession session)
        => session.AccessTokenExpiresAt - DateTimeOffset.UtcNow <= TimeSpan.FromSeconds(_o.RefreshThresholdSeconds);
}

/// <summary>A session's access token has expired and could not be renewed for now. The session is still valid,
/// so this is answered with a retryable failure rather than a sign-out.</summary>
internal sealed class BffRefreshUnavailableException(TimeSpan retryAfter)
    : Exception("The access token has expired and could not be refreshed yet.")
{
    public int RetryAfterSeconds { get; } = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
}
