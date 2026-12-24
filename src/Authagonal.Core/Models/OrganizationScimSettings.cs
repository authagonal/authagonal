using System.Text.Json.Serialization;

namespace Authagonal.Core.Models;

/// <summary>
/// An organisation's own SCIM settings: which tenants of which identity providers provision it, and what
/// the roles and groups they send mean here. This is also the body the admin settings routes accept and
/// answer, so a member that is not set is absent rather than null or empty.
/// </summary>
public sealed class OrganizationScimSettings
{
    /// <summary>
    /// The identity provider tenants whose tokens provision this organisation. One tenant of one issuer
    /// belongs to at most one organisation.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ScimExternalTenant>? ExternalTenants { get; set; }

    /// <summary>Role value the identity provider sends, to the roles it means here.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<string>>? RoleMap { get; set; }

    /// <summary>The role a provisioned member holds when nothing sent maps to one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultRole { get; set; }

    /// <summary>Group display name, to the roles its members hold.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<string>>? GroupRoles { get; set; }

    /// <summary>Whether these settings name the tenant, ignoring case in both parts.</summary>
    public bool Holds(string issuer, string tenantId) =>
        ExternalTenants?.Any(t =>
            string.Equals(t.Issuer, issuer, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)) == true;
}

/// <summary>One tenant of one configured external SCIM issuer.</summary>
public sealed class ScimExternalTenant
{
    /// <summary>The <c>Name</c> of an issuer under the host's <c>Scim:ExternalIssuers</c>.</summary>
    public string Issuer { get; set; } = "";

    /// <summary>The identity provider's own id for the tenant, as its tokens carry it.</summary>
    public string TenantId { get; set; } = "";
}
