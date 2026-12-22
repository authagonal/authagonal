using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Microsoft.Extensions.Configuration;

namespace Authagonal.Server.Services.Scim;

/// <summary>
/// Which role mapping applies to an organisation's SCIM writes: its own settings, else the host's. One place,
/// so that users and groups cannot resolve it differently. A role with a reserved prefix in the host's settings is
/// passed over, as an organisation's settings are refused with one: a membership may not hold it.
/// </summary>
internal static class ScimRoleSettings
{
    /// <summary>What a member holds when neither the organisation nor the host names a default role.</summary>
    internal const string FallbackRole = "Member";

    /// <summary>
    /// The organisation's <c>roleMap</c>, else the host's <c>Scim:RoleMap</c>, else empty; looked up ignoring case.
    /// The organisation's map replaces the host's whole rather than adding to it.
    /// </summary>
    internal static IReadOnlyDictionary<string, List<string>> RoleMap(
        OrganizationScimSettings? settings, IConfiguration configuration)
    {
        if (settings?.RoleMap is { } own)
            return IgnoringCase(own);

        return IgnoringCase(configuration.GetSection("Scim:RoleMap").GetChildren().Select(entry =>
            KeyValuePair.Create(
                entry.Key,
                entry.GetChildren().Select(role => role.Value ?? "")
                    .Where(role => role.Length > 0 && !ReservedRolePrefixes.IsReserved(role)).ToList())));
    }

    /// <summary>The organisation's <c>defaultRole</c>, else the host's <c>Scim:DefaultRole</c>, else <c>Member</c>.</summary>
    internal static string DefaultRole(OrganizationScimSettings? settings, IConfiguration configuration) =>
        settings?.DefaultRole is { Length: > 0 } own ? own
        : configuration["Scim:DefaultRole"] is { Length: > 0 } host && !ReservedRolePrefixes.IsReserved(host) ? host
        : FallbackRole;

    /// <summary>The organisation's group display names and the roles each gives, looked up ignoring case.</summary>
    internal static IReadOnlyDictionary<string, List<string>> GroupRoles(OrganizationScimSettings? settings) =>
        IgnoringCase(settings?.GroupRoles ?? []);

    // Names that differ only in case are one name to the lookup, so their roles are joined.
    private static Dictionary<string, List<string>> IgnoringCase(IEnumerable<KeyValuePair<string, List<string>>> map)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, roles) in map)
            result[name] = result.TryGetValue(name, out var earlier) ? [.. earlier.Union(roles)] : [.. roles];
        return result;
    }
}
