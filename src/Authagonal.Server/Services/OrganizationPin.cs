using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// What an authoritative organisation pin holds an authorization request's parameters to. Shared by
/// <see cref="Middleware.OrganizationPinMiddleware"/>, which applies it to the parameters on the wire, and
/// by the authorize endpoint, which applies it to the parameters of a resumed pushed request.
/// </summary>
internal static class OrganizationPin
{
    /// <summary>
    /// The authorize-request parameter names that carry an organisation. The authorize endpoints accept all
    /// three, so the pin inspects all three.
    /// </summary>
    private static readonly string[] Parameters = ["organization", "org_slug", "org_id"];

    /// <summary>The parameter the pin supplies the organisation in.</summary>
    public const string Parameter = "organization";

    /// <summary>The refusal body, written as a literal so the trimmer has no serialiser to preserve.</summary>
    private const string RefusalBody =
        "{\"error\":\"access_denied\",\"error_description\":\"The requested organization is not available on this domain.\"}";

    public enum Naming
    {
        /// <summary>A value names something other than the pinned organisation.</summary>
        Refused,

        /// <summary>No organisation parameter has a value.</summary>
        None,

        /// <summary>
        /// The pinned organisation is named, but only under a parameter name in some other casing. A
        /// reader that matches names exactly, as the stored pushed request is read, will not see it.
        /// </summary>
        PinnedInAnotherCasing,

        /// <summary>The pinned organisation is named under a parameter name as it is defined.</summary>
        Pinned,
    }

    public static bool IsOrganizationParameter(string name) =>
        Parameters.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>True for an organisation parameter given a blank value, which names no organisation.</summary>
    public static bool IsBlankOrganization(string name, string? value) =>
        IsOrganizationParameter(name) && string.IsNullOrWhiteSpace(value);

    /// <summary>
    /// The organisation the request's host is authoritatively pinned to, or null when there is no pin.
    /// </summary>
    public static async Task<(Organization Organization, IOrganizationStore Store)?> FindAsync(
        HttpContext context, ILogger logger)
    {
        var tenantContext = context.RequestServices.GetService<ITenantContext>();
        if (tenantContext is null
            || !tenantContext.OrganizationIdIsAuthoritative
            || string.IsNullOrEmpty(tenantContext.OrganizationId))
            return null;

        var pinnedId = tenantContext.OrganizationId;

        // Resolved from the request's services rather than up front: a multi-tenant host registers the
        // store per tenant, and the middleware also runs for requests that never resolve a tenant.
        var organizations = context.RequestServices.GetService<IOrganizationStore>();
        var pinned = organizations is null
            ? null
            : await organizations.GetAsync(pinnedId, context.RequestAborted);

        if (pinned is null)
        {
            // Dangling pin: the organisation was deleted and the host outlived it, which is deliberate —
            // deleting an organisation does not delete the hosts pinned to it. Treat it as no pin at
            // all, so the host keeps working as the tenant-level host it was before, rather than
            // injecting an id the endpoint would then refuse and failing every login on the host.
            logger.LogWarning(
                "Host {Host} is pinned to organization {OrganizationId}, which no longer exists in tenant {TenantId}; serving it as a tenant-level host",
                context.Request.Host.Host, pinnedId, tenantContext.TenantId);
            return null;
        }

        return (pinned, organizations!);
    }

    /// <summary>
    /// How <paramref name="fields"/> name an organisation, relative to the pinned one. Parameter names are
    /// compared without regard to case, and every value given under them has to name the pinned
    /// organisation: which one an endpoint goes on to read depends on the name's casing and position.
    /// </summary>
    /// <remarks>
    /// Each value is resolved before comparing, by the rule <see cref="OrganizationSelector"/> uses
    /// everywhere else: a value carrying any uppercase character cannot be a slug (slugs are
    /// lowercase-only), so it is read as an id, exactly and once; an all-lowercase value could be either
    /// and is tried as a slug first. Comparing the raw strings instead would refuse a relying party that
    /// names the pinned organisation by its slug while the host pins its id.
    /// </remarks>
    public static async Task<Naming> CheckAsync(
        IOrganizationStore organizations,
        Organization pinned,
        IEnumerable<(string Name, string? Value)> fields,
        CancellationToken ct)
    {
        var naming = Naming.None;
        // A value repeated is resolved once: any other that does not name the pin ends the loop, so a
        // request costs a few store reads however many values it carries.
        var namesPinned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in fields)
        {
            if (!IsOrganizationParameter(name) || string.IsNullOrWhiteSpace(value)) continue;

            var trimmed = value.Trim();
            if (!namesPinned.Contains(trimmed))
            {
                var resolved = await OrganizationSelector.ResolveBySlugThenIdAsync(organizations, trimmed, ct);
                if (resolved is null || !string.Equals(resolved.Id, pinned.Id, StringComparison.Ordinal))
                    return Naming.Refused;
                namesPinned.Add(trimmed);
            }

            if (Parameters.Contains(name, StringComparer.Ordinal))
                naming = Naming.Pinned;
            else if (naming == Naming.None)
                naming = Naming.PinnedInAnotherCasing;
        }

        return naming;
    }

    /// <summary>
    /// Holds the parameters of a resumed pushed request to the pin on the host resuming it, supplying the
    /// pinned organisation where they name none. Returns true when the request was refused and a response
    /// has already been written.
    /// </summary>
    public static async Task<bool> ApplyToPushedParametersAsync(
        HttpContext context, Dictionary<string, string[]> parameters, ILogger logger)
    {
        if (await FindAsync(context, logger) is not { } pin)
            return false;

        var naming = await CheckAsync(
            pin.Store,
            pin.Organization,
            parameters.SelectMany(p => p.Value.Select(v => (p.Key, (string?)v))),
            context.RequestAborted);

        if (naming == Naming.Refused)
        {
            await RefuseAsync(context, pin.Organization, "the pushed request named a different organization", logger);
            return true;
        }

        if (naming != Naming.Pinned)
        {
            // Blank and differently cased names are dropped, so the pin is the one organisation read.
            foreach (var name in parameters.Keys.Where(IsOrganizationParameter).ToList())
                parameters.Remove(name);
            parameters[Parameter] = [pin.Organization.Id];
        }

        return false;
    }

    /// <summary>
    /// Writes the one refusal a pin has. The <paramref name="reason"/> is logged, never sent.
    /// </summary>
    /// <remarks>
    /// One body for every reason on purpose. A caller learns only that the request may not proceed on
    /// this host, not which of the checks stopped it: a conflicting organisation, a content type whose
    /// fields cannot be inspected and a body too large to inspect are all "this request cannot be
    /// pinned, so it does not run".
    /// </remarks>
    public static async Task RefuseAsync(HttpContext context, Organization pinned, string reason, ILogger logger)
    {
        logger.LogWarning(
            "Refusing an authorization request on {Host}: the host is pinned to organization {OrganizationId} and {Reason}",
            context.Request.Host.Host, pinned.Id, reason);

        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(RefusalBody, context.RequestAborted);
    }
}
