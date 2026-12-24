using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// Reading, setting and clearing an organisation's <see cref="OrganizationSignInRules"/>: the rules of
/// what a rule may say, and the audit row, as operations rather than HTTP handlers, so a host surface
/// doing the same job writes the same rows (see <see cref="OrganizationOperations"/>).
/// </summary>
/// <remarks>
/// Method ids are checked against the tenant-level OIDC and SAML connections and the organisation's own,
/// so a connection another organisation owns is an unknown id here. Nothing in this class enforces a rule
/// at a sign-in: it stores one.
/// </remarks>
public sealed class OrganizationSignInRulesOperations(
    IOrganizationStore orgStore,
    IOidcProviderStore oidcStore,
    ISamlProviderStore samlStore,
    IAuditLogger audit,
    SignInRuleSnapshots? signInRuleSnapshots = null,
    ITenantContext? tenantContext = null)
{
    /// <summary>
    /// The most characters of JSON an organisation's rule may take. An Azure Table property holds 32K, and
    /// the limit is the same on every store.
    /// </summary>
    public const int MaxRuleChars = OrganizationScimOperations.MaxSettingsChars;

    /// <summary>The organisation's rule, or <c>sign_in_rules_not_found</c> when it has none.</summary>
    public async Task<OperationResult<OrganizationSignInRules>> GetSignInRulesAsync(string organizationId, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<OrganizationSignInRules>.NotFound("organization_not_found");
        return org.SignInRules is null
            ? OperationResult<OrganizationSignInRules>.NotFound("sign_in_rules_not_found",
                "This organization has no sign-in rules, so every method the host offers is allowed.")
            : OperationResult<OrganizationSignInRules>.Ok(org.SignInRules);
    }

    private static OperationResult<OrganizationSignInRules> UnknownMethod(string method) =>
        OperationResult<OrganizationSignInRules>.Invalid("unknown_method",
            $"'{method}' is not password, passkey, or the id of a tenant-level or this organization's own OIDC or SAML connection.",
            ["methods"]);

    /// <summary>
    /// Replaces the organisation's rule. Refused with 400-class errors when <c>methods</c> is empty, names an
    /// id that is neither <c>password</c>, <c>passkey</c> nor a connection this organisation may use, when a
    /// pin names a connection that is not in <c>methods</c> or is not OIDC (a tenant or hosted-domain pin is a
    /// claim of an id_token), when a pin carries no tenant id or an empty one, and when a pin list is empty.
    /// </summary>
    public async Task<OperationResult<OrganizationSignInRules>> SetSignInRulesAsync(
        string organizationId, OrganizationSignInRules? rule, string actor, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<OrganizationSignInRules>.NotFound("organization_not_found");

        if (rule is null)
            return OperationResult<OrganizationSignInRules>.Invalid("invalid_sign_in_rules",
                "The body must be a rule: { \"methods\": [...], \"tenantPins\": {...}, \"hostedDomainPins\": [...] }.");

        var methods = Distinct(rule.Methods);
        if (methods.Count == 0)
            return OperationResult<OrganizationSignInRules>.Invalid("methods_required",
                "methods must name at least one sign-in method: password, passkey, or a connection id.");

        // A method is looked up as a store key, and a key cannot hold these, so no connection has such an id.
        foreach (var method in methods)
            if (method.Any(c => c is '/' or '\\' or '#' or '?' || char.IsControl(c)))
                return UnknownMethod(method);

        // Point reads of just the ids named: the connection ids in methods that this organisation may use,
        // by protocol. Whether an id is OIDC is what decides whether it may carry a pin.
        var oidc = new Dictionary<string, OidcProviderConfig>(StringComparer.Ordinal);
        foreach (var method in methods)
        {
            if (method is OrganizationSignInRules.Password or OrganizationSignInRules.Passkey) continue;

            // A session through a connection named for a built-in method in another case carries another mark than
            // its id, so a rule that named it would refuse everyone who signed in through it.
            if (SignInRuleService.ConnectionMethod(method) != method)
                return OperationResult<OrganizationSignInRules>.Invalid("unknown_method",
                    $"'{method}' cannot be named in a rule: password and passkey are the built-in methods, written in lower case.",
                    ["methods"]);

            var oidcConnection = await oidcStore.GetAsync(method, ct);
            if (oidcConnection is not null && Usable(oidcConnection.OrganizationId, org.Id))
            {
                oidc[method] = oidcConnection;
                continue;
            }

            var samlConnection = await samlStore.GetAsync(method, ct);
            if (samlConnection is null || !Usable(samlConnection.OrganizationId, org.Id))
                return UnknownMethod(method);
        }

        var tenantPins = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (connectionId, tenants) in rule.TenantPins ?? [])
        {
            if (PinError(connectionId, "tenantPins", methods, oidc) is { } pinError) return pinError;

            var ids = new List<string>();
            foreach (var tenant in tenants ?? [])
            {
                if (string.IsNullOrWhiteSpace(tenant))
                    return OperationResult<OrganizationSignInRules>.Invalid("invalid_tenant_id",
                        $"tenantPins['{connectionId}'] has an empty tenant id.", ["tenantPins"]);
                if (!ids.Contains(tenant.Trim(), StringComparer.OrdinalIgnoreCase)) ids.Add(tenant.Trim());
            }
            if (ids.Count == 0)
                return OperationResult<OrganizationSignInRules>.Invalid("invalid_tenant_id",
                    $"tenantPins['{connectionId}'] names no tenant. Leave the connection out of tenantPins to pin nothing.",
                    ["tenantPins"]);
            tenantPins[connectionId] = ids;
        }

        var hostedDomainPins = Distinct(rule.HostedDomainPins);
        foreach (var connectionId in hostedDomainPins)
            if (PinError(connectionId, "hostedDomainPins", methods, oidc) is { } pinError) return pinError;

        var stored = new OrganizationSignInRules { Methods = methods, TenantPins = tenantPins, HostedDomainPins = hostedDomainPins };
        var length = JsonSerializer.Serialize(stored, AuthagonalJsonContext.Default.OrganizationSignInRules).Length;
        if (length > MaxRuleChars)
            return OperationResult<OrganizationSignInRules>.Invalid("sign_in_rules_too_large",
                $"The rule takes {length} characters of JSON; the most is {MaxRuleChars}.");

        org.SignInRules = stored;
        org.UpdatedAt = DateTimeOffset.UtcNow;
        if (!await orgStore.TryReplaceAsync(org, ct))
            return OperationResult<OrganizationSignInRules>.NotFound("organization_not_found");
        // This process's sign-ins see the new rule at once (D-2); see SignInRuleSnapshots.
        signInRuleSnapshots?.Drop(tenantContext);

        await audit.LogAsync(new AuditEntry(actor, "organization.sign_in_rules_set", "organization", org.Id,
            $"methods={string.Join(",", methods)} tenantPins={tenantPins.Count} hostedDomainPins={hostedDomainPins.Count}",
            OrganizationId: org.Id), ct);

        return OperationResult<OrganizationSignInRules>.Ok(stored);
    }

    /// <summary>Removes the organisation's rule. Idempotent: an organisation with none is left as it is.</summary>
    public async Task<OperationResult<bool>> ClearSignInRulesAsync(string organizationId, string actor, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<bool>.NotFound("organization_not_found");

        if (org.SignInRules is null)
            return OperationResult<bool>.Ok(true);

        org.SignInRules = null;
        org.UpdatedAt = DateTimeOffset.UtcNow;
        if (!await orgStore.TryReplaceAsync(org, ct))
            return OperationResult<bool>.NotFound("organization_not_found");
        signInRuleSnapshots?.Drop(tenantContext);

        await audit.LogAsync(new AuditEntry(actor, "organization.sign_in_rules_cleared", "organization", org.Id, org.Slug, OrganizationId: org.Id), ct);

        return OperationResult<bool>.Ok(true);
    }

    /// <summary>A tenant-level connection (no organisation, or a blank one) or one of this organisation's own.</summary>
    private static bool Usable(string? connectionOrganizationId, string organizationId) =>
        string.IsNullOrWhiteSpace(connectionOrganizationId) || string.Equals(connectionOrganizationId, organizationId, StringComparison.Ordinal);

    private static OperationResult<OrganizationSignInRules>? PinError(
        string connectionId, string pinList, List<string> methods, Dictionary<string, OidcProviderConfig> oidc)
    {
        if (!methods.Contains(connectionId, StringComparer.Ordinal))
            return OperationResult<OrganizationSignInRules>.Invalid("invalid_pin",
                $"{pinList} names '{connectionId}', which is not in methods.", [pinList]);
        if (!oidc.ContainsKey(connectionId))
            return OperationResult<OrganizationSignInRules>.Invalid("invalid_pin",
                $"{pinList} names '{connectionId}', which is not an OIDC connection: a pin reads a claim of an id_token.", [pinList]);
        return null;
    }

    /// <summary>Trimmed, empty entries dropped, first occurrence kept.</summary>
    private static List<string> Distinct(List<string>? values)
    {
        var result = new List<string>();
        foreach (var value in values ?? [])
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !result.Contains(trimmed, StringComparer.Ordinal)) result.Add(trimmed);
        }
        return result;
    }
}
