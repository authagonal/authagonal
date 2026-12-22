using System.Text.Json.Serialization;

namespace Authagonal.Core.Models;

/// <summary>
/// Which sign-in methods an organisation's people may use, set on <see cref="Organization.SignInRules"/>.
/// </summary>
/// <remarks>
/// A method id is <see cref="Password"/>, <see cref="Passkey"/>, or the id of a tenant-level OIDC or SAML
/// connection or of one of this organisation's own. The host's Microsoft, Google and Apple sign-ins are
/// OIDC connections, so they are named by whatever ids the host gave them. The JSON member names are fixed
/// with <see cref="JsonPropertyNameAttribute"/> so the admin API and every store write the same document.
/// </remarks>
public sealed class OrganizationSignInRules
{
    /// <summary>The method id for email and password sign-in.</summary>
    public const string Password = "password";

    /// <summary>The method id for passkey (passwordless) sign-in.</summary>
    public const string Passkey = "passkey";

    /// <summary>The method ids the organisation allows. A rule with none allows nothing and is refused by the admin API.</summary>
    [JsonPropertyName("methods")]
    public List<string> Methods { get; set; } = [];

    /// <summary>
    /// For an OIDC connection id in <see cref="Methods"/>: the Entra tenant ids (the id_token's
    /// <c>tid</c>) its sign-ins are admitted from. A connection absent from this map is not pinned.
    /// </summary>
    [JsonPropertyName("tenantPins")]
    public Dictionary<string, List<string>> TenantPins { get; set; } = [];

    /// <summary>
    /// OIDC connection ids in <see cref="Methods"/> whose sign-ins are admitted only for a token whose
    /// hosted domain (<c>hd</c>) is one of the organisation's verified domains.
    /// </summary>
    [JsonPropertyName("hostedDomainPins")]
    public List<string> HostedDomainPins { get; set; } = [];
}
