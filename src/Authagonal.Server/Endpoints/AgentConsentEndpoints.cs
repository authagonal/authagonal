using System.Security.Claims;
using System.Text.Json;
using Authagonal.Core.Authority;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Authagonal.Server.Endpoints;

/// <summary>
/// The floor of the agentic invariant: a user's standing, per-agent consent. Everything here
/// pre-intersects with the live ceiling on write AND is re-intersected at every mint, so
/// neither a tampered consent body nor a later ceiling narrowing can widen a delegation.
/// </summary>
public static class AgentConsentEndpoints
{
    public static IEndpointRouteBuilder MapAgentConsentEndpoints(this IEndpointRouteBuilder app)
    {
        // What the user is being asked to allow: the agent's ceiling, rendered against the
        // connector catalog so the consent screen can speak plain language.
        app.MapGet("/consent/agents/{clientId}/info", async (
            string clientId,
            IClientStore clientStore,
            IGrantStore grantStore,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            // Optional seams, resolved lazily: no agent store means no agent exists (404s
            // below); no catalog just means actions render raw.
            var agentStore = AgentStore(httpContext);
            var catalog = httpContext.RequestServices.GetService<IConnectorCatalog>()
                ?? new ConfigConnectorCatalog([]);
            var client = await clientStore.GetAsync(clientId, ct);
            var profile = await agentStore.GetAsync(clientId, ct);
            if (client is null || profile is null)
                return (IResult)TypedResults.Json(new ErrorInfoResponse { Error = "agent_not_found" },
                    AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 404);

            // What the user has ALREADY granted, so the screen can show it.
            //
            // This response carried the ceiling and nothing else, and the page pre-ticked every ceiling
            // action (`selected = granted ?? everything`, with `granted` purely local UI state that starts
            // null). So a user who had previously granted `email:read` only, returning to the same screen,
            // was shown `email:read` AND `email:send` both ticked — and Allow posts the whole ceiling. One
            // click silently widened a deliberately narrowed consent back to the maximum, because
            // POST /consent/agents overwrites the stored floor rather than narrowing it.
            //
            // The page already prefers `granted` when it has it; the server simply never sent it.
            var floorElement = (JsonElement?)null;
            var subjectId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? httpContext.User.FindFirstValue("sub");
            if (!string.IsNullOrWhiteSpace(subjectId))
            {
                var consentGrant = await grantStore.GetAsync(AgentConsent.Key(subjectId, clientId), ct);
                // Same re-checks the token path makes: the key alone is not the authority.
                if (consentGrant is not null
                    && consentGrant.Type == AgentConsent.GrantType
                    && consentGrant.ExpiresAt > DateTimeOffset.UtcNow
                    && string.Equals(consentGrant.SubjectId, subjectId, StringComparison.Ordinal)
                    && string.Equals(consentGrant.ClientId, clientId, StringComparison.Ordinal)
                    && AgentConsent.TryParse(consentGrant.Data, out var storedFloor, out _))
                {
                    floorElement = ToElement(storedFloor);
                }
            }

            var connectors = new List<AgentConsentConnectorView>();
            foreach (var grant in profile.Ceiling.Grants)
            {
                var descriptor = await catalog.GetAsync(grant.Type, ct);
                connectors.Add(new AgentConsentConnectorView
                {
                    Type = grant.Type,
                    DisplayName = descriptor?.DisplayName ?? grant.Type,
                    Description = descriptor?.Description,
                    Actions = grant.Actions.Select(action => new AgentConsentActionView
                    {
                        Name = action,
                        Description = descriptor?.Actions?
                            .FirstOrDefault(a => string.Equals(a.Name, action, StringComparison.Ordinal))?.Description,
                        HighRisk = descriptor?.Actions?
                            .FirstOrDefault(a => string.Equals(a.Name, action, StringComparison.Ordinal))?.HighRisk ?? false,
                        Policy = AuthorityJson.PolicyName(grant.PolicyFor(action)),
                    }).ToList(),
                });
            }

            return TypedResults.Json(new AgentConsentInfoResponse
            {
                ClientId = client.ClientId,
                ClientName = client.ClientName,
                Description = client.Description,
                LogoUri = client.LogoUri,
                Mode = AgentModes.Name(profile.Mode),
                Ceiling = ToElement(profile.Ceiling),
                Granted = floorElement,
                Connectors = connectors,
            }, AuthagonalJsonContext.Default.AgentConsentInfoResponse);
        })
        // Its three siblings below all require authorization; this one did not, and the host sets no
        // FallbackPolicy, so an endpoint with no authorization metadata is anonymous. The body is not
        // a summary — it is the agent's complete RFC 9396 ceiling plus every per-action policy — so
        // any unauthenticated caller could enumerate exactly what each registered agent is permitted
        // to do. The screen it feeds is only ever rendered to a signed-in user.
        .RequireAuthorization();

        // Grant (or replace) standing consent. The stored floor is granted ∩ live ceiling —
        // a floor can tighten a policy (auto → ask) but never loosen or widen anything.
        app.MapPost("/consent/agents", async (
            HttpContext httpContext,
            AgentConsentRequest request,
            IGrantStore grantStore,
            IUserStore userStore,
            IEnumerable<IAuthHook> authHooks,
            CancellationToken ct) =>
        {
            // Granting standing consent with `authority` omitted grants the agent's FULL ceiling, on
            // nothing but the ambient session cookie. SameSite=Lax blocks a cross-SITE request but not
            // a cross-ORIGIN one from a sibling host, and idp.acme.com beside app.acme.com is the
            // normal shape — so script on any same-site origin could do this to a visiting user.
            if (Services.InteractiveOriginGuard.Check(httpContext) is { } originError)
                return originError;

            var subjectId = SubjectId(httpContext);
            if (subjectId is null)
                return Results.Unauthorized();

            // Standing consent lasts years and needs no sign-in to be used, so a cookie the account has
            // moved on from may not grant it.
            if (!await Services.SessionStamp.IsSessionCurrentAsync(httpContext, userStore, subjectId, ct))
            {
                await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return Results.Unauthorized();
            }

            var profile = await AgentStore(httpContext).GetAsync(request.ClientId, ct);
            if (profile is null)
                return (IResult)TypedResults.Json(new ErrorInfoResponse { Error = "agent_not_found" },
                    AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 404);

            var floor = profile.Ceiling;
            if (request.Authority is { } authorityElement)
            {
                if (!AuthorityJson.TryParse(authorityElement.GetRawText(), out var requested))
                    return TypedResults.Json(new ErrorInfoResponse
                    {
                        Error = "invalid_request",
                        ErrorDescription = "authority must be an RFC 9396 authorization_details array",
                    }, AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 400);

                // The consent screen may narrow the ceiling; it may not extend its vocabulary. There is
                // no type schema, so every member AuthorityJson does not recognise becomes a constraint,
                // and a constraint on one side of a meet carries over — which would let this endpoint
                // launder an invented member into the stored floor, from where the token exchange emits
                // it into the signed authorization_details claim. See AuthoritySet.FindUngrantedConstraint.
                if (profile.Ceiling.FindUngrantedConstraint(requested) is { } ungranted)
                    return TypedResults.Json(new ErrorInfoResponse
                    {
                        Error = "invalid_authorization_details",
                        ErrorDescription = $"'{ungranted.Member}' is not a member of the agent's ceiling for type '{ungranted.Type}'",
                    }, AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 400);

                floor = requested.Intersect(profile.Ceiling);
            }

            var now = DateTimeOffset.UtcNow;
            await grantStore.StoreAsync(new PersistedGrant
            {
                Key = AgentConsent.Key(subjectId, request.ClientId),
                Type = AgentConsent.GrantType,
                SubjectId = subjectId,
                ClientId = request.ClientId,
                Data = AgentConsent.Serialize(floor, now),
                CreatedAt = now,
                ExpiresAt = now.AddYears(5), // standing consent; revocation is the exit, not expiry
            }, ct);

            await authHooks.RunOnAgentConsentChangedAsync(subjectId, request.ClientId, "granted", ct);

            return TypedResults.Json(new AgentConsentView
            {
                ClientId = request.ClientId,
                Authority = ToElement(floor),
                ConsentedAt = now,
            }, AuthagonalJsonContext.Default.AgentConsentView);
        }).RequireAuthorization();

        // The user's standing agent consents.
        app.MapGet("/consent/agents", async (
            HttpContext httpContext,
            IClientStore clientStore,
            IGrantStore grantStore,
            CancellationToken ct) =>
        {
            var subjectId = SubjectId(httpContext);
            if (subjectId is null)
                return Results.Unauthorized();

            var grants = await grantStore.GetBySubjectAsync(subjectId, ct);
            var consents = new List<AgentConsentListItem>();
            foreach (var grant in grants.Where(g =>
                g.Type == AgentConsent.GrantType && g.ExpiresAt > DateTimeOffset.UtcNow))
            {
                if (!AgentConsent.TryParse(grant.Data, out var floor, out var consentedAt))
                    continue;
                var client = await clientStore.GetAsync(grant.ClientId, ct);
                consents.Add(new AgentConsentListItem
                {
                    ClientId = grant.ClientId,
                    ClientName = client?.ClientName ?? grant.ClientId,
                    Authority = ToElement(floor),
                    ConsentedAt = consentedAt,
                });
            }
            return TypedResults.Json(new AgentConsentListResponse { Consents = consents },
                AuthagonalJsonContext.Default.AgentConsentListResponse);
        }).RequireAuthorization();

        // Revoke: subsequent exchanges fail with consent_required on their next mint — and
        // delegated tokens are refresh-less and short-lived, so the tail is bounded.
        app.MapDelete("/consent/agents/{clientId}", async (
            string clientId,
            HttpContext httpContext,
            IGrantStore grantStore,
            IEnumerable<IAuthHook> authHooks,
            CancellationToken ct) =>
        {
            // The POST that GRANTS agent consent has carried this since the guard was written; this DELETE,
            // which revokes it, did not. Same ambient cookie, same same-site cross-origin reach — a sibling
            // miss. Revocation is the milder direction, but a page that can silently revoke a user's agent
            // consent can break automation they depend on and re-prompt them until they accept something
            // wider, so it is not a read.
            if (Services.InteractiveOriginGuard.Check(httpContext) is { } originError)
                return originError;

            var subjectId = SubjectId(httpContext);
            if (subjectId is null)
                return Results.Unauthorized();

            await grantStore.RemoveAsync(AgentConsent.Key(subjectId, clientId), ct);
            await authHooks.RunOnAgentConsentChangedAsync(subjectId, clientId, "revoked", ct);
            return Results.NoContent();
        }).RequireAuthorization();

        return app;
    }

    private static IAgentProfileStore AgentStore(HttpContext httpContext) =>
        httpContext.RequestServices.GetService<IAgentProfileStore>() ?? new NullAgentProfileStore();

    private static string? SubjectId(HttpContext httpContext)
    {
        var subjectId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? httpContext.User.FindFirstValue("sub");
        return string.IsNullOrWhiteSpace(subjectId) ? null : subjectId;
    }

    private static JsonElement ToElement(AuthoritySet set)
    {
        using var doc = JsonDocument.Parse(AuthorityJson.Serialize(set));
        return doc.RootElement.Clone();
    }
}

public sealed class AgentConsentRequest
{
    public string ClientId { get; set; } = "";

    /// <summary>The floor the user grants, as an RFC 9396 array. Omitted = consent to the
    /// full ceiling. Always stored pre-intersected with the live ceiling.</summary>
    public JsonElement? Authority { get; set; }
}

public sealed class AgentConsentInfoResponse
{
    public string ClientId { get; set; } = "";
    public string? ClientName { get; set; }
    public string? Description { get; set; }
    public string? LogoUri { get; set; }
    public string Mode { get; set; } = "delegated";
    public JsonElement Ceiling { get; set; }

    /// <summary>
    /// The authority this subject has ALREADY granted this agent, or null when there is no standing consent.
    /// </summary>
    /// <remarks>
    /// The consent screen pre-ticks from this. Without it the page fell back to ticking the whole ceiling, so
    /// re-visiting the screen after deliberately narrowing a grant presented the maximum as the default and a
    /// single Allow restored it — the write path replaces the floor rather than narrowing it.
    /// </remarks>
    public JsonElement? Granted { get; set; }

    public List<AgentConsentConnectorView> Connectors { get; set; } = [];
}

public sealed class AgentConsentConnectorView
{
    public string Type { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Description { get; set; }
    public List<AgentConsentActionView> Actions { get; set; } = [];
}

public sealed class AgentConsentActionView
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool HighRisk { get; set; }
    public string Policy { get; set; } = "auto";
}

public sealed class AgentConsentView
{
    public string ClientId { get; set; } = "";
    public JsonElement Authority { get; set; }
    public DateTimeOffset ConsentedAt { get; set; }
}

public sealed class AgentConsentListItem
{
    public string ClientId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public JsonElement Authority { get; set; }
    public DateTimeOffset ConsentedAt { get; set; }
}

public sealed class AgentConsentListResponse
{
    public List<AgentConsentListItem> Consents { get; set; } = [];
}
