using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services;

/// <summary>
/// The host's SCIM settings that are read as a whole. Bound from <c>Scim</c>.
/// </summary>
public sealed class ScimOptions
{
    /// <summary>
    /// Identity providers whose own access tokens the SCIM endpoints accept, beside the library's tokens.
    /// Empty, the default, accepts library tokens only. Which tenant of an issuer provisions which
    /// organisation is the organisation's own SCIM settings, not the host's.
    /// </summary>
    public List<ScimExternalIssuerOptions> ExternalIssuers { get; set; } = [];

    /// <summary>
    /// Whether an organisation's directory closes the accounts it manages. Off, the default: turning a person
    /// off or deleting them over an organisation-scoped credential ends their membership and leaves the account
    /// as it is. On: it also closes the account and ends its sessions, and turning the person on opens it again.
    /// Client-scoped credentials are not affected.
    /// </summary>
    public bool DeactivateAccounts { get; set; }
}

/// <summary>One entry of <c>Scim:ExternalIssuers</c>.</summary>
public sealed class ScimExternalIssuerOptions
{
    /// <summary>What an organisation's settings call this issuer. Unique, compared ignoring case.</summary>
    public string Name { get; set; } = "";

    /// <summary>The https address of the OpenID metadata document that names the signing keys.</summary>
    public string MetadataAddress { get; set; } = "";

    /// <summary>The expected <c>iss</c>, with <c>{tenantid}</c> where the token's own tenant claim goes.</summary>
    public string Issuer { get; set; } = "";

    /// <summary>The audiences accepted; a token must carry one of them.</summary>
    public List<string> Audiences { get; set; } = [];

    /// <summary>The claim holding the tenant id.</summary>
    public string TenantClaim { get; set; } = "tid";

    /// <summary>Claims a token must carry, each with the one value allowed.</summary>
    public Dictionary<string, string> RequiredClaims { get; set; } = [];

    /// <summary>
    /// Whether a token issued for a signed-in person is accepted. Off by default, provisioning being an
    /// application acting as itself: a token is then refused when it carries <c>scp</c>, and unless it shows it is an
    /// application's own. It has no <c>nonce</c>, and either says <c>idtyp: app</c>, or names a client (<c>appid</c>,
    /// <c>azp</c> or <c>client_id</c>) and its <c>sub</c> is missing, is that client, or equals its <c>oid</c> while it
    /// has no <c>scope</c>. For a provider whose application tokens fit neither, turn this on together with
    /// <see cref="RequiredClaims"/> that only the application's token carries.
    /// </summary>
    public bool AllowDelegatedTokens { get; set; }
}

/// <summary>
/// Refuses a half-written external issuer at startup. Each rule is one whose absence would widen who is
/// accepted or leave an issuer that silently accepts nobody.
/// </summary>
internal sealed class ScimOptionsValidator : IValidateOptions<ScimOptions>
{
    internal const string TenantPlaceholder = "{tenantid}";

    public ValidateOptionsResult Validate(string? name, ScimOptions options)
    {
        var failures = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < options.ExternalIssuers.Count; i++)
        {
            var issuer = options.ExternalIssuers[i];
            var at = $"Scim:ExternalIssuers:{i}";

            if (string.IsNullOrWhiteSpace(issuer.Name))
                failures.Add($"{at}:Name is required.");
            else if (!names.Add(issuer.Name))
                failures.Add($"{at}:Name '{issuer.Name}' is used by an earlier entry.");

            if (!Uri.TryCreate(issuer.MetadataAddress, UriKind.Absolute, out var metadata)
                || metadata.Scheme != Uri.UriSchemeHttps)
                failures.Add($"{at}:MetadataAddress must be an absolute https URL.");

            var placeholder = issuer.Issuer.IndexOf(TenantPlaceholder, StringComparison.Ordinal);
            if (placeholder < 0 || placeholder != issuer.Issuer.LastIndexOf(TenantPlaceholder, StringComparison.Ordinal))
                failures.Add($"{at}:Issuer must contain {TenantPlaceholder} exactly once.");

            if (issuer.Audiences.Count == 0 || issuer.Audiences.Any(string.IsNullOrWhiteSpace))
                failures.Add($"{at}:Audiences must list at least one audience and no empty one.");

            if (string.IsNullOrWhiteSpace(issuer.TenantClaim))
                failures.Add($"{at}:TenantClaim must not be empty.");

            if (issuer.RequiredClaims.Any(c => string.IsNullOrWhiteSpace(c.Value)))
                failures.Add($"{at}:RequiredClaims needs a value for every claim it names.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
