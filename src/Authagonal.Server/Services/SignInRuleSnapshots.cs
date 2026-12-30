using System.Collections.Concurrent;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services;

/// <summary>
/// This process's in-memory copies of which organisation holds each verified domain and which of them carry its
/// <see cref="OrganizationSignInRules"/>, one per tenant and env, each built from
/// <see cref="IOrganizationStore.ListAsync"/>. Read by <see cref="SignInRuleService"/>; a singleton.
/// </summary>
/// <remarks>
/// No store indexes organisations by domain, so finding the rule that holds an email from the store would
/// list every organisation on every sign-in. A snapshot is built instead, on demand, and used until it is
/// older than <see cref="CacheOptions.SignInRulesCacheSeconds"/> (30 seconds by default) or until this
/// process writes an organisation and calls <see cref="Drop"/>, whichever comes first. Another process's
/// write is seen once this process's snapshot ages out.
/// <para>
/// Keyed by tenant and env, as <see cref="DynamicCorsPolicyProvider"/>'s cache is, because one process may
/// serve many tenants whose stores are resolved per request: a snapshot of one tenant's organisations must
/// never answer for another's.
/// </para>
/// <para>
/// A rebuild that fails throws to the caller and installs nothing: the sign-in that needed it fails rather
/// than being judged against no rule, which would let a restricted method through.
/// </para>
/// </remarks>
public sealed class SignInRuleSnapshots
{
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly IOptions<CacheOptions> _options;
    private readonly TimeProvider _time;

    /// <param name="options">Where <see cref="CacheOptions.SignInRulesCacheSeconds"/> is read, on every use.</param>
    /// <param name="time">The clock a snapshot's age is measured by; the system clock when null.</param>
    public SignInRuleSnapshots(IOptions<CacheOptions> options, TimeProvider? time = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// The current snapshot for <paramref name="tenant"/>, built from <paramref name="organizations"/> when
    /// there is none or it has aged out. Concurrent callers for one tenant share one rebuild.
    /// </summary>
    internal async ValueTask<SignInRuleSnapshot> GetAsync(
        IOrganizationStore organizations, ITenantContext? tenant, CancellationToken ct)
    {
        var slot = _slots.GetOrAdd(KeyFor(tenant), static _ => new Slot());
        var maxAge = TimeSpan.FromSeconds(Math.Max(0, _options.Value.SignInRulesCacheSeconds));

        if (Fresh(slot.Current, maxAge) is { } current)
            return current;

        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another caller may have rebuilt it while this one waited.
            if (Fresh(slot.Current, maxAge) is { } rebuilt)
                return rebuilt;

            var version = Volatile.Read(ref slot.Version);
            var builtAt = _time.GetUtcNow();
            var snapshot = SignInRuleSnapshot.From(await organizations.ListAsync(ct).ConfigureAwait(false));

            // A Drop while the store was being read means the listing may predate the write that caused it:
            // this caller uses what it read, but it is not kept for the next one.
            lock (slot)
            {
                if (slot.Version == version)
                    slot.Current = new Built(snapshot, builtAt);
            }

            return snapshot;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>
    /// Discards <paramref name="tenant"/>'s snapshot on this process, so the next sign-in reads the store
    /// again. Call after any write to an organisation: its rule, its domains, or the organisation itself.
    /// A null tenant discards every tenant's snapshot.
    /// </summary>
    public void Drop(ITenantContext? tenant)
    {
        if (tenant is null)
        {
            foreach (var slot in _slots.Values) Discard(slot);
            return;
        }

        if (_slots.TryGetValue(KeyFor(tenant), out var found))
            Discard(found);
    }

    private static void Discard(Slot slot)
    {
        lock (slot)
        {
            slot.Version++;
            slot.Current = null;
        }
    }

    private SignInRuleSnapshot? Fresh(Built? built, TimeSpan maxAge) =>
        built is not null && _time.GetUtcNow() - built.At < maxAge ? built.Snapshot : null;

    private static string KeyFor(ITenantContext? tenant) => $"{tenant?.TenantId ?? "default"}|{tenant?.Env ?? ""}";

    private sealed record Built(SignInRuleSnapshot Snapshot, DateTimeOffset At);

    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Version;
        public volatile Built? Current;
    }
}

/// <summary>
/// One immutable copy of every organisation's verified domains: which organisation holds each, and the rule of
/// those whose organisation has one.
/// </summary>
internal sealed class SignInRuleSnapshot
{
    public static SignInRuleSnapshot Empty { get; } = new(
        new Dictionary<string, SignInRuleMatch>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));

    private readonly Dictionary<string, SignInRuleMatch> _byDomain;
    private readonly Dictionary<string, string> _holders;
    private readonly HashSet<string> _lapsed;

    private SignInRuleSnapshot(
        Dictionary<string, SignInRuleMatch> byDomain, Dictionary<string, string> holders, HashSet<string> lapsed)
    {
        _byDomain = byDomain;
        _holders = holders;
        _lapsed = lapsed;
    }

    /// <summary>True when no organisation has a rule on a verified domain: every sign-in is allowed.</summary>
    public bool IsEmpty => _byDomain.Count == 0;

    /// <summary>
    /// The snapshot of <paramref name="organizations"/>: each organisation contributes its verified domains, and
    /// one with a rule contributes the rule for them; a domain not verified contributes nothing. Whether the
    /// organisation is enabled does not matter. Two organisations cannot hold one domain (the stores refuse
    /// it); should a store hold such a pair anyway, the organisation with the ordinally lower id keeps the
    /// domain, and the one with the lower id among those with a rule keeps the rule.
    /// </summary>
    public static SignInRuleSnapshot From(IEnumerable<Organization> organizations)
    {
        var byDomain = new Dictionary<string, SignInRuleMatch>(StringComparer.Ordinal);
        var holders = new Dictionary<string, string>(StringComparer.Ordinal);
        var lapsed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var organization in organizations.OrderBy(o => o.Id, StringComparer.Ordinal))
        {
            // A stored list can hold a null, which is no claim.
            var verified = organization.Domains
                .Where(d => d?.VerifiedAt is not null)
                .Select(d => OrganizationDomain.Normalize(d.Domain))
                .Where(d => d.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            if (verified.Count == 0)
                continue;

            foreach (var domain in verified)
                if (holders.TryAdd(domain, organization.Id)
                    && organization.Domains.Any(d => d?.Domain == domain && d.LapsedAt is not null))
                    lapsed.Add(domain);

            if (organization.SignInRules is not { } rule)
                continue;

            var match = SignInRuleMatch.From(organization.Id, rule, verified);
            foreach (var domain in verified)
                byDomain.TryAdd(domain, match);
        }

        return holders.Count == 0 ? Empty : new SignInRuleSnapshot(byDomain, holders, lapsed);
    }

    /// <summary>
    /// The rule of the longest verified domain that is <paramref name="domain"/> or one of its parents, walking
    /// up its labels (<c>eng.acme.com</c>, then <c>acme.com</c>, then <c>com</c>), or null.
    /// </summary>
    public SignInRuleMatch? Find(string domain)
    {
        foreach (var candidate in SignInRuleService.DomainAndParents(domain))
            if (_byDomain.TryGetValue(candidate, out var match))
                return match;
        return null;
    }

    /// <summary>
    /// The organisation holding the longest verified domain that is <paramref name="domain"/> or one of its
    /// parents, or null when nobody holds one. Unlike <see cref="Find"/>, an organisation needs no rule to hold
    /// a domain here, so the two may name different organisations: one that verified <c>eng.acme.com</c> and set
    /// no rule holds it, although sign-in there still follows the rule of <c>acme.com</c>.
    /// </summary>
    public string? HolderOf(string domain) => Held(domain)?.OrganizationId;

    /// <summary>
    /// The organisation that may admit somebody by <paramref name="domain"/>: <see cref="HolderOf"/>, but null where
    /// the claim that holds it has lapsed. The domain is still held then, so the holder of a parent does not get it.
    /// </summary>
    public string? AdmittingHolderOf(string domain) =>
        Held(domain) is { } held && !_lapsed.Contains(held.Domain) ? held.OrganizationId : null;

    /// <summary>
    /// The organisation that has verified <paramref name="domain"/> itself, not a parent of it, and whether that
    /// claim has lapsed; null when none has.
    /// </summary>
    public (string OrganizationId, bool Lapsed)? VerifiedClaimOn(string domain)
    {
        var key = OrganizationDomain.Normalize(domain);
        return _holders.TryGetValue(key, out var organizationId) ? (organizationId, _lapsed.Contains(key)) : null;
    }

    private (string Domain, string OrganizationId)? Held(string domain)
    {
        foreach (var candidate in SignInRuleService.DomainAndParents(domain))
            if (_holders.TryGetValue(candidate, out var organizationId))
                return (candidate, organizationId);
        return null;
    }
}
