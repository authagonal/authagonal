using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

/// <summary>
/// Per-tenant store of <see cref="Organization"/> records. Read on the token-issuance path to
/// resolve the organisation an authorization request selected, and managed through the host's admin
/// surface.
/// </summary>
/// <remarks>
/// An empty store is not an error: it is a deployment that has not adopted organisations, where
/// every account behaves exactly as it did before they existed. Lookups therefore return null rather
/// than throwing for an unknown id or slug, and the issuance path treats "no such organisation" as
/// "this request selected none" unless the request named one explicitly — in which case naming one
/// that does not exist is a refusal, not a silent fall-through.
/// </remarks>
public interface IOrganizationStore
{
    /// <summary>The organisation with this <see cref="Organization.Id"/>, or null.</summary>
    Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default);

    /// <summary>
    /// The organisation with this <see cref="Organization.Slug"/>, or null. Separate from
    /// <see cref="GetAsync"/> because the slug is what a relying party sends in the
    /// <c>organization</c> authorize parameter, and resolving it must not cost a scan.
    /// </summary>
    Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default);

    /// <summary>Every organisation in this tenant, unpaged. Prefer <see cref="ListPageAsync"/> for an
    /// admin listing: a tenant serving many customers can hold enough organisations that loading them
    /// all for one screen is the slow path.</summary>
    Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// One page of organisations in ascending ordinal <see cref="Organization.Id"/> order, starting
    /// strictly after the key <paramref name="cursor"/> names (from the start when it is null).
    /// </summary>
    /// <param name="cursor">A <see cref="OrganizationPage.NextCursor"/> from a previous page, or null.</param>
    /// <param name="limit">Page size; clamped to 1..200 (<see cref="KeysetCursor"/>). The default is the caller's choice.</param>
    /// <exception cref="ArgumentException">The cursor is malformed. Callers map this to a 400.</exception>
    /// <remarks>
    /// The default implementation sorts and slices <see cref="ListAsync"/>, so it is correct for every
    /// store, but every page lists every organisation: a custom store in a large deployment should override it,
    /// for the admin listing and the background domain re-check both walk the organisations a page at a time.
    /// Providers with an ordered key range override it with a server-side query that reads one page. A provider leaves out, and logs, a row it cannot read, so a page
    /// can hold fewer than <paramref name="limit"/> organisations, or none, and still name a next one.
    /// </remarks>
    async Task<OrganizationPage> ListPageAsync(string? cursor, int limit, CancellationToken ct = default)
    {
        // Validate the cursor before paying for the listing.
        KeysetCursor.Decode(cursor);
        var all = await ListAsync(ct).ConfigureAwait(false);
        var (items, next) = KeysetCursor.Slice(all, o => o.Id, cursor, limit);
        return new OrganizationPage(items, next);
    }

    /// <summary>
    /// The organisation whose <see cref="Organization.Scim"/> settings name this external tenant of this
    /// configured SCIM issuer, or null. Both are compared ignoring case: the tenant id arrives in a
    /// token's claim, in whatever case the identity provider writes it.
    /// </summary>
    /// <remarks>
    /// The default implementation scans <see cref="ListAsync"/>, so it is correct for every store but
    /// reads every row, and it does not by itself stop two organisations naming one tenant: it answers
    /// only when exactly one does. Providers override it with a point read over an index their
    /// <see cref="UpsertAsync"/> keeps, and refuse the second claim with
    /// <see cref="ScimTenantTakenException"/>.
    /// </remarks>
    async Task<Organization?> FindByScimTenantAsync(string issuer, string tenantId, CancellationToken ct = default)
    {
        var all = await ListAsync(ct).ConfigureAwait(false);
        var holders = all.Where(o => o.Scim?.Holds(issuer, tenantId) == true).Take(2).ToList();
        return holders.Count == 1 ? holders[0] : null;
    }

    /// <summary>
    /// Create or replace an organisation. Implementations maintain the slug lookup used by
    /// <see cref="GetBySlugAsync"/>, and reject a slug already held by a different organisation —
    /// two rows answering one slug would make the <c>organization</c> parameter ambiguous. A create that
    /// fails must remove what it wrote, so that the slug is not left held. The exception is a create whose last
    /// write landed but whose answer was lost or cancelled: the organisation may stay, with its slug.
    /// </summary>
    /// <remarks>
    /// Overlapping calls that create one organisation id are not supported: if one fails, its clean-up can
    /// remove the rows the other reports as written. The server gives every create an id of its own.
    /// </remarks>
    /// <exception cref="StoreItemTooLargeException">
    /// The organisation is larger than the storage service accepts; nothing changed. Optional: a store that
    /// lets the service's own exception through answers as it always has.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// As above. The library's SQL, DynamoDB and Azure Table stores also throw it, writing nothing, for an
    /// organisation that was there when they read it and was deleted before they wrote.
    /// </exception>
    Task UpsertAsync(Organization organization, CancellationToken ct = default);

    /// <summary>
    /// Replace an organisation that is there, as <see cref="UpsertAsync"/> does, and answer true. False, with
    /// nothing written, when there is no such organisation: one deleted since the caller read it stays deleted,
    /// where <see cref="UpsertAsync"/> could create it again. The server's administration of an existing
    /// organisation writes with this.
    /// </summary>
    /// <remarks>
    /// The default implementation reads and then calls <see cref="UpsertAsync"/>, so in a store that does not
    /// implement this a delete landing between the two can still bring the organisation back.
    /// </remarks>
    async Task<bool> TryReplaceAsync(Organization organization, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organization);
        if (await GetAsync(organization.Id, ct).ConfigureAwait(false) is null) return false;
        await UpsertAsync(organization, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Read an organisation, let <paramref name="change"/> edit it, and write it back. True when it was
    /// written. False, with nothing written, when there is no such organisation or when
    /// <paramref name="change"/> returned false. A store with a conditional write also answers false and writes
    /// nothing when something else wrote or deleted the row in between, so a deleted organisation is not put
    /// back; the default implementation does not (see the remarks).
    /// </summary>
    /// <param name="organizationId">The <see cref="Organization.Id"/> to update.</param>
    /// <param name="change">Edits the organisation as it is stored now, and returns whether to write it. It
    /// is called at most once and must not change the id or the slug. Nor may it change which external tenants
    /// <see cref="Organization.Scim"/> names: the library's SQL, DynamoDB and Azure Table stores refuse that with
    /// an <see cref="InvalidOperationException"/>, and <see cref="UpsertAsync"/> is what claims and releases
    /// them.</param>
    /// <param name="ct">Cancels the read or the write.</param>
    /// <exception cref="StoreItemTooLargeException">
    /// The changed organisation is larger than the storage service accepts; nothing changed. Optional, as on
    /// <see cref="UpsertAsync"/>.
    /// </exception>
    /// <remarks>
    /// The default implementation is a read followed by <see cref="UpsertAsync"/>, which a concurrent write
    /// can slip between: that write is overwritten, and an organisation deleted there is written again. A
    /// store with a conditional write should override it; the library's SQL, DynamoDB and Azure Table stores
    /// do.
    /// <para>
    /// The background domain re-check writes through this. A store that maps organisation fields itself has to
    /// persist <see cref="Organization.DomainsCheckedAt"/> and, on each of <see cref="Organization.Domains"/>,
    /// <see cref="OrganizationDomain.LastConfirmedAt"/>, <see cref="OrganizationDomain.FirstMissedAt"/>,
    /// <see cref="OrganizationDomain.LastMissedAt"/>, <see cref="OrganizationDomain.MissedChecks"/> and
    /// <see cref="OrganizationDomain.LapsedAt"/>. One that drops the claim's fields never lapses a domain, and
    /// writes an <c>organization.domain_missed</c> audit row at every check that finds a record missing. One that
    /// drops <see cref="Organization.DomainsCheckedAt"/> looks every healthy domain up again on every run.
    /// </para>
    /// </remarks>
    async Task<bool> TryUpdateAsync(
        string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var organization = await GetAsync(organizationId, ct).ConfigureAwait(false);
        if (organization is null || !change(organization)) return false;
        await UpsertAsync(organization, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Delete an organisation and its slug lookup. Memberships are NOT cascaded here — the caller
    /// owns that ordering, because a half-deleted organisation that still has members is recoverable
    /// while orphaned memberships pointing at nothing are not.
    /// </summary>
    Task DeleteAsync(string organizationId, CancellationToken ct = default);
}
