using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;

namespace Authagonal.AwsProvider.Stores;

/// <summary>DynamoDB <see cref="IOrganizationStore"/>. Two tables: the organization document
/// (pk = "org", sk = organizationId, data = the full document) and a slug lookup (pk = "orgslug",
/// sk = slug, data = the owning organization id) so <see cref="GetBySlugAsync"/> is a point read
/// rather than a scan. The slug is immutable once an organization exists — <see cref="UpsertAsync"/>
/// refuses to change it — and ids/slugs share no namespace, so a new organization is also refused
/// when its slug reads as an existing organization's id or its id reads as an existing organization's
/// slug. A brand-new slug is claimed with an insert-only conditional write before the organization
/// document itself is written, so two concurrent creates for the same new slug cannot both succeed;
/// a crash between that write and the organization write is self-healed rather than refused forever,
/// because the lost race and "this is my own half-finished create" look identical except for who owns
/// the slug row already there.</summary>
public sealed class DynamoOrganizationStore(
    DynamoTable organizations,
    DynamoTable slugs,
    EnvPartitioner partitioner,
    IChangeWriter? tombstones = null,
    ILogger<DynamoOrganizationStore>? logger = null) : IOrganizationStore
{
    private const string OrgPartition = "org";
    private const string SlugPartition = "orgslug";

    // DynamoDB's limit on a sort key, in UTF-8 bytes.
    private const int MaxSortKeyBytes = 1024;

    private readonly TenantClaims _claims = new(slugs, partitioner, tombstones);

    public Task<Organization?> FindByScimTenantAsync(string issuer, string tenantId, CancellationToken ct = default) =>
        ScimTenantClaims.FindAsync(_claims, issuer, tenantId, GetAsync, ct);

    public async Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default)
    {
        var item = await organizations.GetAsync(partitioner.PK(OrgPartition), organizationId, ct).ConfigureAwait(false);
        return item is null ? null : Read(item);
    }

    public async Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default)
    {
        var lookup = await slugs.GetAsync(partitioner.PK(SlugPartition), slug, ct).ConfigureAwait(false);
        return lookup is null ? null : await GetAsync(lookup.GetStr("data"), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default)
    {
        var results = new List<Organization>();
        // Consistently: the sign-in rules are rebuilt from this straight after a rule is saved.
        await foreach (var item in organizations.QueryAsync(partitioner.PK(OrgPartition), consistentRead: true, ct: ct).ConfigureAwait(false))
            results.Add(Read(item));
        return results;
    }

    /// <summary>Server-side keyset page within the one organization partition: <c>sk &gt; after</c>, stopping one
    /// item past the page, which only proves a next page exists. An item that cannot be read is logged and left
    /// out; the page and its cursor are cut by sort key, so it costs no other item.</summary>
    public async Task<OrganizationPage> ListPageAsync(string? cursor, int limit, CancellationToken ct = default)
    {
        var after = KeysetCursor.Decode(cursor);
        // The table cannot hold a longer sort key, so this listing never issued such a cursor.
        if (after is not null && Encoding.UTF8.GetByteCount(after) > MaxSortKeyBytes)
            throw new ArgumentException(KeysetCursor.MalformedMessage, nameof(cursor));
        var take = KeysetCursor.ClampLimit(limit);
        var values = after is null
            ? null
            : new Dictionary<string, AttributeValue> { [":after"] = new() { S = after } };

        var window = new List<Dictionary<string, AttributeValue>>(take + 1);
        await foreach (var item in organizations.QueryAsync(
            partitioner.PK(OrgPartition), after is null ? null : "sk > :after", values: values, consistentRead: true,
            ct: ct).ConfigureAwait(false))
        {
            window.Add(item);
            if (window.Count > take) break;
        }

        var (page, next) = KeysetCursor.Page(window, i => i.GetStr(Dyn.Sk), take);

        var items = new List<Organization>(page.Count);
        foreach (var item in page)
        {
            try
            {
                items.Add(Read(item) ?? throw new JsonException("The document is null."));
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Organization row {OrganizationId} could not be read and is left out of the listing.", item.GetStr(Dyn.Sk));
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
        // The shape a slug must have lives once on the model, not re-declared per store.
        OrganizationSlug.Validate(organization.Slug);

        var orgPk = partitioner.PK(OrgPartition);
        var slugPk = partitioner.PK(SlugPartition);

        var existingItem = await organizations.GetAsync(orgPk, organization.Id, ct).ConfigureAwait(false);
        if (existingItem is not null)
        {
            // The slug is immutable once set: it is the value a relying party hard-codes (as the
            // `organization` authorize parameter), and changing what it resolves to under the same
            // string is a silent redirect to a different customer, not an update.
            var existing = Read(existingItem);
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
        var idClash = await organizations.GetAsync(orgPk, organization.Slug, ct).ConfigureAwait(false);
        if (idClash is not null)
            throw new InvalidOperationException($"Slug '{organization.Slug}' is already in use as another organization's id.");

        var slugClash = await slugs.GetAsync(slugPk, organization.Id, ct).ConfigureAwait(false);
        if (slugClash is not null)
        {
            var owner = slugClash.GetStr("data");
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

        // Concurrent creates of one slug are settled by conditional writes of the slug item; the reads
        // above are a fast, friendlier rejection for the common (non-racing) case.
        await OrganizationSlugClaim.CreateAsync(
            new SlugRows(this, OrgItem(orgPk, organization), slugPk, organization.Slug),
            orgPk, organization.Id, slugPk, organization.Slug, tombstones, ct).ConfigureAwait(false);
    }

    /// <summary>Over the item that is there, and nothing else: one deleted since it was read stays deleted.</summary>
    private async Task ReplaceDocumentAsync(Organization organization, CancellationToken ct)
    {
        var orgPk = partitioner.PK(OrgPartition);
        try
        {
            if (!await organizations.PutIfExistsAsync(OrgItem(orgPk, organization), ct).ConfigureAwait(false))
                throw new DeletedMeanwhileException(organization.Id);
        }
        catch (AmazonDynamoDBException ex) when (DynamoErrors.IsItemTooLarge(ex))
        {
            throw TooLarge(ex);
        }

        if (tombstones is not null)
            await tombstones.WriteUpsertAsync("Organizations", orgPk, organization.Id, ct).ConfigureAwait(false);
    }

    private static StoreItemTooLargeException TooLarge(AmazonDynamoDBException ex) => new(
        "The organization is larger than DynamoDB accepts in one item.", ex);

    private sealed class DeletedMeanwhileException(string organizationId)
        : InvalidOperationException($"Organization '{organizationId}' was deleted while it was being updated.");

    private async Task WriteOrganizationAsync(Dictionary<string, AttributeValue> item, CancellationToken ct)
    {
        try
        {
            await organizations.PutAsync(item, ct).ConfigureAwait(false);
        }
        catch (AmazonDynamoDBException ex) when (DynamoErrors.IsItemTooLarge(ex))
        {
            throw TooLarge(ex);
        }
    }

    /// <summary>The token is the slug item's <c>claim</c> attribute, renewed by every write. An item written
    /// before the attribute existed reads as the empty token.</summary>
    private sealed class SlugRows(
        DynamoOrganizationStore store, Dictionary<string, AttributeValue> organization, string slugPk, string slug)
        : IOrganizationSlugRows
    {
        private const string Claim = "claim";

        private string OrganizationPk => organization[Dyn.Pk].S;

        private string OrganizationId => organization[Dyn.Sk].S;

        private (Dictionary<string, AttributeValue> Item, string Token) NewSlugItem()
        {
            var token = Guid.NewGuid().ToString("N");
            var item = Dyn.Item(slugPk, slug);
            item.PutS("data", OrganizationId);
            item.PutS(Claim, token);
            return (item, token);
        }

        public async Task<string?> TryAddSlugAsync(CancellationToken ct)
        {
            var (item, token) = NewSlugItem();
            return await store.Slugs.PutIfAbsentAsync(item, ct).ConfigureAwait(false) ? token : null;
        }

        public async Task<(string OrganizationId, string Token)?> ReadSlugAsync(CancellationToken ct)
        {
            var item = await store.Slugs.GetAsync(slugPk, slug, ct).ConfigureAwait(false);
            return item is null ? null : (item.GetStr("data"), item.GetS(Claim) ?? "");
        }

        public async Task<string?> TryReplaceSlugAsync(string token, CancellationToken ct)
        {
            var (item, next) = NewSlugItem();
            return await store.Slugs.PutIfAttrEqualsAsync(item, Claim, token.Length == 0 ? null : token, ct)
                .ConfigureAwait(false) ? next : null;
        }

        public Task<bool> TryDeleteSlugAsync(string token, CancellationToken ct)
            => store.Slugs.DeleteIfAttrEqualsAsync(slugPk, slug, Claim, token, ct);

        public async Task<bool> OrganizationExistsAsync(string organizationId, CancellationToken ct)
            => await store.GetAsync(organizationId, ct).ConfigureAwait(false) is not null;

        public Task WriteOrganizationAsync(CancellationToken ct) => store.WriteOrganizationAsync(organization, ct);

        public Task DeleteOrganizationAsync(CancellationToken ct)
            => store.Organizations.DeleteAsync(OrganizationPk, OrganizationId, ct);
    }

    private DynamoTable Organizations => organizations;

    private DynamoTable Slugs => slugs;

    /// <summary>Conditional on the stored document being the one that was read. Organization items carry no
    /// version attribute and <see cref="UpsertAsync"/> writes them unconditionally, so the document itself is
    /// what tells whether anything wrote in between.</summary>
    public async Task<bool> TryUpdateAsync(
        string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        var orgPk = partitioner.PK(OrgPartition);
        var item = await organizations.GetAsync(orgPk, organizationId, ct).ConfigureAwait(false);
        if (item is null) return false;

        var organization = Read(item);
        var (id, slug) = (organization.Id, organization.Slug);
        // A second copy: the change may edit the settings in place.
        var scim = Read(item).Scim;
        if (!change(organization)) return false;

        if (!string.Equals(id, organization.Id, StringComparison.Ordinal))
            throw new InvalidOperationException($"Organization '{id}' id is immutable; cannot change it to '{organization.Id}'.");
        if (!string.Equals(slug, organization.Slug, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Organization '{id}' slug is immutable; cannot change '{slug}' to '{organization.Slug}'.");
        if (!ScimTenantClaims.SameTenants(scim, organization.Scim))
            throw new InvalidOperationException(
                $"Organization '{id}' external SCIM tenants are claimed by UpsertAsync and cannot be changed here.");

        var updated = OrgItem(orgPk, organization);
        try
        {
            if (!await organizations.UpdateIfAttrEqualsAsync(updated, "data", item.GetStr("data"), ct).ConfigureAwait(false))
                return false;
        }
        catch (AmazonDynamoDBException ex) when (DynamoErrors.IsItemTooLarge(ex))
        {
            throw TooLarge(ex);
        }

        if (tombstones is not null)
            await tombstones.WriteUpsertAsync("Organizations", orgPk, organizationId, ct).ConfigureAwait(false);
        return true;
    }

    public async Task DeleteAsync(string organizationId, CancellationToken ct = default)
    {
        var orgPk = partitioner.PK(OrgPartition);
        var old = await organizations.DeleteIfExistsReturningAsync(orgPk, organizationId, ct).ConfigureAwait(false);
        if (old is null) return; // already gone — no-op, matching every other store's delete semantics

        if (tombstones is not null)
            await tombstones.WriteAsync("Organizations", orgPk, organizationId, ct).ConfigureAwait(false);

        var slugPk = partitioner.PK(SlugPartition);
        var deleted = Read(old);
        var slug = deleted.Slug;
        // Only while it names this organisation: with the organisation item gone, a create may already have
        // taken the slug over.
        if (await slugs.DeleteIfAttrEqualsAsync(slugPk, slug, "data", organizationId, ct).ConfigureAwait(false)
            && tombstones is not null)
            await tombstones.WriteAsync("OrganizationSlugs", slugPk, slug, ct).ConfigureAwait(false);

        // Last: the organisation is gone, so this is not run again, and a claim left behind is ignored by the lookup
        // where a slug left behind is taken for good.
        await ScimTenantClaims.ReleaseAllAsync(_claims, deleted, GetAsync, CancellationToken.None).ConfigureAwait(false);
    }

    private static Dictionary<string, AttributeValue> OrgItem(string orgPk, Organization organization)
    {
        var item = Dyn.Item(orgPk, organization.Id);
        item.PutS("data", JsonSerializer.Serialize(organization, AwsJsonContext.Default.Organization));
        return item;
    }

    private static Organization Read(Dictionary<string, AttributeValue> item)
        => JsonSerializer.Deserialize(item.GetStr("data"), AwsJsonContext.Default.Organization)!;

    /// <summary>External-tenant claims, a partition of their own in the slug table.</summary>
    private sealed class TenantClaims(DynamoTable table, EnvPartitioner partitioner, IChangeWriter? changes)
        : IScimTenantClaimTable
    {
        private string Pk => partitioner.PK("orgscim");

        public async Task<ScimTenantClaim?> GetAsync(string key, CancellationToken ct)
        {
            var item = await table.GetAsync(Pk, key, ct).ConfigureAwait(false);
            return item is null
                ? null
                : new ScimTenantClaim(item.GetStr("data"), item.GetDateOrNull("pendingUntil"), item.GetStr("stamp"));
        }

        public async Task<bool> TryInsertAsync(
            string key, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct)
        {
            if (!await table.PutIfAbsentAsync(Item(key, organizationId, pendingUntil), ct).ConfigureAwait(false))
                return false;

            await RecordUpsertAsync(key, ct).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> TryReplaceAsync(
            string key, ScimTenantClaim current, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct)
        {
            if (!await table.PutIfAttrsEqualAsync(
                    Item(key, organizationId, pendingUntil),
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

        private Dictionary<string, AttributeValue> Item(string key, string organizationId, DateTimeOffset? pendingUntil)
        {
            var item = Dyn.Item(Pk, key);
            item.PutS("data", organizationId);
            item.PutDate("pendingUntil", pendingUntil);
            item.PutS("stamp", Guid.NewGuid().ToString("N"));
            return item;
        }

        private Task RecordUpsertAsync(string key, CancellationToken ct) =>
            changes?.WriteUpsertAsync("OrganizationSlugs", Pk, key, ct) ?? Task.CompletedTask;
    }
}
