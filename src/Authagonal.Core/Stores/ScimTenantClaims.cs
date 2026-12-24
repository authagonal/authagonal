using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

/// <summary>Another organisation already holds an external tenant a write tried to take.</summary>
public sealed class ScimTenantTakenException(string issuer, string tenantId)
    : InvalidOperationException($"Tenant '{tenantId}' of SCIM issuer '{issuer}' belongs to another organisation.")
{
    public string Issuer { get; } = issuer;

    public string TenantId { get; } = tenantId;
}

/// <summary>One row of a store's index of external tenants.</summary>
/// <param name="OrganizationId">The organisation that claimed the tenant.</param>
/// <param name="PendingUntil">
/// Set while the claimant's organisation row is still being written: until then the claim stands although
/// the row does not yet name the tenant. Null once it has been written.
/// </param>
/// <param name="Stamp">The store's own version of the row; every write changes it.</param>
public sealed record ScimTenantClaim(string OrganizationId, DateTimeOffset? PendingUntil, string Stamp);

/// <summary>The conditional writes a store offers <see cref="ScimTenantClaims"/>, each atomic on one row.</summary>
public interface IScimTenantClaimTable
{
    Task<ScimTenantClaim?> GetAsync(string key, CancellationToken ct);

    /// <summary>False when the row already exists.</summary>
    Task<bool> TryInsertAsync(string key, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct);

    /// <summary>False when the row has changed or gone since <paramref name="current"/> was read.</summary>
    Task<bool> TryReplaceAsync(
        string key, ScimTenantClaim current, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct);

    /// <summary>False when the row has changed or gone since <paramref name="current"/> was read.</summary>
    Task<bool> TryDeleteAsync(string key, ScimTenantClaim current, CancellationToken ct);
}

/// <summary>
/// Keeps one tenant of one issuer with one organisation, for stores that have no transaction spanning the
/// organisation row and its index.
/// </summary>
/// <remarks>
/// A claim is taken before the organisation row is written and only counts while that row names the
/// tenant. So a claim left behind by a crash, a removal or a deletion needs no repair: the next claimant
/// reads the holder's row, finds the tenant gone and takes the claim over. The one window where the row
/// cannot yet be read for an answer — claimed, not yet written — is covered by
/// <see cref="ScimTenantClaim.PendingUntil"/>.
/// </remarks>
public static class ScimTenantClaims
{
    // Longer than any single organisation write takes, short enough that a crashed one is not noticed.
    private static readonly TimeSpan PendingFor = TimeSpan.FromSeconds(30);

    // Each retry follows a conditional write that lost to another writer; this many in a row is contention
    // that is better reported than waited out.
    private const int Attempts = 8;

    /// <summary>
    /// The row key of a tenant. Hashed because a tenant id is any text and a store key is not, and
    /// upper-cased first so that case never yields a second row.
    /// </summary>
    public static string Key(string issuer, string tenantId) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(issuer.ToUpperInvariant() + "\n" + tenantId.ToUpperInvariant())));

    /// <summary>
    /// Writes an organisation with its tenants claimed around the write.
    /// </summary>
    /// <param name="previous">The settings on the stored row before this write, or null.</param>
    /// <param name="write">Writes the organisation row.</param>
    /// <param name="read">Reads an organisation row by id.</param>
    /// <param name="rewrite">
    /// Writes the row again once it has been written; <paramref name="write"/> where that does as well.
    /// </param>
    /// <exception cref="ScimTenantTakenException">
    /// A tenant the write adds belongs to another organisation. Either nothing has been written, or the write
    /// outlived its claim and the row has been written again without the tenant.
    /// </exception>
    public static async Task WriteAsync(
        IScimTenantClaimTable claims,
        Organization organization,
        OrganizationScimSettings? previous,
        Func<Task> write,
        Func<string, CancellationToken, Task<Organization?>> read,
        CancellationToken ct,
        Func<Task>? rewrite = null)
    {
        var before = Keyed(previous);
        var after = Keyed(organization.Scim);
        var added = after.Where(t => !before.ContainsKey(t.Key)).ToList();

        var claimed = new List<string>();
        try
        {
            foreach (var (key, tenant) in added)
            {
                if (!await TryClaimAsync(claims, key, organization.Id, DateTimeOffset.UtcNow + PendingFor, read, ct)
                        .ConfigureAwait(false))
                    throw new ScimTenantTakenException(tenant.Issuer, tenant.TenantId);
                claimed.Add(key);
            }

            await write().ConfigureAwait(false);
        }
        catch
        {
            foreach (var key in claimed)
            {
                try
                {
                    await ReleaseAsync(claims, key, organization.Id, includePending: true, read, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The write's own failure is the one to report; an unreleased claim lapses by itself.
                }
            }

            throw;
        }

        var refused = new List<KeyValuePair<string, ScimExternalTenant>>();
        foreach (var tenantToClaim in added)
        {
            if (!await TryClaimAsync(claims, tenantToClaim.Key, organization.Id, pendingUntil: null, read, ct).ConfigureAwait(false))
                refused.Add(tenantToClaim);
        }

        if (refused.Count > 0)
        {
            // Another organisation took the tenant while the row was being written, and the row names it now:
            // it comes off again, so that two rows never go on naming one tenant.
            var all = organization.Scim!.ExternalTenants!;
            organization.Scim.ExternalTenants = all
                .Where(t => refused.All(r => r.Key != Key(t.Issuer, t.TenantId)))
                .ToList();
            try
            {
                await (rewrite ?? write)().ConfigureAwait(false);
            }
            finally
            {
                organization.Scim.ExternalTenants = all;
            }

            throw new ScimTenantTakenException(refused[0].Value.Issuer, refused[0].Value.TenantId);
        }

        // A tenant the row already named is re-claimed if its index row is missing or stale, and left
        // alone if it is not: an unrelated change to the organisation must not fail on it.
        foreach (var key in after.Keys.Where(before.ContainsKey))
        {
            var claim = await claims.GetAsync(key, ct).ConfigureAwait(false);
            if (claim?.OrganizationId != organization.Id)
                await TryClaimAsync(claims, key, organization.Id, pendingUntil: null, read, ct).ConfigureAwait(false);
        }

        foreach (var key in before.Keys.Where(k => !after.ContainsKey(k)))
            await ReleaseAsync(claims, key, organization.Id, includePending: false, read, ct).ConfigureAwait(false);
    }

    /// <summary>Frees the tenants of a deleted organisation, after its row has gone.</summary>
    public static async Task ReleaseAllAsync(
        IScimTenantClaimTable claims,
        Organization deleted,
        Func<string, CancellationToken, Task<Organization?>> read,
        CancellationToken ct)
    {
        foreach (var key in Keyed(deleted.Scim).Keys)
            await ReleaseAsync(claims, key, deleted.Id, includePending: true, read, ct).ConfigureAwait(false);
    }

    /// <summary>The organisation holding a tenant: the claimant, provided its row still names it.</summary>
    public static async Task<Organization?> FindAsync(
        IScimTenantClaimTable claims,
        string issuer,
        string tenantId,
        Func<string, CancellationToken, Task<Organization?>> read,
        CancellationToken ct)
    {
        var claim = await claims.GetAsync(Key(issuer, tenantId), ct).ConfigureAwait(false);
        if (claim is null) return null;

        var organization = await read(claim.OrganizationId, ct).ConfigureAwait(false);
        return organization?.Scim?.Holds(issuer, tenantId) == true ? organization : null;
    }

    /// <summary>Whether two settings name the same external tenants, and so hold the same claims.</summary>
    internal static bool SameTenants(OrganizationScimSettings? stored, OrganizationScimSettings? changed)
        => Keyed(stored).Keys.ToHashSet(StringComparer.Ordinal).SetEquals(Keyed(changed).Keys);

    private static Dictionary<string, ScimExternalTenant> Keyed(OrganizationScimSettings? settings)
    {
        var keyed = new Dictionary<string, ScimExternalTenant>(StringComparer.Ordinal);
        foreach (var tenant in settings?.ExternalTenants ?? [])
            keyed[Key(tenant.Issuer, tenant.TenantId)] = tenant;
        return keyed;
    }

    /// <summary>False when another organisation holds the tenant.</summary>
    private static async Task<bool> TryClaimAsync(
        IScimTenantClaimTable claims,
        string key,
        string organizationId,
        DateTimeOffset? pendingUntil,
        Func<string, CancellationToken, Task<Organization?>> read,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            // The claim is read before the holder's row: a holder that claims again in between changes
            // the stamp, and the takeover below then fails instead of overtaking it.
            var claim = await claims.GetAsync(key, ct).ConfigureAwait(false);
            if (claim is null)
            {
                if (await claims.TryInsertAsync(key, organizationId, pendingUntil, ct).ConfigureAwait(false))
                    return true;
                continue;
            }

            if (claim.OrganizationId != organizationId)
            {
                if (claim.PendingUntil > DateTimeOffset.UtcNow) return false;

                var holder = await read(claim.OrganizationId, ct).ConfigureAwait(false);
                if (holder?.Scim?.ExternalTenants?.Any(t => Key(t.Issuer, t.TenantId) == key) == true) return false;
            }

            if (await claims.TryReplaceAsync(key, claim, organizationId, pendingUntil, ct).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    private static async Task ReleaseAsync(
        IScimTenantClaimTable claims,
        string key,
        string organizationId,
        bool includePending,
        Func<string, CancellationToken, Task<Organization?>> read,
        CancellationToken ct)
    {
        var claim = await claims.GetAsync(key, ct).ConfigureAwait(false);
        if (claim?.OrganizationId != organizationId) return;

        // A pending claim is another write of this organisation in flight, about to name the tenant.
        if (!includePending && claim.PendingUntil > DateTimeOffset.UtcNow) return;

        var organization = await read(organizationId, ct).ConfigureAwait(false);
        if (organization?.Scim?.ExternalTenants?.Any(t => Key(t.Issuer, t.TenantId) == key) == true) return;

        await claims.TryDeleteAsync(key, claim, ct).ConfigureAwait(false);
    }
}
