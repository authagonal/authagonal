using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Authagonal.Bff;

/// <summary>Discovers and caches each tenant's OIDC metadata (endpoints + signing keys), keyed by authority,
/// refreshing on the usual schedule and on signing-key rotation. One <see cref="ConfigurationManager{T}"/> per
/// authority — so a single multi-tenant BFF discovers each tenant's auth host independently. Singleton.</summary>
/// <remarks>
/// The discovery document is the trust anchor for the whole connection: <c>issuer</c> read out of it becomes
/// <c>ValidIssuer</c> in <c>CallbackAsync</c>, and <c>jwks_uri</c> read out of it supplies the keys every
/// id_token is checked against. Both halves of that comparison came from the same document, so anyone who can
/// answer the metadata URL could mint an id_token for any <c>sub</c> and receive a BFF session cookie for that
/// user. The server's own federation path (<c>Authagonal.Server/Services/Oidc/OidcDiscoveryClient</c>) has
/// carried controls against this; this client had none of them, and neither did its TypeScript twin.
/// </remarks>
public sealed class BffOidcConfig
{
    /// <summary>How long after a failed re-fetch before the next one, while a cached document is being served.</summary>
    private static readonly TimeSpan RefetchPause = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, Source> _sources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>ConfigurationManager does not pass the caller's cancellation to the fetch, so this is what ends
    /// one that is not answered.</summary>
    private static readonly HttpClient DiscoveryClient = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly ILogger<BffOidcConfig>? _log;
    private readonly HttpClient _discovery = DiscoveryClient;

    public BffOidcConfig()
    {
    }

    public BffOidcConfig(ILogger<BffOidcConfig>? log) => _log = log;

    /// <summary>For tests, which answer the discovery request themselves.</summary>
    internal BffOidcConfig(ILogger<BffOidcConfig>? log, HttpClient discovery) : this(log) => _discovery = discovery;

    /// <summary>The current OIDC configuration for the given authority (cached; refreshed automatically).
    /// A re-fetch that fails, or returns a document that is refused, leaves the last good one in use.</summary>
    public async Task<OpenIdConnectConfiguration> GetAsync(string authority, CancellationToken ct = default)
    {
        var normalized = authority.TrimEnd('/');

        var source = _sources.GetOrAdd(normalized, static (a, client) => new Source(a, client), _discovery);
        var config = await source.Manager.GetConfigurationAsync(ct);

        try
        {
            Validate(normalized, config);
        }
        catch (InvalidOperationException) when (source.Trusted is not null)
        {
            source.Manager.RequestRefresh();
            return source.Trusted;
        }
        catch (InvalidOperationException)
        {
            // Nothing to fall back to. Dropped so the next call fetches again, rather than the manager holding
            // a refused document for its whole refresh interval.
            _sources.TryRemove(new KeyValuePair<string, Source>(normalized, source));
            throw;
        }

        DropPlaintextRevocationEndpoint(normalized, config, source);
        source.Trusted = config;
        source.Retriever.HasCachedDocument = true;
        return config;
    }

    /// <summary>A plaintext <c>revocation_endpoint</c> under an https authority is removed from the document rather
    /// than refusing all of it: revocation is best-effort, and nothing else depends on that endpoint.</summary>
    private void DropPlaintextRevocationEndpoint(string authority, OpenIdConnectConfiguration config, Source source)
    {
        var endpoint = config.RevocationEndpoint;
        if (string.IsNullOrEmpty(endpoint) || !IsWeakerThan(authority, endpoint))
            return;

        config.RevocationEndpoint = null;
        if (Interlocked.Exchange(ref source.WarnedEndpoint, endpoint) != endpoint)
            _log?.LogWarning(
                "OIDC discovery for https authority {Authority} names a non-https revocation_endpoint "
                + "({Endpoint}). It is not used: refresh tokens are not revoked at logout.", authority, endpoint);
    }

    private static bool IsWeakerThan(string authority, string endpoint) =>
        authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        && !(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>Asks the authority's cached document to be fetched again.</summary>
    internal void RequestRefresh(string authority)
    {
        if (_sources.TryGetValue(authority.TrimEnd('/'), out var source))
            source.Manager.RequestRefresh();
    }

    private sealed class Source
    {
        public Source(string authority, HttpClient client)
        {
            var requireHttps = authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            Retriever = new PausingDocumentRetriever(
                new HttpDocumentRetriever(client) { RequireHttps = requireHttps }, RefetchPause);
            Manager = new ConfigurationManager<OpenIdConnectConfiguration>(
                $"{authority}/.well-known/openid-configuration",
                new OpenIdConnectConfigurationRetriever(),
                Retriever);
        }

        public PausingDocumentRetriever Retriever { get; }

        public ConfigurationManager<OpenIdConnectConfiguration> Manager { get; }

        /// <summary>The last document that passed <see cref="Validate"/>.</summary>
        public volatile OpenIdConnectConfiguration? Trusted;

        public string? WarnedEndpoint;
    }

    /// <summary>
    /// The two trust-anchor checks this client can make without breaking a supported topology.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Issuer binding (OIDC Discovery §4.3).</b> The <c>issuer</c> a document declares MUST match the URL it
    /// was served from. Unenforced, <c>issuer</c> is simply whatever the document's author chose, while
    /// <c>CallbackAsync</c> validates the id_token with <c>ValidIssuer = config.Issuer</c> — checking the forged
    /// document against itself. Binding them makes the operator's CONFIGURED authority the thing that is
    /// actually trusted, and it is the check that closes the authentication bypass regardless of scheme.
    /// </para>
    /// <para>
    /// <b>No endpoint weaker than the authority.</b> <c>HttpDocumentRetriever.RequireHttps</c> constrains the
    /// metadata address and nothing else, so a document could name <c>http://…</c> for
    /// <c>token_endpoint</c> (which carries the client secret and the authorization code),
    /// <c>jwks_uri</c> (the signing keys), or <c>end_session_endpoint</c> (which
    /// <c>GET /bff/logout</c> redirects the browser to with <c>id_token_hint</c> attached) even when the
    /// authority itself was https. An http authority is left alone deliberately: reaching an identity server on
    /// a private address is a topology this library explicitly supports, and such a deployment has already
    /// accepted plaintext on that path. What it has not accepted is being downgraded to plaintext by a value
    /// the document chose. A plaintext <c>revocation_endpoint</c> is not refused here but removed from the
    /// document (<see cref="GetAsync"/>), so nothing is sent to it.
    /// </para>
    /// </remarks>
    internal static void Validate(string authority, OpenIdConnectConfiguration config)
    {
        var declared = config.Issuer?.TrimEnd('/');
        if (!string.Equals(declared, authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"OIDC discovery issuer mismatch: the document for authority '{authority}' declares issuer "
                + $"'{config.Issuer}'. Per OIDC Discovery §4.3 they must match. Refusing rather than trusting "
                + "an issuer the configured authority does not vouch for — the id_token is validated against "
                + "this value, so accepting it would let whoever served the document authenticate as any user.");

        if (!authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var (name, endpoint) in new (string, string?)[]
                 {
                     ("jwks_uri", config.JwksUri),
                     ("token_endpoint", config.TokenEndpoint),
                     ("authorization_endpoint", config.AuthorizationEndpoint),
                     ("userinfo_endpoint", config.UserInfoEndpoint),
                     ("end_session_endpoint", config.EndSessionEndpoint),
                 })
        {
            if (string.IsNullOrEmpty(endpoint) || !IsWeakerThan(authority, endpoint)) continue;

            throw new InvalidOperationException(
                $"OIDC discovery document for https authority '{authority}' declared a non-https {name} "
                + $"('{endpoint}'). That would move the signing keys, the client secret, the authorization "
                + "code or the id_token over cleartext on a connection the operator configured as https.");
        }
    }
}

/// <summary>Holds off re-fetching for a short while after a failure, once there is a cached document to serve.
/// <see cref="ConfigurationManager{T}"/> otherwise tries again on every call for as long as the endpoint is down.</summary>
internal sealed class PausingDocumentRetriever(IDocumentRetriever inner, TimeSpan pause) : IDocumentRetriever
{
    private long _resumeAtTicks;

    public volatile bool HasCachedDocument;

    public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
    {
        if (HasCachedDocument && DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _resumeAtTicks))
            throw new IOException($"Not fetching '{address}' yet: the last attempt failed moments ago.");

        try
        {
            return await inner.GetDocumentAsync(address, cancel);
        }
        catch
        {
            Interlocked.Exchange(ref _resumeAtTicks, (DateTimeOffset.UtcNow + pause).UtcTicks);
            throw;
        }
    }
}
