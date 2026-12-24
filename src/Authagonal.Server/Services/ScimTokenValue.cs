using System.Security.Cryptography;
using System.Text;

namespace Authagonal.Server.Services;

/// <summary>
/// The raw value of a library SCIM token and the hash it is stored under, for the mint route and the handler alike.
/// </summary>
/// <remarks>
/// A server that does not know <c>ScimToken.OrganizationScoped</c>, one being upgraded or rolled back to, would
/// serve an organisation-scoped token as a client-scoped one. Such a value carries a prefix and is hashed over a
/// label too, so that server, which hashes the value alone, does not find it.
/// </remarks>
internal static class ScimTokenValue
{
    private const string OrganizationPrefix = "authagonal_org_";
    private const string OrganizationLabel = "authagonal:scim:organization-scoped\n";

    public static string Create(bool organizationScoped)
    {
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return organizationScoped ? OrganizationPrefix + value : value;
    }

    /// <summary>Whether the value says it is organisation-scoped. Base64, a client-scoped value, has no underscore.</summary>
    public static bool IsOrganizationScoped(string value) => value.StartsWith(OrganizationPrefix, StringComparison.Ordinal);

    public static string Hash(string value)
    {
        var hashed = IsOrganizationScoped(value) ? OrganizationLabel + value : value;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashed))).ToLowerInvariant();
    }
}
