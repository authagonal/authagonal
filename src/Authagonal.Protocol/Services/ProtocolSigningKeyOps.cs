using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Protocol.Services;

/// <summary>
/// Signing-key operations — generation, rotation checks, JWKS assembly, EC key serialization.
/// Public so host-side rotation services (e.g. cluster-aware rotation) can reuse them.
///
/// Authagonal signs JWTs with ES256 (ECDSA P-256 + SHA-256). Per-token signing cost is roughly
/// an order of magnitude lower than RSA-2048; tokens and JWKS are smaller. Historical RSA keys
/// in storage are ignored at refresh time and replaced.
/// </summary>
public static class ProtocolSigningKeyOps
{
    public const string Algorithm = SecurityAlgorithms.EcdsaSha256;
    private const string CurveName = "P-256";

    /// <summary>Resource name the generation lease contends on.</summary>
    private const string KeyGenerationLease = "authagonal-signing-key-generation";

    /// <summary>
    /// Long enough to cover a key generation plus the store round-trips, short enough that a node
    /// that dies mid-generation does not block the cluster for long.
    /// </summary>
    private static readonly TimeSpan KeyGenerationLeaseTtl = TimeSpan.FromSeconds(30);

    /// <param name="lease">
    /// Cluster lease provider, when the host has one. Generation is single-writer under it.
    /// </param>
    /// <param name="nodeId">This node's identity, for the lease.</param>
    /// <remarks>
    /// Generation used to be unguarded, and every node runs this at startup and again on each cache
    /// refresh. The rotation service that IS leader-gated only ever DEACTIVATES — it never generates —
    /// so its doc comment's "only the cluster leader performs the rotation to avoid concurrent key
    /// generation" described a guarantee nothing implemented. Worse, KeyRotationEnabled defaults to
    /// false, so in the default configuration rollover at expiry is driven entirely by this path, on
    /// every replica at once, with StoreAsync an unconditional upsert on every provider and
    /// GetActiveKeyAsync returning the FIRST active row — several simultaneously-active keys are
    /// representable, and which one is "the" active key can flap between reads.
    ///
    /// The lease makes generation single-writer wherever the host has one. Where it does not — a
    /// single-node deployment, or a host that registered no provider — behaviour is unchanged, which
    /// is correct: one node cannot race itself.
    /// </remarks>
    public static async Task<SigningKeyInfo> EnsureActiveKeyAsync(
        ISigningKeyStore keyStore, int keyLifetimeDays, ILogger logger, CancellationToken ct = default,
        ILeaseProvider? lease = null, string? nodeId = null, int rotationLeadTimeDays = 0)
    {
        // NullLogger: the misconfiguration this reports is reported by PublishSuccessorIfDueAsync, which
        // runs immediately after this on the same refresh. Passing the real logger here would emit the same
        // error twice per refresh.
        var (_, successorFloor) = PublishAheadThresholds(
            keyLifetimeDays, rotationLeadTimeDays, NullLogger.Instance);
        var now = DateTimeOffset.UtcNow;
        var activeKey = await keyStore.GetActiveKeyAsync(ct);

        if (!NeedsGeneration(activeKey, now))
            return await ReadableActiveKeyAsync(keyStore, activeKey!, successorFloor, logger, ct);

        var holdsLease = false;
        if (lease is not null && !string.IsNullOrEmpty(nodeId))
        {
            try
            {
                holdsLease = await lease.TryAcquireOrRenewAsync(KeyGenerationLease, nodeId, KeyGenerationLeaseTtl, ct);
            }
            catch (Exception ex)
            {
                // A lease backend that is down must not stop the server from having a signing key —
                // an IdP that cannot sign is completely unavailable, which is worse than a duplicate
                // key. Proceed unguarded and say so.
                logger.LogWarning(ex, "Signing-key generation lease unavailable; generating without it");
            }

            if (!holdsLease)
            {
                // Another node is generating. Re-read rather than racing it; only generate if it did
                // not produce one, so a lease holder that dies mid-generation still resolves.
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                activeKey = await keyStore.GetActiveKeyAsync(ct);
                if (!NeedsGeneration(activeKey, DateTimeOffset.UtcNow))
                    return await ReadableActiveKeyAsync(keyStore, activeKey!, successorFloor, logger, ct);
            }
        }

        try
        {
            // Re-read under the lease: another node may have generated between the first read and the
            // acquisition, and generating again would deactivate the key it just published.
            if (holdsLease)
            {
                activeKey = await keyStore.GetActiveKeyAsync(ct);
                if (!NeedsGeneration(activeKey, DateTimeOffset.UtcNow))
                    return await ReadableActiveKeyAsync(keyStore, activeKey!, successorFloor, logger, ct);
            }

            var all = await keyStore.GetAllAsync(ct);
            var current = DateTimeOffset.UtcNow;

            // The first active row cannot sign, but another active one may: a successor already stored by a
            // take-over whose deactivation did not happen, or a second key beside this one.
            if (OtherSigningKey(all, current) is { } other)
            {
                await DeactivatePassedOverAsync(keyStore, all, activeKey, current, logger, ct);
                return other;
            }

            // Promote the successor that was published ahead, if there is one.
            //
            // This deactivated the old key and generated its replacement in the same breath, and
            // BuildSigningCredentials then made that brand-new key the signer immediately — so a kid first
            // appeared in JWKS at the exact instant it started signing. Peers cache keys for
            // SigningKeyCacheRefreshMinutes and both JWKS endpoints send `max-age=3600`, so every token minted
            // under the new key was rejected by peer nodes and by any shared cache until their TTL lapsed.
            // Both endpoints' comments assert the opposite — "the next key is published days ahead of use, so
            // a short shared cache is always safe" — and SigningKeyRotationTests
            // .Rotation_PublishAhead_NewKeyActive_OldKeyStillInJwks is named for a publish-ahead that did not
            // exist.
            //
            // PublishSuccessorIfDueAsync puts the successor in the store INACTIVE well before this point, and
            // BuildJwksAsync publishes every unexpired key regardless of IsActive — so by the time it is
            // promoted here, every peer and every cache has already seen it.
            var successor = FindPublishedSuccessor(all, current, successorFloor);
            if (successor is not null)
            {
                logger.LogInformation(
                    "Promoting pre-published signing key {KeyId} (published {Age:F0}h ago) to active",
                    successor.KeyId, (DateTimeOffset.UtcNow - successor.CreatedAt).TotalHours);

                // Stored first: should the write fail, the old row is still the active one and the next call tries again.
                successor.IsActive = true;
                await keyStore.StoreAsync(successor, ct);
                await DeactivatePassedOverAsync(keyStore, all, activeKey, current, logger, ct);
                return successor;
            }

            // An unexpired key that cannot be read is not a missing key. Generating over it would have every node
            // mint a new key for as long as the cipher is unavailable.
            var unreadable = UnreadableUnexpired(all, current);
            if (unreadable.Count > 0)
                throw UnreadableKeys(unreadable, logger);

            // Nothing was published ahead — first boot, or a key that expired faster than the publish-ahead
            // window. Mint one now and accept the cache lag, which is the old behaviour and the only option.
            logger.LogInformation(
                "Active signing key missing/expired/unsupported algorithm and no successor was published "
                + "ahead. Generating a new ES256 key, which peers will not know until their key cache "
                + "refreshes.");

            if (activeKey is not null)
                await keyStore.DeactivateKeyAsync(activeKey.KeyId, ct);

            activeKey = GenerateNewKey(DateTimeOffset.UtcNow, keyLifetimeDays);
            await keyStore.StoreAsync(activeKey, ct);
            return activeKey;
        }
        finally
        {
            if (holdsLease && lease is not null && nodeId is not null)
            {
                try { await lease.ReleaseAsync(KeyGenerationLease, nodeId, CancellationToken.None); }
                catch { /* best effort — the lease expires on its own */ }
            }
        }
    }

    /// <summary>
    /// How far ahead of the moment a key could first be PROMOTED its successor is published.
    /// </summary>
    /// <remarks>
    /// Has to exceed the longest window in which another party could still be holding a stale key set: the
    /// JWKS <c>max-age</c> both endpoints send (1 hour) and the in-process
    /// <c>SigningKeyCacheRefreshMinutes</c>. A day is generously past both and costs only one extra published
    /// key, which is what a JWKS is for.
    /// <para>
    /// This is a margin on top of the rotation lead time, not an absolute window against expiry. Measuring it
    /// against expiry is what made publish-ahead dead code whenever <c>Auth:KeyRotationEnabled</c> was on:
    /// <see cref="CheckAndRotateAsync"/> retires the key at <c>KeyRotationLeadTimeDays</c> (14 by default),
    /// thirteen days before a one-day window against expiry would ever open, so no successor was ever
    /// published and <see cref="EnsureActiveKeyAsync"/> minted a key that signed the instant it appeared.
    /// </para>
    /// </remarks>
    private static readonly TimeSpan PublishAheadMargin = TimeSpan.FromDays(1);

    /// <summary>
    /// The two coupled thresholds publish-ahead needs, derived from the host's rotation lead time.
    /// </summary>
    /// <param name="rotationLeadTimeDays">
    /// How far before expiry <see cref="CheckAndRotateAsync"/> retires the active key, or 0 when the host
    /// runs no rotation service and a key is only ever replaced once it has actually expired.
    /// </param>
    /// <returns>
    /// <c>PublishWhenRemaining</c>: publish once the active key has this much life left. Null when the
    /// configuration cannot support publish-ahead at all.
    /// <c>SuccessorFloor</c>: minimum remaining life for an inactive key to count as a published successor
    /// rather than a retired one.
    /// </returns>
    /// <remarks>
    /// A retired key has at most <c>rotationLeadTimeDays</c> left, by construction — that is why it was
    /// retired. A freshly published successor has a full lifetime. The floor has to sit between the two,
    /// which needs the lifetime to be more than twice the publish point. On the defaults it is: 90d against
    /// 15d. When it is not, publish-ahead is refused loudly rather than silently inverting and promoting the
    /// key rotation just retired.
    /// </remarks>
    private static (TimeSpan? PublishWhenRemaining, TimeSpan SuccessorFloor) PublishAheadThresholds(
        int keyLifetimeDays, int rotationLeadTimeDays, ILogger logger)
    {
        var lifetime = TimeSpan.FromDays(keyLifetimeDays);
        var lead = TimeSpan.FromDays(Math.Max(0, rotationLeadTimeDays));
        var publishWhen = lead + PublishAheadMargin;

        if (lifetime <= publishWhen * 2)
        {
            logger.LogError(
                "Signing-key rotation lead time ({Lead:F0}d) is too large for the key lifetime "
                + "({Lifetime:F0}d): a key would be retired before its successor could be published far "
                + "enough ahead to be told apart from it. Publish-ahead is DISABLED, so a new key will not "
                + "be in JWKS before it starts signing and verifiers may reject tokens for up to the JWKS "
                + "max-age. Set the lead time below {Max:F0}d.",
                lead.TotalDays, lifetime.TotalDays,
                (lifetime / 2).TotalDays - PublishAheadMargin.TotalDays);

            // The floor is still the publish point, NOT lifetime/2. A retired key has at most `lead`
            // remaining, and with a lead time this large lifetime/2 sits BELOW that — so it would classify
            // the key rotation just retired as a published successor and promote it straight back, which is
            // the original defect. Publishing is off; excluding retired keys is not optional.
            return (null, publishWhen);
        }

        return (publishWhen, publishWhen);
    }

    /// <summary>
    /// An unexpired, inactive key already in the store — the successor published ahead of promotion.
    /// </summary>
    /// <remarks>
    /// <paramref name="successorFloor"/> is what separates a PUBLISHED SUCCESSOR from a RETIRED key. Both
    /// are inactive and unexpired, and the first version of this looked only at IsActive — so immediately
    /// after <see cref="CheckAndRotateAsync"/> deactivated the outgoing key, this found that very key and
    /// promoted it straight back. The suite caught it:
    /// <c>Rotation_PublishAhead_NewKeyActive_OldKeyStillInJwks</c> failed with <c>fresh.KeyId == old.KeyId</c>.
    /// <para>
    /// Newest first, so a store that somehow holds several inactive keys promotes the freshest rather than one
    /// about to expire. Keys past their own expiry are skipped: they are retained in JWKS for verification
    /// (see <c>JwksRetentionGrace</c>) but must never be promoted to signer.
    /// </para>
    /// </remarks>
    private static SigningKeyInfo? FindPublishedSuccessor(
        IReadOnlyList<SigningKeyInfo> all, DateTimeOffset now, TimeSpan successorFloor) =>
        SuccessorCandidates(all, now, successorFloor).FirstOrDefault(k => ReadFailure(k) is null);

    /// <summary>The published successor that can take over at <paramref name="at"/>, by the rule that promotes it.</summary>
    internal static SigningKeyInfo? FindSuccessor(
        IReadOnlyList<SigningKeyInfo> keys, DateTimeOffset at, int keyLifetimeDays, int rotationLeadTimeDays)
    {
        var (_, successorFloor) = PublishAheadThresholds(keyLifetimeDays, rotationLeadTimeDays, NullLogger.Instance);
        return FindPublishedSuccessor(keys, at, successorFloor);
    }

    private static IEnumerable<SigningKeyInfo> SuccessorCandidates(
        IReadOnlyList<SigningKeyInfo> all, DateTimeOffset now, TimeSpan successorFloor) =>
        all.Where(k => !k.IsActive
                       && !k.Deactivated
                       && k.ExpiresAt > now
                       && k.ExpiresAt - now > successorFloor
                       && IsSupportedAlgorithm(k.Algorithm))
            .OrderByDescending(k => k.CreatedAt);

    /// <summary>Why a stored key cannot be used, or null when it can.</summary>
    private static Exception? ReadFailure(SigningKeyInfo key)
    {
        if (key.ReadError is not null)
            return key.ReadError;

        try
        {
            using var ecdsa = ECDsa.Create(DeserializeEcParameters(key.KeyMaterialJson));
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>The key that signs when the first active one cannot be read.</summary>
    private static SigningKeyInfo? OtherSigningKey(IReadOnlyList<SigningKeyInfo> keys, DateTimeOffset now) =>
        keys.Where(k => k.IsActive && CanSign(k, now)).OrderByDescending(k => k.CreatedAt).FirstOrDefault();

    internal static bool CanSign(SigningKeyInfo key, DateTimeOffset now) =>
        key.ExpiresAt > now && IsSupportedAlgorithm(key.Algorithm) && ReadFailure(key) is null;

    private static List<(SigningKeyInfo Key, Exception Error)> UnreadableUnexpired(
        IEnumerable<SigningKeyInfo> keys, DateTimeOffset now) =>
        keys.Where(k => k.ExpiresAt > now && IsSupportedAlgorithm(k.Algorithm))
            .Select(k => (Key: k, Error: ReadFailure(k)))
            .Where(k => k.Error is not null)
            .Select(k => (k.Key, k.Error!))
            .ToList();

    private static InvalidOperationException UnreadableKeys(
        List<(SigningKeyInfo Key, Exception Error)> unreadable, ILogger logger)
    {
        foreach (var (key, error) in unreadable)
            logger.LogError(error, "Signing key {KeyId} is unexpired and cannot be read", key.KeyId);

        return new InvalidOperationException(
            $"Signing key(s) {string.Join(", ", unreadable.Select(k => k.Key.KeyId))} cannot be read and no other "
            + "active, unexpired key can sign. No replacement is generated, because the at-rest cipher may only be "
            + "temporarily unavailable. Restore access to it, or remove the row if its key is lost for good.",
            unreadable[0].Error);
    }

    /// <summary>
    /// The active key itself when it can be read, otherwise another active, unexpired key that can.
    /// </summary>
    private static async Task<SigningKeyInfo> ReadableActiveKeyAsync(
        ISigningKeyStore keyStore, SigningKeyInfo activeKey, TimeSpan successorFloor, ILogger logger,
        CancellationToken ct)
    {
        var error = ReadFailure(activeKey);
        if (error is null)
            return activeKey;

        var now = DateTimeOffset.UtcNow;
        var all = await keyStore.GetAllAsync(ct);
        var other = OtherSigningKey(all, now);
        if (other is not null)
        {
            await DeactivatePassedOverAsync(keyStore, all, passedOver: null, now, logger, ct);
            return other;
        }

        // The key that signed beside the unreadable one has expired: its published successor takes over. Stored first:
        // only the expired row, still active, says that a take-over is due, so a failed write can be tried again.
        var expired = all.Where(k => k.IsActive && k.ExpiresAt <= now).ToList();
        if (expired.Count > 0
            && SuccessorCandidates(all, now, successorFloor).FirstOrDefault(k => ReadFailure(k) is null) is { } successor)
        {
            logger.LogInformation("Promoting pre-published signing key {KeyId} to active", successor.KeyId);
            successor.IsActive = true;
            await keyStore.StoreAsync(successor, ct);
            await DeactivatePassedOverAsync(keyStore, all, passedOver: null, now, logger, ct);
            return successor;
        }

        var unreadable = UnreadableUnexpired(all, now);
        if (unreadable.All(k => k.Key.KeyId != activeKey.KeyId))
            unreadable.Insert(0, (activeKey, error));
        throw UnreadableKeys(unreadable, logger);
    }

    /// <summary>
    /// Deactivates expired rows left active beside the key that signs, and the row it takes over from, or one could
    /// later be read as the active key ahead of it. A failure is logged and does not fail a call that has a key to
    /// sign with.
    /// </summary>
    /// <param name="passedOver">The row that was read as active and cannot sign, expired or not.</param>
    private static async Task DeactivatePassedOverAsync(
        ISigningKeyStore keyStore, IReadOnlyList<SigningKeyInfo> all, SigningKeyInfo? passedOver, DateTimeOffset now,
        ILogger logger, CancellationToken ct)
    {
        foreach (var key in all.Where(k => k.IsActive && (k.ExpiresAt <= now || k.KeyId == passedOver?.KeyId)))
        {
            try
            {
                await keyStore.DeactivateKeyAsync(key.KeyId, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Signing key {KeyId} could not be deactivated", key.KeyId);
            }
        }
    }

    /// <summary>
    /// Publishes the next signing key ahead of its use, so no verifier meets it for the first time in a token.
    /// </summary>
    /// <remarks>
    /// Stored INACTIVE: <see cref="BuildJwksAsync"/> advertises every unexpired key whatever its IsActive
    /// state, while signing is chosen by <c>GetActiveKeyAsync</c>. So the successor is published and unused
    /// until <see cref="EnsureActiveKeyAsync"/> promotes it, which is exactly what both JWKS endpoints already
    /// told callers happens.
    /// <para>
    /// Idempotent, and lease-guarded like generation is: a cluster must publish ONE successor, not one per
    /// node. Returns true when it published, so the caller can log it.
    /// </para>
    /// </remarks>
    public static async Task<bool> PublishSuccessorIfDueAsync(
        ISigningKeyStore keyStore,
        int keyLifetimeDays,
        ILogger logger,
        CancellationToken ct = default,
        Authagonal.Core.Clustering.ILeaseProvider? lease = null,
        string? nodeId = null,
        int rotationLeadTimeDays = 0)
    {
        var (publishWhenRemaining, successorFloor) =
            PublishAheadThresholds(keyLifetimeDays, rotationLeadTimeDays, logger);

        if (publishWhenRemaining is null)
            return false;

        var now = DateTimeOffset.UtcNow;
        var activeKey = await keyStore.GetActiveKeyAsync(ct);

        // No active key at all is EnsureActiveKeyAsync's job, not this one.
        if (activeKey is null)
            return false;

        // What falls due is the key that signs, which is another active one when the first cannot sign.
        if (!CanSign(activeKey, now))
            activeKey = OtherSigningKey(await keyStore.GetAllAsync(ct), now) ?? activeKey;

        if (activeKey.ExpiresAt - now > publishWhenRemaining)
            return false;

        // Already published — nothing to do. Checked before taking the lease so the common case is one read.
        if (!SuccessorWanted(await keyStore.GetAllAsync(ct), successorFloor, logger))
            return false;

        var holdsLease = false;
        if (lease is not null && !string.IsNullOrEmpty(nodeId))
        {
            try
            {
                holdsLease = await lease.TryAcquireOrRenewAsync(KeyGenerationLease, nodeId, KeyGenerationLeaseTtl, ct);
            }
            catch (Exception ex)
            {
                // Unlike generation, publishing ahead is not urgent: if the lease backend is down, skip this
                // pass and try again on the next refresh rather than risk every node publishing its own.
                logger.LogWarning(ex, "Signing-key publish-ahead lease unavailable; skipping this pass");
                return false;
            }

            if (!holdsLease)
            {
                // Said out loud, because a lease that NEVER grants turns this control off permanently and
                // silently. NeverLeaseProvider is installed container-wide by Cluster:RunLeaderElection=false
                // and by each UseAzureStorageBus/UseAwsDynamoBus/UseSqlBus helper, so a whole Deployment can
                // be in that state with nothing to distinguish it from a healthy one until a key expires.
                // Generation deliberately proceeds on the same refusal (an IdP that cannot sign is down);
                // publishing cannot, because two nodes publishing two successors is the race the lease exists
                // to prevent. The Server host's SigningKeyPublishAheadWarning reports the permanent case at
                // boot, which is where it can actually be acted on; this covers the transient one.
                logger.LogInformation(
                    "Signing-key publish-ahead skipped: another node holds the generation lease, or this "
                    + "node can never hold one. The active key expires in {Hours:F0}h; if no node publishes "
                    + "a successor before then, its replacement will not be in JWKS before it signs.",
                    (activeKey.ExpiresAt - now).TotalHours);
                return false;
            }
        }

        try
        {
            // Re-read under the lease: another node may have published between the check above and here.
            if (!SuccessorWanted(await keyStore.GetAllAsync(ct), successorFloor, logger))
                return false;

            var successor = GenerateNewKey(DateTimeOffset.UtcNow, keyLifetimeDays);
            successor.IsActive = false;
            await keyStore.StoreAsync(successor, ct);

            logger.LogInformation(
                "Published successor signing key {KeyId} ahead of use; active key {ActiveKeyId} expires in "
                + "{Hours:F0}h. It will be promoted to signer only after every verifier has had the chance to "
                + "see it.",
                successor.KeyId, activeKey.KeyId, (activeKey.ExpiresAt - now).TotalHours);

            return true;
        }
        finally
        {
            if (holdsLease && lease is not null && nodeId is not null)
            {
                try { await lease.ReleaseAsync(KeyGenerationLease, nodeId, CancellationToken.None); }
                catch { /* best effort — the lease expires on its own */ }
            }
        }
    }

    /// <summary>
    /// Whether to publish a successor. None is wanted while a readable one is held, and unreadable ones must not pile
    /// up: one is replaced once, since one damaged row must not end in an outage at expiry.
    /// </summary>
    private static bool SuccessorWanted(
        IReadOnlyList<SigningKeyInfo> held, TimeSpan successorFloor, ILogger logger)
    {
        var now = DateTimeOffset.UtcNow;
        var successors = SuccessorCandidates(held, now, successorFloor).ToList();
        if (successors.Any(k => ReadFailure(k) is null))
            return false;

        if (successors.Count >= 2)
        {
            logger.LogError(ReadFailure(successors[0]),
                "Successor signing keys {KeyIds} cannot be read; no other is published. Restore access to the at-rest "
                + "cipher, or remove the rows if their keys are lost for good",
                string.Join(", ", successors.Select(k => k.KeyId)));
            return false;
        }

        // Only just published and already unreadable points at the cipher, so it is replaced once it is an hour old.
        if (successors.Any(k => now - k.CreatedAt < TimeSpan.FromHours(1)))
        {
            logger.LogWarning("The published successor signing key cannot be read; not publishing another yet");
            return false;
        }

        return true;
    }

    private static bool NeedsGeneration(SigningKeyInfo? key, DateTimeOffset now) =>
        key is null || key.ExpiresAt <= now || !IsSupportedAlgorithm(key.Algorithm);

    /// <summary>
    /// Checks whether the active signing key is approaching expiry and rotates if so.
    /// Returns true if rotation occurred. Callers should <c>ForceRefreshAsync</c> the key
    /// manager after a successful rotation so the new key is picked up promptly.
    /// </summary>
    public static async Task<bool> CheckAndRotateAsync(
        ISigningKeyStore keyStore, int keyLifetimeDays, int leadTimeDays,
        ILogger logger, CancellationToken ct = default)
    {
        var activeKey = await keyStore.GetActiveKeyAsync(ct);
        if (activeKey is null)
        {
            logger.LogWarning("No active signing key found — will be generated on next refresh");
            return false;
        }

        var timeUntilExpiry = activeKey.ExpiresAt - DateTimeOffset.UtcNow;
        var rotationThreshold = TimeSpan.FromDays(leadTimeDays);

        if (timeUntilExpiry > rotationThreshold)
        {
            logger.LogDebug(
                "Active key {KeyId} expires in {Days:F0} days — no rotation needed (threshold: {Threshold} days)",
                activeKey.KeyId, timeUntilExpiry.TotalDays, leadTimeDays);
            return false;
        }

        logger.LogInformation(
            "Active key {KeyId} expires in {Days:F0} days (threshold: {Threshold} days). Rotating",
            activeKey.KeyId, timeUntilExpiry.TotalDays, leadTimeDays);

        await keyStore.DeactivateKeyAsync(activeKey.KeyId, ct);
        return true;
    }

    public static SigningCredentials BuildSigningCredentials(SigningKeyInfo key)
    {
        if (key.ReadError is not null)
            throw new InvalidOperationException($"Signing key '{key.KeyId}' could not be read from the store.", key.ReadError);

        var ecParams = DeserializeEcParameters(key.KeyMaterialJson);
        var ecdsa = ECDsa.Create(ecParams);
        var securityKey = new ECDsaSecurityKey(ecdsa) { KeyId = key.KeyId };
        return new SigningCredentials(securityKey, Algorithm);
    }

    /// <summary>
    /// How long a key stays published after its own expiry.
    /// </summary>
    /// <remarks>
    /// A key was dropped from JWKS at exactly <c>ExpiresAt</c>, with no grace for the tokens already
    /// minted under it. Access tokens live 1800s by default, so every token signed in the half hour
    /// before expiry was still inside its own <c>exp</c> while its <c>kid</c> had already vanished —
    /// and every relying party rejected it. A verification key is needed for as long as any token it
    /// signed can still be live, which is a different lifetime from "may still be used for signing".
    /// </remarks>
    public static readonly TimeSpan JwksRetentionGrace = SigningKeyInfo.RetentionGrace;

    /// <summary>The JWKS of the stored keys. Throws what reading a key still inside its retention threw: a set without
    /// it would replace a good one for a caller that serves what this returns.</summary>
    public static async Task<List<JsonWebKey>> BuildJwksAsync(
        ISigningKeyStore keyStore, CancellationToken ct = default)
    {
        var keys = await keyStore.GetAllAsync(ct);
        // Back by the grace, so that an expired key BuildJwks would still publish counts too.
        if (UnreadableUnexpired(keys, DateTimeOffset.UtcNow - JwksRetentionGrace) is [var first, ..])
            ExceptionDispatchInfo.Throw(first.Error);

        return BuildJwks(keys, NullLogger.Instance);
    }

    /// <param name="published">What this node served before. A key that is still stored and inside its retention but
    /// cannot be read just now keeps the public key from there: the tokens it signed are still live.</param>
    internal static List<JsonWebKey> BuildJwks(
        IReadOnlyList<SigningKeyInfo> allKeys, ILogger logger, IReadOnlyList<JsonWebKey>? published = null)
    {
        var now = DateTimeOffset.UtcNow;
        var validKeys = new List<JsonWebKey>();

        foreach (var keyInfo in allKeys)
        {
            // Retained past expiry — see JwksRetentionGrace. Publishing a key is not authorising its
            // use: signing is gated separately, on ExpiresAt itself.
            if (keyInfo.ExpiresAt.Add(JwksRetentionGrace) <= now) continue;
            if (!IsSupportedAlgorithm(keyInfo.Algorithm)) continue;

            if (ReadFailure(keyInfo) is { } error)
            {
                var kept = published?.FirstOrDefault(k => k.Kid == keyInfo.KeyId);
                if (kept is null)
                {
                    logger.LogError(error, "Signing key {KeyId} cannot be read and is left out of the JWKS", keyInfo.KeyId);
                    continue;
                }

                logger.LogError(error,
                    "Signing key {KeyId} cannot be read; its public key stays in the JWKS as published before",
                    keyInfo.KeyId);
                validKeys.Add(kept);
                continue;
            }

            validKeys.Add(BuildJwk(keyInfo));
        }

        return validKeys;
    }

    internal static JsonWebKey BuildJwk(SigningKeyInfo key)
    {
        // Hand-build the JWK rather than using JsonWebKeyConverter — older versions of
        // Microsoft.IdentityModel don't reliably populate Crv from an in-memory ECDsa
        // when the curve was attached via ECParameters (vs. from a key file).
        var ecParams = DeserializeEcParameters(key.KeyMaterialJson);
        return new JsonWebKey
        {
            Kty = "EC",
            Crv = CurveName,
            X = ecParams.Q.X is null ? null : Base64UrlEncoder.Encode(ecParams.Q.X),
            Y = ecParams.Q.Y is null ? null : Base64UrlEncoder.Encode(ecParams.Q.Y),
            Kid = key.KeyId,
            Use = JsonWebKeyUseNames.Sig,
            Alg = Algorithm,
        };
    }

    public static SigningKeyInfo GenerateNewKey(DateTimeOffset now, int lifetimeDays)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ecParams = ecdsa.ExportParameters(includePrivateParameters: true);

        return new SigningKeyInfo
        {
            KeyId = Guid.NewGuid().ToString("N"),
            Algorithm = Algorithm,
            KeyMaterialJson = SerializeEcParameters(ecParams),
            IsActive = true,
            CreatedAt = now,
            ExpiresAt = now.AddDays(lifetimeDays)
        };
    }

    private static bool IsSupportedAlgorithm(string algorithm) =>
        string.Equals(algorithm, Algorithm, StringComparison.Ordinal);

    /// <summary>
    /// Converts a <see cref="JsonWebKey"/> back to a typed <see cref="SecurityKey"/>
    /// so JwtBearer's signature-validation pipeline can resolve a CryptoProviderFactory
    /// reliably. Used wherever we need to validate tokens against the keys advertised
    /// in the JWKS.
    /// </summary>
    public static SecurityKey JwkToSecurityKey(JsonWebKey jwk) => jwk.Kty switch
    {
        "EC" => new ECDsaSecurityKey(ECDsa.Create(new ECParameters
        {
            Curve = jwk.Crv switch
            {
                "P-256" => ECCurve.NamedCurves.nistP256,
                "P-384" => ECCurve.NamedCurves.nistP384,
                "P-521" => ECCurve.NamedCurves.nistP521,
                _ => throw new InvalidOperationException($"Unsupported EC curve: {jwk.Crv}"),
            },
            Q = new ECPoint
            {
                X = Base64UrlEncoder.DecodeBytes(jwk.X),
                Y = Base64UrlEncoder.DecodeBytes(jwk.Y),
            }
        }))
        { KeyId = jwk.Kid },
        "RSA" => new RsaSecurityKey(new RSAParameters
        {
            Modulus = Base64UrlEncoder.DecodeBytes(jwk.N),
            Exponent = Base64UrlEncoder.DecodeBytes(jwk.E),
        })
        { KeyId = jwk.Kid },
        _ => jwk,
    };

    private static string SerializeEcParameters(ECParameters p)
    {
        var dict = new Dictionary<string, string> { ["Curve"] = CurveName };
        if (p.D is not null) dict["D"] = Convert.ToBase64String(p.D);
        if (p.Q.X is not null) dict["QX"] = Convert.ToBase64String(p.Q.X);
        if (p.Q.Y is not null) dict["QY"] = Convert.ToBase64String(p.Q.Y);
        return JsonSerializer.Serialize(dict, ProtocolJsonContext.Default.DictionaryStringString);
    }

    private static ECParameters DeserializeEcParameters(string json)
    {
        var dict = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.DictionaryStringString)
            ?? throw new InvalidOperationException("Failed to deserialize EC parameters");

        if (!dict.TryGetValue("QX", out var qx) || !dict.TryGetValue("QY", out var qy))
            throw new InvalidOperationException("EC parameter blob missing QX/QY (legacy RSA key?)");

        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = dict.TryGetValue("D", out var d) ? Convert.FromBase64String(d) : null,
            Q = new ECPoint
            {
                X = Convert.FromBase64String(qx),
                Y = Convert.FromBase64String(qy),
            }
        };
    }
}
