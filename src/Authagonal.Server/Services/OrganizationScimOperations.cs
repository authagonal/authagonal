using System.Text.Json;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services;

/// <summary>
/// Reading, setting and clearing an organisation's <see cref="OrganizationScimSettings"/>: the rules of what
/// they may say, and the audit row, as operations rather than HTTP handlers, so a host surface doing the same
/// job writes the same rows (see <see cref="OrganizationOperations"/>).
/// </summary>
/// <remarks>
/// A change applies to the next SCIM request on every node: nothing between a token and these settings is
/// cached.
/// </remarks>
public sealed class OrganizationScimOperations(
    IOrganizationStore orgStore,
    IOptions<ScimOptions> scimOptions,
    IAuditLogger audit,
    OrganizationGroupRoles? groupRoles = null)
{
    /// <summary>
    /// The most characters of JSON an organisation's settings may take. An Azure Table property holds 32K, and
    /// the limit is the same on every store.
    /// </summary>
    public const int MaxSettingsChars = 30_000;

    /// <summary>The organisation's settings, or <c>scim_settings_not_found</c> when it has none.</summary>
    public async Task<OperationResult<OrganizationScimSettings>> GetSettingsAsync(string organizationId, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<OrganizationScimSettings>.NotFound("organization_not_found");
        return org.Scim is null
            ? OperationResult<OrganizationScimSettings>.NotFound("scim_settings_not_found",
                "This organization has no SCIM settings.")
            : OperationResult<OrganizationScimSettings>.Ok(org.Scim);
    }

    /// <summary>
    /// Replaces the organisation's settings; a member left out is unset. Refused with 400-class errors when a
    /// tenant names an issuer the host does not configure or carries no id, a role or group name is empty, or
    /// a role has a reserved prefix, or the whole is over <see cref="MaxSettingsChars"/>, and as <c>scim_tenant_taken</c> when another organisation holds a tenant.
    /// </summary>
    public async Task<OperationResult<OrganizationScimSettings>> SetSettingsAsync(
        string organizationId, OrganizationScimSettings? settings, string actor, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<OrganizationScimSettings>.NotFound("organization_not_found");

        if (settings is null)
            return OperationResult<OrganizationScimSettings>.Invalid("invalid_scim_settings",
                "The body must be the settings: { \"externalTenants\": [...], \"roleMap\": {...}, \"defaultRole\": \"...\", \"groupRoles\": {...} }.");

        List<ScimExternalTenant>? tenants = null;
        if (settings.ExternalTenants is { } named)
        {
            tenants = [];
            foreach (var tenant in named)
            {
                var issuer = scimOptions.Value.ExternalIssuers
                    .FirstOrDefault(i => string.Equals(i.Name, tenant?.Issuer, StringComparison.OrdinalIgnoreCase));
                if (issuer is null)
                    return OperationResult<OrganizationScimSettings>.Invalid("unknown_issuer",
                        $"'{tenant?.Issuer}' is not the name of an issuer the host configures for SCIM.", ["externalTenants"]);

                var tenantId = tenant!.TenantId?.Trim();
                if (string.IsNullOrEmpty(tenantId))
                    return OperationResult<OrganizationScimSettings>.Invalid("invalid_tenant_id",
                        $"externalTenants has an empty tenantId for issuer '{issuer.Name}'.", ["externalTenants"]);

                if (!tenants.Any(t => t.Issuer == issuer.Name
                        && string.Equals(t.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)))
                    tenants.Add(new ScimExternalTenant { Issuer = issuer.Name, TenantId = tenantId });
            }
        }

        if (RoleListsError(settings.RoleMap, "roleMap") is { } roleMapError) return roleMapError;
        if (RoleListsError(settings.GroupRoles, "groupRoles") is { } groupRolesError) return groupRolesError;
        if (settings.DefaultRole is { } defaultRole && RoleError(defaultRole, "defaultRole") is { } defaultRoleError)
            return defaultRoleError;

        var stored = new OrganizationScimSettings
        {
            ExternalTenants = tenants,
            RoleMap = settings.RoleMap,
            DefaultRole = settings.DefaultRole,
            GroupRoles = settings.GroupRoles,
        };
        var length = JsonSerializer.Serialize(stored, AuthagonalJsonContext.Default.OrganizationScimSettings).Length;
        if (length > MaxSettingsChars)
            return OperationResult<OrganizationScimSettings>.Invalid("scim_settings_too_large",
                $"The settings take {length} characters of JSON; the most is {MaxSettingsChars}.");

        // A friendly refusal for the ordinary case. The store's own claim is what settles two writes racing.
        foreach (var tenant in tenants ?? [])
        {
            var holder = await orgStore.FindByScimTenantAsync(tenant.Issuer, tenant.TenantId, ct);
            if (holder is not null && !string.Equals(holder.Id, org.Id, StringComparison.Ordinal))
                return Taken(tenant.Issuer, tenant.TenantId);
        }

        org.Scim = stored;
        org.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            if (!await orgStore.TryReplaceAsync(org, ct))
                return OperationResult<OrganizationScimSettings>.NotFound("organization_not_found");
        }
        catch (ScimTenantTakenException ex)
        {
            return Taken(ex.Issuer, ex.TenantId);
        }

        await audit.LogAsync(new AuditEntry(actor, "organization.scim_settings_set", "organization", org.Id,
            $"externalTenants={string.Join(",", (tenants ?? []).Select(t => $"{t.Issuer}/{t.TenantId}"))} "
            + $"roleMap={stored.RoleMap?.Count ?? 0} defaultRole={stored.DefaultRole} groupRoles={stored.GroupRoles?.Count ?? 0}",
            OrganizationId: org.Id), ct);
        await RefreshGroupRolesAsync(org.Id);

        return OperationResult<OrganizationScimSettings>.Ok(stored);
    }

    /// <summary>
    /// Removes the organisation's settings, and with them the roles its groups gave. Idempotent: an organisation
    /// with none is left as it is.
    /// </summary>
    public async Task<OperationResult<bool>> ClearSettingsAsync(string organizationId, string actor, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<bool>.NotFound("organization_not_found");

        if (org.Scim is null)
        {
            // The request before this one may have cleared them and got no further.
            await RefreshGroupRolesAsync(org.Id);
            return OperationResult<bool>.Ok(true);
        }

        org.Scim = null;
        org.UpdatedAt = DateTimeOffset.UtcNow;
        if (!await orgStore.TryReplaceAsync(org, ct))
            return OperationResult<bool>.NotFound("organization_not_found");

        await audit.LogAsync(new AuditEntry(actor, "organization.scim_settings_cleared", "organization", org.Id, org.Slug, OrganizationId: org.Id), ct);
        await RefreshGroupRolesAsync(org.Id);

        return OperationResult<bool>.Ok(true);
    }

    // The settings are saved whether or not the one who asked is still there, so the roles follow them all the same.
    // A failure is the request's: sent again, it saves the same settings and carries on.
    private Task RefreshGroupRolesAsync(string organizationId) =>
        groupRoles?.RefreshAsync(organizationId, CancellationToken.None) ?? Task.CompletedTask;

    private static OperationResult<OrganizationScimSettings> Taken(string issuer, string tenantId) =>
        OperationResult<OrganizationScimSettings>.Conflict("scim_tenant_taken",
            $"Tenant '{tenantId}' of issuer '{issuer}' belongs to another organization.");

    /// <summary>Names and roles of one map, or null when all are usable. A null list is stored as an empty one.</summary>
    private static OperationResult<OrganizationScimSettings>? RoleListsError(
        Dictionary<string, List<string>>? map, string member)
    {
        foreach (var (name, roles) in map ?? [])
        {
            if (string.IsNullOrWhiteSpace(name))
                return OperationResult<OrganizationScimSettings>.Invalid("invalid_scim_settings",
                    $"{member} has an empty name.", [member]);

            if (roles is null)
            {
                map![name] = [];
                continue;
            }

            foreach (var role in roles)
                if (RoleError(role, member) is { } error) return error;
        }

        return null;
    }

    private static OperationResult<OrganizationScimSettings>? RoleError(string? role, string member)
    {
        if (string.IsNullOrWhiteSpace(role))
            return OperationResult<OrganizationScimSettings>.Invalid("invalid_role",
                $"{member} has an empty role.", [member]);

        // The same refusal as a membership's roles: tenant: and platform: roles are not an organisation's to give.
        return ReservedRolePrefixes.IsReserved(role)
            ? OperationResult<OrganizationScimSettings>.Invalid("role_reserved",
                $"{member} names '{role}', which has a reserved prefix.", [member])
            : null;
    }
}
