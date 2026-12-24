using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Microsoft.Extensions.Logging;

namespace Authagonal.SqlProvider.Stores;

/// <summary>
/// SQL <see cref="IOrganizationStore"/>. Two tables: all organizations share one partition ("org"),
/// sk = <see cref="Organization.Id"/>, carrying the full document; the slug index shares its own
/// partition ("orgslug"), sk = <see cref="Organization.Slug"/>, carrying only the <c>organizationId</c>
/// attribute the point lookup needs to redirect into the first table. Same two-table shape as
/// <see cref="SqlRoleStore"/>/<see cref="SqlScopeStore"/> for the primary row, plus a slug index the
/// same way <see cref="SqlSsoDomainStore"/> indexes by domain.
/// <para>
/// The slug is immutable once an organization exists — <see cref="UpsertAsync"/> refuses to change
/// it, since it is the value a relying party hard-codes as the <c>organization</c> authorize
/// parameter, and changing what it resolves to under the same string is a silent redirect to a
/// different customer, not an update. Ids and slugs also share no namespace: a NEW organization is
/// refused when its slug reads as an existing organization's id, or its id reads as an existing
/// organization's slug — otherwise a bare string accepted as either would resolve to different
/// entities depending on which lookup read it. A brand-new slug is claimed with an insert-only
/// conditional write (<see cref="SqlTable.PutIfAbsentAsync"/>) before the organization document
/// itself is written, so two concurrent creates for the same new slug cannot both succeed. That
/// ordering opens one narrow, self-healing window: a crash between the slug insert and the
/// organization write leaves a slug row owned by an id with no organization row behind it yet, and
/// <see cref="UpsertAsync"/> recognises a retry of that same id/slug pair as exactly this case —
/// finishing the write — rather than rejecting it as held by another organization.
/// </para>
/// </summary>
public sealed class SqlOrganizationStore(
    SqlTable organizations, SqlTable slugs, EnvPartitioner partitioner, IChangeWriter? tombstones = null,
    ILogger<SqlOrganizationStore>? logger = null)
    : IOrganizationStore
{
    private const string OrgPartition = "org";
    private const string SlugPartition = "orgslug";

    private readonly TenantClaims _claims = new(slugs, partitioner, tombstones);

    public Task<Organization?> FindByScimTenantAsync(string issuer, string tenantId, CancellationToken ct = default) =>
        ScimTenantClaims.FindAsync(_claims, issuer, tenantId, GetAsync, ct);

    public async Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default)
    {
        var row = await organizations.GetAsync(partitioner.PK(OrgPartition), organizationId, ct: ct).ConfigureAwait(false);
        return row is null ? null : Read(row);
    }

    public async Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default)
    {
        var slugRow = await slugs.GetAsync(partitioner.PK(SlugPartition), slug, ct: ct).ConfigureAwait(false);
        if (slugRow is null) return null;

        var row = await organizations.GetAsync(partitioner.PK(OrgPartition), slugRow.GetStr("organizationId"), ct: ct)
            .ConfigureAwait(false);
        return row is null ? null : Read(row);
    }

    public async Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default)
    {
        var results = new List<Organization>();
        await foreach (var row in organizations.QueryPartitionAsync(partitioner.PK(OrgPartition), ct).ConfigureAwait(false))
            results.Add(Read(row));
        return results;
    }

    /// <summary>Server-side keyset page within the one organization partition: <c>sk &gt; after</c>, reading at
    /// most one row past the page, which only proves a next page exists. A row that cannot be read is logged and
    /// left out; the page and its cursor are cut by row key, so it costs no other row.</summary>
    public async Task<OrganizationPage> ListPageAsync(string? cursor, int limit, CancellationToken ct = default)
    {
        var after = KeysetCursor.Decode(cursor);
        // Where a key cannot hold NUL, this listing never issued such a cursor.
        if (after is not null && after.Contains('\0') && !organizations.Source.Dialect.KeysCanHoldNul)
            throw new ArgumentException(KeysetCursor.MalformedMessage, nameof(cursor));
        var take = KeysetCursor.ClampLimit(limit);
        var filter = SqlKeyFilter.Partition(partitioner.PK(OrgPartition)) with { SkAfter = after };

        var (rows, _) = await organizations.ScanPageAsync(filter, null, take + 1, ct).ConfigureAwait(false);
        var (page, next) = KeysetCursor.Page(rows.ToList(), r => r.Sk, take);

        var items = new List<Organization>(page.Count);
        foreach (var row in page)
        {
            try
            {
                items.Add(Read(row) ?? throw new JsonException("The document is null."));
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Organization row {OrganizationId} could not be read and is left out of the listing.", row.Sk);
            }
        }
        return new OrganizationPage(items, next);
    }

    public Task UpsertAsync(Organization organization, CancellationToken ct = default)
        => WriteAsync(organization, replaceOnly: false, ct);

    public async Task<bool> TryReplaceAsync(Organization organization, CancellationToken ct = default)
    {
        try
        {
            return await WriteAsync(organization, replaceOnly: true, ct).ConfigureAwait(false);
        }
        catch (DeletedMeanwhileException)
        {
            return false;
        }
    }

    /// <summary>False only when <paramref name="replaceOnly"/> and there is no such organization.</summary>
    private async Task<bool> WriteAsync(Organization organization, bool replaceOnly, CancellationToken ct)
    {
        // The rule lives once in Core so every store enforces the same shape.
        OrganizationSlug.Validate(organization.Slug);

        var orgPk = partitioner.PK(OrgPartition);
        var slugPk = partitioner.PK(SlugPartition);

        var existingRow = await organizations.GetAsync(orgPk, organization.Id, ct: ct).ConfigureAwait(false);
        if (existingRow is not null)
        {
            // The slug is immutable once set — see the class remarks. Everything else on the
            // document is freely mutable, so this is the only field upsert has to police.
            var existing = Read(existingRow);
            if (!string.Equals(existing.Slug, organization.Slug, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Organization '{organization.Id}' slug is immutable; cannot change '{existing.Slug}' to '{organization.Slug}'.");
            }

            await ScimTenantClaims.WriteAsync(
                _claims, organization, existing.Scim, () => ReplaceDocumentAsync(organization, ct), GetAsync, ct)
                .ConfigureAwait(false);
            return true;
        }

        if (replaceOnly) return false;

        // New organization. Ids and slugs share no namespace: a slug that reads as another
        // organization's id, or an id that reads as another organization's slug, would make "which
        // one did the caller mean" ambiguous wherever a bare string is accepted as either.
        var idClash = await organizations.GetAsync(orgPk, organization.Slug, ct: ct).ConfigureAwait(false);
        if (idClash is not null)
            throw new InvalidOperationException($"Slug '{organization.Slug}' is already in use as another organization's id.");

        var slugClash = await slugs.GetAsync(slugPk, organization.Id, ct: ct).ConfigureAwait(false);
        if (slugClash is not null)
        {
            var owner = slugClash.GetStr("organizationId");
            throw new InvalidOperationException($"Id '{organization.Id}' is already held by organization '{owner}' as its slug.");
        }

        // External SCIM tenants are claimed around the two writes, so a tenant another organisation holds
        // refuses the create before the slug is taken.
        await ScimTenantClaims.WriteAsync(
            _claims, organization, previous: null, () => CreateAsync(organization, ct), GetAsync, ct,
            rewrite: () => ReplaceDocumentAsync(organization, CancellationToken.None))
            .ConfigureAwait(false);
        return true;
    }

    private async Task CreateAsync(Organization organization, CancellationToken ct)
    {
        var orgPk = partitioner.PK(OrgPartition);
        var slugPk = partitioner.PK(SlugPartition);
        var orgRow = OrgRow(orgPk, organization);

        // Concurrent creates of one slug are settled by conditional writes of the slug row; the reads
        // above are a fast, friendlier rejection for the common non-racing case.
        await OrganizationSlugClaim.CreateAsync(
            new SlugRows(organizations, slugs, orgRow, slugPk, organization.Slug),
            orgPk, organization.Id, slugPk, organization.Slug, tombstones, ct).ConfigureAwait(false);
    }

    /// <summary>Over the row that is there, and nothing else: one deleted since it was read stays deleted.</summary>
    private async Task ReplaceDocumentAsync(Organization organization, CancellationToken ct)
    {
        var orgPk = partitioner.PK(OrgPartition);
        if (!await organizations.UpdateIfAttrsMatchAsync(OrgRow(orgPk, organization), [], ct).ConfigureAwait(false))
            throw new DeletedMeanwhileException(organization.Id);
        if (tombstones is not null)
            await tombstones.WriteUpsertAsync("Organizations", orgPk, organization.Id, ct).ConfigureAwait(false);
    }

    private sealed class DeletedMeanwhileException(string organizationId)
        : InvalidOperationException($"Organization '{organizationId}' was deleted while it was being updated.");

    private static SqlRow OrgRow(string orgPk, Organization organization) => new(orgPk, organization.Id)
    {
        Data = JsonSerializer.Serialize(organization, SqlJsonContext.Default.Organization),
    };

    /// <summary>The token is the slug row's <c>claim</c> attribute, renewed by every write. The row version
    /// restarts at 0 when a row is deleted and inserted again, so it cannot tell the two apart. A row
    /// written before the attribute existed reads as the empty token.</summary>
    private sealed class SlugRows(
        SqlTable organizations, SqlTable slugs, SqlRow organization, string slugPk, string slug) : IOrganizationSlugRows
    {
        private const string Claim = "claim";

        private (SqlRow Row, string Token) NewSlugRow()
        {
            var token = Guid.NewGuid().ToString("N");
            var row = new SqlRow(slugPk, slug);
            row.PutS("organizationId", organization.Sk);
            row.PutS(Claim, token);
            return (row, token);
        }

        public async Task<string?> TryAddSlugAsync(CancellationToken ct)
        {
            var (row, token) = NewSlugRow();
            return await slugs.PutIfAbsentAsync(row, ct).ConfigureAwait(false) ? token : null;
        }

        public async Task<(string OrganizationId, string Token)?> ReadSlugAsync(CancellationToken ct)
        {
            var row = await slugs.GetAsync(slugPk, slug, ct: ct).ConfigureAwait(false);
            return row is null ? null : (row.GetStr("organizationId"), row.GetS(Claim) ?? "");
        }

        public async Task<string?> TryReplaceSlugAsync(string token, CancellationToken ct)
        {
            var (row, next) = NewSlugRow();
            var replaced = token.Length == 0
                ? await slugs.UpdateIfAttrNullAsync(row, Claim, ct).ConfigureAwait(false)
                : await slugs.UpdateIfAttrEqualsAsync(row, Claim, token, ct).ConfigureAwait(false);
            return replaced ? next : null;
        }

        public Task<bool> TryDeleteSlugAsync(string token, CancellationToken ct)
            => slugs.DeleteIfAttrEqualsAsync(slugPk, slug, Claim, token, ct);

        public async Task<bool> OrganizationExistsAsync(string organizationId, CancellationToken ct)
            => await organizations.GetAsync(organization.Pk, organizationId, ct: ct).ConfigureAwait(false) is not null;

        /// <summary>A new row starts at a version of its own, so that a conditional update which read an earlier
        /// organization of this id, deleted since, cannot land on this one.</summary>
        public async Task WriteOrganizationAsync(CancellationToken ct)
        {
            if (!await organizations.PutIfAbsentAsync(organization, Random.Shared.NextInt64(1L << 62), ct).ConfigureAwait(false))
                await organizations.PutAsync(organization, ct).ConfigureAwait(false);
        }

        public Task DeleteOrganizationAsync(CancellationToken ct)
            => organizations.DeleteIfExistsReturningAsync(organization.Pk, organization.Sk, ct);
    }

    /// <summary>A compare-and-set on the row version: <see cref="SqlTable.PutAsync"/> bumps it, so a write
    /// since the read moves it, and <see cref="SqlTable.UpdateIfVersionAsync"/> never inserts.</summary>
    public async Task<bool> TryUpdateAsync(
        string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        var orgPk = partitioner.PK(OrgPartition);
        var row = await organizations.GetAsync(orgPk, organizationId, ct: ct).ConfigureAwait(false);
        if (row is null) return false;

        var organization = Read(row);
        var (id, slug) = (organization.Id, organization.Slug);
        // A second copy: the change may edit the settings in place.
        var scim = Read(row).Scim;
        if (!change(organization)) return false;

        if (!string.Equals(id, organization.Id, StringComparison.Ordinal))
            throw new InvalidOperationException($"Organization '{id}' id is immutable; cannot change it to '{organization.Id}'.");
        if (!string.Equals(slug, organization.Slug, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Organization '{id}' slug is immutable; cannot change '{slug}' to '{organization.Slug}'.");
        if (!ScimTenantClaims.SameTenants(scim, organization.Scim))
            throw new InvalidOperationException(
                $"Organization '{id}' external SCIM tenants are claimed by UpsertAsync and cannot be changed here.");

        var updatedRow = new SqlRow(orgPk, organizationId)
        {
            Data = JsonSerializer.Serialize(organization, SqlJsonContext.Default.Organization),
        };
        if (!await organizations.UpdateIfVersionAsync(updatedRow, row.Version, ct).ConfigureAwait(false))
            return false;

        if (tombstones is not null)
            await tombstones.WriteUpsertAsync("Organizations", orgPk, organizationId, ct).ConfigureAwait(false);
        return true;
    }

    public async Task DeleteAsync(string organizationId, CancellationToken ct = default)
    {
        // Memberships are NOT cascaded here — the caller owns that ordering (see the interface remarks).
        var orgPk = partitioner.PK(OrgPartition);
        var old = await organizations.DeleteIfExistsReturningAsync(orgPk, organizationId, ct).ConfigureAwait(false);
        if (old is null) return;

        if (tombstones is not null)
            await tombstones.WriteAsync("Organizations", orgPk, organizationId, ct).ConfigureAwait(false);

        var slugPk = partitioner.PK(SlugPartition);
        var deleted = Read(old);
        var slug = deleted.Slug;
        // Only while it names this organisation: with the organisation row gone, a create may already have
        // taken the slug over.
        var removedSlug = await slugs.DeleteIfAttrEqualsAsync(slugPk, slug, "organizationId", organizationId, ct)
            .ConfigureAwait(false);
        if (removedSlug && tombstones is not null)
            await tombstones.WriteAsync("OrganizationSlugs", slugPk, slug, ct).ConfigureAwait(false);

        // Last: the organisation is gone, so this is not run again, and a claim left behind is ignored by the lookup
        // where a slug left behind is taken for good.
        await ScimTenantClaims.ReleaseAllAsync(_claims, deleted, GetAsync, CancellationToken.None).ConfigureAwait(false);
    }

    private static Organization Read(SqlRow row)
        => JsonSerializer.Deserialize(row.DataOrEmpty, SqlJsonContext.Default.Organization)!;

    /// <summary>External-tenant claims, a partition of their own in the slug table.</summary>
    private sealed class TenantClaims(SqlTable table, EnvPartitioner partitioner, IChangeWriter? changes)
        : IScimTenantClaimTable
    {
        private string Pk => partitioner.PK("orgscim");

        public async Task<ScimTenantClaim?> GetAsync(string key, CancellationToken ct)
        {
            var row = await table.GetAsync(Pk, key, ct: ct).ConfigureAwait(false);
            return row is null
                ? null
                : new ScimTenantClaim(row.GetStr("organizationId"), row.GetDateOrNull("pendingUntil"), row.GetStr("stamp"));
        }

        public async Task<bool> TryInsertAsync(
            string key, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct)
        {
            if (!await table.PutIfAbsentAsync(Row(key, organizationId, pendingUntil), ct).ConfigureAwait(false))
                return false;

            await RecordUpsertAsync(key, ct).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> TryReplaceAsync(
            string key, ScimTenantClaim current, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct)
        {
            if (!await table.UpdateIfAttrsEqualAsync(
                    Row(key, organizationId, pendingUntil),
                    new Dictionary<string, string> { ["stamp"] = current.Stamp }, ct).ConfigureAwait(false))
                return false;

            await RecordUpsertAsync(key, ct).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> TryDeleteAsync(string key, ScimTenantClaim current, CancellationToken ct)
        {
            if (!await table.DeleteIfAttrEqualsAsync(Pk, key, "stamp", current.Stamp, ct).ConfigureAwait(false))
                return false;

            // Recorded after the delete: it is conditional, and a tombstone for a row that stayed would
            // remove it from a restore.
            if (changes is not null)
                await changes.WriteAsync("OrganizationSlugs", Pk, key, ct).ConfigureAwait(false);
            return true;
        }

        private SqlRow Row(string key, string organizationId, DateTimeOffset? pendingUntil)
        {
            var row = new SqlRow(Pk, key);
            row.PutS("organizationId", organizationId);
            row.PutDate("pendingUntil", pendingUntil);
            row.PutS("stamp", Guid.NewGuid().ToString("N"));
            return row;
        }

        private Task RecordUpsertAsync(string key, CancellationToken ct) =>
            changes?.WriteUpsertAsync("OrganizationSlugs", Pk, key, ct) ?? Task.CompletedTask;
    }
}
