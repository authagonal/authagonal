using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;

namespace Authagonal.AzureProvider.Entities;

public sealed class OrganizationEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public const string OrganizationsPartition = "org";

    public required string Slug { get; set; }
    public required string DisplayName { get; set; }
    public string? MetadataJson { get; set; }
    public string? BrandingJson { get; set; }

    /// <summary>
    /// <see cref="Organization.Domains"/> as JSON. Null when the organisation has none, and absent on
    /// every row written before the property existed; both read back as an empty list.
    /// </summary>
    public string? DomainsJson { get; set; }

    public bool Enabled { get; set; } = true;
    public bool AllowAutoMembership { get; set; }
    public bool RequireMembershipForTokens { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>
    /// <see cref="Organization.DomainsCheckedAt"/>, in a column of its own so that it takes no room from
    /// <see cref="DomainsJson"/>. Absent until the re-check has stamped the organisation.
    /// </summary>
    public DateTimeOffset? DomainsCheckedAt { get; set; }

    /// <summary>
    /// <see cref="Organization.SignInRules"/> as JSON. Null when the organisation has no rule, and absent
    /// on every row written before the property existed; both read back as no rule.
    /// </summary>
    public string? SignInRulesJson { get; set; }

    /// <summary>
    /// <see cref="Organization.Scim"/> as JSON. Null when the organisation has no SCIM settings, and absent
    /// on every row written before the property existed; both read back as none.
    /// </summary>
    public string? ScimJson { get; set; }

    /// <summary>Full document: PK="org" (env-prefixed by the store), RK=Id.</summary>
    public static OrganizationEntity FromModel(Organization org) => new()
    {
        PartitionKey = OrganizationsPartition,
        RowKey = org.Id,
        Slug = org.Slug,
        DisplayName = org.DisplayName,
        MetadataJson = org.Metadata.Count == 0
            ? null
            : JsonSerializer.Serialize(org.Metadata, AzureJsonContext.Default.DictionaryStringString),
        BrandingJson = org.BrandingJson,
        DomainsJson = org.Domains.Count == 0
            ? null
            : JsonSerializer.Serialize(org.Domains, AzureJsonContext.Default.ListOrganizationDomain),
        Enabled = org.Enabled,
        AllowAutoMembership = org.AllowAutoMembership,
        RequireMembershipForTokens = org.RequireMembershipForTokens,
        CreatedAt = org.CreatedAt,
        UpdatedAt = org.UpdatedAt,
        DomainsCheckedAt = org.DomainsCheckedAt,
        SignInRulesJson = org.SignInRules is null
            ? null
            : JsonSerializer.Serialize(org.SignInRules, AzureJsonContext.Default.OrganizationSignInRules),
        ScimJson = org.Scim is null
            ? null
            : JsonSerializer.Serialize(org.Scim, AzureJsonContext.Default.OrganizationScimSettings),
    };

    public Organization ToModel() => new()
    {
        Id = RowKey,
        Slug = Slug,
        DisplayName = DisplayName,
        Metadata = string.IsNullOrEmpty(MetadataJson)
            ? []
            : JsonSerializer.Deserialize(MetadataJson, AzureJsonContext.Default.DictionaryStringString) ?? [],
        BrandingJson = BrandingJson,
        Domains = string.IsNullOrEmpty(DomainsJson)
            ? []
            : JsonSerializer.Deserialize(DomainsJson, AzureJsonContext.Default.ListOrganizationDomain) ?? [],
        Enabled = Enabled,
        AllowAutoMembership = AllowAutoMembership,
        RequireMembershipForTokens = RequireMembershipForTokens,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        DomainsCheckedAt = DomainsCheckedAt,
        SignInRules = string.IsNullOrEmpty(SignInRulesJson)
            ? null
            : JsonSerializer.Deserialize(SignInRulesJson, AzureJsonContext.Default.OrganizationSignInRules),
        Scim = string.IsNullOrEmpty(ScimJson)
            ? null
            : JsonSerializer.Deserialize(ScimJson, AzureJsonContext.Default.OrganizationScimSettings),
    };

    /// <summary>Slug index entity: PK="orgslug" (env-prefixed by the store), RK=Slug.</summary>
    public static OrganizationSlugEntity CreateSlugIndex(Organization org) => new()
    {
        PartitionKey = OrganizationSlugEntity.SlugsPartition,
        RowKey = org.Slug,
        OrganizationId = org.Id,
    };
}

/// <summary>
/// Slug lookup index for <see cref="OrganizationEntity"/> — mirrors
/// <see cref="ScimGroupExternalIdEntity"/>'s role: a separate table holding only the pointer, so
/// resolving the <c>organization</c> authorize parameter to an id is a point read rather than a scan.
/// </summary>
public sealed class OrganizationSlugEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public const string SlugsPartition = "orgslug";

    public required string OrganizationId { get; set; }
}

/// <summary>
/// One claimed external SCIM tenant, kept in the slug table under a partition of its own so that an
/// existing deployment needs no new table. See <see cref="Authagonal.Core.Stores.ScimTenantClaims"/>.
/// </summary>
public sealed class OrganizationScimTenantEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public const string ScimTenantsPartition = "orgscim";

    public required string OrganizationId { get; set; }
    public DateTimeOffset? PendingUntil { get; set; }
}
