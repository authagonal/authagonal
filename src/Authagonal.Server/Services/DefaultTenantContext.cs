using Authagonal.Core.Services;

namespace Authagonal.Server.Services;

/// <summary>
/// Default single-tenant implementation of <see cref="ITenantContext"/>.
/// Reads the issuer from IConfiguration, suitable for standalone (non-Cloud) deployments.
/// </summary>
/// <remarks>
/// <para>
/// The issuer is the request's: a request whose host is the host of an <c>IssuerAliases</c> entry is answered
/// as that alias's issuer, any other request, and any read with no request, as <c>Issuer</c>. Every reader of
/// <see cref="Issuer"/> — discovery, the token service, userinfo, introspection, revocation, end-session — so
/// answers an alias host as its own issuer. With no aliases configured it is <c>Issuer</c> always, as it was.
/// </para>
/// It also pins hosts to organisations from configuration alone. The section
/// <c>Organizations:PinnedHosts</c> maps a host name to an organisation id:
/// <c>Organizations__PinnedHosts__login.acme.example=ORG_ID</c> in the environment, or
/// <c>--Organizations:PinnedHosts:login.acme.example=ORG_ID</c> on the command line. The map is read on
/// every request, so an edit to a reloadable configuration source applies at once.
/// </remarks>
public sealed class DefaultTenantContext : ITenantContext
{
    /// <summary>The configuration section that maps a host name to the organisation it is pinned to.</summary>
    public const string PinnedHostsSection = "Organizations:PinnedHosts";

    private readonly IConfiguration _configuration;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly string _issuer;
    private readonly IssuerAliasSet _issuerAliases;

    public string TenantId => "default";

    /// <summary>
    /// The issuer of the alias whose host the request arrived at, or <c>Issuer</c> when the host is no
    /// alias's, when no aliases are configured, or when there is no request.
    /// </summary>
    public string Issuer => _issuerAliases.Count == 0
        ? _issuer
        : _issuerAliases.IssuerFor(RequestHost) ?? _issuer;

    /// <summary>The <c>Issuer</c> setting, whichever host the request arrived at.</summary>
    public string PrimaryIssuer => _issuer;

    /// <summary>
    /// The constructor that existed before pins: a context with no request to read, so it never pins.
    /// Kept as its own overload (rather than an optional parameter) so code that constructs it by
    /// reflection or from a compiled caller keeps working.
    /// </summary>
    public DefaultTenantContext(IConfiguration configuration) : this(configuration, null)
    {
    }

    /// <summary>
    /// A context that reads <c>Issuer</c>, and the <c>IssuerAliases</c> it answers alias hosts with, from
    /// <paramref name="configuration"/>.
    /// </summary>
    public DefaultTenantContext(IConfiguration configuration, IHttpContextAccessor? httpContextAccessor)
        : this(configuration, httpContextAccessor, IssuerAliasSet.Read(configuration))
    {
    }

    /// <summary>The registration's constructor: the aliases were read and checked once, at startup.</summary>
    internal DefaultTenantContext(
        IConfiguration configuration, IHttpContextAccessor? httpContextAccessor, IssuerAliasSet issuerAliases)
    {
        _configuration = configuration;
        _httpContextAccessor = httpContextAccessor;
        _issuerAliases = issuerAliases;
        _issuer = configuration["Issuer"]
            ?? throw new InvalidOperationException("Issuer is not configured");
    }

    /// <summary>The host the current request arrived at, or null with no request.</summary>
    private string? RequestHost => _httpContextAccessor?.HttpContext?.Request.Host.Host;

    /// <summary>
    /// The organisation id the request's host is pinned to, or null when the host has no entry, the
    /// entry is empty, or there is no request.
    /// </summary>
    /// <remarks>
    /// The host is compared with <see cref="StringComparison.OrdinalIgnoreCase"/> against
    /// <c>Request.Host.Host</c>, so a port plays no part, a trailing <c>.</c> trimmed from both
    /// (<see cref="HostNameRule"/>, the rule <c>IssuerAliases</c> matches hosts by too). The entries are
    /// walked rather than looked up by key: a host name carries dots and an IPv6 literal carries colons, and
    /// a colon is the configuration key delimiter.
    /// </remarks>
    public string? OrganizationId
    {
        get
        {
            var host = HostNameRule.Normalize(RequestHost);
            if (host is null) return null;

            foreach (var entry in _configuration.GetSection(PinnedHostsSection).GetChildren())
            {
                if (!HostNameRule.Matches(entry.Key, host)) continue;

                var id = entry.Value?.Trim();
                return string.IsNullOrEmpty(id) ? null : id;
            }

            return null;
        }
    }

    /// <summary>A host a configured entry pins is authoritative; a host with none is as it always was.</summary>
    public bool OrganizationIdIsAuthoritative => !string.IsNullOrEmpty(OrganizationId);
}
