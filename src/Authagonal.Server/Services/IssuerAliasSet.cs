namespace Authagonal.Server.Services;

/// <summary>
/// How a configured host name is compared with the host a request arrived at: against
/// <c>Request.Host.Host</c>, so a port plays no part, with a trailing <c>.</c> trimmed from both and
/// <see cref="StringComparison.OrdinalIgnoreCase"/>. One rule for every host-keyed setting —
/// <c>Organizations:PinnedHosts</c>, <c>IssuerAliases</c>, and whether a host is inside
/// <c>Authentication:CookieDomain</c> — so a host that matches one matches them all.
/// </summary>
internal static class HostNameRule
{
    /// <summary>The host with a trailing <c>.</c> trimmed, or null when nothing is left.</summary>
    public static string? Normalize(string? host)
    {
        var trimmed = host?.TrimEnd('.');
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>True when both name the same host. An empty host matches nothing.</summary>
    public static bool Matches(string? configuredHost, string? requestHost)
    {
        var configured = Normalize(configuredHost);
        var request = Normalize(requestHost);
        return configured is not null && request is not null
            && string.Equals(configured, request, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the request host domain-matches <paramref name="cookieDomain"/> (RFC 6265 §5.1.3): with the
    /// domain's leading <c>.</c> trimmed, the host equals it or ends with <c>.</c> and it.
    /// </summary>
    public static bool IsInsideDomain(string? requestHost, string? cookieDomain)
    {
        var host = Normalize(requestHost);
        var domain = cookieDomain?.TrimStart('.');
        if (host is null || string.IsNullOrEmpty(domain)) return false;

        return string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// The <c>IssuerAliases</c> setting: extra host names one instance answers at, each as its own issuer.
/// Read and checked once, at startup, by <see cref="Read"/>; a host whose entries are wrong refuses to start
/// rather than answering as an issuer nobody configured.
/// </summary>
/// <remarks>
/// Each entry is an absolute http(s) issuer URL, <c>https://host</c> with an optional path
/// (<c>IssuerAliases:0</c>, <c>IssuerAliases__0</c> in the environment). A trailing <c>/</c> is trimmed. A
/// request whose host is an entry's host (<see cref="HostNameRule"/>; exact hosts, no wildcards) is answered
/// as that entry's issuer by <see cref="DefaultTenantContext"/>. Absent or empty, the set is empty and nothing
/// consults it.
/// </remarks>
internal sealed class IssuerAliasSet
{
    /// <summary>The configuration section holding the list.</summary>
    public const string Section = "IssuerAliases";

    /// <summary>No aliases: every request is answered as the instance's own issuer.</summary>
    public static readonly IssuerAliasSet None = new([]);

    private readonly (string Host, string Issuer)[] _entries;

    private IssuerAliasSet((string Host, string Issuer)[] entries) => _entries = entries;

    /// <summary>How many aliases are configured.</summary>
    public int Count => _entries.Length;

    /// <summary>The aliases' issuers, in configuration order.</summary>
    public IEnumerable<string> Issuers => _entries.Select(e => e.Issuer);

    /// <summary>The issuer of the alias whose host is <paramref name="requestHost"/>, or null when none is.</summary>
    public string? IssuerFor(string? requestHost)
    {
        foreach (var (host, issuer) in _entries)
        {
            if (HostNameRule.Matches(host, requestHost))
                return issuer;
        }

        return null;
    }

    /// <summary>
    /// Reads <c>IssuerAliases</c> from <paramref name="configuration"/> and checks every entry. Throws
    /// <see cref="InvalidOperationException"/>, its message naming the offending entry as written (for a
    /// repeated host, the host), on an entry that is not an absolute http(s) URL, carries a query or a
    /// fragment, has the host of the instance's own <c>Issuer</c>, or repeats another entry's host.
    /// </summary>
    public static IssuerAliasSet Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(Section);

        // A single value where a list belongs (IssuerAliases=https://… rather than IssuerAliases:0=…) would
        // otherwise be read as no aliases at all, and the operator would see the main issuer at the alias host
        // with nothing saying why.
        if (!string.IsNullOrWhiteSpace(section.Value))
            throw new InvalidOperationException(
                $"{Section} is a list, but it is set to the single value '{section.Value}'. Set each alias as " +
                $"{Section}:0, {Section}:1, … ({Section}__0 in the environment).");

        string? mainHost = Uri.TryCreate(configuration["Issuer"], UriKind.Absolute, out var mainIssuer)
            ? mainIssuer.Host
            : null;

        var entries = new List<(string Host, string Issuer, string Written)>();
        foreach (var child in section.GetChildren())
        {
            var written = child.Value;
            if (string.IsNullOrWhiteSpace(written)) continue;

            var name = $"{Section}:{child.Key}";
            var value = written.Trim();

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                throw new InvalidOperationException(
                    $"{name} '{written}' is not an absolute URL. Each issuer alias is an absolute https URL, " +
                    "for example https://sso.example.com.");

            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                throw new InvalidOperationException(
                    $"{name} '{written}' is not an http(s) URL. Each issuer alias is an absolute https URL, " +
                    "for example https://sso.example.com.");

            if (value.Contains('?') || uri.Query.Length > 0)
                throw new InvalidOperationException(
                    $"{name} '{written}' carries a query. An issuer URL has none (OpenID Connect Discovery 1.0 §3).");

            if (value.Contains('#') || uri.Fragment.Length > 0)
                throw new InvalidOperationException(
                    $"{name} '{written}' carries a fragment. An issuer URL has none (OpenID Connect Discovery 1.0 §3).");

            if (HostNameRule.Matches(uri.Host, mainHost))
                throw new InvalidOperationException(
                    $"{name} '{written}' has the host of Issuer ('{configuration["Issuer"]}'). A host answers as " +
                    "one issuer: an alias needs a host of its own.");

            foreach (var earlier in entries)
            {
                if (HostNameRule.Matches(earlier.Host, uri.Host))
                    throw new InvalidOperationException(
                        $"{name} '{written}' repeats the host {HostNameRule.Normalize(uri.Host)} of '{earlier.Written}'. " +
                        "A host answers as one issuer: list each alias host once.");
            }

            entries.Add((uri.Host, value.TrimEnd('/'), written));
        }

        return entries.Count == 0
            ? None
            : new IssuerAliasSet(entries.Select(e => (e.Host, e.Issuer)).ToArray());
    }
}
