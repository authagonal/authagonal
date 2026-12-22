using System.Text.Json;
using System.Text.Json.Nodes;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Endpoints;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// What a login document carries inline so the login app can paint without its own round trips: the
/// branding for the client and the organisation the request is for, the provider list, and that organisation.
/// </summary>
/// <remarks>
/// Serialised with <see cref="JsonSerializerDefaults.Web"/> it is
/// <c>{ "branding": {...}, "providers": {...}, "organization": { "id", "slug", "name" } | null }</c>,
/// the three members the login app reads off the <c>authagonal-boot</c> element
/// (<c>login-app/src/branding.ts</c>, <c>getBoot</c>). <see cref="LoginBootPayloadBuilder.InjectIntoShell"/>
/// does that serialisation.
/// </remarks>
/// <param name="Branding">
/// The tenant's branding with the client's branding set merged over it and the organisation's over that, or
/// the tenant's alone.
/// </param>
/// <param name="Providers">The <c>/api/auth/providers</c> payload for the same organisation.</param>
/// <param name="Organization">The organisation the login page is for, or null when it is for none.</param>
public sealed record LoginBootPayload(
    JsonObject Branding,
    SsoProviderListResponse Providers,
    LoginBootOrganization? Organization);

/// <summary>The organisation a login page is for, as the login app shows it.</summary>
/// <param name="Id">The organisation's id.</param>
/// <param name="Slug">The organisation's slug.</param>
/// <param name="Name">The organisation's display name.</param>
public sealed record LoginBootOrganization(string Id, string Slug, string Name);

/// <summary>
/// Builds the login boot payload for one request, and inlines it into the login document.
/// </summary>
/// <remarks>
/// A host that serves the login document itself calls <see cref="BuildAsync"/> and then
/// <see cref="InjectIntoShell"/>, and serves the plain document when either fails. The standalone
/// server does so in <c>MapAuthagonalLoginFallback</c>; a host with a different login document adds its
/// own headers and its own per-request values (a Turnstile site key, say) around the same two calls.
/// <para>
/// One organisation resolution (<see cref="PreAuthOrganizationResolver.ResolveForLoginPageAsync"/>)
/// serves all three members, so the branding, the provider list with its <c>autoChallenge</c>, and the
/// organisation block always agree on which organisation the page is for.
/// </para>
/// <para>
/// The client's branding set needs <paramref name="clients"/> and <paramref name="brandingSets"/>. A host
/// with no store for sets has none, and its pages are the tenant's and the organisation's.
/// </para>
/// </remarks>
public sealed class LoginBootPayloadBuilder(
    PreAuthOrganizationResolver organizations,
    IOidcProviderStore oidcStore,
    ISamlProviderStore samlStore,
    ILogger<LoginBootPayloadBuilder> logger,
    IClientStore? clients = null,
    IBrandingSetStore? brandingSets = null)
{
    /// <summary>The id of the element <see cref="InjectIntoShell"/> inserts, which the login app reads.</summary>
    public const string ElementId = "authagonal-boot";

    /// <summary>
    /// The longest a page waits for its client's set, the client read and the set read together. The set's
    /// own, and well inside what the caller allows the whole payload, so that a store that hangs here costs
    /// the page its set and this wait.
    /// </summary>
    private static readonly TimeSpan BrandingSetTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Makes the payload for <paramref name="request"/>: one login-page resolution, then the branding,
    /// the provider list and the organisation block from it, with the branding set of the client the page
    /// names merged between the tenant's branding and the organisation's.
    /// </summary>
    /// <param name="request">The request for the login document.</param>
    /// <param name="tenantBranding">
    /// The tenant's branding: the operator's <c>branding.json</c> on the standalone server. Never changed.
    /// </param>
    /// <param name="turnstileSiteKey">The Turnstile site key the provider list carries, or null for none.</param>
    /// <param name="cancellationToken">Cancels the store reads.</param>
    /// <remarks>
    /// The resolver never throws: a store that cannot answer resolves to no organisation. The provider
    /// list reads the stores directly, so a store that is down throws from here; the caller serves the
    /// plain document. Looking up the set never throws and never takes over two seconds: a page whose set
    /// cannot be had is served without one. The set is looked up after everything else, so its reads overlap
    /// none of the page's; only a look-up given up on can still be running when this returns.
    /// </remarks>
    public async Task<LoginBootPayload> BuildAsync(
        HttpRequest request, JsonObject tenantBranding, string? turnstileSiteKey, CancellationToken cancellationToken)
    {
        var organization = await organizations.ResolveForLoginPageAsync(request, cancellationToken);

        var providers = await AuthEndpoints.BuildProvidersResponseAsync(
            oidcStore, samlStore, turnstileSiteKey, cancellationToken, organization?.Id);

        // Last, and on its own. The organisation's resolution reads the client store too, and a host's store
        // need not allow two reads at once in one request: overlapped, the set's read could cost the page its
        // organisation, even for a client with no set. It stays in the request's scope, not one of its own,
        // because a host's scoped stores may depend on what its middleware put there.
        var branding = tenantBranding;
        if (await FindBrandingSetAsync(ClientOf(request), cancellationToken) is { } set)
            branding = OrganizationBranding.Merge(branding, set, logger);
        if (organization is not null)
            branding = OrganizationBranding.Merge(branding, organization, logger);

        return new LoginBootPayload(
            branding,
            providers,
            organization is null
                ? null
                : new LoginBootOrganization(organization.Id, organization.Slug, organization.DisplayName));
    }

    /// <summary>
    /// The client that sent the person to this page: the one its returnUrl's authorize request names, else
    /// the page's own <c>client_id</c> (a device's sign-in), else its <c>continue_client</c> (a link from an
    /// email). The first that is there decides, whether or not that client has a set, so a page never wears
    /// the set of a client other than the one the sign-in goes on to.
    /// </summary>
    private static string? ClientOf(HttpRequest request)
    {
        string?[] named =
        [
            AuthEndpoints.ExtractClientIdFromReturnUrl(request.Query["returnUrl"].FirstOrDefault()),
            request.Query["client_id"].FirstOrDefault(),
            request.Query["continue_client"].FirstOrDefault(),
        ];
        return named.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
    }

    /// <summary>
    /// The set <paramref name="clientId"/> names, or null for every reason there may be none. Never throws.
    /// </summary>
    private async Task<BrandingSet?> FindBrandingSetAsync(string? clientId, CancellationToken cancellationToken)
    {
        if (clientId is null || clients is null || brandingSets is null)
            return null;

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(BrandingSetTimeout);
        try
        {
            // On another thread, and waited for rather than trusted to stop: a store may block before its
            // first await (SQLite's driver answers synchronously) or ignore its token.
            var reading = Task.Run(() => ReadBrandingSetAsync(clients, brandingSets, clientId, bound.Token), bound.Token);
            // A read given up on may still fail, and nobody else is left to look at that failure.
            _ = reading.ContinueWith(
                static failed => _ = failed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return await reading.WaitAsync(bound.Token);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return null; // The caller gave up on the whole page, which is not the set's fault.
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            logger.LogWarning(
                "The branding set of client {ClientId} was not found within {Seconds} seconds; serving the login page without it",
                LogSafe.Text(clientId), BrandingSetTimeout.TotalSeconds);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "The branding set of client {ClientId} could not be read; serving the login page without it",
                LogSafe.Text(clientId));
            return null;
        }
    }

    private async Task<BrandingSet?> ReadBrandingSetAsync(
        IClientStore clientStore, IBrandingSetStore setStore, string clientId, CancellationToken ct)
    {
        if (await clientStore.GetAsync(clientId, ct) is not { Enabled: true } client
            || string.IsNullOrWhiteSpace(client.BrandingSet))
            return null;

        // A client read that comes back late finds the page served and, it may be, its stores disposed.
        ct.ThrowIfCancellationRequested();
        var set = await setStore.GetAsync(client.BrandingSet, ct);
        if (set is null)
            logger.LogWarning(
                "Client {ClientId} names the branding set {BrandingSet}, which does not exist; serving the login page without it",
                LogSafe.Text(clientId), LogSafe.Text(client.BrandingSet));
        return set;
    }

    /// <summary>
    /// Inserts <paramref name="payload"/> into <paramref name="indexHtml"/> as a
    /// <c>&lt;script type="application/json" id="authagonal-boot"&gt;</c> element just before
    /// <c>&lt;/head&gt;</c>. Returns null when the document has no <c>&lt;/head&gt;</c>, so the caller
    /// serves it as it is.
    /// </summary>
    /// <remarks>
    /// A non-executable JSON block, not an assignment: <c>script-src</c> does not govern it, so the
    /// server's strict CSP (no <c>unsafe-inline</c>, no nonce) serves it. The payload is serialised with
    /// <see cref="JsonSerializerDefaults.Web"/> and the default encoder, which escapes <c>&lt;</c> and
    /// <c>&gt;</c> as <c><</c> and <c>></c>, so a branding string can never form a
    /// <c>&lt;/script&gt;</c> and break out of the element. The rest of the document is unchanged.
    /// </remarks>
    public static string? InjectIntoShell(string indexHtml, LoginBootPayload payload)
    {
        var headEnd = indexHtml.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headEnd < 0)
            return null;

        // Built as nodes rather than by serialising the record: the reflection serialiser the record
        // would need is not trim-safe, and the providers member has a source-generated type already.
        var root = new JsonObject
        {
            ["branding"] = payload.Branding.DeepClone(),
            ["providers"] = JsonSerializer.SerializeToNode(
                payload.Providers, AuthagonalJsonContext.Default.SsoProviderListResponse),
            ["organization"] = payload.Organization is { } organization
                ? new JsonObject
                {
                    ["id"] = organization.Id,
                    ["slug"] = organization.Slug,
                    ["name"] = organization.Name,
                }
                : null,
        };

        // The default encoder (not UnsafeRelaxedJsonEscaping), which is what escapes '<' and '>'.
        var json = root.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return indexHtml.Insert(headEnd, $"<script type=\"application/json\" id=\"{ElementId}\">{json}</script>");
    }
}
