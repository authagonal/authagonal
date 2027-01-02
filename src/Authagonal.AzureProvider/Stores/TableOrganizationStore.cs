using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Core.Services;
using Authagonal.AzureProvider.Entities;
using Microsoft.Extensions.Logging;

namespace Authagonal.AzureProvider.Stores;

public sealed class TableOrganizationStore(
    TableClient organizationsTable,
    TableClient organizationSlugsTable,
    EnvPartitioner partitioner,
    IChangeWriter? changeWriter = null,
    ILogger<TableOrganizationStore>? logger = null) : IOrganizationStore
{
    private readonly TenantClaims _claims = new(organizationSlugsTable, partitioner, changeWriter);

    public Task<Organization?> FindByScimTenantAsync(string issuer, string tenantId, CancellationToken ct = default) =>
        ScimTenantClaims.FindAsync(_claims, issuer, tenantId, GetAsync, ct);

    public async Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default)
    {
        // An account's legacy organisation value is free text and is asked for here as an id. One the service
        // refuses in a key has no row, and asking the service for it would throw.
        if (!TableKey.CanBeKey(organizationId)) return null;

        try
        {
            var response = await organizationsTable.GetEntityAsync<OrganizationEntity>(
                partitioner.PK(OrganizationEntity.OrganizationsPartition), organizationId, cancellationToken: ct);
            return response.Value.ToModel();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default)
    {
        try
        {
            var index = await organizationSlugsTable.GetEntityAsync<OrganizationSlugEntity>(
                partitioner.PK(OrganizationSlugEntity.SlugsPartition), slug, cancellationToken: ct);
            return await GetAsync(index.Value.OrganizationId, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default)
    {
        var pk = partitioner.PK(OrganizationEntity.OrganizationsPartition);
        var results = new List<Organization>();
        await foreach (var entity in organizationsTable.QueryAsync<OrganizationEntity>(
            e => e.PartitionKey == pk, cancellationToken: ct))
        {
            results.Add(entity.ToModel());
        }
        return results;
    }

    /// <summary>
    /// The longest a <c>PartitionKey</c> or <c>RowKey</c> can be: "a string up to 1024 characters in size"
    /// (https://learn.microsoft.com/en-us/azure/storage/tables/scalability-targets), counted in the UTF-16 code units
    /// a string is stored as.
    /// </summary>
    internal const int MaxKeyLength = 1024;

    /// <summary>
    /// Server-side keyset page: <c>PartitionKey eq pk and RowKey gt after</c>, reading at most one row
    /// past the page (which only proves a next page exists). Rows come back in RowKey order within the
    /// single partition, so no client-side sort is needed and a large tenant is never loaded whole. A row that
    /// cannot be read is logged and left out; the page and its cursor are cut by RowKey, so it costs no other row.
    /// </summary>
    public async Task<OrganizationPage> ListPageAsync(string? cursor, int limit, CancellationToken ct = default)
    {
        var after = KeysetCursor.Decode(cursor);
        // A row key cannot hold these or be this long, so this listing never issued such a cursor.
        if (after is not null
            && (after.Length > MaxKeyLength || after.Any(c => c is '/' or '\\' or '#' or '?' || char.IsControl(c))))
            throw new ArgumentException(KeysetCursor.MalformedMessage, nameof(cursor));
        var take = KeysetCursor.ClampLimit(limit);
        var pk = partitioner.PK(OrganizationEntity.OrganizationsPartition);

        var filter = after is null
            ? TableClient.CreateQueryFilter($"PartitionKey eq {pk}")
            : TableClient.CreateQueryFilter($"PartitionKey eq {pk} and RowKey gt {after}");

        // The window is kept as row keys, each with its entity where the query could produce one.
        var window = new List<(string RowKey, OrganizationEntity? Entity)>(take + 1);
        try
        {
            await foreach (var entity in organizationsTable.QueryAsync<OrganizationEntity>(
                filter, maxPerPage: take + 1, cancellationToken: ct))
            {
                window.Add((entity.RowKey, entity));
                if (window.Count > take) break;
            }
        }
        catch (Exception ex) when (IsColumnOfTheWrongType(ex))
        {
            // The SDK converts a whole response at once, so one such column fails the query for every row in
            // it. Take the keys alone, and read the rows one at a time below.
            window.Clear();
            await foreach (var key in organizationsTable.QueryAsync<TableEntity>(
                filter, maxPerPage: take + 1, select: ["PartitionKey", "RowKey"], cancellationToken: ct))
            {
                window.Add((key.RowKey, null));
                if (window.Count > take) break;
            }
        }

        var (page, next) = KeysetCursor.Page(window, r => r.RowKey, take);

        var items = new List<Organization>(page.Count);
        foreach (var (rowKey, queried) in page)
        {
            var entity = queried;
            try
            {
                entity ??= (await organizationsTable.GetEntityAsync<OrganizationEntity>(pk, rowKey, cancellationToken: ct)).Value;
                items.Add(entity.ToModel());
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Deleted since its key was read.
            }
            // With the entity in hand only the conversion can have thrown; without it, so can the read.
            catch (Exception ex) when (entity is not null || IsColumnOfTheWrongType(ex))
            {
                // The SDK's FormatException quotes the stored value, which stays out of the log.
                var error = ex is FormatException
                    ? new FormatException("A column holds text that does not parse as its type.")
                    : ex;
                logger?.LogError(error, "Organization row {OrganizationId} could not be read and is left out of the listing.", rowKey);
            }
        }
        return new OrganizationPage(items, next);
    }

    // What the SDK throws when a stored column cannot be bound to its property.
    // A number or a boolean where a date belongs is an ArgumentNullException.
    private static bool IsColumnOfTheWrongType(Exception ex)
        => ex is InvalidCastException or FormatException or ArgumentNullException;

    public Task UpsertAsync(Organization organization, CancellationToken ct = default)
        => WriteAsync(organization, replaceOnly: false, ct);

    public async Task<bool> TryReplaceAsync(Organization organization, CancellationToken ct = default)
    {
        try
        {
            return await WriteAsync(organization, replaceOnly: true, ct);
        }
        catch (DeletedMeanwhileException)
        {
            return false;
        }
    }

    /// <summary>False only when <paramref name="replaceOnly"/> and there is no such organization.</summary>
    private async Task<bool> WriteAsync(Organization organization, bool replaceOnly, CancellationToken ct)
    {
        // R7: the pattern lives once, in Core, so every provider and the in-memory reference enforce
        // the identical rule rather than each keeping its own copy in sync by hand.
        OrganizationSlug.Validate(organization.Slug);

        var orgsPk = partitioner.PK(OrganizationEntity.OrganizationsPartition);
        var slugsPk = partitioner.PK(OrganizationSlugEntity.SlugsPartition);

        // F11: the slug is immutable once set. A rename attempt is refused before anything else is
        // even looked at, let alone written — the whole point is that a relying party can hard-code
        // it.
        OrganizationEntity? existingOrg = null;
        try
        {
            existingOrg = (await organizationsTable.GetEntityAsync<OrganizationEntity>(
                orgsPk, organization.Id, cancellationToken: ct)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }

        if (existingOrg is null && replaceOnly) return false;

        if (existingOrg is not null && !string.Equals(existingOrg.Slug, organization.Slug, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Organization '{organization.Id}' slug is immutable: cannot change '{existingOrg.Slug}' to '{organization.Slug}'.");

        // Cross-namespace: an id and a slug must never resolve to two different organizations, or
        // which one an authorize request means depends on which of the two lookups the caller used.
        try
        {
            var idOwner = await organizationsTable.GetEntityAsync<OrganizationEntity>(
                orgsPk, organization.Slug, cancellationToken: ct);
            if (!string.Equals(idOwner.Value.RowKey, organization.Id, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Slug '{organization.Slug}' collides with organization id '{idOwner.Value.RowKey}'.");
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }

        try
        {
            var slugOwner = await organizationSlugsTable.GetEntityAsync<OrganizationSlugEntity>(
                slugsPk, organization.Id, cancellationToken: ct);
            if (!string.Equals(slugOwner.Value.OrganizationId, organization.Id, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Organization id '{organization.Id}' collides with slug '{organization.Id}', held by organization '{slugOwner.Value.OrganizationId}'.");
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }

        // External SCIM tenants are claimed around the writes below, so a tenant another organisation
        // holds refuses the upsert before anything, the slug included, has been written.
        await ScimTenantClaims.WriteAsync(
            _claims, organization, existingOrg?.ToModel().Scim,
            () => WriteRowsAsync(organization, isNew: existingOrg is null, ct), GetAsync, ct,
            rewrite: () => WriteRowsAsync(organization, isNew: false, CancellationToken.None));
        return true;
    }

    private async Task WriteRowsAsync(Organization organization, bool isNew, CancellationToken ct)
    {
        var entity = OrganizationEntity.FromModel(organization);
        entity.PartitionKey = partitioner.PK(entity.PartitionKey);

        if (isNew)
        {
            // F4: uniqueness is enforced by the storage layer's own insert-only and ETag primitives
            // rather than a read-then-write check, so concurrent creates of one slug cannot both win.
            var slugEntity = OrganizationEntity.CreateSlugIndex(organization);
            slugEntity.PartitionKey = partitioner.PK(slugEntity.PartitionKey);
            await OrganizationSlugClaim.CreateAsync(
                new SlugRows(this, entity, slugEntity), entity.PartitionKey, entity.RowKey,
                slugEntity.PartitionKey, slugEntity.RowKey, changeWriter, ct);
            return;
        }

        // Existing organization: the slug is unchanged (enforced above), so its slug row already
        // points here and is left as is — nothing to write on this table for an update.
        await ReplaceOrganizationAsync(entity, ct);
        if (changeWriter is not null)
            await changeWriter.WriteUpsertAsync("Organizations", entity.PartitionKey, entity.RowKey, ct);
    }

    private async Task WriteOrganizationAsync(OrganizationEntity entity, CancellationToken ct)
    {
        try
        {
            await organizationsTable.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
        }
        catch (RequestFailedException ex) when (TableErrors.IsTooLarge(ex))
        {
            throw TooLarge(ex);
        }
    }

    /// <summary>Over the row that is there, and nothing else: one deleted since it was read stays deleted.</summary>
    private async Task ReplaceOrganizationAsync(OrganizationEntity entity, CancellationToken ct)
    {
        try
        {
            await organizationsTable.UpdateEntityAsync(entity, ETag.All, TableUpdateMode.Replace, ct);
        }
        catch (RequestFailedException ex) when (TableErrors.IsTooLarge(ex))
        {
            throw TooLarge(ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new DeletedMeanwhileException(entity.RowKey);
        }
    }

    private sealed class DeletedMeanwhileException(string organizationId)
        : InvalidOperationException($"Organization '{organizationId}' was deleted while it was being updated.");

    private sealed class SlugRows(
        TableOrganizationStore store, OrganizationEntity organization, OrganizationSlugEntity slug) : IOrganizationSlugRows
    {
        public async Task<string?> TryAddSlugAsync(CancellationToken ct)
        {
            try
            {
                var response = await store.SlugsTable.AddEntityAsync(slug, ct);
                return response.Headers.ETag?.ToString()
                    ?? throw new InvalidOperationException("The table service returned no ETag for the slug row.");
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return null;
            }
        }

        public async Task<(string OrganizationId, string Token)?> ReadSlugAsync(CancellationToken ct)
        {
            var row = await store.ReadSlugAsync(slug.PartitionKey, slug.RowKey, ct);
            return row is null ? null : (row.OrganizationId, row.ETag.ToString());
        }

        public async Task<string?> TryReplaceSlugAsync(string token, CancellationToken ct)
        {
            try
            {
                var response = await store.SlugsTable.UpdateEntityAsync(slug, new ETag(token), TableUpdateMode.Replace, ct);
                return response.Headers.ETag?.ToString()
                    ?? throw new InvalidOperationException("The table service returned no ETag for the slug row.");
            }
            catch (RequestFailedException ex) when (ex.Status is 412 or 404)
            {
                return null;
            }
        }

        public Task<bool> TryDeleteSlugAsync(string token, CancellationToken ct)
            => store.TryDeleteSlugAsync(slug.PartitionKey, slug.RowKey, new ETag(token), ct);

        public async Task<bool> OrganizationExistsAsync(string organizationId, CancellationToken ct)
            => await store.GetAsync(organizationId, ct) is not null;

        public Task WriteOrganizationAsync(CancellationToken ct) => store.WriteOrganizationAsync(organization, ct);

        public async Task DeleteOrganizationAsync(CancellationToken ct)
        {
            try
            {
                await store.OrganizationsTable.DeleteEntityAsync(
                    organization.PartitionKey, organization.RowKey, cancellationToken: ct);
            }
            catch (RequestFailedException ex) when (ex.Status == 404) { }
        }
    }

    private TableClient OrganizationsTable => organizationsTable;

    private TableClient SlugsTable => organizationSlugsTable;

    private async Task<OrganizationSlugEntity?> ReadSlugAsync(string slugsPk, string slug, CancellationToken ct)
    {
        try
        {
            return (await organizationSlugsTable.GetEntityAsync<OrganizationSlugEntity>(
                slugsPk, slug, cancellationToken: ct)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task<bool> TryDeleteSlugAsync(string slugsPk, string slug, ETag etag, CancellationToken ct)
    {
        try
        {
            var response = await organizationSlugsTable.DeleteEntityAsync(slugsPk, slug, etag, ct);
            return response.Status != 404;
        }
        catch (RequestFailedException ex) when (ex.Status is 412 or 404)
        {
            return false;
        }
    }

    /// <summary>Removes the slug row only while it names <paramref name="organizationId"/>: another
    /// organisation may have taken the slug over since it was read.</summary>
    private async Task DeleteSlugOfAsync(string slug, string organizationId, CancellationToken ct)
    {
        var slugsPk = partitioner.PK(OrganizationSlugEntity.SlugsPartition);
        var tombstoned = false;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var row = await ReadSlugAsync(slugsPk, slug, ct);
            if (row is null) return;
            if (!string.Equals(row.OrganizationId, organizationId, StringComparison.Ordinal))
            {
                if (tombstoned && changeWriter is not null)
                    await changeWriter.WriteUpsertAsync("OrganizationSlugs", slugsPk, slug, ct);
                return;
            }

            // Tombstone-first (F24e).
            if (changeWriter is not null)
                await changeWriter.WriteAsync("OrganizationSlugs", slugsPk, slug, ct);
            tombstoned = true;
            if (await TryDeleteSlugAsync(slugsPk, slug, row.ETag, ct)) return;
        }

        throw new InvalidOperationException($"Slug '{slug}' kept changing while organization '{organizationId}' was being deleted.");
    }

    /// <summary>ETag compare-and-set: any write since the read moves the ETag, and an update (unlike an upsert)
    /// never puts a deleted row back.</summary>
    public async Task<bool> TryUpdateAsync(
        string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        var orgsPk = partitioner.PK(OrganizationEntity.OrganizationsPartition);
        OrganizationEntity existing;
        try
        {
            existing = (await organizationsTable.GetEntityAsync<OrganizationEntity>(
                orgsPk, organizationId, cancellationToken: ct)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }

        var organization = existing.ToModel();
        var (id, slug) = (organization.Id, organization.Slug);
        // A second copy: the change may edit the settings in place.
        var scim = existing.ToModel().Scim;
        if (!change(organization)) return false;

        if (!string.Equals(id, organization.Id, StringComparison.Ordinal))
            throw new InvalidOperationException($"Organization '{id}' id is immutable: cannot change it to '{organization.Id}'.");
        if (!string.Equals(slug, organization.Slug, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Organization '{id}' slug is immutable: cannot change '{slug}' to '{organization.Slug}'.");
        if (!ScimTenantClaims.SameTenants(scim, organization.Scim))
            throw new InvalidOperationException(
                $"Organization '{id}' external SCIM tenants are claimed by UpsertAsync and cannot be changed here.");

        var entity = OrganizationEntity.FromModel(organization);
        entity.PartitionKey = partitioner.PK(entity.PartitionKey);
        try
        {
            await organizationsTable.UpdateEntityAsync(entity, existing.ETag, TableUpdateMode.Replace, ct);
        }
        catch (RequestFailedException ex) when (TableErrors.IsTooLarge(ex))
        {
            throw TooLarge(ex);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            // 404: deleted since the read. 412: written since the read.
            return false;
        }

        if (changeWriter is not null)
            await changeWriter.WriteUpsertAsync("Organizations", entity.PartitionKey, entity.RowKey, ct);
        return true;
    }

    public async Task DeleteAsync(string organizationId, CancellationToken ct = default)
    {
        var orgsPk = partitioner.PK(OrganizationEntity.OrganizationsPartition);
        try
        {
            var existing = await organizationsTable.GetEntityAsync<OrganizationEntity>(orgsPk, organizationId, cancellationToken: ct);

            // Tombstone-first (F24e): record each delete before removing anything.
            if (changeWriter is not null)
                await changeWriter.WriteAsync("Organizations", orgsPk, organizationId, ct);

            await DeleteSlugOfAsync(existing.Value.Slug, organizationId, ct);

            // Memberships are NOT cascaded here — the caller owns that ordering (IOrganizationStore).
            await organizationsTable.DeleteEntityAsync(orgsPk, organizationId, cancellationToken: ct);
            await ScimTenantClaims.ReleaseAllAsync(_claims, existing.Value.ToModel(), GetAsync, CancellationToken.None);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }
    }

    /// <summary>External-tenant claims, a partition of their own in the slug table.</summary>
    private sealed class TenantClaims(TableClient table, EnvPartitioner partitioner, IChangeWriter? changeWriter)
        : IScimTenantClaimTable
    {
        private string Pk => partitioner.PK(OrganizationScimTenantEntity.ScimTenantsPartition);

        public async Task<ScimTenantClaim?> GetAsync(string key, CancellationToken ct)
        {
            try
            {
                var entity = (await table.GetEntityAsync<OrganizationScimTenantEntity>(Pk, key, cancellationToken: ct)).Value;
                return new ScimTenantClaim(entity.OrganizationId, entity.PendingUntil, entity.ETag.ToString());
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
        }

        public async Task<bool> TryInsertAsync(
            string key, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct)
        {
            try
            {
                await table.AddEntityAsync(Entity(key, organizationId, pendingUntil), ct);
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return false;
            }

            await RecordUpsertAsync(key, ct);
            return true;
        }

        public async Task<bool> TryReplaceAsync(
            string key, ScimTenantClaim current, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct)
        {
            try
            {
                await table.UpdateEntityAsync(
                    Entity(key, organizationId, pendingUntil), new ETag(current.Stamp), TableUpdateMode.Replace, ct);
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                return false;
            }

            await RecordUpsertAsync(key, ct);
            return true;
        }

        public async Task<bool> TryDeleteAsync(string key, ScimTenantClaim current, CancellationToken ct)
        {
            try
            {
                var response = await table.DeleteEntityAsync(Pk, key, new ETag(current.Stamp), ct);
                if (response.IsError) return false;
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                return false;
            }

            // Recorded after the delete: it is conditional, and a tombstone for a row that stayed would
            // remove it from a restore.
            if (changeWriter is not null)
                await changeWriter.WriteAsync("OrganizationSlugs", Pk, key, ct);
            return true;
        }

        private OrganizationScimTenantEntity Entity(string key, string organizationId, DateTimeOffset? pendingUntil) => new()
        {
            PartitionKey = Pk,
            RowKey = key,
            OrganizationId = organizationId,
            PendingUntil = pendingUntil,
        };

        private Task RecordUpsertAsync(string key, CancellationToken ct) =>
            changeWriter?.WriteUpsertAsync("OrganizationSlugs", Pk, key, ct) ?? Task.CompletedTask;
    }

    private static StoreItemTooLargeException TooLarge(RequestFailedException ex) => new(
        "The organization is larger than Azure Table Storage accepts.", ex);
}
