using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Saml;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Endpoints;

public static class SamlEndpoints
{
    /// <summary>
    /// Cap on the decoded SAML response. A real assertion is a few KB; ASP.NET Core's default form limit
    /// would otherwise permit ~4 MB of attacker XML to reach the parser on an anonymous endpoint.
    /// </summary>
    private const int MaxSamlResponseBytes = 512 * 1024;

    /// <summary>
    /// Browser-binding cookie carrying the AuthnRequest id this user-agent started the flow with.
    /// </summary>
    /// <remarks>
    /// The OIDC federation host beside this one has carried the equivalent (<c>oidc_state</c>) since F48d,
    /// and names the threat in its own comment. This path had nothing: the AuthnRequest row is global, so
    /// the ACS accepted any response whose <c>InResponseTo</c> matched ANY outstanding request rather than
    /// the one this browser initiated — SAML login CSRF. An attacker starts a flow, obtains a valid
    /// assertion for their own account at the same IdP, and delivers the ACS POST to a victim's browser,
    /// which is then signed in as the attacker.
    /// <para>
    /// <c>SameSite=None</c>, unlike <c>oidc_state</c>: the HTTP-POST binding delivers the response as a
    /// cross-site form POST, and Lax withholds cookies from those. Lax on plain HTTP only, where None
    /// would be dropped for want of Secure and no real IdP is in play anyway.
    /// </para>
    /// </remarks>
    private const string RequestCookieName = "saml_request";

    /// <summary>
    /// One-shot marker that this browser's unsolicited SAML response has already been turned into an
    /// SP-initiated login. Present on a second unsolicited response means the IdP ignored the AuthnRequest,
    /// so the ACS refuses instead of bouncing again.
    /// </summary>
    private const string IdpInitiatedRetryCookieName = "saml_idp_init";

    /// <summary>Cookie options for <see cref="RequestCookieName"/>; also used to delete it.</summary>
    private static CookieOptions RequestCookieOptions(HttpContext httpContext) => new()
    {
        HttpOnly = true,
        // Same policy as the session cookie, not Request.IsHttps — see CookieSecurity. SameSite stays
        // coupled to it because SameSite=None is only valid on a Secure cookie, and None is what the SAML
        // POST-binding callback needs to survive the cross-site return.
        Secure = Services.CookieSecurity.Secure(httpContext),
        SameSite = Services.CookieSecurity.Secure(httpContext) ? SameSiteMode.None : SameSiteMode.Lax,
        Path = "/saml",
    };

    public static IEndpointRouteBuilder MapSamlEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/saml/{connectionId}/login", LoginAsync).AllowAnonymous();
        app.MapPost("/saml/{connectionId}/acs", AcsAsync).AllowAnonymous().DisableAntiforgery();
        app.MapGet("/saml/{connectionId}/metadata", MetadataAsync).AllowAnonymous();
        // F55: single logout. /logout starts SP-initiated SLO for the current session; /slo receives
        // IdP-initiated LogoutRequests and the LogoutResponse leg of SP-initiated SLO.
        app.MapGet("/saml/{connectionId}/logout", LogoutAsync).AllowAnonymous();
        // The confirmation page's own post.
        app.MapPost("/saml/{connectionId}/logout", LogoutAsync).AllowAnonymous().DisableAntiforgery();
        app.MapGet("/saml/{connectionId}/slo", SloAsync).AllowAnonymous();
        app.MapPost("/saml/{connectionId}/slo", SloAsync).AllowAnonymous().DisableAntiforgery();

        return app;
    }

    private static async Task<IResult> LoginAsync(
        string connectionId,
        string? returnUrl,
        string? loginHint,
        HttpContext httpContext,
        ISamlProviderStore samlStore,
        SamlMetadataParser metadataParser,
        Authagonal.Core.Services.ISamlReplayCache replayCache,
        IMemoryCache memoryCache,
        Authagonal.Core.Services.ITenantContext tenantContext,
        Authagonal.Core.Services.ISecretProvider secretProvider,
        IOptions<CacheOptions> cacheOptions,
        Authagonal.Core.Services.IRateLimiter rateLimiter,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var config = await samlStore.GetAsync(connectionId, ct);
        if (config is null)
            return Results.NotFound(new { error = "not_found", error_description = $"SAML connection '{connectionId}' not found" });

        // Anonymous, and each hit stores a request row, so it has a budget of its own: as large as the one the ACS
        // route gives the same sign-in, and keyed the same way.
        var loginPeer = Services.Cluster.InternalEndpointGuard.SourceQuotaKey(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"saml-login|{connectionId}|{loginPeer}", 60, TimeSpan.FromMinutes(1), ct))
        {
            logger.LogWarning("SAML login rate limit hit for connection {ConnectionId}", connectionId);
            return Results.StatusCode(429);
        }

        // Parse IdP metadata (cached)
        var metadata = await GetCachedMetadataAsync(config, metadataParser, memoryCache, cacheOptions.Value, ct);

        // Generate request ID
        var requestId = "_" + Guid.NewGuid().ToString("N");

        // Store request ID in replay cache, carrying the post-login return URL server-side. F56:
        // the SAML spec caps RelayState at 80 bytes and some IdPs truncate it — a full /authorize
        // returnUrl doesn't fit, so it rides the request row and comes back via InResponseTo.
        await replayCache.StoreRequestAsync(requestId, connectionId, SanitizeReturnUrl(returnUrl), ct);

        // Bind this attempt to the initiating browser. The row above is global — the ACS matched an
        // InResponseTo against ANY outstanding request — so without this, a response obtained in one
        // browser was accepted in another. Expiry matches the request row's usefulness: long enough for an
        // IdP login (including a password reset at the IdP), short enough not to linger.
        var cookieOptions = RequestCookieOptions(httpContext);
        cookieOptions.Expires = DateTimeOffset.UtcNow.AddMinutes(15);
        httpContext.Response.Cookies.Append(RequestCookieName, requestId, cookieOptions);

        // Build the issuer (our entity ID)
        var issuer = config.EntityId;
        var baseUrl = tenantContext.Issuer;
        var acsUrl = $"{baseUrl}/saml/{connectionId}/acs";

        // Build redirect URL (no RelayState — the return URL is server-side state now)
        var url = SamlRequestBuilder.BuildAuthnRequestUrl(
            requestId, issuer, acsUrl, metadata.SingleSignOnServiceUrl, loginHint, config.NameIdFormat,
            forceAuthn: UpstreamAuthenticationDemand.From(SanitizeReturnUrl(returnUrl)).Any);

        // F54: sign the redirect binding when we have an SP key and either the connection forces it
        // or the IdP's metadata declares WantAuthnRequestsSigned (ADFS configured for signed requests).
        if (!string.IsNullOrEmpty(config.SpCertificate) &&
            (config.SignAuthnRequests == true || metadata.WantAuthnRequestsSigned))
        {
            using var spCert = SamlSpKey.Load(await secretProvider.ResolveAsync(config.SpCertificate, ct));
            using var rsa = spCert.GetRSAPrivateKey();
            // Fail loudly rather than send the request unsigned. A null private key here used to fall
            // through silently, so a connection configured for signed AuthnRequests — and whose
            // published metadata says AuthnRequestsSigned="true" — sent unsigned requests that a
            // strict IdP rejects and a lenient one accepts. Neither outcome is visible from here, and
            // the lenient one is the request forgery the signature exists to prevent.
            if (rsa is null)
            {
                logger.LogError(
                    "SAML connection {ConnectionId} requires signed AuthnRequests but its SP certificate has no usable private key",
                    connectionId);
                return Results.Problem(
                    "This SAML connection is configured to sign AuthnRequests but its SP certificate has no usable private key.",
                    statusCode: 500);
            }
            url = SamlRedirectBinding.Sign(url, rsa);
        }

        logger.LogInformation("SAML login initiated for connection {ConnectionId}, RequestId={RequestId}",
            connectionId, requestId);

        return Results.Redirect(url);
    }

    private static async Task<IResult> AcsAsync(
        string connectionId,
        HttpContext httpContext,
        ISamlProviderStore samlStore,
        IUserStore userStore,
        IClientStore clientStore,
        IGrantStore grantStore,
        IMfaStore mfaStore,
        WebAuthnService webAuthnService,
        IEnumerable<IAuthHook> authHooks,
        SamlMetadataParser metadataParser,
        SamlResponseParser responseParser,
        Authagonal.Core.Services.ISamlReplayCache replayCache,
        IMemoryCache memoryCache,
        Authagonal.Core.Services.ITenantContext tenantContext,
        Authagonal.Core.Services.ISecretProvider secretProvider,
        IProvisioningOrchestrator provisioning,
        ISsoDomainStore ssoDomainStore,
        IOrganizationStore organizationStore,
        IOrganizationMembershipStore memberships,
        IConfiguration configuration,
        IOptions<AuthOptions> authOptions,
        IOptions<CacheOptions> cacheOptions,
        Authagonal.Core.Services.IRateLimiter rateLimiter,
        SignInRuleService signInRules,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // The ACS is anonymous, antiforgery-disabled and does real cryptographic work per request
        // (RSA unwrap + symmetric decrypt + signature verification). Unthrottled, it is both a CPU
        // amplifier and the request budget an adaptive chosen-ciphertext attack spends — the padding-oracle
        // and Bleichenbacher attacks on the EncryptedAssertion path need ~10^4-10^5 probes, so a per-source
        // ceiling is a real cost increase even with the error responses now collapsed to one constant.
        // Keyed through SourceQuotaKey, so it cannot be evaded by spoofing X-Forwarded-For — and so it is
        // per-client wherever the operator declared their proxy. Reading RawPeerAddress directly, as this
        // did, yields the TCP peer always: behind any reverse proxy the whole deployment shared one 60/min
        // bucket per connection, so 60 probes from anyone locked every user of that connection out of SSO.
        // The connection is resolved BEFORE the limiter is consulted, because connectionId is a raw route
        // segment on an anonymous, antiforgery-disabled POST and it was going straight into the limiter key.
        // Every request with a fresh random id therefore minted a new tracked window, and the in-process
        // limiter is one process-wide dictionary with a hard entry cap — so an unauthenticated caller could
        // push it to capacity and force evictions, and an eviction hands the evicted key a fresh budget. That
        // is a remote reset of every security throttle on the node, across tenants. The eviction ORDER is fixed
        // too (see InProcessRateLimiter.MaintainCapacity); this bounds the key space to connections that
        // actually exist, which is the half an attacker controls.
        var config = await samlStore.GetAsync(connectionId, ct);
        if (config is null)
            return Results.NotFound(new { error = "not_found", error_description = $"SAML connection '{connectionId}' not found" });

        var acsPeer = Services.Cluster.InternalEndpointGuard.SourceQuotaKey(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"saml-acs|{connectionId}|{acsPeer}", 60, TimeSpan.FromMinutes(1), ct))
        {
            logger.LogWarning("SAML ACS rate limit hit for connection {ConnectionId}", connectionId);
            return Results.StatusCode(429);
        }

        // Read form data. RelayState is only meaningful for IdP-initiated flows now (the IdP's
        // configured default RelayState); SP-initiated return URLs ride the stored request row (F56).
        var form = await httpContext.Request.ReadFormAsync(ct);
        var samlResponse = form["SAMLResponse"].ToString();
        var relayState = SanitizeReturnUrl(form["RelayState"].ToString());

        if (string.IsNullOrEmpty(samlResponse))
            return Results.BadRequest(new { error = "missing_saml_response" });

        // Parse IdP metadata (cached)
        var metadata = await GetCachedMetadataAsync(config, metadataParser, memoryCache, cacheOptions.Value, ct);

        var baseUrl = tenantContext.Issuer;
        var acsUrl = $"{baseUrl}/saml/{connectionId}/acs";

        // Try to extract InResponseTo for replay validation
        string? expectedInResponseTo = null;
        try
        {
            // Quick parse to find InResponseTo before signature validation. Uses the SAME hardened loader
            // as the full parse — this used to be a bare XmlDocument.LoadXml, whose XmlTextReader parses
            // DTDs with no entity-expansion cap, so a ~1 KB document of nested internal entities expanded
            // to gigabytes here before any authentication, signature or replay check ran. XmlResolver =
            // null blocked external entities but not internal expansion.
            var responseBytes = Convert.FromBase64String(samlResponse);
            if (responseBytes.Length > MaxSamlResponseBytes)
            {
                logger.LogWarning("SAML response exceeds {Max} bytes; refusing", MaxSamlResponseBytes);
                return RedirectWithError(relayState, "saml_error", "SAML response is too large.");
            }
            var responseXml = Services.Saml.SamlResponseParser.DecodeMessage(responseBytes);
            var quickDoc = Services.Saml.SamlResponseParser.LoadHardened(responseXml);
            expectedInResponseTo = quickDoc.DocumentElement?.Attributes?["InResponseTo"]?.Value;
        }
        catch (Services.Saml.SamlXmlLimitException ex)
        {
            // Not "unsolicited": the document is refused outright, with the answer any unreadable one gets.
            logger.LogWarning(ex, "SAML response is outside the accepted XML limits; refusing");
            return RedirectWithError(relayState, "saml_error", "Invalid XML in SAML response.");
        }
        catch
        {
            // If we can't extract it, proceed without replay validation
            logger.LogWarning("Could not extract InResponseTo from SAML response for replay validation");
        }

        // A response with no InResponseTo is unsolicited: this server issued no AuthnRequest for it, so
        // there is no pending request and no browser it can be tied to. Every other §4.1.4.3 rule is
        // satisfied by an assertion the attacker obtained legitimately for their OWN account at the same
        // IdP — Issuer matches the metadata entityID, Destination and Recipient are this ACS, Audience is
        // this SP, the signature verifies, the assertion id is a first sighting — so accepting it
        // unconditionally let anyone with an account at the IdP sign a session in from any user-agent.
        //
        // It also decided whether the binding below meant anything: requiring the request cookie on the
        // SP-initiated path is worth nothing while the same assertion can be replayed with InResponseTo
        // removed. The profile permits IdP-initiated SSO, so the connection may opt in.
        if (expectedInResponseTo is null && !config.AllowUnsolicitedResponses)
        {
            // The assertion is refused — but the tile the user clicked is a legitimate thing to have
            // clicked, so instead of handing them an error, restart the flow as the one that IS safe:
            // redirect to this connection's own login endpoint, which issues an AuthnRequest and binds the
            // attempt to this browser. They are already authenticated at the IdP, so it answers straight
            // away with a solicited assertion and the round trip is invisible. The unsolicited assertion is
            // discarded rather than consumed, so nothing an attacker planted survives the bounce — the user
            // arrives as whoever the IdP says they are in the NEW exchange, not whoever the old one named.
            //
            // This is the same remedy the documentation recommends configuring at the IdP (Okta's "Login
            // initiated: App Only" with a login URL, Entra's sign-on URL), performed here so it works
            // without every administrator finding that setting, and on the IdPs that do not have it.
            //
            // Guarded by a one-shot cookie against an IdP that answers an AuthnRequest with yet another
            // unsolicited response, which would otherwise bounce the user between the two endpoints
            // forever. SameSite=None like the request cookie: the ACS is a cross-site form POST, so a Lax
            // cookie would be withheld at exactly the moment the guard has to be read, and the loop it
            // exists to stop would become the behaviour.
            if (httpContext.Request.Cookies.ContainsKey(IdpInitiatedRetryCookieName))
            {
                httpContext.Response.Cookies.Delete(IdpInitiatedRetryCookieName, RequestCookieOptions(httpContext));
                logger.LogWarning(
                    "Refusing unsolicited SAML response on connection {ConnectionId}: it arrived again after "
                    + "this server had already restarted the flow as SP-initiated, so the IdP is not "
                    + "honouring the AuthnRequest. Point its app tile at this server's "
                    + "/saml/{ConnectionId}/login URL, or set AllowUnsolicitedResponses on the connection to "
                    + "accept the unsolicited assertion as it stands.", connectionId, connectionId);
                return RedirectWithError(relayState, "saml_unsolicited",
                    "This connection does not accept IdP-initiated sign-in.");
            }

            var retryCookie = RequestCookieOptions(httpContext);
            retryCookie.Expires = DateTimeOffset.UtcNow.AddMinutes(5);
            httpContext.Response.Cookies.Append(IdpInitiatedRetryCookieName, "1", retryCookie);

            logger.LogInformation(
                "Unsolicited SAML response on connection {ConnectionId}; restarting it as SP-initiated",
                connectionId);

            // RelayState is the IdP's configured deep link for the tile, already sanitised to a local path
            // above, so the user still lands where the tile meant to send them.
            var loginUrl = $"/saml/{Uri.EscapeDataString(connectionId)}/login";
            if (!string.IsNullOrEmpty(relayState))
                loginUrl += $"?returnUrl={Uri.EscapeDataString(relayState)}";

            return Results.Redirect(loginUrl);
        }

        // Validate replay cache if we have an InResponseTo.
        // IdP-initiated flows have no InResponseTo and skip this block entirely.
        // If InResponseTo IS present, replay validation must pass — reject otherwise.
        if (expectedInResponseTo is not null)
        {
            // Browser binding, checked BEFORE the row is consumed so a cross-browser response cannot burn
            // the victim's pending request. Same ordering and reasoning as OidcEndpoints' state cookie.
            var boundRequestId = httpContext.Request.Cookies[RequestCookieName];
            httpContext.Response.Cookies.Delete(RequestCookieName, RequestCookieOptions(httpContext));
            if (string.IsNullOrEmpty(boundRequestId)
                || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                        System.Text.Encoding.UTF8.GetBytes(boundRequestId),
                        System.Text.Encoding.UTF8.GetBytes(expectedInResponseTo)))
            {
                logger.LogWarning(
                    "SAML request cookie missing or mismatched on connection {ConnectionId} — possible login "
                    + "CSRF. InResponseTo(sha256)={Digest}", connectionId, LogSafeDigest(expectedInResponseTo));
                return Results.BadRequest(new
                {
                    error = "saml_binding",
                    error_description = "This SAML response was not requested by this browser.",
                });
            }

            var requestState = await replayCache.ValidateAndConsumeRequestAsync(expectedInResponseTo, ct);
            if (requestState is null)
            {
                // InResponseTo comes off an unauthenticated POST body, so it is logged as a hash
                // rather than verbatim: the raw value can carry CR/LF and forge log entries in any
                // line-oriented sink, and it correlates just as well hashed.
                logger.LogWarning("SAML replay detected or unknown request ID: InResponseTo(sha256)={Digest}",
                    LogSafeDigest(expectedInResponseTo));
                return Results.BadRequest(new { error = "saml_replay", error_description = "SAML response replay detected or unknown request ID." });
            }
            else if (!string.Equals(requestState.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("SAML connection mismatch: expected={Expected}, actual={Actual}",
                    requestState.ConnectionId, connectionId);
                return Results.BadRequest(new { error = "connection_mismatch" });
            }

            // A solicited response got through, so whatever restart produced it is finished. Clearing the
            // marker here rather than letting it lapse is what makes a SECOND tile click work: the guard
            // outlives the login it protected by minutes otherwise, and the next unsolicited response in
            // that window would be refused instead of bounced.
            httpContext.Response.Cookies.Delete(IdpInitiatedRetryCookieName, RequestCookieOptions(httpContext));

            // F56: the SP-initiated return URL comes from the stored request row, not RelayState.
            if (!string.IsNullOrEmpty(requestState.ReturnUrl))
                relayState = SanitizeReturnUrl(requestState.ReturnUrl);
        }

        // F54: when the connection carries an SP keypair, hand the parser its private key so an
        // EncryptedAssertion (ADFS default once our metadata advertises an encryption cert) decrypts.
        using var spCert = string.IsNullOrEmpty(config.SpCertificate)
            ? null
            : SamlSpKey.Load(await secretProvider.ResolveAsync(config.SpCertificate, ct));
        using var spDecryptionKey = spCert?.GetRSAPrivateKey();

        // Build validation context
        var validationContext = new SamlResponseValidationContext(
            ExpectedAcsUrl: acsUrl,
            ExpectedAudience: config.EntityId,
            ExpectedInResponseTo: expectedInResponseTo,
            TrustedCertificates: metadata.SigningCertificates,
            // From the IdP's own metadata — the trust anchor's declaration of who it is — rather than
            // a separately-configured value that could drift from it. Null-safe: metadata without an
            // entityID leaves the previous behaviour rather than failing every login on upgrade.
            ExpectedIssuer: metadata.EntityId,
            DecryptionKey: spDecryptionKey);

        // Parse and validate the response.
        //
        // Wrapped, because Parse walks attacker-supplied XML through several BCL APIs and cannot be
        // proved to convert every one of their failure modes into a result. Anything it does throw
        // reaches the same generic saml_error the validation failures use — an unhandled exception
        // here is a bare 500 (with a stack trace under Development) on an endpoint that already has a
        // graceful failure path, and the message must stay generic because the input is hostile.
        SamlParseResult parseResult;
        try
        {
            parseResult = responseParser.Parse(samlResponse, validationContext);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SAML response parsing threw for connection {ConnectionId}", connectionId);
            return RedirectWithError(relayState, "saml_error", "The SAML response could not be processed.");
        }

        // F52: a signature failure right after an IdP cert rollover means our cached metadata is
        // stale (the new cert was published after our last fetch). Evict, refetch once, and retry
        // validation — rate-limited per metadata location so a garbage assertion can't be used to
        // hammer the IdP's metadata endpoint. Without this, rollover = failed logins per pod until
        // the cache TTL lapses.
        if (!parseResult.Success &&
            parseResult.Error == SamlResponseParser.SignatureFailure &&
            !string.IsNullOrWhiteSpace(config.MetadataLocation) &&
            string.IsNullOrWhiteSpace(config.MetadataXml))
        {
            var cooldownKey = $"saml-metadata-refetch:{config.MetadataLocation}";
            if (!memoryCache.TryGetValue(cooldownKey, out _))
            {
                memoryCache.Set(cooldownKey, true, TimeSpan.FromMinutes(5));
                memoryCache.Remove($"saml-metadata:{config.MetadataLocation}");
                try
                {
                    metadata = await GetCachedMetadataAsync(config, metadataParser, memoryCache, cacheOptions.Value, ct);
                    validationContext = validationContext with { TrustedCertificates = metadata.SigningCertificates };
                    parseResult = responseParser.Parse(samlResponse, validationContext);
                    logger.LogInformation("SAML metadata refetched after signature failure for connection {ConnectionId}; retry {Outcome}",
                        connectionId, parseResult.Success ? "succeeded (IdP cert rollover)" : "still failing");
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "SAML metadata refetch after signature failure failed for connection {ConnectionId}", connectionId);
                }
            }
        }

        if (!parseResult.Success)
        {
            logger.LogWarning("SAML response validation failed: {Error}", parseResult.Error);
            return RedirectWithError(relayState, "saml_error", parseResult.Error ?? "Unknown error");
        }

        // The SIGNED InResponseTo decides whether this was SP-initiated — not the Response wrapper's
        // copy, which sits outside the signature whenever the IdP signs only the assertion (the common
        // configuration). Deleting that one unsigned attribute from a captured response turned an
        // SP-initiated response into one accepted as "IdP-initiated", which skipped request validation
        // and replay consumption entirely, while the signature still verified.
        //
        // So an assertion carrying InResponseTo must always be matched to a real outstanding request,
        // regardless of what the wrapper said.
        if (parseResult.SignedInResponseTo is { Length: > 0 } signedInResponseTo
            && expectedInResponseTo is null)
        {
            var signedRequestState = await replayCache.ValidateAndConsumeRequestAsync(signedInResponseTo, ct);
            if (signedRequestState is null)
            {
                logger.LogWarning(
                    "SAML assertion carries a signed InResponseTo with no matching outstanding request " +
                    "(the Response wrapper's copy was absent — likely stripped): {InResponseTo}",
                    signedInResponseTo);
                return Results.BadRequest(new { error = "saml_replay", error_description = "SAML response replay detected or unknown request ID." });
            }

            if (!string.Equals(signedRequestState.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("SAML connection mismatch on the signed InResponseTo: expected={Expected}, actual={Actual}",
                    signedRequestState.ConnectionId, connectionId);
                return Results.BadRequest(new { error = "connection_mismatch" });
            }

            if (!string.IsNullOrEmpty(signedRequestState.ReturnUrl))
                relayState = SanitizeReturnUrl(signedRequestState.ReturnUrl);
        }

        // Enforce assertion single-use for EVERY accepted assertion, regardless of flow.
        // The SP-initiated request-ID check above keys off the <Response> InResponseTo attribute,
        // which is NOT covered when an IdP signs only the <Assertion> (the common case). An attacker
        // who captures such a response can strip the unsigned InResponseTo to reach the
        // "IdP-initiated" branch and replay it. Storing the assertion ID unconditionally closes that:
        // the ID lives inside the signed assertion, so it cannot be altered without breaking the
        // signature, and a second presentation of the same assertion is rejected.
        if (string.IsNullOrEmpty(parseResult.AssertionId))
        {
            logger.LogWarning("SAML assertion has no ID; cannot guarantee single-use. ConnectionId={ConnectionId}", connectionId);
            return Results.BadRequest(new { error = "saml_invalid", error_description = "SAML assertion is missing an ID." });
        }

        // Namespaced per connection: the assertion ID space belongs to the issuing IdP, so a global
        // namespace let one IdP's assertion ID collide with another's and be rejected as a replay —
        // and, on a multi-tenant host, let one tenant's traffic deny another's by ID collision.
        var isNewAssertion = await replayCache.CheckAndStoreAssertionIdAsync(
            $"{connectionId}|{parseResult.AssertionId}", parseResult.AcceptableUntil, ct);
        if (!isNewAssertion)
        {
            logger.LogWarning("SAML assertion replay detected: AssertionId={AssertionId}, ConnectionId={ConnectionId}",
                parseResult.AssertionId, connectionId);
            return Results.BadRequest(new { error = "saml_replay", error_description = "SAML assertion replay detected." });
        }

        // Refused before anything is created or linked for a sign-in that will not be completed.
        var statedAuthTime = parseResult.AuthnInstant?.ToUnixTimeSeconds();
        if (UpstreamAuthenticationDemand.SessionClaims(
                relayState, statedAuthTime, DateTimeOffset.UtcNow, config.AllowUnstatedAuthTime,
                statedUnreadable: parseResult.AuthnInstantUnreadable) is not { } authenticationClaims)
        {
            if (statedAuthTime is > 0)
                logger.LogWarning("SAML AuthnInstant is too old for the request on connection {ConnectionId}", connectionId);
            else if (parseResult.AuthnInstantUnreadable || statedAuthTime is not null)
                logger.LogWarning(
                    "SAML AuthnInstant is not a time, and the request needs one, on connection {ConnectionId}", connectionId);
            else
                logger.LogWarning(
                    "SAML assertion states no AuthnInstant, which the request needs, on connection {ConnectionId} (AllowUnstatedAuthTime is off)",
                    connectionId);
            return RedirectWithError(relayState, "login_required", UpstreamAuthenticationDemand.NotMetDescription);
        }

        // Map claims
        var userInfo = SamlClaimMapper.MapClaims(
            parseResult.NameId!, parseResult.NameIdFormat, parseResult.Attributes, parseResult.AttributeValues);

        if (string.IsNullOrEmpty(userInfo.Email))
        {
            logger.LogWarning("No email address found in SAML response for connection {ConnectionId}", connectionId);
            return RedirectWithError(relayState, "saml_error", "No email address found in SAML assertion.");
        }

        var email = userInfo.Email.ToLowerInvariant();
        var emailDomain = email.Contains('@') ? email[(email.LastIndexOf('@') + 1)..] : "";

        // A SAML assertion has no standard "email verified" flag; the connection's AllowedDomains is
        // the admin's explicit statement of which domains this IdP is authorised to assert. Enforce it
        // (when configured) to stop one connection asserting another's domain or a local user's email.
        var domainAllowed = config.AllowedDomains is { Count: > 0 } &&
            config.AllowedDomains.Any(d => string.Equals(d, emailDomain, StringComparison.OrdinalIgnoreCase));
        if (config.AllowedDomains is { Count: > 0 } && !domainAllowed)
        {
            logger.LogWarning("SAML email domain '{Domain}' not permitted for connection {ConnectionId}", emailDomain, connectionId);
            return RedirectWithError(relayState, "access_denied", "Your email domain is not permitted for this connection.");
        }

        // Resolve a returning user by their STABLE federated identity (provider + NameID) first —
        // never by email alone.
        // F50: a transient NameID rotates every login — using it as the federated key would JIT a
        // duplicate user per sign-in. Fall back to the IdP's stable object id when asserted;
        // otherwise reject with an actionable error rather than silently multiplying accounts.
        var provider = $"saml:{connectionId}";
        var providerKey = parseResult.NameId!;
        if (string.Equals(parseResult.NameIdFormat, Services.Saml.SamlConstants.NameIdTransient, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(userInfo.ObjectId))
            {
                providerKey = userInfo.ObjectId;
            }
            else
            {
                logger.LogWarning("SAML connection {ConnectionId} asserted a transient NameID with no stable object-id attribute", connectionId);
                return RedirectWithError(relayState, "saml_error",
                    "The IdP sent a transient NameID and no stable identifier. Configure a persistent or emailAddress NameID format at your IdP, or assert an object-id attribute.");
            }
        }
        // Once more from here where another sign-in takes the address while this one is creating its account.
        var lookedAgain = false;
    LookUp:
        var existingLogin = await userStore.FindLoginAsync(provider, providerKey, ct);
        var user = existingLogin is not null ? await userStore.GetAsync(existingLogin.UserId, ct) : null;
        // Set only when this request creates the account, so a failed link can take it back.
        var createdUser = false;

        // The organisation sign-in rule (D-7): this connection. Against the stored user's address when the
        // federated identity is already linked, else the asserted one, which is also the address an account
        // adopted below is found by. Before adoption and before a just-in-time user is created, so a refused
        // sign-in leaves nothing behind; answered by redirect, as this endpoint's other refusals are. A SAML
        // assertion carries no tid or hd, so a pin on a SAML connection refuses it as not managed.
        var signInRule = await signInRules.EvaluateConnectionAsync(user?.Email ?? email, connectionId, config.OrganizationId, ct: ct);
        if (!signInRule.IsAllowed)
        {
            logger.LogInformation(
                "SAML sign-in through connection {ConnectionId} refused by the sign-in rule of organisation {OrganizationId} ({Error})",
                connectionId, signInRule.Rule?.OrganizationId, signInRule.Error);
            // "/" is a sign-in that named nowhere to return to, and nothing there shows the refusal: it goes to the
            // login app, as the OIDC callback's does.
            return RedirectWithError(relayState == "/" ? "/login" : relayState, signInRule.Error!, signInRule.ErrorDescription!);
        }

        var accountAdoption = new FederatedAccountAdoption(
            "SAML", connectionId, config.OrganizationId, provider, config.AllowedDomains, domainAllowed,
            linksByAddress: false, email, emailDomain, static () => Task.FromResult(false),
            userStore, organizationStore, memberships, ssoDomainStore, signInRules, grantStore,
            httpContext.RequestServices.GetService<IRevokedTokenStore>(), logger);

        // A directory changed this account's address and nobody has proven the new one: a login from before opens the
        // account only by proving it. A deactivated account is answered as one, below.
        if (user is { IsActive: true } && MovedAddress.IsMarked(user))
        {
            var (opened, error, description) = await accountAdoption.OpenMovedAsync(user, "saml_error", ct);
            if (opened is null)
                return RedirectWithError(relayState, error!, description!);
            user = opened;
        }

        // Attach this IdP to an existing local account by email only where the connection may adopt it, which is
        // never on the upstream's word alone: see FederatedAccountAdoption.
        var startsAfresh = false;
        var adoption = FederatedDomainTrust.Adoption.Refused;
        if (user is null && await userStore.FindByEmailAsync(email, ct) is { } existingByEmail)
        {
            var decided = await accountAdoption.DecideAsync(existingByEmail, ct);
            if (decided.Refusal is { } refusal)
            {
                // Looking again, the account is most likely one whose login is still being written: the next sign-in
                // finds it, or is told why this connection may not have it.
                return lookedAgain
                    ? RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined))
                    : RedirectWithError(relayState, "access_denied", refusal);
            }
            await accountAdoption.EvictAsync(decided, ct);

            user = existingByEmail;
            adoption = decided.Adoption;
            startsAfresh = FederatedAdoptionReset.StartsAfresh(existingByEmail);
        }

        if (user is null)
        {
            // Whitelisted authorize-request params captured from the SP-initiated return URL (relayState =
            // the /authorize URL) to carry the downstream provisioning context onto the JIT user. The
            // downstream provisioner is the gate on the VALUES; only whitelisted keys are kept.
            var provisioningAttributes = CollectProvisioningAttributes(config.ProvisioningAttributeParams, relayState).ToList();

            // Shared JIT gate (see FederationJitPolicy — same decision as the OIDC path).
            switch (FederationJitPolicy.Evaluate(config.JitProvisioningEnabled, config.ProvisioningAttributeParams.Count, provisioningAttributes.Count, config.AllowUninvitedJit))
            {
                case FederationJitPolicy.Decision.RejectJitDisabled:
                    logger.LogInformation("JIT provisioning disabled for SAML connection {ConnectionId}, rejecting unknown user {Email}", connectionId, email);
                    return RedirectWithError(relayState, "access_denied", "User not found. Contact your administrator to be provisioned.");
                case FederationJitPolicy.Decision.RejectInviteRequired:
                    logger.LogInformation("JIT rejected for SAML connection {ConnectionId}: no provisioning context on the request for unknown user {Email}", connectionId, email);
                    return RedirectWithError(relayState, "access_denied", "This login requires an invitation. Contact your administrator.");
            }

            // The domain must not already belong to a DIFFERENT connection, or a permissive connection
            // can squat addresses in a domain another connection is the authority for.
            //
            // This closes the squat only once the victim domain is ROUTED here. It was previously described
            // as closing the takeover outright, matching the OIDC host — it does not, on either host: the
            // attack squats `ceo@acme.com` BEFORE Acme onboards, so the domain has no row, this check passes,
            // and the genuine user's first login later adopts the account under their own domain-vouched
            // connection and inherits the squatter's still-attached external login. What closes it is that
            // adoption no longer inherits a foreign binding; see FederationAdoptionPolicy.
            //
            // Note this account is created with EmailConfirmed = true when the connection may speak for
            // the domain — the SAML assertion is the vouching — which is why that authority has to be
            // established before the assertion is allowed to mean it.
            var jitEmailDomain = email.Split('@').Last().ToLowerInvariant();
            var jitDomainOwner = await FederatedDomainTrust.RouteOfAsync(ssoDomainStore, jitEmailDomain, ct);
            if (jitDomainOwner is not null && !string.Equals(jitDomainOwner.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "SAML JIT rejected: domain {Domain} is routed to connection {Owner}, not {ConnectionId}",
                    jitEmailDomain, jitDomainOwner.ConnectionId, connectionId);
                return RedirectWithError(relayState, "access_denied",
                    "This email domain is managed by a different identity provider. Contact your administrator.");
            }

            var standing = await FederatedDomainTrust.EvaluateAsync(
                organizationStore, config.OrganizationId, config.AllowedDomains, jitEmailDomain, logger, ct);
            if (standing == FederatedDomainTrust.Standing.Refused)
            {
                logger.LogWarning("SAML JIT rejected for connection {ConnectionId}: domain {Domain} is verified by another organization", connectionId, jitEmailDomain);
                return RedirectWithError(relayState, "access_denied", "Your email domain is not permitted for this connection.");
            }

            user = new AuthUser
            {
                Id = Guid.NewGuid().ToString("N"),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = standing == FederatedDomainTrust.Standing.Vouches,
                FirstName = userInfo.FirstName,
                LastName = userInfo.LastName,
                CreatedAt = DateTimeOffset.UtcNow,
                LockoutEnabled = true,
                SecurityStamp = Convert.ToBase64String(
                    System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            };

            foreach (var kv in provisioningAttributes.Where(a => !OwnMarks.Is(a.Key)))
                user.CustomAttributes[kv.Key] = kv.Value;

            // Uninvited SSO auto-provision: tag the user with the connection they federated through so the
            // downstream provisioner can place them in that tenant (bullclip names its SAML connections
            // by org id) rather than creating a new one. Only when there was no invite context.
            if (config.AllowUninvitedJit && provisioningAttributes.Count == 0)
                user.CustomAttributes["federated_connection"] = config.ConnectionName;

            if (string.IsNullOrWhiteSpace(config.OrganizationId) && standing == FederatedDomainTrust.Standing.Vouches)
                FederatedAdoptionReset.RememberCreated(user, logger);
            if (await FederatedDomainTrust.IsTrustedForAsync(
                organizationStore, config.OrganizationId, config.AllowedDomains, jitEmailDomain, logger, ct))
            {
                user.CustomAttributesRoom ??= OwnMarks.RoomBeforeItIsRead;
                UserInviteOperations.NoteAccepted(user, email, logger);
            }

            try
            {
                await userStore.CreateAsync(user, ct);
            }
            // Where the address has been taken since it was looked up, most likely by this same person's first
            // sign-in elsewhere, the lookup and everything decided from it are run again, once, as for any later
            // sign-in. The collision itself is no ground for linking anything.
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                if (await userStore.FindByEmailAsync(email, ct) is null)
                    throw;
                if (lookedAgain)
                    return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
                logger.LogInformation(
                    "SAML sign-in for {Email} found the address taken while creating the account; looking again", email);
                lookedAgain = true;
                goto LookUp;
            }
            createdUser = true;

            try
            {
                await provisioning.ProvisionAsync(user, ct);
            }
            catch (ProvisioningException ex)
            {
                await ProvisioningRollback.RollBackAsync(user, userStore, httpContext.RequestServices.GetService<IUserProvisionStore>());
                logger.LogWarning(ex, "Provisioning rejected SAML SSO user {Email}", email);
                return Results.BadRequest(new { error = "provisioning_rejected", message = ex.Message });
            }

            logger.LogInformation("Created new user {UserId} ({Email}) via SAML SSO", user.Id, email);
            await authHooks.RunOnUserCreatedAsync(user.Id, email, "saml", ct);
        }
        else
        {
            // Update name fields if they were empty and we now have them
            bool FillNames(AuthUser account)
            {
                var filled = false;
                if (string.IsNullOrEmpty(account.FirstName) && !string.IsNullOrEmpty(userInfo.FirstName))
                {
                    account.FirstName = userInfo.FirstName;
                    filled = true;
                }
                if (string.IsNullOrEmpty(account.LastName) && !string.IsNullOrEmpty(userInfo.LastName))
                {
                    account.LastName = userInfo.LastName;
                    filled = true;
                }
                if (filled)
                    account.UpdatedAt = DateTimeOffset.UtcNow;
                return filled;
            }

            if ((string.IsNullOrEmpty(user.FirstName) && !string.IsNullOrEmpty(userInfo.FirstName))
                || (string.IsNullOrEmpty(user.LastName) && !string.IsNullOrEmpty(userInfo.LastName)))
            {
                var (outcome, current) = await FederatedSignInWrite.ApplyAsync(userStore, user, FillNames, ct);
                if (current is null)
                {
                    // This is a browser navigation, so it goes back with an error rather than on to the
                    // middleware's JSON.
                    logger.LogWarning("SAML login for user {UserId} stopped while its name was being written: {Outcome}", user.Id, outcome);
                    return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(outcome));
                }
                user = current;
            }
        }

        // Check if account is active
        if (!user.IsActive)
        {
            logger.LogWarning("SAML login denied for deactivated user {UserId} ({Email})", user.Id, email);
            return RedirectWithError(relayState, "account_disabled", "Account has been deactivated.");
        }

        // Before the link below, so a removal that fails leaves the account unadopted.
        if (startsAfresh)
        {
            // Confirmed since that was decided, as the name write found: whoever confirmed the address may have just
            // set the password, so nothing is removed or linked, and the next sign-in is judged on the account as it is.
            if (!FederatedAdoptionReset.StartsAfresh(user))
            {
                logger.LogWarning("SAML login for user {UserId} stopped: its address was confirmed while signing in", user.Id);
                return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
            }
            try
            {
                user = await FederatedAdoptionReset.AdoptAsync(
                    user, adoption == FederatedDomainTrust.Adoption.Trusted, config.OrganizationId,
                    userStore, mfaStore, grantStore,
                    httpContext.RequestServices.GetService<IRevokedTokenStore>(), logger, provesAddress: true, ct: ct);
            }
            // Nothing is linked. Where something was removed before the write that failed, the next sign-in removes
            // it all again.
            catch (Exception ex) when (ex is AdoptionNotWrittenException or UserNotFoundException)
            {
                var outcome = (ex as AdoptionNotWrittenException)?.Outcome ?? AccountWriteOutcome.NotFound;
                logger.LogWarning("SAML login for user {UserId} stopped while the account was being adopted: {Outcome}", user.Id, outcome);
                return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(outcome));
            }
            // A sign-in through a provider trusted for the address accepts an invitation as a mailed link does.
            if (adoption == FederatedDomainTrust.Adoption.Trusted)
            {
                var (outcome, current) = await FederatedSignInWrite.ApplyAsync(
                    userStore, user,
                    account => string.Equals(account.Email, email, StringComparison.OrdinalIgnoreCase)
                        && UserInviteOperations.NoteAccepted(account, email, logger), ct);
                if (current is null)
                {
                    logger.LogWarning("SAML login for user {UserId} stopped while the account was being adopted: {Outcome}", user.Id, outcome);
                    return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(outcome));
                }
                user = current;
            }
            // Deactivated since the check above: adopting the account reads it again.
            if (!user.IsActive)
            {
                logger.LogWarning("SAML login denied for deactivated user {UserId}", user.Id);
                return RedirectWithError(relayState, "account_disabled", "Account has been deactivated.");
            }
        }
        // A later sign-in through such a provider accepts too, where it asserts the address the account has and no
        // acceptance is on record for that address. It asks of the address what adoption asks.
        else if (!createdUser && !UserInviteOperations.HasAccepted(user)
            && string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)
            && UserInviteOperations.HasRoomToNoteAccepted(user, logger)
            // Where this request has just adopted the account, that decision answers, without a second listing.
            && (adoption != FederatedDomainTrust.Adoption.Refused
                ? adoption == FederatedDomainTrust.Adoption.Trusted
                : await FederatedDomainTrust.MayRecordLaterSignInAsync(
                    signInRules, organizationStore, ssoDomainStore, connectionId,
                    config.OrganizationId, config.AllowedDomains, emailDomain, logger, ct)))
        {
            var (outcome, current) = await FederatedSignInWrite.NoteAcceptedAsync(userStore, user, email, logger, ct);
            if (current is null)
            {
                logger.LogWarning("SAML login for user {UserId} stopped while its acceptance was being written: {Outcome}", user.Id, outcome);
                return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(outcome));
            }
            user = current;
        }

        // What an account read again is refused with, where it was deleted, switched off or moved to another address
        // since this request found it.
        async Task<IResult?> RefusedAsync(AuthUser? stored)
        {
            if (stored is null)
            {
                logger.LogWarning("SAML login for user {UserId} stopped: the account was deleted meanwhile", user.Id);
                return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.NotFound));
            }
            if (!stored.IsActive)
            {
                logger.LogWarning("SAML login denied for deactivated user {UserId}", user.Id);
                return RedirectWithError(relayState, "account_disabled", "Account has been deactivated.");
            }
            // Moved to another address since it was read above: this sign-in proved nothing of that one.
            if (MovedAddress.IsMarked(stored))
            {
                logger.LogWarning("SAML login for user {UserId} stopped: its address was changed meanwhile", user.Id);
                var (refusalCode, refusalMessage) = await MovedAddress.RefusalAsync(
                    stored, MovedAddress.CompanyLoginMessage, ssoDomainStore, signInRules, ct);
                return RedirectWithError(relayState, refusalCode, refusalMessage);
            }

            return null;
        }

        // Establish the federated identity link on first sign-in (provider/providerKey resolved above), or
        // repoint one that names a user who no longer exists.
        if (existingLogin?.UserId != user.Id)

        {
            var login = new ExternalLoginInfo
            {
                UserId = user.Id,
                Provider = provider,
                ProviderKey = providerKey,
                DisplayName = config.ConnectionName
            };
            // Another sign-in may have linked this login since it was looked for: that link is not this one's to take
            // off. An account made here has none.
            var linkedBefore = !createdUser
                && (await userStore.FindLoginAsync(provider, providerKey, ct))?.UserId == user.Id;
            try
            {
                await userStore.AddLoginAsync(login, ct);
            }
            catch when (createdUser)
            {
                await FederatedUserRollback.RunAsync(
                    user, login, "saml", userStore, provisioning, authHooks, httpContext.RequestServices, logger);
                throw;
            }

            logger.LogInformation("Linked external login {Provider}:{ProviderKey} to user {UserId}",
                provider, providerKey, user.Id);

            // The account can have been written since it was last read. One deleted, or moved to another address, which
            // the provider was not asked about, is not left linked. One only switched off keeps the login, so that it
            // can be used once the account is on again.
            var linked = await userStore.GetAsync(user.Id, ct);
            var elsewhere = linked is not null && !string.Equals(linked.Email, email, StringComparison.OrdinalIgnoreCase);
            if ((linked is null || elsewhere) && !linkedBefore)
                await userStore.RemoveLoginAsync(user.Id, provider, providerKey, ct);
            if (await RefusedAsync(linked) is { } refusedAsLinked)
                return refusedAsLinked;
            // Moved by something that leaves no mark.
            if (elsewhere)
            {
                logger.LogWarning("SAML login for user {UserId} stopped: its address was changed meanwhile", user.Id);
                return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
            }
        }
        // Somebody new proving the address of an account a directory moved takes this login off it, and replaces the
        // security stamp once it is off. Found still there after the last read of the account above, the login is
        // taken off later, and the stamp replaced later than the one this session is given.
        else if ((await userStore.FindLoginAsync(provider, providerKey, ct))?.UserId != user.Id)
        {
            logger.LogWarning("SAML login for user {UserId} stopped: the login was taken off the account meanwhile", user.Id);
            return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
        }

        // F42: federation proves the FIRST factor only. If the user's effective policy requires MFA, route
        // through the local MFA challenge/setup rather than signing a fully-authenticated session — else a
        // bare SAML login silently satisfies a tenant's MFA requirement. relayState carries them onward.
        // Per-connection override: the tenant may trust the IdP's own MFA as the second factor,
        // in which case the local challenge is skipped and federation signs in mfa-authenticated.
        // Built HERE, above the MFA decision, so the challenge branch can park exactly what the fall-through
        // branch would have signed. These used to be assembled only below this point, so parking on an MFA
        // challenge discarded all of them — see PendingFederatedSession.
        var federationClaims = new List<Claim>
        {
            // F55: remember the SAML session so /saml/{id}/logout can build a LogoutRequest (NameID +
            // SessionIndex) and IdP-initiated SLO can be matched to this browser's session.
            new("saml_connection", connectionId),
            new("saml_name_id", parseResult.NameId!),
            // How this session signed in (D-5): the connection, carried through an MFA challenge like the rest.
            new(CookieSignInHelper.SignInMethodClaim, SignInRuleService.ConnectionMethod(connectionId)),
        };
        if (!string.IsNullOrEmpty(parseResult.NameIdFormat))
            federationClaims.Add(new Claim("saml_name_id_format", parseResult.NameIdFormat));
        if (!string.IsNullOrEmpty(parseResult.SessionIndex))
            federationClaims.Add(new Claim("saml_session_index", parseResult.SessionIndex));
        // An ORG-SCOPED connection binds this session to its organisation and makes the user a member of
        // it. Added to the federation claims rather than to the sign-in list below so it survives the MFA
        // park/resume path, where the resumed sign-in mints org_id from exactly this claim.
        if (!string.IsNullOrWhiteSpace(config.OrganizationId))
        {
            // The binding accepts the organisation's invitation and may activate the membership, so the account is
            // asked for once more: a sign-in refused for a deactivation or a change of address does neither.
            var stored = await userStore.GetAsync(user.Id, ct);
            if (await RefusedAsync(stored) is { } refused)
                return refused;

            var (organizationClaim, takeBackBinding) = await FederatedOrganizationBinding.BindUndoablyAsync(
                organizationStore, memberships, userStore, config.OrganizationId, stored!, connectionId, logger,
                httpContext.RequestServices.GetService<OrganizationGroupRoles>(), ct);

            // And once more after it, for what landed while it was writing: the membership goes back as it was.
            var bound = await userStore.GetAsync(user.Id, ct);
            var refusedSince = await RefusedAsync(bound);
            if (refusedSince is null && !string.Equals(bound!.NormalizedEmail, stored!.NormalizedEmail, StringComparison.Ordinal))
            {
                logger.LogWarning("SAML login for user {UserId} stopped: its address was changed meanwhile", user.Id);
                refusedSince = RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
            }
            if (refusedSince is not null)
            {
                await takeBackBinding();
                return refusedSince;
            }
            federationClaims.Add(organizationClaim);

            // Somebody removed and signing in through it again gets back what the removal took off their account.
            if (OrganizationOperations.HasClearedTag(user))
            {
                await OrganizationOperations.RestoreTagAsync(
                    organizationStore, userStore, memberships, config.OrganizationId, user.Id, logger, CancellationToken.None);
                var stampThen = user.SecurityStamp;
                user = await userStore.GetAsync(user.Id, ct) ?? user;
                if (!user.IsActive)
                {
                    logger.LogWarning("SAML login denied for deactivated user {UserId}", user.Id);
                    await takeBackBinding();
                    await FederatedOrganizationBinding.TakeBackRestoredTagAsync(
                        organizationStore, memberships, userStore, config.OrganizationId, bound!, logger);
                    return RedirectWithError(relayState, "account_disabled", "Account has been deactivated.");
                }
                // Replaced since the login was found on the account: the session would carry the stamp of whoever
                // the account is for now.
                if (!AuthEndpoints.SameStamp(user.SecurityStamp, stampThen))
                {
                    logger.LogWarning("SAML login for user {UserId} stopped: the account's sessions were ended meanwhile", user.Id);
                    await takeBackBinding();
                    await FederatedOrganizationBinding.TakeBackRestoredTagAsync(
                        organizationStore, memberships, userStore, config.OrganizationId, bound!, logger);
                    return RedirectWithError(relayState, "saml_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
                }
            }
        }
        // The IdP's own session bound, carried onto the cookie as session_max_exp — the claim the subject
        // resolver reads, which clamps every access, id and refresh token issued from this session.
        if (parseResult.SessionNotOnOrAfter is { } idpSessionBound)
            federationClaims.Add(new Claim("session_max_exp", idpSessionBound.ToUnixTimeSeconds().ToString()));

        // When the IdP authenticated the user (auth_time). In this list so it survives the MFA step too.
        federationClaims.AddRange(authenticationClaims);

        var loginAppBase = configuration["LoginAppUrl"] ?? "/login";
        if (config.ChallengeMfaAfterLogin)
        {
            var mfaRedirect = await FederatedMfaFlow.MaybeChallengeAsync(
                user,
                httpContext, relayState, loginAppBase, clientStore, mfaStore, webAuthnService, authHooks, authOptions.Value, logger, ct,
                grantStore, federationClaims, parseResult.SessionNotOnOrAfter);
            if (mfaRedirect is not null)
                return mfaRedirect;
        }

        // Sign in with cookie auth
        var displayName = $"{user.FirstName} {user.LastName}".Trim();
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new("sub", user.Id),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, string.IsNullOrWhiteSpace(displayName) ? user.Email : displayName),
            new("security_stamp", user.SecurityStamp ?? ""),
            new("sid", Guid.NewGuid().ToString("N")),
            // Federation satisfies the local MFA requirement — the upstream IdP owns authentication.
            new(CookieSignInHelper.MfaAuthenticatedClaim, "true")
        };

        // The connection's organisation OVERRIDES the account's own tag: this session was authenticated
        // at that organisation's IdP, while the tag is a downstream provisioning artefact that may name a
        // different one. CookieSignInHelper applies the identical rule on the MFA resume path.
        var organizationId = string.IsNullOrWhiteSpace(config.OrganizationId)
            ? user.OrganizationId
            : config.OrganizationId;
        if (!string.IsNullOrWhiteSpace(organizationId))
            claims.Add(new Claim("org_id", organizationId));

        // The same list the MFA branch parks — assembled once, above.
        claims.AddRange(federationClaims);

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        // Run the onUserAuthenticated hook BEFORE establishing the session, so an enforced hook that
        // rejects the login prevents the cookie from being issued (not a 500 after it's already set).
        await authHooks.RunOnUserAuthenticatedAsync(user.Id, email, "saml", ct: ct);

        // The cookie itself expires no later than the IdP's stated bound.
        var signInProperties = new AuthenticationProperties();
        if (parseResult.SessionNotOnOrAfter is { } cookieBound && cookieBound < DateTimeOffset.UtcNow.AddDays(30))
        {
            signInProperties.ExpiresUtc = cookieBound;
            signInProperties.IsPersistent = true;
        }

        CookieSignInHelper.MarkCompletedLogin(signInProperties);
        await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, signInProperties);

        logger.LogInformation("User {UserId} ({Email}) signed in via SAML connection {ConnectionId}",
            user.Id, email, connectionId);

        // Redirect to RelayState (already sanitized)
        return Results.Redirect(relayState);
    }

    private static async Task<IResult> MetadataAsync(
        string connectionId,
        ISamlProviderStore samlStore,
        SamlMetadataParser metadataParser,
        IMemoryCache memoryCache,
        IOptions<CacheOptions> cacheOptions,
        Authagonal.Core.Services.ITenantContext tenantContext,
        Authagonal.Core.Services.ISecretProvider secretProvider,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var config = await samlStore.GetAsync(connectionId, ct);
        if (config is null)
            return Results.NotFound(new { error = "not_found", error_description = $"SAML connection '{connectionId}' not found" });

        var baseUrl = tenantContext.Issuer;
        var acsUrl = $"{baseUrl}/saml/{connectionId}/acs";
        var sloUrl = $"{baseUrl}/saml/{connectionId}/slo";
        var issuer = config.EntityId;

        // F51: advertise the connection's requested NameID format; omit the element when the
        // connection omits NameIDPolicy ("none") — advertising a format we don't request misleads.
        var nameIdFormatLine = string.Equals(config.NameIdFormat, Services.Saml.SamlRequestBuilder.NameIdFormatNone, StringComparison.OrdinalIgnoreCase)
            ? ""
            : $"""
                <md:NameIDFormat>{System.Security.SecurityElement.Escape(config.NameIdFormat ?? Services.Saml.SamlConstants.NameIdEmail)}</md:NameIDFormat>
            """;

        // F54: when the connection has an SP keypair, publish its PUBLIC cert as both signing and
        // encryption KeyDescriptors. The encryption descriptor is what makes ADFS start encrypting
        // assertions — which we now decrypt — and the signing one lets IdPs verify our signed
        // AuthnRequests/logout messages.
        var keyDescriptors = "";
        if (!string.IsNullOrEmpty(config.SpCertificate))
        {
            using var spCert = Services.Saml.SamlSpKey.Load(await secretProvider.ResolveAsync(config.SpCertificate, ct));
            var certBase64 = Convert.ToBase64String(spCert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert));
            keyDescriptors = $"""

                <md:KeyDescriptor use="signing">
                  <ds:KeyInfo xmlns:ds="http://www.w3.org/2000/09/xmldsig#">
                    <ds:X509Data><ds:X509Certificate>{certBase64}</ds:X509Certificate></ds:X509Data>
                  </ds:KeyInfo>
                </md:KeyDescriptor>
                <md:KeyDescriptor use="encryption">
                  <ds:KeyInfo xmlns:ds="http://www.w3.org/2000/09/xmldsig#">
                    <ds:X509Data><ds:X509Certificate>{certBase64}</ds:X509Certificate></ds:X509Data>
                  </ds:KeyInfo>
                </md:KeyDescriptor>
            """;
        }

        // This must publish the condition the LOGIN PATH uses, not a simpler one that happens to be
        // easy to compute here. That path signs when there is an SP key AND (the connection forces it
        // OR the IdP's own metadata declares WantAuthnRequestsSigned) — so a connection with
        // SignAuthnRequests unset, talking to an IdP that wants signed requests, signed every
        // AuthnRequest while advertising AuthnRequestsSigned="false". Metadata that contradicts
        // observable behaviour is worse than no metadata: it is what the IdP administrator configures
        // against.
        var wantAuthnRequestsSigned = false;
        if (!string.IsNullOrEmpty(config.SpCertificate) && config.SignAuthnRequests != true)
        {
            // Only the undecided case needs the IdP's opinion, so a connection that forces signing
            // publishes correct metadata even while the IdP is unreachable.
            try
            {
                var idpMetadata = await GetCachedMetadataAsync(config, metadataParser, memoryCache, cacheOptions.Value, ct);
                wantAuthnRequestsSigned = idpMetadata.WantAuthnRequestsSigned;
            }
            catch (Exception ex)
            {
                // Publishing metadata must not depend on the IdP being up. Falling back to "false"
                // matches what the login path would do in the same conditions — it loads the same
                // metadata and fails the login outright — so the two do not diverge silently.
                logger.LogWarning(ex,
                    "SAML metadata for {ConnectionId}: could not load IdP metadata to determine AuthnRequestsSigned",
                    connectionId);
            }
        }

        var authnRequestsSigned = !string.IsNullOrEmpty(config.SpCertificate)
            && (config.SignAuthnRequests == true || wantAuthnRequestsSigned)
            ? "true" : "false";

        // Metadata §2.4.4.1 defines WantAssertionsSigned as a REQUIREMENT that received
        // <saml:Assertion> elements be signed. This was hardcoded "true" while the ACS accepts a
        // Response-level signature instead (SamlResponseParser: responseSignatureValid ||
        // assertionSignatureValid) — which is correct per Web Browser SSO errata E26 for the POST
        // binding, and is deliberately kept. So the attribute was advertising a requirement the SP
        // does not enforce, and an IdP administrator reading the metadata could not tell what would
        // actually be accepted. Declared "false" to match the implementation: a signature is still
        // mandatory, it simply may sit at either level, which this attribute cannot express.
        const string wantAssertionsSigned = "false";

        // Every interpolated value is escaped. entityID and the endpoint Locations were not, while the
        // NameIDFormat two lines up was — and EntityId is stored by the admin API with no charset
        // validation, so a value containing a double quote closed the attribute and injected arbitrary
        // markup into a document a customer's IdP administrator then imports as trusted configuration.
        var safeIssuer = System.Security.SecurityElement.Escape(issuer);
        var safeSloUrl = System.Security.SecurityElement.Escape(sloUrl);
        var safeAcsUrl = System.Security.SecurityElement.Escape(acsUrl);

        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <md:EntityDescriptor xmlns:md="urn:oasis:names:tc:SAML:2.0:metadata"
                entityID="{safeIssuer}">
              <md:SPSSODescriptor
                  AuthnRequestsSigned="{authnRequestsSigned}"
                  WantAssertionsSigned="{wantAssertionsSigned}"
                  protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol">{keyDescriptors}{nameIdFormatLine}
                <md:SingleLogoutService
                    Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect"
                    Location="{safeSloUrl}" />
                <md:SingleLogoutService
                    Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST"
                    Location="{safeSloUrl}" />
                <md:AssertionConsumerService
                    Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST"
                    Location="{safeAcsUrl}"
                    index="0"
                    isDefault="true" />
              </md:SPSSODescriptor>
            </md:EntityDescriptor>
            """;

        return Results.Content(xml, "application/xml");
    }

    /// <summary>
    /// F55: SP-initiated single logout. Ends the local cookie session, then — when the IdP supports
    /// SLO and this browser's session came from this connection — sends a LogoutRequest to the IdP
    /// (redirect binding, signed when the SP has a key). IdPs with no SLO (Google) just get the
    /// local sign-out.
    /// </summary>
    /// <remarks>
    /// A session is ended on the same proof <c>/connect/endsession</c> takes: an <c>id_token_hint</c> naming its
    /// subject, or the post of the confirmation page, which any other request for a session gets.
    /// </remarks>
    private static async Task<IResult> LogoutAsync(
        string connectionId,
        string? returnUrl,
        HttpContext httpContext,
        IClientStore clientStore,
        IGrantStore grantStore,
        Authagonal.Core.Services.IKeyManager keyManager,
        IHttpClientFactory httpClientFactory,
        ISamlProviderStore samlStore,
        SamlMetadataParser metadataParser,
        Authagonal.Core.Services.ISamlReplayCache replayCache,
        IMemoryCache memoryCache,
        Authagonal.Core.Services.ITenantContext tenantContext,
        Authagonal.Core.Services.ISecretProvider secretProvider,
        IOptions<CacheOptions> cacheOptions,
        IStringLocalizer<SharedMessages> localizer,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var config = await samlStore.GetAsync(connectionId, ct);
        if (config is null)
            return Results.NotFound(new { error = "not_found", error_description = $"SAML connection '{connectionId}' not found" });

        var request = httpContext.Request;
        var posted = HttpMethods.IsPost(request.Method);
        var form = request.HasFormContentType ? await request.ReadFormAsync(ct) : null;
        returnUrl ??= form?["returnUrl"].FirstOrDefault();
        var target = SanitizeReturnUrl(returnUrl);

        // The page policy's form-action 'self' also covers where the answer to a post redirects, so a post is
        // moved on by a page instead.
        IResult MoveOn(string url) => posted ? RenderContinuation(url, localizer) : Results.Redirect(url);

        var auth = await httpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (SessionReadState.RefuseSignOut(httpContext) is { } refusal)
            return refusal;
        var principal = auth.Succeeded ? auth.Principal : null;
        var sessionConnection = principal?.FindFirst("saml_connection")?.Value;
        var nameId = principal?.FindFirst("saml_name_id")?.Value;
        var nameIdFormat = principal?.FindFirst("saml_name_id_format")?.Value;
        var sessionIndex = principal?.FindFirst("saml_session_index")?.Value;
        var subjectId = principal?.FindFirst("sub")?.Value
            ?? principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

        if (LogoutConfirmationPayload(httpContext, subjectId, principal?.FindFirst("sid")?.Value) is { } confirmation)
        {
            var idTokenHint = request.Query["id_token_hint"].FirstOrDefault() ?? form?["id_token_hint"].FirstOrDefault();
            var hint = await EndSessionEndpoint.ValidateIdTokenHintAsync(idTokenHint, keyManager, tenantContext.Issuer);
            var hintMatchesSession = hint is not null
                && !string.IsNullOrEmpty(subjectId)
                && string.Equals(hint.Subject, subjectId, StringComparison.Ordinal);

            if (!hintMatchesSession && !HasLogoutConfirmation(httpContext, form, confirmation))
                return RenderLogoutConfirmation(
                    httpContext, confirmation, returnUrl, idTokenHint, tenantContext.Issuer, localizer);
        }
        else if (posted)
        {
            // Another site's post arrives without the SameSite=Lax session cookie. Signing out here would still
            // expire that cookie in the browser.
            return MoveOn(target);
        }

        // What "logged out" means, shared with /connect/endsession and POST /api/auth/logout. Both SAML
        // legs signed out the cookie and NOTHING else: no relying party was notified and no grant was
        // revoked, so a refresh token obtained minutes earlier kept rotating and every RP with a
        // BackChannelLogoutUri still believed the user was present. On the IdP-initiated leg that is an
        // offboarding request from the IdP, which propagated to one cookie and to nothing holding tokens.
        // Called BEFORE SignOutAsync, because the grant lookup needs the subject and the sid comes off the
        // live principal.
        await SessionTermination.NotifyAndRevokeAsync(
            httpContext,
            subjectId,
            principal?.FindFirst("sid")?.Value,
            clientStore, grantStore, keyManager, tenantContext, httpClientFactory, ct);

        // Always end the local session first — the user asked to log out; IdP SLO is best-effort.
        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        if (nameId is null || !string.Equals(sessionConnection, connectionId, StringComparison.OrdinalIgnoreCase))
            return MoveOn(target);

        SamlIdpMetadata metadata;
        try
        {
            metadata = await GetCachedMetadataAsync(config, metadataParser, memoryCache, cacheOptions.Value, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SAML SLO: could not load IdP metadata for {ConnectionId}; local sign-out only", connectionId);
            return MoveOn(target);
        }
        if (string.IsNullOrEmpty(metadata.SingleLogoutServiceUrl))
            return MoveOn(target);

        var requestId = "_" + Guid.NewGuid().ToString("N");
        // Namespaced away from pending AuthnRequest IDs, which share this store under the same sort
        // key. Without the prefix a LogoutResponse could consume a pending login's row (and an ACS
        // Response a pending logout's), letting one leg cancel the other's state. The signature and
        // Issuer gates close the exploit; the namespace closes the collision itself.
        await replayCache.StoreRequestAsync(LogoutStateKey(requestId), connectionId, target, ct);

        var url = SamlRequestBuilder.BuildLogoutRequestUrl(
            requestId, config.EntityId, metadata.SingleLogoutServiceUrl, nameId, nameIdFormat, sessionIndex);

        if (!string.IsNullOrEmpty(config.SpCertificate))
        {
            using var spCert = SamlSpKey.Load(await secretProvider.ResolveAsync(config.SpCertificate, ct));
            using var rsa = spCert.GetRSAPrivateKey();
            // Same reasoning as the login path: silently sending unsigned is the one outcome nobody
            // can see. A connection that publishes an SP signing certificate has told its IdP to
            // expect signatures, so a missing private key is a broken deployment, not a fallback.
            if (rsa is null)
            {
                logger.LogError(
                    "SAML connection {ConnectionId} has an SP certificate with no usable private key; refusing to send an unsigned LogoutRequest",
                    connectionId);
                return Results.Problem(
                    "This SAML connection's SP certificate has no usable private key, so the LogoutRequest cannot be signed.",
                    statusCode: 500);
            }
            url = SamlRedirectBinding.Sign(url, rsa);
        }

        logger.LogInformation("SAML SP-initiated logout for connection {ConnectionId}, RequestId={RequestId}", connectionId, requestId);
        return MoveOn(url);
    }

    /// <summary>Purpose string for the confirmation token of a browser-started SAML logout.</summary>
    private const string LogoutConfirmationPurpose = "Authagonal.SamlLogout.Confirm.v1";

    /// <summary>How long a rendered confirmation page stays actionable.</summary>
    private static readonly TimeSpan LogoutConfirmationLifetime = TimeSpan.FromMinutes(15);

    private static ITimeLimitedDataProtector LogoutConfirmationProtector(HttpContext httpContext) =>
        httpContext.RequestServices
            .GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(LogoutConfirmationPurpose)
            .ToTimeLimitedDataProtector();

    /// <summary>
    /// What a confirmation token is bound to: the session's subject and sid, or for a session that cannot be
    /// decoded a hash of the key the cookie carries. Null when the request has no session.
    /// </summary>
    private static string? LogoutConfirmationPayload(HttpContext httpContext, string? subjectId, string? sessionId)
    {
        if (!string.IsNullOrEmpty(subjectId))
            return $"{subjectId}|{sessionId}";

        return SessionReadState.UndecodableKey(httpContext) is { } key
            ? $"|undecodable|{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))}"
            : null;
    }

    private static bool HasLogoutConfirmation(HttpContext httpContext, IFormCollection? form, string expected)
    {
        if (!HttpMethods.IsPost(httpContext.Request.Method)) return false;

        var supplied = form?["logout_confirm"].FirstOrDefault();
        if (string.IsNullOrEmpty(supplied)) return false;

        try
        {
            var payload = LogoutConfirmationProtector(httpContext).Unprotect(supplied);
            return string.Equals(payload, expected, StringComparison.Ordinal);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Tampered, expired, or minted under a different key ring.
            return false;
        }
    }

    /// <summary>A page with no side effects whose only action posts back here with the confirmation token.</summary>
    private static IResult RenderLogoutConfirmation(
        HttpContext httpContext,
        string confirmation,
        string? returnUrl,
        string? idTokenHint,
        string issuer,
        IStringLocalizer<SharedMessages> localizer)
    {
        static string Enc(string? v) => System.Net.WebUtility.HtmlEncode(v ?? string.Empty);

        var token = LogoutConfirmationProtector(httpContext).Protect(confirmation, LogoutConfirmationLifetime);
        var hidden = new System.Text.StringBuilder();
        hidden.Append($"<input type=\"hidden\" name=\"logout_confirm\" value=\"{Enc(token)}\">");
        if (!string.IsNullOrWhiteSpace(returnUrl))
            hidden.Append($"<input type=\"hidden\" name=\"returnUrl\" value=\"{Enc(returnUrl)}\">");
        if (!string.IsNullOrWhiteSpace(idTokenHint))
            hidden.Append($"<input type=\"hidden\" name=\"id_token_hint\" value=\"{Enc(idTokenHint)}\">");

        var prompt = Enc(string.Format(
            System.Globalization.CultureInfo.CurrentCulture, localizer["EndSession_ConfirmPrompt"].Value, issuer));
        var action = Enc($"{httpContext.Request.PathBase}{httpContext.Request.Path}");

        var html = $"<!DOCTYPE html><html {HtmlDocumentLocale.HtmlAttributes()}><head><meta charset=\"utf-8\"><title>{Enc(localizer["EndSession_TitleConfirm"].Value)}</title></head><body>" +
                   $"<p>{prompt}</p>" +
                   $"<form method=\"post\" action=\"{action}\">" +
                   hidden +
                   $"<button type=\"submit\">{Enc(localizer["EndSession_ConfirmButton"].Value)}</button>" +
                   "</form></body></html>";

        return Results.Content(html, "text/html; charset=utf-8");
    }

    /// <summary>The page that moves a browser on after the confirmation post, by meta refresh: no script.</summary>
    private static IResult RenderContinuation(string url, IStringLocalizer<SharedMessages> localizer)
    {
        static string Enc(string v) => System.Net.WebUtility.HtmlEncode(v);

        var html = $"<!DOCTYPE html><html {HtmlDocumentLocale.HtmlAttributes()}><head><meta charset=\"utf-8\">" +
                   $"<meta http-equiv=\"refresh\" content=\"0;url={Enc(url)}\">" +
                   $"<title>{Enc(localizer["EndSession_TitleSignedOut"].Value)}</title></head>" +
                   $"<body><p><a href=\"{Enc(url)}\">{Enc(localizer["EndSession_SignedOut"].Value)}</a></p></body></html>";

        return Results.Content(html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// F55: the SLO endpoint. Receives IdP-initiated LogoutRequests (redirect GET or POST binding)
    /// and the LogoutResponse leg of SP-initiated SLO. Front-channel only — the message arrives in
    /// the user's browser, so ending the cookie session logs out exactly that browser.
    /// </summary>
    private static async Task<IResult> SloAsync(
        string connectionId,
        HttpContext httpContext,
        IClientStore clientStore,
        IGrantStore grantStore,
        Authagonal.Core.Services.IKeyManager keyManager,
        IHttpClientFactory httpClientFactory,
        ISamlProviderStore samlStore,
        SamlMetadataParser metadataParser,
        Authagonal.Core.Services.ISamlReplayCache replayCache,
        IMemoryCache memoryCache,
        Authagonal.Core.Services.ITenantContext tenantContext,
        Authagonal.Core.Services.ISecretProvider secretProvider,
        IOptions<CacheOptions> cacheOptions,
        Authagonal.Core.Services.IRateLimiter rateLimiter,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var config = await samlStore.GetAsync(connectionId, ct);
        if (config is null)
            return Results.NotFound(new { error = "not_found", error_description = $"SAML connection '{connectionId}' not found" });

        // Anonymous, so it has a budget of its own, both bindings together: as large as the one the ACS route gives
        // a sign-in, and keyed the same way.
        var sloPeer = Services.Cluster.InternalEndpointGuard.SourceQuotaKey(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"saml-slo|{connectionId}|{sloPeer}", 60, TimeSpan.FromMinutes(1), ct))
        {
            logger.LogWarning("SAML logout rate limit hit for connection {ConnectionId}", connectionId);
            return Results.StatusCode(429);
        }

        var isPost = HttpMethods.IsPost(httpContext.Request.Method);
        string? samlRequest, samlResponse;
        if (isPost)
        {
            var form = await httpContext.Request.ReadFormAsync(ct);
            samlRequest = form["SAMLRequest"].ToString();
            samlResponse = form["SAMLResponse"].ToString();
        }
        else
        {
            samlRequest = httpContext.Request.Query["SAMLRequest"].ToString();
            samlResponse = httpContext.Request.Query["SAMLResponse"].ToString();
        }

        // LogoutResponse: the IdP answering our SP-initiated LogoutRequest.
        //
        // This leg was entirely unauthenticated — no signature check and no Status check — while
        // sharing the "request" sort key with pending AuthnRequest IDs. Anyone could therefore POST a
        // forged LogoutResponse naming a pending AuthnRequest ID and consume it, so the legitimate
        // SAML login that followed was rejected as a replay: an unauthenticated login-denial
        // primitive. The signature is now required on the same terms as a LogoutRequest, and a
        // non-Success Status is reported rather than presented to the user as a completed logout.
        if (!string.IsNullOrEmpty(samlResponse))
        {
            var xml = DecodeSloMessage(samlResponse, isPost, logger);
            if (xml?.DocumentElement is not { LocalName: "LogoutResponse" } logoutResponse)
                return Results.BadRequest(new { error = "saml_invalid", error_description = "Expected a LogoutResponse." });

            var responseMetadata = await GetCachedMetadataAsync(config, metadataParser, memoryCache, cacheOptions.Value, ct);

            // Authenticated only. The harm in this leg is not the redirect, it is CONSUMING the
            // InResponseTo out of the replay cache: that cache shares its "request" sort key with
            // pending AuthnRequest IDs, so an unauthenticated attacker who POSTed a forged
            // LogoutResponse naming a pending AuthnRequest ID consumed it, and the legitimate SAML
            // login that followed was then rejected as a replay. That is a login-denial primitive
            // available to anyone who can reach the endpoint.
            //
            // So: verify the signature, Issuer and Status before honouring the message. An
            // unverifiable one still lands the user somewhere sensible — not every IdP signs this
            // leg, and by this point the local session is already gone — but it consumes nothing and
            // carries no state from the attacker.
            var responseSignatureValid = isPost
                ? SamlResponseParser.ValidateElementSignature(logoutResponse, responseMetadata.SigningCertificates, logger)
                // "SAMLResponse": this leg decoded Query["SAMLResponse"], and the verifier used to prefer a
                // SAMLRequest if one was present — so an attacker could append a forged SAMLResponse to a
                // captured, correctly-signed SAMLRequest triple and have it honoured.
                : SamlRedirectBinding.Verify(
                    httpContext.Request.QueryString.Value ?? "", "SAMLResponse", responseMetadata.SigningCertificates,
                    logger);

            var statusCode = logoutResponse
                .GetElementsByTagName("StatusCode", SamlConstants.Saml2Protocol)
                .Cast<System.Xml.XmlNode>()
                .FirstOrDefault()?.Attributes?["Value"]?.Value;

            if (!responseSignatureValid || !IsIssuerExpected(logoutResponse, responseMetadata.EntityId))
            {
                logger.LogWarning(
                    "SAML SLO: unauthenticated LogoutResponse for {ConnectionId} — redirecting without consuming request state",
                    connectionId);
                return Results.Redirect(SanitizeReturnUrl(null));
            }

            if (!string.Equals(statusCode, SamlConstants.StatusSuccess, StringComparison.Ordinal))
            {
                logger.LogWarning("SAML SLO: LogoutResponse for {ConnectionId} carried status {Status}", connectionId, statusCode);
                return Results.BadRequest(new { error = "saml_logout_failed", error_description = "The IdP reported that logout did not succeed." });
            }

            var inResponseTo = logoutResponse.Attributes?["InResponseTo"]?.Value;
            var state = inResponseTo is null
                ? null
                : await replayCache.ValidateAndConsumeRequestAsync(LogoutStateKey(inResponseTo), ct);
            return Results.Redirect(SanitizeReturnUrl(state?.ReturnUrl));
        }

        if (string.IsNullOrEmpty(samlRequest))
            return Results.BadRequest(new { error = "missing_saml_message" });

        // IdP-initiated LogoutRequest.
        var requestXml = DecodeSloMessage(samlRequest, isPost, logger);
        if (requestXml?.DocumentElement is not { LocalName: "LogoutRequest" } logoutRequest)
            return Results.BadRequest(new { error = "saml_invalid", error_description = "Expected a LogoutRequest." });

        var requestIdAttr = logoutRequest.Attributes?["ID"]?.Value;
        if (string.IsNullOrEmpty(requestIdAttr))
            return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest has no ID." });

        var metadata = await GetCachedMetadataAsync(config, metadataParser, memoryCache, cacheOptions.Value, ct);

        // Authenticate the request: a signature (query-level for the redirect binding, XML for POST)
        // validated against the IdP's certs. Nothing else will do.
        //
        // There used to be an unsigned fallback, honoured whenever the browser's own cookie session
        // named this connection, justified as "an unauthenticated attacker can then log out nobody but
        // themselves." That reasoning is backwards. This is an anonymous GET route and the SSO cookie
        // cannot be SameSite=Strict — the ACS POST-binding round trip is itself cross-site — so a
        // third-party page that navigates the VICTIM's browser here supplies the victim's session, not
        // the attacker's. The check confirmed that a session existed; it never confirmed who initiated
        // the request, which is the whole of logout CSRF. Every gate added below (freshness, replay,
        // NameID binding) raises the attacker's required knowledge without removing that.
        //
        // Profiles §4.4.3.1 requires the IdP to sign a LogoutRequest delivered over the Redirect or
        // POST binding anyway, and the connection's metadata already supplies the certificates, so
        // refusing an unsigned one costs no conformant IdP anything.
        var signatureValid = isPost
            ? SamlResponseParser.ValidateElementSignature(logoutRequest, metadata.SigningCertificates, logger)
            : SamlRedirectBinding.Verify(
                httpContext.Request.QueryString.Value ?? "", "SAMLRequest", metadata.SigningCertificates, logger);
        if (!signatureValid)
        {
            logger.LogWarning("SAML SLO: unsigned or unverifiable LogoutRequest for {ConnectionId} — ignored", connectionId);
            return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest is not signed by this connection's IdP." });
        }

        // Destination, the anti-forwarding binding Core §3.2.2 makes mandatory on a signed message:
        // the IdP states which endpoint it addressed, and a recipient that is not that endpoint MUST
        // discard the message. Without it, one signed LogoutRequest the IdP minted for a DIFFERENT SP
        // in the same federation is replayable here — the signature verifies, the Issuer matches, and
        // nothing else says the message was ever meant for us.
        var expectedSloUrl = $"{tenantContext.Issuer}/saml/{connectionId}/slo";
        var requestDestination = logoutRequest.Attributes?["Destination"]?.Value;
        if (string.IsNullOrEmpty(requestDestination)
            || !string.Equals(requestDestination, expectedSloUrl, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "SAML SLO: LogoutRequest Destination {Destination} is not this connection's SLO endpoint",
                requestDestination);
            return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest Destination does not address this SLO endpoint." });
        }

        // The request must come from the IdP this connection is bound to, not merely from a holder of
        // a certificate in its trust set.
        if (!IsIssuerExpected(logoutRequest, metadata.EntityId))
        {
            logger.LogWarning("SAML SLO: LogoutRequest Issuer does not match the IdP for {ConnectionId}", connectionId);
            return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest Issuer does not match this connection's IdP." });
        }

        // Freshness. A LogoutRequest carries no expiry of its own, so without a bound on IssueInstant
        // a signed one captured off the wire logs the user out on demand, forever.
        var issueInstantAttr = logoutRequest.Attributes?["IssueInstant"]?.Value;
        if (issueInstantAttr is null
            || !SamlResponseParser.TryParseSamlInstant(issueInstantAttr, out var issuedAt))
        {
            return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest has no usable IssueInstant." });
        }

        if (DateTimeOffset.UtcNow - issuedAt > LogoutRequestMaxAge
            || issuedAt - DateTimeOffset.UtcNow > LogoutRequestClockSkew)
        {
            logger.LogWarning("SAML SLO: LogoutRequest for {ConnectionId} is outside its freshness window", connectionId);
            return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest is outside the accepted freshness window." });
        }

        // NotOnOrAfter is optional on a LogoutRequest (Core §3.7.1), but when the IdP states one it is
        // the tighter bound and ignoring it means honouring a request its own issuer has expired.
        var notOnOrAfterAttr = logoutRequest.Attributes?["NotOnOrAfter"]?.Value;
        if (notOnOrAfterAttr is not null)
        {
            if (!SamlResponseParser.TryParseSamlInstant(notOnOrAfterAttr, out var notOnOrAfter))
                return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest has an unparseable NotOnOrAfter." });

            if (DateTimeOffset.UtcNow >= notOnOrAfter + LogoutRequestClockSkew)
            {
                logger.LogWarning("SAML SLO: LogoutRequest for {ConnectionId} is past its NotOnOrAfter", connectionId);
                return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest is past its NotOnOrAfter." });
            }
        }

        // Core §3.7.1 makes an identifier mandatory on a LogoutRequest, and the identifier is the only
        // thing that says WHOSE session is to end. Reading it here rather than inside the session block
        // below is the point: treating "no NameID" as "nothing to compare" made the binding fail open,
        // and on an anonymous GET route that is a forced-logout gadget — an <img src> pointing at this
        // URL with an unsigned request carrying a fresh ID and no NameID logged out every visitor on
        // the connection, repeatedly, because each hit missed the replay cache on a new ID.
        //
        // An EncryptedID is refused rather than ignored for the same reason: it is an identifier this
        // code cannot resolve, so it cannot be the one this session was established with.
        var requestedNameId = logoutRequest
            .GetElementsByTagName("NameID", SamlConstants.Saml2Assertion)
            .Cast<System.Xml.XmlNode>()
            .FirstOrDefault()?.InnerText?.Trim();

        if (string.IsNullOrEmpty(requestedNameId))
        {
            logger.LogWarning("SAML SLO: LogoutRequest for {ConnectionId} carries no usable NameID — ignored", connectionId);
            return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest carries no NameID." });
        }

        // Read, and refused, ahead of the replay record: the IdP's retry of this same request must still be good.
        var sloAuth = await httpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (SessionReadState.RefuseSignOut(httpContext) is { } refusal)
            return refusal;

        // Single-use, in the same per-connection namespace assertions use. Within the freshness
        // window a captured request was otherwise replayable without limit.
        if (!await replayCache.CheckAndStoreAssertionIdAsync(
                $"{connectionId}|logout|{requestIdAttr}", DateTimeOffset.UtcNow.Add(LogoutRequestMaxAge), ct))
        {
            logger.LogWarning("SAML SLO: LogoutRequest replay detected for {ConnectionId}", connectionId);
            return Results.BadRequest(new { error = "saml_replay", error_description = "LogoutRequest replay detected." });
        }

        // Bound to the browser's own session: the NameID being logged out must be the one this
        // session was established with. Without it, a signed LogoutRequest naming ANY subject ended
        // whichever session happened to be in the browser that fetched the URL — so an attacker who
        // obtained one signed request could log out an arbitrary user by getting them to load it.
        if (sloAuth.Succeeded)
        {
            // A session that this connection did not establish is not this IdP's to end. Both halves
            // failed open before: a session with no saml_name_id is a local password session, and
            // honouring an IdP's LogoutRequest against one let a federated connection terminate
            // sessions it never issued.
            var sessionConnectionId = sloAuth.Principal?.FindFirst("saml_connection")?.Value;
            var sessionNameId = sloAuth.Principal?.FindFirst("saml_name_id")?.Value;

            if (string.IsNullOrEmpty(sessionNameId)
                || !string.Equals(sessionConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "SAML SLO: LogoutRequest for {ConnectionId} against a session this connection did not establish — ignored",
                    connectionId);
                return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest does not match this session." });
            }

            if (!string.Equals(sessionNameId, requestedNameId, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "SAML SLO: LogoutRequest names a different subject than this browser's session for {ConnectionId} — ignored",
                    connectionId);
                return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest does not match this session." });
            }

            // SessionIndex, when the IdP supplies one (Core §3.7.1). The ACS stored it for exactly
            // this comparison. A NameID match alone ends every session that subject holds, so an
            // IdP asking to terminate one session terminated all of them.
            var sessionIndex = sloAuth.Principal?.FindFirst("saml_session_index")?.Value;
            var requestedSessionIndex = logoutRequest
                .GetElementsByTagName("SessionIndex", SamlConstants.Saml2Protocol)
                .Cast<System.Xml.XmlNode>()
                .FirstOrDefault()?.InnerText?.Trim();

            if (!string.IsNullOrEmpty(sessionIndex) && !string.IsNullOrEmpty(requestedSessionIndex)
                && !string.Equals(sessionIndex, requestedSessionIndex, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "SAML SLO: LogoutRequest names a different session than this browser's for {ConnectionId} — ignored",
                    connectionId);
                return Results.BadRequest(new { error = "saml_invalid", error_description = "LogoutRequest does not match this session." });
            }
        }

        // Same shared termination as the SP-initiated leg above — see the note there. An IdP-initiated
        // LogoutRequest is an offboarding signal, so revoking the grants is the point of honouring it.
        // Only for a session the checks above could read: nothing ties this request to one that cannot be decoded,
        // so its row's user is not to be taken as the subject.
        if (sloAuth.Succeeded)
        {
            await SessionTermination.NotifyAndRevokeAsync(
                httpContext,
                sloAuth.Principal?.FindFirst("sub")?.Value
                    ?? sloAuth.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
                sloAuth.Principal?.FindFirst("sid")?.Value,
                clientStore, grantStore, keyManager, tenantContext, httpClientFactory, ct);
        }

        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        logger.LogInformation("SAML IdP-initiated logout for connection {ConnectionId}", connectionId);

        if (string.IsNullOrEmpty(metadata.SingleLogoutServiceUrl))
            return Results.Text("Logged out.");

        var responseUrl = SamlRequestBuilder.BuildLogoutResponseUrl(requestIdAttr, config.EntityId, metadata.SingleLogoutServiceUrl);
        if (!string.IsNullOrEmpty(config.SpCertificate))
        {
            using var spCert = SamlSpKey.Load(await secretProvider.ResolveAsync(config.SpCertificate, ct));
            using var rsa = spCert.GetRSAPrivateKey();
            // The session has already ended by this point, so this leg reports the outcome rather than
            // guarding it — but an unsigned LogoutResponse a strict IdP discards leaves the IdP
            // believing the SP never completed, which is exactly the state that is impossible to
            // diagnose from either side. Say so instead.
            if (rsa is null)
            {
                logger.LogError(
                    "SAML connection {ConnectionId} has an SP certificate with no usable private key; refusing to send an unsigned LogoutResponse",
                    connectionId);
                return Results.Problem(
                    "This SAML connection's SP certificate has no usable private key, so the LogoutResponse cannot be signed.",
                    statusCode: 500);
            }
            responseUrl = SamlRedirectBinding.Sign(responseUrl, rsa);
        }
        return Results.Redirect(responseUrl);
    }

    /// <summary>
    /// True when the message's <c>&lt;saml:Issuer&gt;</c> is the IdP this connection is bound to.
    /// </summary>
    /// <remarks>
    /// Absent an issuer check, a signature was the whole of the authentication — and the certificate
    /// set comes from the connection's metadata, so a multi-IdP deployment whose connections share a
    /// federation certificate would accept one IdP's logout messages on another's connection. An
    /// absent Issuer is treated as a mismatch: it cannot be shown to be the expected one.
    /// </remarks>
    private static bool IsIssuerExpected(System.Xml.XmlElement message, string expectedEntityId)
    {
        if (string.IsNullOrEmpty(expectedEntityId))
            return true; // nothing to compare against

        var issuer = message
            .GetElementsByTagName("Issuer", SamlConstants.Saml2Assertion)
            .Cast<System.Xml.XmlNode>()
            .FirstOrDefault()?.InnerText?.Trim();

        return string.Equals(issuer, expectedEntityId, StringComparison.Ordinal);
    }

    /// <summary>
    /// How old a LogoutRequest may be when its issuer states no <c>NotOnOrAfter</c> of its own.
    /// </summary>
    private static readonly TimeSpan LogoutRequestMaxAge = TimeSpan.FromMinutes(5);

    /// <summary>Tolerance for an IdP clock running ahead of ours.</summary>
    private static readonly TimeSpan LogoutRequestClockSkew = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Namespaces an SP-initiated LogoutRequest's pending state away from pending AuthnRequest IDs,
    /// which live in the same store under the same sort key.
    /// </summary>
    private static string LogoutStateKey(string requestId) => "logout|" + requestId;

    /// <summary>Decode an SLO message: base64+deflate for the redirect binding, plain base64 for POST.</summary>
    private static System.Xml.XmlDocument? DecodeSloMessage(string value, bool isPost, ILogger logger)
    {
        try
        {
            string xml;
            if (isPost)
            {
                // The POST binding is held to the size Inflate allows the redirect binding.
                var bytes = Convert.FromBase64String(value);
                if (bytes.Length > SamlRedirectBinding.MaxRedirectMessageBytes)
                    throw new InvalidOperationException("SAML SLO message exceeds the size limit.");
                xml = SamlResponseParser.DecodeMessage(bytes);
            }
            else
            {
                xml = SamlRedirectBinding.Inflate(value);
            }
            return SamlResponseParser.LoadHardened(xml);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not decode SAML SLO message");
            return null;
        }
    }

    // Extract the config-whitelisted query params from the SP-initiated return URL (the original
    // /authorize URL) so they can be attached to a JIT user as provisioning CustomAttributes. Only
    // whitelisted keys are captured; the downstream provisioner is the security gate on the values.
    private static IEnumerable<KeyValuePair<string, string>> CollectProvisioningAttributes(
        IReadOnlyList<string> whitelist, string? returnUrl)
    {
        if (whitelist.Count == 0 || string.IsNullOrWhiteSpace(returnUrl)) yield break;
        var queryStart = returnUrl.IndexOf('?');
        if (queryStart < 0) yield break;
        var query = System.Web.HttpUtility.ParseQueryString(returnUrl[queryStart..]);
        foreach (var key in whitelist)
        {
            var value = query[key];
            if (!string.IsNullOrEmpty(value))
                yield return new KeyValuePair<string, string>(key, value);
        }
    }

    /// <summary>
    /// RelayState and returnUrl are attacker-controllable, so this is load-bearing (F37). Delegates to the
    /// one shared implementation — the four local copies had already drifted, and none of them rejected the
    /// ASCII tab that the URL parser strips and Kestrel forwards verbatim, which defeated all of them.
    /// </summary>
    /// <summary>
    /// A short digest, for correlating an attacker-supplied identifier in logs without writing it.
    /// </summary>
    private static string LogSafeDigest(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "(none)";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static string SanitizeReturnUrl(string? url) => Authagonal.Core.Services.LocalRedirect.Sanitize(url);

    private static IResult RedirectWithError(string relayState, string error, string description)
        => Results.Redirect(ReturnUrlError.Append(relayState, error, description));

    private static async Task<SamlIdpMetadata> GetCachedMetadataAsync(
        SamlProviderConfig config,
        SamlMetadataParser metadataParser,
        IMemoryCache memoryCache,
        CacheOptions cacheOpts,
        CancellationToken ct)
    {
        // F49: pasted metadata (IdPs with no metadata URL — Google Workspace, private-network ADFS)
        // takes precedence over MetadataLocation. Cached content-addressed (hash of the XML), which
        // is inherently poison-proof: identical content parses identically regardless of tenant.
        if (!string.IsNullOrWhiteSpace(config.MetadataXml))
        {
            var xmlHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(config.MetadataXml)));
            var xmlCacheKey = $"saml-metadata-xml:{xmlHash}";
            if (memoryCache.TryGetValue<SamlIdpMetadata>(xmlCacheKey, out var cachedXml) && cachedXml is not null)
                return cachedXml;

            var parsed = SamlMetadataParser.Parse(config.MetadataXml);
            memoryCache.Set(xmlCacheKey, parsed, MetadataCacheTtl(parsed, cacheOpts));
            return parsed;
        }

        // F34: key by the authoritative MetadataLocation, NOT the (attacker-settable, semi-public)
        // connectionId. The process-wide IMemoryCache is shared across every tenant on the pod; keying by
        // connectionId let a malicious tenant create a connection reusing a victim's connectionId with its
        // OWN metadata URL and poison the victim's signing certs (→ forged-assertion takeover). Keyed by URL,
        // each connection's metadata is cached under its own source, so no cross-tenant confusion is possible.
        var cacheKey = $"saml-metadata:{config.MetadataLocation}";
        if (memoryCache.TryGetValue<SamlIdpMetadata>(cacheKey, out var cached) && cached is not null)
            return cached;

        var metadata = await metadataParser.ParseFromUrlAsync(config.MetadataLocation, ct);
        memoryCache.Set(cacheKey, metadata, MetadataCacheTtl(metadata, cacheOpts));
        return metadata;
    }

    /// <summary>
    /// The configured TTL, shortened by whatever the IdP said about this document.
    /// </summary>
    /// <remarks>
    /// The fixed hour ignored both <c>cacheDuration</c> ("do not hold this longer than…") and
    /// <c>validUntil</c> ("do not trust this after…"), so a document the IdP expired in five minutes was
    /// still serving signing certificates an hour later — the window in which a revoked key still
    /// validates assertions. A floor of one minute keeps an IdP publishing a tiny or already-elapsed
    /// duration from turning every login into a metadata fetch.
    /// </remarks>
    private static TimeSpan MetadataCacheTtl(SamlIdpMetadata metadata, CacheOptions cacheOpts)
    {
        var ttl = TimeSpan.FromMinutes(cacheOpts.SamlMetadataCacheMinutes);

        if (metadata.CacheDuration is { } cacheDuration && cacheDuration < ttl)
            ttl = cacheDuration;

        if (metadata.ValidUntil is { } validUntil)
        {
            var untilExpiry = validUntil - DateTimeOffset.UtcNow;
            if (untilExpiry < ttl)
                ttl = untilExpiry;
        }

        return ttl < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : ttl;
    }
}
