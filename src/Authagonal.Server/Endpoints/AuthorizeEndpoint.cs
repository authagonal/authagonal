using System.Security.Claims;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Endpoints;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;

namespace Authagonal.Server.Endpoints;

public static class AuthorizeEndpoint
{
    public static IEndpointRouteBuilder MapAuthorizeEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet("/connect/authorize", async (
            HttpContext httpContext,
            IClientStore clientStore,
            IUserStore userStore,
            IProvisioningOrchestrator provisioningOrchestrator,
            IConfiguration configuration,
            IGrantStore grantStore,
            IOidcProviderStore oidcProviderStore,
            ISsoDomainStore ssoDomainStore,
            // Explicit for the same reason as IScopeRoleGate below: an unresolvable service on a GET
            // binds as a body parameter instead, which surfaces as an opaque empty 400.
            [FromServices] ISamlProviderStore samlProviderStore,
            [FromServices] PreAuthOrganizationResolver preAuthOrganizations,
            UserStoreOidcSubjectResolver subjectResolver,
            // Explicit: an unresolvable service on a GET binds as a body parameter instead, which
            // surfaces as an opaque empty 400 rather than a missing-dependency error.
            [FromServices] IScopeRoleGate scopeRoleGate,
            [FromServices] OrganizationSelector organizationSelector,
            [FromServices] IScimGroupRoleMappingStore groupRoleMappingStore,
            [FromServices] IScimGroupStore scimGroupStore,
            ProtocolAuthorizationCodeService authCodeService,
            ProtocolPushedAuthorizationService parService,
            // Explicit for the same reason as IScopeRoleGate above: unresolvable services on a GET bind
            // as a body parameter and fail as an opaque 400.
            [FromServices] ITenantContext tenantContext,
            // Explicit for the same reason as the two above. Needed for MfaPolicy resolution, which a host
            // may override through IAuthHook.
            [FromServices] IEnumerable<IAuthHook> authHooks,
            // Explicit for the same reason as the services above.
            [FromServices] SignInRuleService signInRules,
            ILogger<ProtocolAuthorizationCodeService> logger,
            CancellationToken ct) =>
        {
            var clientId = httpContext.Request.Query["client_id"].FirstOrDefault();
            var initialState = httpContext.Request.Query["state"].FirstOrDefault();
            var requestUri = httpContext.Request.Query["request_uri"].FirstOrDefault();
            // Pre-lookup redirect-back target — only honoured for non-PAR flow, since a PAR
            // request keeps redirect_uri inside the pushed payload.
            var initialRedirectUri = string.IsNullOrWhiteSpace(requestUri)
                ? httpContext.Request.Query["redirect_uri"].FirstOrDefault()
                : null;

            // F46: with no client (missing / unknown client_id) there is nothing to validate redirect_uri
            // against, so the error MUST be delivered directly — reflecting it to the attacker-supplied
            // redirect_uri would be an open redirect.
            if (string.IsNullOrWhiteSpace(clientId))
                return AuthorizeRequestSupport.BuildErrorRedirect(null, "invalid_request", "client_id is required", initialState, tenantContext.Issuer);

            var client = await clientStore.GetAsync(clientId, ct);
            if (client is null)
                return AuthorizeRequestSupport.BuildErrorRedirect(null, "unauthorized_client", "Unknown client_id", initialState, tenantContext.Issuer);

            if (!client.Enabled)
            {
                // F46: only reflect the error to a redirect_uri actually registered for this (disabled)
                // client; an unregistered one gets a direct error, never a bounce to an attacker URL.
                var safeRedirect = !string.IsNullOrWhiteSpace(initialRedirectUri)
                    && AuthorizeRequestSupport.IsRedirectUriRegistered(initialRedirectUri, client.RedirectUris)
                    ? initialRedirectUri
                    : null;
                return AuthorizeRequestSupport.BuildErrorRedirect(safeRedirect, "unauthorized_client", "Client is disabled", initialState, tenantContext.Issuer);
            }

            // OIDC Core §3.1.2.6 — refuse, don't ignore. RFC 9101 request objects are not implemented:
            // nothing reads `request`, and the only `request_uri` values honoured are the opaque URNs
            // this server's own PAR endpoint issued. Dropping either silently downgraded a JAR client
            // to its unsigned query string, which is the substitution the request object exists to
            // prevent. The prefix test keeps an expired pushed request reporting as expired.
            if (!string.IsNullOrWhiteSpace(httpContext.Request.Query["request"].FirstOrDefault()))
                return AuthorizeRequestSupport.BuildErrorRedirect(null, "request_not_supported",
                    "Request objects (RFC 9101) are not supported", initialState, tenantContext.Issuer);

            if (!string.IsNullOrWhiteSpace(requestUri) &&
                !requestUri.StartsWith(Authagonal.Protocol.Services.ProtocolPushedAuthorizationService.RequestUriPrefix, StringComparison.Ordinal))
                return AuthorizeRequestSupport.BuildErrorRedirect(null, "request_uri_not_supported",
                    "request_uri is supported only for pushed authorization requests", initialState, tenantContext.Issuer);

            // Scanned here, not only inside AuthorizeRequest.Read: on the PAR leg Read's source is the
            // pushed payload, so without this the query string is never examined for duplicates at all.
            if (AuthorizeRequest.FindDuplicatedQueryParameter(
                    new QueryRequestParameters(httpContext.Request.Query)) is { } duplicated)
                return AuthorizeRequestSupport.BuildErrorRedirect(null, "invalid_request",
                    $"Parameter '{duplicated}' appears more than once", initialState, tenantContext.Issuer);

            IReadableRequestParameters source;
            DateTimeOffset? parCreatedAt = null;
            if (!string.IsNullOrWhiteSpace(requestUri))
            {
                var record = await parService.LoadAsync(requestUri, clientId, ct);
                if (record is null || !AuthorizeRequestSupport.IsResumableUnder(record, tenantContext.Issuer))
                    return AuthorizeRequestSupport.BuildErrorRedirect(null, "invalid_request", "request_uri is unknown, expired, or already consumed", initialState, tenantContext.Issuer);
                if (await OrganizationPin.ApplyToPushedParametersAsync(httpContext, record.Parameters, logger))
                    return Results.Empty;
                await parService.ExtendForInteractiveLegAsync(requestUri, record, ct);
                source = new ParRequestParameters(record.Parameters);
                parCreatedAt = record.CreatedAt;
            }
            else
            {
                if (client.RequirePushedAuthorizationRequests)
                    return AuthorizeRequestSupport.BuildErrorRedirect(null, "invalid_request", "This client requires requests to be pushed via /connect/par", initialState, tenantContext.Issuer);
                source = new QueryRequestParameters(httpContext.Request.Query);
            }

            var request = AuthorizeRequest.Read(source);

            if (AuthorizeRequestSupport.Validate(client, request, tenantContext.Issuer) is { } validationError)
                return validationError;

            var (redirectUri, state, requestedScopes) = (request.RedirectUri!, request.State, request.RequestedScopes);

            // prompt=login (OIDC): the RP demands a fresh authentication even if a session exists. Used
            // by the guest share-link flow so the host doesn't silently reuse an SSO cookie that outlived
            // the caller's downstream session and claim the link as the wrong identity. When set, treat
            // an authenticated principal as unauthenticated and re-run login/federation.
            var isAuthenticated = httpContext.User.Identity?.IsAuthenticated == true;
            var subjectId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? httpContext.User.FindFirstValue("sub");

            // Compared here, ahead of everything a session can obtain or be redirected to: the cookie
            // handler's own check is periodic, and a code issued on a cookie the account has moved on from
            // buys a refresh token that outlives it. A stale session is no session.
            AuthUser? authenticatedUser = null;
            if (isAuthenticated && !string.IsNullOrWhiteSpace(subjectId))
            {
                authenticatedUser = await userStore.GetAsync(subjectId, ct);
                if (!SessionStamp.IsSessionCurrent(httpContext.User, authenticatedUser))
                {
                    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    isAuthenticated = false;
                }
            }

            var forceReauth = request.DemandsFreshAuthentication;

            // OIDC Core §3.1.2.1: when the elapsed time since the end-user last actively authenticated
            // exceeds max_age, the OP MUST actively re-authenticate them. The parameter was read
            // nowhere in the product, so `max_age=0` was answered from whatever cookie session existed
            // — up to the absolute session cap — with no re-authentication and no signal to the RP.
            // The auth_time needed to honour it has been minted on every sign-in since 0.11.0 and is
            // already read three lines below for the PAR loop-breaker; it was simply never compared.
            var sessionAuthTime = ReadAuthTime(httpContext.User);
            if (isAuthenticated && request.RequiresReauthentication(sessionAuthTime, DateTimeOffset.UtcNow))
                forceReauth = true;

            // A delegated sign-in whose provider stated no time cannot show that it is within max_age.
            if (isAuthenticated && request.MaxAge is not null
                && UpstreamAuthenticationDemand.AuthTimeIsUnknown(httpContext.User))
                forceReauth = true;

            // prompt=login is satisfied only by a session established AFTER this request began. For a PAR
            // request the prompt rides the pushed payload (not the live query), so it can't be stripped on
            // the login round-trip; instead we require auth_time >= the record's CreatedAt. A pre-existing
            // or replayed cookie (auth_time < CreatedAt) fails and is forced to re-authenticate; a genuine
            // login during the round-trip passes, so the return trip issues a code instead of looping. The
            // reference (CreatedAt) is server-side, so a client can't forge its way past the demand.
            if (isAuthenticated && parCreatedAt is { } parCreated)
            {
                // A delegated sign-in's auth_time is the identity provider's and can precede the push, so for
                // those sessions the time the sign-in completed here is what shows the round trip happened.
                var established = httpContext.User.FindFirst(UpstreamAuthenticationDemand.SignedInAtClaim)?.Value
                    ?? httpContext.User.FindFirst(CookieSignInHelper.AuthTimeClaim)?.Value;
                if (long.TryParse(established, out var seconds) && seconds >= parCreated.ToUnixTimeSeconds())
                {
                    // The federation callback checks the demand it reads off a URL the browser holds. The
                    // pushed request is the server's own record of it, so a delegated session is checked
                    // against that too. Refused rather than sent round again, which would get the same answer.
                    var pushedDemand = new UpstreamAuthenticationDemand(request.Prompts.Contains("login"), request.MaxAge);
                    if (!pushedDemand.IsMetBy(httpContext.User))
                        return AuthorizeRequestSupport.BuildErrorRedirect(
                            redirectUri, "login_required", UpstreamAuthenticationDemand.NotMetDescription,
                            state, tenantContext.Issuer);

                    forceReauth = false;
                }
            }

            // What a URL built below asks of a delegated sign-in: what this request asks, replacing anything the
            // client put there under the server's names. The exception is a request that asks nothing but comes
            // back from a sign-in (a failed federation round, or a session that may still owe a second factor):
            // its prompt and max_age may be the ones taken off the URL on the way out, and what is under those
            // names is then the only record of them.
            var demand = new UpstreamAuthenticationDemand(request.Prompts.Contains("login"), request.MaxAge);
            var cameBackFromSignIn = (isAuthenticated && !forceReauth)
                || !string.IsNullOrWhiteSpace(httpContext.Request.Query["error"]);
            if (!demand.Any && string.IsNullOrWhiteSpace(requestUri) && cameBackFromSignIn)
                demand = UpstreamAuthenticationDemand.From(httpContext.Request.QueryString.Value);
            string CarryDemand(string url) => UpstreamAuthenticationDemand.Carry(url, demand.PromptLogin, demand.MaxAge);

            // The organisation sign-in rule, again (D-6): a session whose way in the user's organisation no longer
            // allows is not signed in. Its cookie is signed out, so it stays ended when the rule changes back, and
            // the request takes the unauthenticated branch below: login_required under prompt=none, else the
            // login app, with the user's address as the login hint when the request gave none. Read only when
            // some organisation has a rule, so a host with none reads nothing more than it did before.
            string? signInRuleLoginHint = null;
            if (isAuthenticated && !forceReauth && await signInRules.AnyRuleAsync(ct))
            {
                var sessionSubjectId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? httpContext.User.FindFirstValue("sub");
                var sessionUser = string.IsNullOrWhiteSpace(sessionSubjectId)
                    ? null
                    : await userStore.GetAsync(sessionSubjectId, ct);
                if (sessionUser is not null)
                {
                    var sessionRule = await signInRules.EvaluateSessionAsync(sessionUser.Email, httpContext.User, ct);
                    if (!sessionRule.IsAllowed)
                    {
                        logger.LogInformation(
                            "Ending the session of {SubjectId} at authorize for client {ClientId}: its sign-in method is no longer allowed by the sign-in rule of organisation {OrganizationId} ({Error})",
                            sessionUser.Id, clientId, sessionRule.Rule?.OrganizationId, sessionRule.Error);
                        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                        isAuthenticated = false;
                        signInRuleLoginHint = sessionUser.Email;
                    }
                }
            }

            // Check authentication
            if (!isAuthenticated || forceReauth)
            {
                // OIDC Core §3.1.2.1: with prompt=none the OP MUST NOT display authentication UI —
                // it answers with an error instead. Everything below this line renders something.
                if (request.NoInteractionAllowed)
                    return AuthorizeRequestSupport.BuildErrorRedirect(
                        redirectUri, "login_required",
                        "The end-user is not authenticated and prompt=none forbids interaction",
                        state, tenantContext.Issuer);

                // prompt=login: drop any existing session before sending the user to log in, so a stale SSO
                // cookie can't be silently reused as the re-authenticated identity.
                if (forceReauth && isAuthenticated)
                    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

                // Non-PAR: strip the re-authentication demands from the returnUrl so the fresh session isn't
                // force-re-authed again when login/federation returns here (which would loop). A PAR request
                // keeps its URL as-is — its prompt lives in the pushed payload, and the auth_time >= CreatedAt
                // check above is what breaks its loop on return.
                var authorizeRelativeUrl = (forceReauth || request.MaxAge is not null) && string.IsNullOrWhiteSpace(requestUri)
                    ? BuildRelativeUrlWithoutReauthDemands(httpContext.Request)
                    : $"{httpContext.Request.Path}{httpContext.Request.QueryString}";

                // A federated callback that a sign-in rule refused, or that did not prove an address a directory
                // changed (MovedAddress), comes back here as error=<code>. There is no session, so this goes on to
                // the login app; lift the code onto that URL, where the app reads it, and drop it from the returnUrl
                // so a retry is the original request and not a refused one.
                string? federatedRefusal = null;
                if (!string.IsNullOrEmpty(httpContext.Request.Query["error"]))
                {
                    var returned = httpContext.Request.Query["error"].ToString();
                    if (returned is SignInRuleService.NotAllowedError or SignInRuleService.NotManagedError
                        or MovedAddress.ErrorCode or MovedAddress.ContactAdminErrorCode)
                    {
                        federatedRefusal = returned;
                        authorizeRelativeUrl = WithoutErrorParameters(authorizeRelativeUrl);
                    }
                }

                // A sign-in delegated to an upstream identity provider has to ask it for the same thing, and
                // the federation endpoints see only this URL.
                authorizeRelativeUrl = CarryDemand(authorizeRelativeUrl);

                // RP-specified upstream IdP. The hint is an OIDC connection id understood
                // by the host's federation surface (/oidc/{conn}/login). We don't validate
                // it here — if it's unknown, that endpoint surfaces a 404 rather than
                // silently falling back to the login UI.
                var idpHint = source.Get("idp_hint");
                var loginHint = source.Get("login_hint");
                if (string.IsNullOrWhiteSpace(loginHint))
                    loginHint = signInRuleLoginHint;

                // A failed federation round redirects back to this URL with error params appended. Every
                // home-realm rule below re-federates without being asked to, so each of them has to notice
                // this or it loops forever ("too many redirects") instead of reporting the failure.
                //
                // Read from the LIVE request query, never from `source`: for a PAR request `source` is the
                // pushed payload, which by construction cannot carry an error the federation return appended
                // to the authorize URL — reading `source` there would miss it and loop anyway.
                //
                // One variable rather than the same three lines in three places: these rules are tried in
                // order, so a rule that forgot the check would be reached only for the requests the rules
                // above it did not claim — which is exactly the shape of defect that survives review.
                var federationReturnError = httpContext.Request.Query["error"].ToString();
                var federationReturned = !string.IsNullOrWhiteSpace(federationReturnError);

                // The provider answered with a sign-in older than the request allows. Asking it again would
                // get the same answer, so the relying party is told, whichever rule below chose the provider.
                if (federationReturnError == "login_required"
                    && UpstreamAuthenticationDemand.From(httpContext.Request.QueryString.Value).Any)
                {
                    return AuthorizeRequestSupport.BuildErrorRedirect(
                        redirectUri, "login_required", UpstreamAuthenticationDemand.NotMetDescription,
                        state, tenantContext.Issuer);
                }

                // ── Organisation-scoped home-realm discovery ────────────────────────────────────
                //
                // An organisation resolved BEFORE authentication (the `organization` parameter, a client
                // restricted to exactly one, or a host that pins one per request) narrows federation to
                // that organisation's OWN connections. Those connections are absent from the tenant-wide
                // SsoDomain index by construction, so nothing below this point can find them — and it
                // runs first deliberately: a customer's own IdP must win over a tenant-level connection
                // that happens to claim the same email domain.
                //
                // Everything it can reach is a registered connection of an organisation the client is
                // permitted to use and that is enabled (PreAuthOrganizationResolver refuses the rest and
                // returns null, which falls through to exactly today's behaviour). No new redirect target
                // enters the endpoint.
                var preAuthOrganization = await preAuthOrganizations.ResolveAsync(request.Organization, client, ct);
                if (preAuthOrganization is not null)
                {
                    var orgConnections = await PreAuthOrganizationResolver.ListConnectionsAsync(
                        samlProviderStore, oidcProviderStore, preAuthOrganization.Id, ct);

                    OrganizationConnection? target = null;
                    if (!string.IsNullOrWhiteSpace(idpHint))
                    {
                        // An explicit hint selects within the organisation. One naming something else is
                        // NOT refused here — it falls through to the tenant-wide idp_hint path below,
                        // which is what such a request has always done.
                        target = orgConnections.FirstOrDefault(
                            c => string.Equals(c.ConnectionId, idpHint, StringComparison.Ordinal));
                    }
                    else
                    {
                        var hintDomain = !string.IsNullOrWhiteSpace(loginHint) && loginHint.Contains('@')
                            ? Authagonal.Core.Services.EmailDomain.Of(loginHint)
                            : null;

                        if (orgConnections.Count == 1)
                        {
                            // The organisation has exactly one IdP, so the login card can only offer a
                            // password attempt this connection's users do not have. Go straight to it —
                            // unless a login_hint names a domain the connection explicitly does not claim,
                            // which is the one case where the request contradicts the auto-challenge. A
                            // connection listing NO domains claims the whole organisation.
                            var only = orgConnections[0];
                            if (hintDomain is null || only.AllowedDomains.Count == 0 || only.ClaimsDomain(hintDomain))
                                target = only;
                        }
                        else if (hintDomain is not null)
                        {
                            // Several: the hinted domain is what tells them apart.
                            target = orgConnections.FirstOrDefault(c => c.ClaimsDomain(hintDomain));
                        }
                    }

                    // Nothing is chosen for the person that a sign-in rule would then refuse: the login app offers
                    // what the rule does allow. The rule is the one holding the hinted address, else the
                    // organisation's own. A connection the relying party named is left to it.
                    if (target is not null && string.IsNullOrWhiteSpace(idpHint))
                    {
                        var methods = !string.IsNullOrWhiteSpace(loginHint) && loginHint.Contains('@')
                            ? (await signInRules.FindAsync(loginHint, ct))?.Methods
                            : preAuthOrganization.Domains.Any(d => d.VerifiedAt is not null)
                                ? preAuthOrganization.SignInRules?.Methods
                                : null;
                        if (methods is not null && !methods.Contains(SignInRuleService.ConnectionMethod(target.ConnectionId)))
                            target = null;
                    }

                    if (target is not null)
                    {
                        // The organisation's IdP is the only way into this organisation, so a failure
                        // there is reported to the relying party rather than dropped onto a login card
                        // that offers nothing else — the same call the idp_hint path makes below.
                        if (federationReturned)
                        {
                            var orgFederationErrorDescription = httpContext.Request.Query["error_description"].ToString();
                            return AuthorizeRequestSupport.BuildErrorRedirect(
                                redirectUri, federationReturnError,
                                string.IsNullOrWhiteSpace(orgFederationErrorDescription) ? "Federated login failed" : orgFederationErrorDescription,
                                state, tenantContext.Issuer);
                        }

                        // The same connection interstitial the idp_hint path renders — a connection that
                        // declares one declares it wherever it is reached from.
                        if (!string.IsNullOrWhiteSpace(target.InteractionPath))
                        {
                            var orgInteractionAppUrl = configuration["LoginAppUrl"] ?? "/login";
                            return Results.Redirect(
                                $"{orgInteractionAppUrl.TrimEnd('/')}{target.InteractionPath}" +
                                $"?returnUrl={Uri.EscapeDataString(authorizeRelativeUrl)}" +
                                $"&connection={Uri.EscapeDataString(target.ConnectionId)}");
                        }

                        var orgFederationLoginUrl =
                            $"{target.LoginUrl}?returnUrl={Uri.EscapeDataString(authorizeRelativeUrl)}";
                        if (!string.IsNullOrWhiteSpace(loginHint))
                            orgFederationLoginUrl += $"&loginHint={Uri.EscapeDataString(loginHint)}";
                        return Results.Redirect(orgFederationLoginUrl);
                    }
                }

                if (!string.IsNullOrWhiteSpace(idpHint))
                {
                    // The relying party DEMANDED this IdP, so there is nothing to fall back to: return
                    // the error to it instead, per OAuth (redirect_uri is already validated above).
                    if (federationReturned)
                    {
                        var federationErrorDescription = httpContext.Request.Query["error_description"].ToString();
                        return AuthorizeRequestSupport.BuildErrorRedirect(
                            redirectUri, federationReturnError,
                            string.IsNullOrWhiteSpace(federationErrorDescription) ? "Federated login failed" : federationErrorDescription,
                            state, tenantContext.Issuer);
                    }

                    // Connection interstitial: a connection can declare a login-app path to render
                    // BEFORE federating (e.g. a guest share-link's name/terms form). The page appends
                    // what it collects to the returnUrl query — the passthrough/provisioning source —
                    // and continues to /oidc/{conn}/login itself. Normally only unauthenticated entries
                    // reach here; an existing session CAN too when prompt=login forces re-auth (forceReauth),
                    // which is the intended behaviour — a forced re-auth should still see the interstitial.
                    var hintedConnection = await oidcProviderStore.GetAsync(idpHint, ct);
                    if (!string.IsNullOrWhiteSpace(hintedConnection?.InteractionPath))
                    {
                        var interactionAppUrl = configuration["LoginAppUrl"] ?? "/login";
                        var interactionUrl = $"{interactionAppUrl.TrimEnd('/')}{hintedConnection.InteractionPath}" +
                            $"?returnUrl={Uri.EscapeDataString(authorizeRelativeUrl)}" +
                            $"&connection={Uri.EscapeDataString(idpHint)}";
                        return Results.Redirect(interactionUrl);
                    }

                    var federationLoginUrl = $"/oidc/{Uri.EscapeDataString(idpHint)}/login" +
                        $"?returnUrl={Uri.EscapeDataString(authorizeRelativeUrl)}";
                    return Results.Redirect(federationLoginUrl);
                }

                // A hinted email whose domain is SSO-governed goes STRAIGHT to its IdP — the login
                // card would only 409 a password attempt for it anyway (sso_required), and product
                // flows that know the user (invite acceptance) shouldn't detour through an
                // interactive card. Mirrors /sso-check's resolution; loginHint rides along so the
                // IdP can prefill.
                //
                // …unless this request IS a federation that just failed and bounced back here. This rule
                // fires on a hint the relying party sent for convenience, not on anything it asked to
                // federate, and it re-fired on the returned URL — so the IdP bounced back, this sent the
                // browser to the IdP again, and the round repeated until the user-agent gave up with "too
                // many redirects". The two rules above it have refused this since they were written; this
                // one never did.
                //
                // It falls through to the login card rather than reflecting the error to the relying
                // party, which is the opposite of what those two do, because the situations are opposite:
                // an idp_hint or an organisation's sole IdP is the only way in, so a failure there is
                // terminal and belongs to the RP. A login_hint is a shortcut past a card that is still
                // perfectly reachable — it may offer another connection, and the user may not be an SSO
                // user at all — so the recoverable outcome is to show it. The error stays on the returnUrl
                // that rides along, so finishing the sign-in still lands back here.
                if (!federationReturned && !string.IsNullOrWhiteSpace(loginHint) && loginHint.Contains('@'))
                {
                    var hintDomain = Authagonal.Core.Services.EmailDomain.Of(loginHint);
                    if (!string.IsNullOrWhiteSpace(hintDomain))
                    {
                        var ssoDomain = await ssoDomainStore.GetAsync(hintDomain, ct);
                        if (ssoDomain is not null)
                        {
                            var federationPath = ssoDomain.ProviderType.Equals("oidc", StringComparison.OrdinalIgnoreCase)
                                ? $"/oidc/{Uri.EscapeDataString(ssoDomain.ConnectionId)}/login"
                                : $"/saml/{Uri.EscapeDataString(ssoDomain.ConnectionId)}/login";
                            return Results.Redirect(
                                $"{federationPath}?returnUrl={Uri.EscapeDataString(authorizeRelativeUrl)}" +
                                $"&loginHint={Uri.EscapeDataString(loginHint)}");
                        }
                    }
                }

                var loginAppUrl = configuration["LoginAppUrl"] ?? "/login";
                // prompt=create sends a new, unauthenticated user straight to registration; the
                // authorize URL rides along as returnUrl so finishing sign-up completes the flow.
                var interactionPath = request.WantsRegistration ? $"{loginAppUrl}/register" : loginAppUrl;
                var loginUrl = $"{interactionPath}?returnUrl={Uri.EscapeDataString(authorizeRelativeUrl)}";

                if (!string.IsNullOrWhiteSpace(loginHint))
                    loginUrl += $"&login_hint={Uri.EscapeDataString(loginHint)}";

                if (federatedRefusal is not null)
                    loginUrl += $"&error={Uri.EscapeDataString(federatedRefusal)}";

                return Results.Redirect(loginUrl);
            }

            if (string.IsNullOrWhiteSpace(subjectId))
                return AuthorizeRequestSupport.BuildErrorRedirect(redirectUri, "server_error", "Unable to determine user identity", state, tenantContext.Issuer);

            // MFA enforcement (defence-in-depth): an MFA-enrolled user's session MUST have completed
            // MFA (local challenge) or have been established via an external IdP. After the login fix
            // every normal session satisfies this; a session lacking the marker is forced back through
            // authentication rather than being silently honoured for code issuance.
            if (authenticatedUser is { MfaEnabled: true } &&
                httpContext.User.FindFirst(CookieSignInHelper.MfaAuthenticatedClaim)?.Value != "true")
            {
                // A step-up is interaction, so prompt=none cannot have it either. interaction_required
                // rather than login_required: the user IS authenticated, they just have not cleared a
                // second factor, and telling the RP "log in" would send it round a loop that ends here
                // again.
                if (request.NoInteractionAllowed)
                    return AuthorizeRequestSupport.BuildErrorRedirect(
                        redirectUri, "interaction_required",
                        "Multi-factor authentication is required and prompt=none forbids interaction",
                        state, tenantContext.Issuer);

                await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                var stepUpLoginUrl = configuration["LoginAppUrl"] ?? "/login";
                var stepUpReturn = CarryDemand($"{httpContext.Request.Path}{httpContext.Request.QueryString}");
                return Results.Redirect($"{stepUpLoginUrl}?returnUrl={Uri.EscapeDataString(stepUpReturn)}");
            }

            // MfaPolicy.Required — "force enrolment for users without MFA" — enforced HERE, which is the only
            // place both the subject and the client are known for certain.
            //
            // It was previously evaluated in exactly two places, the password-login handler and the federated
            // MFA flow, and both derived the client (and therefore the policy) from the `returnUrl` QUERY
            // PARAMETER. When that was absent or named a different client the policy fell back to Disabled and
            // a full session cookie was signed with no second factor. The check above closes the ENROLLED case
            // regardless of returnUrl — an enrolled user is always challenged — but the enrolment-forcing case
            // rested entirely on an attacker-controllable value, so an unenrolled user reached a Required
            // client with a password-only session simply by arriving without the parameter.
            //
            // `client` here came from the validated authorization request, not from a query string.
            if (authenticatedUser is { MfaEnabled: false })
            {
                var effectivePolicy = await authHooks.RunResolveMfaPolicyAsync(
                    authenticatedUser.Id, authenticatedUser.Email, client.MfaPolicy, client.ClientId, ct);

                if (effectivePolicy == Core.Models.MfaPolicy.Required)
                {
                    // Enrolment is interaction, so prompt=none cannot have it — same reasoning as the step-up
                    // above, and the same code, because the RP's correct response is to retry interactively.
                    if (request.NoInteractionAllowed)
                        return AuthorizeRequestSupport.BuildErrorRedirect(
                            redirectUri, "interaction_required",
                            "Multi-factor authentication enrolment is required and prompt=none forbids interaction",
                            state, tenantContext.Issuer);

                    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    var enrolLoginUrl = configuration["LoginAppUrl"] ?? "/login";
                    var enrolReturn = CarryDemand($"{httpContext.Request.Path}{httpContext.Request.QueryString}");
                    return Results.Redirect($"{enrolLoginUrl}?returnUrl={Uri.EscapeDataString(enrolReturn)}");
                }
            }

            // Per-user scope entitlement (Scope.AllowedRoles). Runs here because it is the first point
            // at which the subject is known, and BEFORE consent so the screen never offers a permission
            // this user cannot be granted. Scopes they do not qualify for are dropped, not refused —
            // a client whose staff surface is one scope among several must stay usable by everyone else.
            //
            // The gate sees the account's own roles and, only where an organisation is EXPLICITLY selected (an
            // organisation-scoped SSO connection, the `organization` parameter, a single-entry client
            // restriction), the other roles the code's token will carry: those a SCIM group mapping grants and
            // those of the active membership. With none selected it sees the account's own alone. The extra
            // roles come from a read-only lookup, made only when the account's own roles already cost a
            // scope, so a host with no gated scopes reads nothing more. The lookup never writes, refuses
            // or throws: the selection proper, with its auto-join and its refusals, stays at subject
            // resolution below, where it has always been.
            var entitledScopes = await scopeRoleGate.FilterAsync(requestedScopes, authenticatedUser?.Roles, ct);
            var connectionOrganization = httpContext.User.FindFirst(CookieSignInHelper.ConnectionOrganizationClaim)?.Value;
            var selectsOrganization = !string.IsNullOrWhiteSpace(connectionOrganization)
                || !string.IsNullOrWhiteSpace(request.Organization)
                || client.RestrictedToOrganizationIds.Count == 1;
            if (entitledScopes.Count < requestedScopes.Length && authenticatedUser is not null && selectsOrganization)
            {
                // Roles a SCIM group mapping grants, which the subject resolver puts in the token's
                // `roles` beside the account's own.
                var mappedRoles = new List<string>();
                var mappings = await groupRoleMappingStore.GetAllAsync(ct);
                if (mappings.Count > 0)
                {
                    var memberGroupIds = OrganizationGroups
                        .TenantWide(await scimGroupStore.GetGroupsByUserIdAsync(authenticatedUser.Id, ct))
                        .Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
                    mappedRoles.AddRange(mappings.Where(m => memberGroupIds.Contains(m.GroupId)).Select(m => m.Role));
                }

                var organizationRoles = await organizationSelector.PeekGrantableRolesAsync(
                    authenticatedUser, client, request.Organization, connectionOrganization, ct);
                if (mappedRoles.Count > 0 || organizationRoles.Count > 0)
                    entitledScopes = await scopeRoleGate.FilterAsync(
                        requestedScopes, authenticatedUser.Roles.Concat(mappedRoles).Concat(organizationRoles), ct);
            }

            if (entitledScopes.Count < requestedScopes.Length)
            {
                if (entitledScopes.Count == 0)
                {
                    logger.LogWarning("Refusing all requested scopes for {SubjectId} on client {ClientId}: none are role-entitled",
                        subjectId, clientId);
                    return AuthorizeRequestSupport.BuildErrorRedirect(redirectUri, "access_denied",
                        "The user is not entitled to any of the requested scopes", state, tenantContext.Issuer);
                }

                logger.LogInformation("Dropping role-gated scopes for {SubjectId} on client {ClientId}: {Dropped}",
                    subjectId, clientId, string.Join(',', requestedScopes.Except(entitledScopes, StringComparer.Ordinal)));

                // Both, for the reason spelled out at the consent narrowing below: one is read by the
                // subject resolver, the other when the authorization code is minted.
                requestedScopes = [.. entitledScopes];
                request.RequestedScopes = requestedScopes;
            }

            // Check consent — because this client requires it, or because the RP asked for it.
            //
            // `prompt=consent` used to be accepted by Validate (it is in the OIDC registry, and an
            // unrecognised prompt is refused two lines away) and then read at exactly ONE place: inside
            // this block. `OAuthClient.RequireConsent` defaults to false and only dynamic registration
            // sets it, so for every admin-created or config-seeded client the parameter was parsed,
            // validated, and dropped — no screen, and no `consent_required` either. An RP whose whole
            // reason for sending it is to make the user re-affirm a permission got a silent code.
            if (client.RequireConsent || request.DemandsConsent)
            {
                var consentKey = $"consent:{subjectId}:{clientId}";

                // Built identically at every exit below, so it is written once.
                async Task<IResult> RedirectToConsentAsync()
                {
                    if (request.NoInteractionAllowed)
                        return AuthorizeRequestSupport.BuildErrorRedirect(
                            redirectUri, "consent_required",
                            "Consent is required and prompt=none forbids interaction",
                            state, tenantContext.Issuer);

                    // Record what is being OFFERED, server-side, before the user-agent is sent
                    // anywhere. The consent POST used to derive this from its own returnUrl field —
                    // caller-supplied, and a DIFFERENT parameter from the `scope` that drove what the
                    // screen actually rendered, so the displayed set and the recorded offered set
                    // could be made to diverge by construction. That matters because the authorize
                    // endpoint reads OfferedScopes as "already asked about" and SUPPRESSES the prompt
                    // for anything inside it: a wide offered set is a way to never be asked again.
                    // This is the only point at which the true offered set is known and not asserted
                    // by the caller.
                    await grantStore.StoreAsync(new Authagonal.Core.Models.PersistedGrant
                    {
                        Key = ConsentOfferKey(subjectId, clientId),
                        Type = PersistedGrantTypes.ConsentOffer,
                        ClientId = clientId,
                        SubjectId = subjectId,
                        Data = string.Join(" ", requestedScopes),
                        CreatedAt = DateTimeOffset.UtcNow,
                        // Long enough for a user to read the screen and decide; short enough that it
                        // cannot be harvested and replayed against a later, narrower request.
                        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
                    }, ct);

                    var consentAppUrl = configuration["LoginAppUrl"] ?? "/login";
                    var authorizeUrl = $"{httpContext.Request.Path}{httpContext.Request.QueryString}";
                    return Results.Redirect(
                        $"{consentAppUrl.TrimEnd('/')}/consent?returnUrl={Uri.EscapeDataString(authorizeUrl)}&client_id={Uri.EscapeDataString(clientId)}&scope={Uri.EscapeDataString(string.Join(" ", requestedScopes))}");
                }

                // prompt=consent: the RP asks for the screen regardless of what is stored. Combined
                // with none it is already refused as invalid_request, so this cannot reach the UI on a
                // no-interaction request.
                //
                // Satisfied ONCE per authorization request, not once per pass through this endpoint. The
                // consent POST sends the user-agent back to this same URL with `prompt` still on it, so an
                // unconditional re-prompt is an infinite redirect loop between the two endpoints — which is
                // what a RequireConsent client asking for prompt=consent already got.
                if (request.DemandsConsent)
                {
                    var promptKey = ConsentPromptKey(subjectId, clientId);
                    var promptSatisfied = await grantStore.GetAsync(promptKey, ct);
                    if (promptSatisfied is null || promptSatisfied.ExpiresAt <= DateTimeOffset.UtcNow)
                        return await RedirectToConsentAsync();

                    // Single-use: the next prompt=consent request is a new demand and gets its own screen.
                    await grantStore.RemoveAsync(promptKey, ct);
                }

                var existingConsent = await grantStore.GetAsync(consentKey, ct);
                if (existingConsent is null)
                    return await RedirectToConsentAsync();

                ConsentData? consentData;
                try
                {
                    consentData = System.Text.Json.JsonSerializer.Deserialize(existingConsent.Data, AuthagonalJsonContext.Default.ConsentData);
                }
                catch (Exception ex)
                {
                    // Consent data malformed — treat as not consented (require re-consent)
                    logger.LogWarning(ex, "Malformed consent data for key {ConsentKey}, requiring re-consent", consentKey);
                    await grantStore.RemoveAsync(consentKey, ct);
                    return await RedirectToConsentAsync();
                }

                var consentedScopes = new HashSet<string>(consentData?.Scopes ?? [], StringComparer.Ordinal);

                // What the user was SHOWN, which is not what they necessarily granted — the consent
                // screen lets them deselect. Keeping the two apart is what stops a client that keeps
                // asking for a scope the user declined from re-prompting on every single authorize.
                // Grants written before OfferedScopes existed carry none, so fall back to the granted
                // set — which reproduces the previous "re-prompt on anything not granted" behaviour.
                var offeredScopes = consentData?.OfferedScopes is { Count: > 0 } offered
                    ? new HashSet<string>(offered, StringComparer.Ordinal)
                    : consentedScopes;

                if (!requestedScopes.All(offeredScopes.Contains))
                {
                    // A scope the user has never been asked about. Ask.
                    await grantStore.RemoveAsync(consentKey, ct);
                    return await RedirectToConsentAsync();
                }

                // Everything requested has already been put to this user, so honour the answer they
                // gave: narrow the grant to what they approved instead of prompting again. Re-prompting
                // here would loop forever against a client that always requests its full scope set.
                // RFC 6749 §3.3 — the token response echoes the granted `scope`, so the client is told
                // it got less than it asked for.
                var grantedScopes = requestedScopes.Where(consentedScopes.Contains).ToArray();
                if (grantedScopes.Length == 0)
                {
                    return AuthorizeRequestSupport.BuildErrorRedirect(redirectUri, "access_denied",
                        "The user approved none of the requested scopes", state, tenantContext.Issuer);
                }

                // Both of these are read downstream — requestedScopes by the subject resolver, and
                // request.RequestedScopes when the authorization code is minted. Narrowing one without
                // the other would issue a token wider than the resolver was asked about.
                request.RequestedScopes = grantedScopes;
                requestedScopes = grantedScopes;
            }

            // Provision user into required downstream apps (TCC)
            if (client.ProvisioningApps.Count > 0)
            {
                var provisionUser = await userStore.GetAsync(subjectId, ct);
                if (provisionUser is null)
                    return AuthorizeRequestSupport.BuildErrorRedirect(redirectUri, "server_error", "User not found", state, tenantContext.Issuer);

                try
                {
                    await provisioningOrchestrator.ProvisionAsync(provisionUser, client.ProvisioningApps, ct);
                }
                catch (ProvisioningException ex)
                {
                    return AuthorizeRequestSupport.BuildErrorRedirect(redirectUri, "access_denied",
                        ex.Reason ?? "User provisioning failed", state, tenantContext.Issuer);
                }
            }

            // Resolve the subject through the host-registered resolver. The resolver reads
            // AuthUser from the user store, applies any session_max_exp cap captured in the
            // principal, and is the single place that maps identity → OidcSubject.
            var resolution = await subjectResolver.ResolveAsync(
                httpContext.User,
                // The `organization` parameter reaches the resolver here and nowhere else. It survives
                // the round trip through login because the whole authorize URL rides as returnUrl, and
                // a PAR request carries it in the pushed payload rather than the query — so neither leg
                // needed teaching about it.
                new OidcSubjectResolutionContext(
                    clientId, requestedScopes, request.Resources, request.Organization),
                ct);

            if (resolution is OidcSubjectResult.Rejected rejected)
            {
                var error = AuthorizeRequestSupport.MapRejectionError(rejected.Reason);
                return AuthorizeRequestSupport.BuildErrorRedirect(redirectUri, error, rejected.Description ?? "Subject not permitted", state, tenantContext.Issuer);
            }

            var subject = ((OidcSubjectResult.Allowed)resolution).Subject;

            return await AuthorizeRequestSupport.IssueCodeAndRedirectAsync(
                authCodeService, parService, clientId, subject, request, requestUri, tenantContext.Issuer, ct);
        })
        .AllowAnonymous()
        .WithTags("OAuth");

        return app;
    }

    /// <summary>
    /// The same authorize URL with the re-authentication demands removed, for the round-trip through
    /// login.
    /// </summary>
    /// <remarks>
    /// <c>max_age</c> and the <c>prompt</c> values <c>login</c> and <c>select_account</c> are demands the user
    /// is about to satisfy by actually authenticating; leaving them on the return URL re-triggers them and
    /// loops. <c>max_age=0</c> especially is unsatisfiable by any session that has existed for a measurable
    /// moment. The other <c>prompt</c> values stay, so <c>consent</c> is still asked after the sign-in.
    /// <para>
    /// The URL is in the browser's hands, so the removal proves nothing to the client: the code issued on
    /// return carries <c>auth_time</c>, which is what lets the RP check for itself. A sign-in delegated to an
    /// identity provider keeps the provider's <c>auth_time</c>, and the demand is checked when its answer
    /// arrives (<see cref="UpstreamAuthenticationDemand"/>). PAR requests keep their URL: their parameters
    /// ride the pushed payload, and the <c>auth_time &gt;= CreatedAt</c> rule is what breaks their loop.
    /// </para>
    /// </remarks>
    private static string BuildRelativeUrlWithoutReauthDemands(Microsoft.AspNetCore.Http.HttpRequest request)
    {
        var qs = Microsoft.AspNetCore.Http.QueryString.Empty;
        foreach (var kv in request.Query)
        {
            if (string.Equals(kv.Key, "max_age", StringComparison.OrdinalIgnoreCase)) continue;
            var isPrompt = string.Equals(kv.Key, "prompt", StringComparison.OrdinalIgnoreCase);
            foreach (var v in kv.Value)
            {
                if (!isPrompt)
                {
                    qs = qs.Add(kv.Key, v ?? string.Empty);
                    continue;
                }

                var kept = string.Join(' ', (v ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Where(value => value is not ("login" or "select_account")));
                if (kept.Length > 0)
                    qs = qs.Add(kv.Key, kept);
            }
        }
        return $"{request.Path}{qs}";
    }

    /// <summary>The URL without its <c>error</c> and <c>error_description</c> parameters, the rest as it was.</summary>
    internal static string WithoutErrorParameters(string relativeUrl)
    {
        var at = relativeUrl.IndexOf('?');
        if (at < 0) return relativeUrl;
        var kept = relativeUrl[(at + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair =>
            {
                // As the query parser reads the name, encoded or not.
                var name = Uri.UnescapeDataString(pair.Split('=', 2)[0]);
                return !name.Equals("error", StringComparison.Ordinal)
                    && !name.Equals("error_description", StringComparison.Ordinal);
            });
        var query = string.Join('&', kept);
        return query.Length == 0 ? relativeUrl[..at] : $"{relativeUrl[..at]}?{query}";
    }

    /// <summary>The session's <c>auth_time</c> — when the user last actively authenticated.</summary>
    private static DateTimeOffset? ReadAuthTime(System.Security.Claims.ClaimsPrincipal principal)
    {
        var claim = principal.FindFirst(CookieSignInHelper.AuthTimeClaim)?.Value;
        return long.TryParse(claim, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    /// <summary>
    /// Key of the record naming what this subject is currently being offered for this client.
    /// </summary>
    /// <remarks>
    /// Written here, read and consumed by <see cref="ConsentEndpoint"/>. Shared as a builder because the
    /// two endpoints agreeing on the format is what binds the consent screen to a pending request.
    /// </remarks>
    internal static string ConsentOfferKey(string subjectId, string clientId)
        => $"{PersistedGrantTypes.ConsentOffer}:{subjectId}:{clientId}";

    /// <summary>Key of the one-shot marker that a <c>prompt=consent</c> demand has been satisfied.</summary>
    internal static string ConsentPromptKey(string subjectId, string clientId)
        => $"{PersistedGrantTypes.ConsentPrompt}:{subjectId}:{clientId}";

    internal sealed class ConsentData
    {
        /// <summary>The scopes the user approved. This is the grant.</summary>
        public List<string> Scopes { get; set; } = [];

        /// <summary>
        /// The scopes the user was shown when they decided — a superset of <see cref="Scopes"/> whenever
        /// they deselected something. Recorded so a client that keeps requesting a declined scope
        /// prompts once rather than on every authorize. Null on grants written before per-scope consent.
        /// </summary>
        public List<string>? OfferedScopes { get; set; }

        public DateTimeOffset ConsentedAt { get; set; }
    }
}
