using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Oidc;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Server.Endpoints;

public static class OidcEndpoints
{
    /// <summary>The single upstream-federation callback route, and the <c>redirect_uri</c> built from it.</summary>
    /// <remarks>
    /// One definition because there were three copies of the literal — the route registration and both
    /// legs of the flow — and the two legs MUST agree: the upstream compares the <c>redirect_uri</c> on
    /// the token exchange against the one on the authorize request and rejects a mismatch.
    /// <para>
    /// Derived per request from the issuer rather than read from configuration, which is why
    /// <see cref="Authagonal.Core.Models.OidcProviderConfig.RedirectUrl"/> is not consulted: in a
    /// multi-tenant host the callback has to be on the origin the browser is actually on, so no single
    /// stored value could be correct for every tenant sharing a connection.
    /// </para>
    /// </remarks>
    public const string CallbackPath = "/oidc/callback";

    /// <inheritdoc cref="CallbackPath"/>
    public static string CallbackUriFor(string issuer) => issuer.TrimEnd('/') + CallbackPath;

    /// <summary>
    /// Signing algorithms accepted on an upstream IdP's id_token. Asymmetric only — an HMAC algorithm
    /// here is the key-confusion shape, where the IdP's public key doubles as a shared secret the
    /// attacker also has, and the absence of any entry would permit `alg: none`.
    /// </summary>
    private static readonly string[] UpstreamIdTokenAlgorithms =
    [
        "RS256", "RS384", "RS512",
        "PS256", "PS384", "PS512",
        "ES256", "ES384", "ES512",
    ];

    // Browser-binding cookie for the federation state (F48d). Scoped to /oidc so it rides the login→callback
    // navigation only.
    private const string StateCookieName = "oidc_state";

    public static IEndpointRouteBuilder MapOidcEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/oidc/{connectionId}/login", LoginAsync).AllowAnonymous();
        app.MapGet(CallbackPath, CallbackAsync).AllowAnonymous();

        return app;
    }

    private static async Task<IResult> LoginAsync(
        HttpContext httpContext,
        string connectionId,
        string? returnUrl,
        string? loginHint,
        IOidcProviderStore oidcStore,
        OidcDiscoveryClient discoveryClient,
        Authagonal.Core.Services.IOidcStateStore stateStore,
        Authagonal.Core.Services.ITenantContext tenantContext,
        Authagonal.Core.Services.IRateLimiter rateLimiter,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var config = await oidcStore.GetAsync(connectionId, ct);
        if (config is null)
            return Results.NotFound(new { error = "not_found", error_description = $"OIDC connection '{connectionId}' not found" });

        // Anonymous, and each hit stores a state row, so it has a budget, keyed on the connection and the source.
        var loginPeer = Services.Cluster.InternalEndpointGuard.SourceQuotaKey(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"oidc-login|{connectionId}|{loginPeer}", 60, TimeSpan.FromMinutes(1), ct))
        {
            logger.LogWarning("OIDC login rate limit hit for connection {ConnectionId}", connectionId);
            return Results.StatusCode(429);
        }

        // Fetch discovery document. An upstream that cannot be reached is answered as the callback answers it; a
        // connection that is wrong itself is left to fail.
        OidcDiscoveryDocument discovery;
        try
        {
            discovery = await discoveryClient.GetDiscoveryAsync(config.MetadataLocation, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            logger.LogWarning(ex, "Failed to fetch OIDC discovery document for connection {ConnectionId}", connectionId);
            return RedirectWithError(SanitizeReturnUrl(returnUrl), "oidc_error", "Failed to fetch provider configuration");
        }

        // Generate PKCE parameters
        var stateBytes = RandomNumberGenerator.GetBytes(32);
        var state = Base64UrlEncode(stateBytes);

        var nonceBytes = RandomNumberGenerator.GetBytes(32);
        var nonce = Base64UrlEncode(nonceBytes);

        var codeVerifierBytes = RandomNumberGenerator.GetBytes(32);
        var codeVerifier = Base64UrlEncode(codeVerifierBytes);

        var codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

        // Store state (validate returnUrl to prevent open redirect)
        var effectiveReturnUrl = SanitizeReturnUrl(returnUrl);
        await stateStore.StoreAsync(state, connectionId, effectiveReturnUrl, codeVerifier, nonce, ct);

        // F48d: bind this attempt to the initiating browser. The callback requires a cookie matching the
        // state param, so an attacker can't run the federation for their own identity and deliver the
        // callback URL to a victim (login CSRF — the nonce binds the id_token to the state, not the
        // browser). SameSite=Lax survives the top-level GET redirect back from the IdP.
        httpContext.Response.Cookies.Append(StateCookieName, state, new CookieOptions
        {
            HttpOnly = true,
            // Same policy as the session cookie, not Request.IsHttps — see CookieSecurity.
            Secure = Services.CookieSecurity.Secure(httpContext),
            SameSite = SameSiteMode.Lax,
            Path = "/oidc",
            Expires = DateTimeOffset.UtcNow.AddMinutes(15),
        });

        // Build authorization URL
        var redirectUri = CallbackUriFor(tenantContext.Issuer);

        // Forward the originally-requested scopes from the downstream RP so the upstream
        // releases the same claim set. Scope rides in the /authorize URL preserved as
        // returnUrl when the host's auth middleware challenges the cookie scheme. If
        // returnUrl isn't an /authorize URL or has no scope, fall back to the OIDC baseline.
        var upstreamScope = ExtractScopeFromReturnUrl(effectiveReturnUrl)
            ?? "openid profile email";

        // Upstream-federated refresh: force offline_access on the hop so the upstream issues a refresh
        // token we can redeem to revalidate the session on each local refresh (Option A). Idempotent.
        if (config.RevalidateOnRefresh &&
            !upstreamScope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("offline_access"))
        {
            upstreamScope += " offline_access";
        }

        // '?' only when the endpoint has no query of its own. Several IdPs publish an
        // authorization_endpoint that already carries one (a tenant or policy parameter — Azure AD B2C
        // and PingFederate both do), and appending a second '?' produced a URL whose first real
        // parameter was swallowed into the previous value. The whole federation then failed with an
        // error from the upstream that named a parameter this server had sent correctly.
        var authorizeSeparator = discovery.AuthorizationEndpoint.Contains('?') ? '&' : '?';

        var authorizationUrl = $"{discovery.AuthorizationEndpoint}" +
            $"{authorizeSeparator}client_id={Uri.EscapeDataString(config.ClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&response_type=code" +
            $"&scope={Uri.EscapeDataString(upstreamScope)}" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&nonce={Uri.EscapeDataString(nonce)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256";

        // Straight-to-IdP prefill: the authorize endpoint appends &loginHint= for an SSO-domain email.
        // Forward it as the standard OIDC login_hint so the upstream can prefill its username field.
        if (!string.IsNullOrWhiteSpace(loginHint))
            authorizationUrl += $"&login_hint={Uri.EscapeDataString(loginHint)}";

        // prompt=login and max_age from the downstream /authorize request are always passed on.
        var demand = UpstreamAuthenticationDemand.From(effectiveReturnUrl);
        authorizationUrl = demand.AppendTo(authorizationUrl);

        // Whitelisted passthroughs from the downstream /authorize request to upstream.
        // Source order: returnUrl query first (canonical, since returnUrl IS the
        // original /authorize URL), then this endpoint's own query as a fallback so
        // ad-hoc callers can pass values directly. The whitelist is the OidcProviderConfig
        // contract — anything not on it is dropped.
        if (config.PassthroughParams.Count > 0)
        {
            var passthroughs = CollectPassthroughs(
                config.PassthroughParams, effectiveReturnUrl, httpContext.Request.Query);
            foreach (var (key, value) in passthroughs)
            {
                if (demand.Supplies(key)) continue;
                authorizationUrl += $"&{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
            }
        }

        logger.LogInformation("OIDC login initiated for connection {ConnectionId}, returnUrl={ReturnUrl}", connectionId, effectiveReturnUrl);

        return Results.Redirect(authorizationUrl);
    }

    private static async Task<IResult> CallbackAsync(
        HttpContext httpContext,
        IOidcProviderStore oidcStore,
        IUserStore userStore,
        IClientStore clientStore,
        IGrantStore grantStore,
        IMfaStore mfaStore,
        WebAuthnService webAuthnService,
        IEnumerable<IAuthHook> authHooks,
        OidcDiscoveryClient discoveryClient,
        Authagonal.Core.Services.IOidcStateStore stateStore,
        IHttpClientFactory httpClientFactory,
        ISecretProvider secretProvider,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IProvisioningOrchestrator provisioning,
        ISsoDomainStore ssoDomainStore,
        IOrganizationStore organizationStore,
        IOrganizationMembershipStore memberships,
        IConfiguration configuration,
        IOptions<AuthOptions> authOptions,
        SignInRuleService signInRules,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var query = httpContext.Request.Query;
        var code = query["code"].ToString();
        var state = query["state"].ToString();

        // Check for error from the IdP
        var idpError = query["error"].ToString();
        if (!string.IsNullOrEmpty(idpError))
        {
            var idpErrorDescription = query["error_description"].ToString();
            logger.LogWarning("OIDC IdP returned error: {Error} - {Description}", idpError, idpErrorDescription);

            var landing = $"/login?error=oidc_error&error_description={Uri.EscapeDataString(idpErrorDescription ?? idpError)}";
            if (await ReturnUrlOfRefusedSignInAsync(httpContext, stateStore, state, logger, ct) is { } refusedReturnUrl)
                landing += $"&returnUrl={Uri.EscapeDataString(refusedReturnUrl)}";
            return Results.Redirect(landing);
        }

        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
            return Results.BadRequest(new { error = "missing_parameters", error_description = "Missing code or state parameter" });

        // F48d: the state must match the browser-bound cookie set at /oidc/{id}/login (login-CSRF defense).
        // Checked before consuming state so a cross-browser callback can't burn a victim's pending state.
        httpContext.Response.Cookies.Delete(StateCookieName, new CookieOptions { Path = "/oidc" });
        if (!IsBoundToThisBrowser(httpContext, state))
        {
            logger.LogWarning("OIDC state cookie missing or mismatched — possible login CSRF");
            return Results.BadRequest(new { error = "invalid_state", error_description = "State binding validation failed" });
        }

        // Consume state
        var stateData = await stateStore.ConsumeAsync(state, ct);
        if (stateData is null)
        {
            logger.LogWarning("OIDC state not found or expired for state parameter");
            return Results.BadRequest(new { error = "invalid_state", error_description = "State parameter is invalid or expired" });
        }

        var returnUrl = stateData.ReturnUrl;

        // Load OIDC provider config
        var config = await oidcStore.GetAsync(stateData.ConnectionId, ct);
        if (config is null)
        {
            logger.LogWarning("OIDC connection {ConnectionId} not found during callback", stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "OIDC connection not found");
        }

        // Fetch discovery document
        OidcDiscoveryDocument discovery;
        try
        {
            discovery = await discoveryClient.GetDiscoveryAsync(config.MetadataLocation, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to fetch OIDC discovery document for connection {ConnectionId}", stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "Failed to fetch provider configuration");
        }

        // Exchange code for tokens. The same value the authorize leg sent, from the same helper — the
        // upstream compares them and rejects the exchange if they differ.
        var redirectUri = CallbackUriFor(tenantContext.Issuer);

        // Resolve the client secret (may be a Key Vault reference)
        var clientSecret = await secretProvider.ResolveAsync(config.ClientSecret, ct);

        string idToken;
        string? accessToken;
        string? upstreamRefreshToken;
        try
        {
            (idToken, accessToken, upstreamRefreshToken) = await ExchangeCodeForTokensAsync(
                httpClientFactory, discovery.TokenEndpoint, code, redirectUri,
                config.ClientId, clientSecret, stateData.CodeVerifier, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "OIDC token exchange failed for connection {ConnectionId}", stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "Token exchange failed");
        }

        // Validate id_token
        JsonWebTokenHandler tokenHandler = new();
        TokenValidationResult validationResult;
        try
        {
            var validationParameters = new TokenValidationParameters
            {
                ValidIssuer = discovery.Issuer,
                ValidAudience = config.ClientId,
                IssuerSigningKeys = discovery.SigningKeys,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(5),
                // Pin the signing algorithms to asymmetric ones. The keys already come from the upstream's
                // discovery document rather than from the token, which is what stops key substitution;
                // this closes the other half — `alg: none`, and the HS256 confusion where a token is
                // HMAC'd using the IdP's PUBLIC key as the shared secret. Both are refused by the
                // handler's defaults today, so this states the requirement rather than repairing a hole,
                // and keeps it true if those defaults ever move.
                ValidAlgorithms = UpstreamIdTokenAlgorithms,
            };

            validationResult = await tokenHandler.ValidateTokenAsync(idToken, validationParameters);

            // The upstream may be signing with a key published since the cached JWKS was read.
            if (validationResult.Exception is SecurityTokenSignatureKeyNotFoundException
                    or SecurityTokenInvalidSignatureException
                && await discoveryClient.TryRefetchAsync(config.MetadataLocation, discovery, ct) is { } refetched)
            {
                discovery = refetched;
                validationParameters.ValidIssuer = refetched.Issuer;
                validationParameters.IssuerSigningKeys = refetched.SigningKeys;
                validationResult = await tokenHandler.ValidateTokenAsync(idToken, validationParameters);
            }

            if (!validationResult.IsValid)
            {
                logger.LogWarning("OIDC id_token validation failed: {Error}", validationResult.Exception?.Message);
                return RedirectWithError(returnUrl, "oidc_error", "ID token validation failed");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "OIDC id_token validation threw for connection {ConnectionId}", stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "ID token validation failed");
        }

        // OIDC Core §3.1.3.7 steps 4-5 — the multi-audience case.
        //
        // ValidAudience = config.ClientId is satisfied by IdentityModel when ANY entry of a
        // multi-valued aud matches, so an id_token minted for this client AND others passed with no
        // further questions. The spec's answer is azp: when aud has more than one value azp MUST be
        // present, and wherever azp appears it MUST be this client. Without it, a token the upstream
        // IdP issued for a different relying party — one that merely also lists us — is accepted as
        // if it were issued to us.
        // Counting the audiences is fiddlier than it looks, and getting it wrong made this whole check
        // dead code once already. TokenValidationResult.Claims boxes a REPEATED claim into a
        // List<object>, which is not IEnumerable<string>; and a single aud arrives as a string, which
        // IS IEnumerable<char> but not IEnumerable<string>. So matching on IEnumerable<string> matched
        // neither shape, audiences was always 0 or 1, and the multi-audience branch below could never
        // run. String is tested first here precisely because a string is itself enumerable.
        var audiences = validationResult.Claims.TryGetValue("aud", out var audClaim) switch
        {
            true when audClaim is string => 1,
            true when audClaim is System.Collections.IEnumerable many => many.Cast<object>().Count(),
            true when audClaim is not null => 1,
            _ => 0,
        };
        var azp = Claim(validationResult.Claims, "azp");
        if (audiences > 1 && string.IsNullOrEmpty(azp))
        {
            logger.LogWarning("OIDC id_token has {Count} audiences but no azp for connection {ConnectionId}",
                audiences, stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "ID token validation failed");
        }
        if (!string.IsNullOrEmpty(azp) && !string.Equals(azp, config.ClientId, StringComparison.Ordinal))
        {
            logger.LogWarning("OIDC id_token azp does not match this client for connection {ConnectionId}",
                stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "ID token validation failed");
        }

        // Verify nonce — must be present and match the stored value
        var nonceClaim = Claim(validationResult.Claims, "nonce");
        if (string.IsNullOrEmpty(nonceClaim) ||
            !string.Equals(nonceClaim, stateData.Nonce, StringComparison.Ordinal))
        {
            logger.LogWarning("OIDC nonce missing or mismatch for connection {ConnectionId}", stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "Nonce validation failed");
        }

        // Refused before anything is created or linked for a sign-in that will not be completed.
        var statedAuthTime = ReadUnixSecondsClaim(validationResult.Claims, "auth_time");
        if (UpstreamAuthenticationDemand.SessionClaims(
                returnUrl, statedAuthTime, DateTimeOffset.UtcNow, config.AllowUnstatedAuthTime,
                statedUnreadable: statedAuthTime is null && validationResult.Claims.ContainsKey("auth_time")) is not { } authenticationClaims)
        {
            if (statedAuthTime is > 0)
                logger.LogWarning("OIDC auth_time is too old for the request on connection {ConnectionId}", stateData.ConnectionId);
            else
                logger.LogWarning(
                    "OIDC id_token states no auth_time, which the request needs, on connection {ConnectionId} (AllowUnstatedAuthTime is off)",
                    stateData.ConnectionId);
            return RedirectWithError(returnUrl, "login_required", UpstreamAuthenticationDemand.NotMetDescription);
        }

        // Extract claims from validated id_token
        var sub = Claim(validationResult.Claims, "sub");
        var email = ExtractEmail(validationResult.Claims);
        var emailVerified = validationResult.Claims.TryGetValue("email_verified", out var evClaim)
            && (evClaim is bool evBool ? evBool : bool.TryParse(evClaim?.ToString(), out var evParsed) && evParsed);
        var emailDenied = FederatedDomainTrust.IsExplicitlyUnverified(evClaim);
        var name = Claim(validationResult.Claims, "name");
        var givenName = Claim(validationResult.Claims, "given_name");
        var familyName = Claim(validationResult.Claims, "family_name");

        var tokenCarriedEmail = !string.IsNullOrEmpty(email);

        // If no email in id_token, try userinfo endpoint
        if (string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(accessToken) && !string.IsNullOrEmpty(discovery.UserinfoEndpoint))
        {
            try
            {
                var userinfoClaims = await FetchUserinfoAsync(httpClientFactory, discovery.UserinfoEndpoint, accessToken, ct);

                // OIDC Core 5.3.2 (F48b): the userinfo `sub` MUST match the id_token `sub`, else the
                // response may describe a DIFFERENT subject — ignore it rather than adopt its email.
                var userinfoSub = userinfoClaims.GetValueOrDefault("sub") as string;
                if (string.IsNullOrEmpty(userinfoSub) || !string.Equals(userinfoSub, sub, StringComparison.Ordinal))
                {
                    logger.LogWarning("OIDC userinfo sub mismatch for connection {ConnectionId}; ignoring userinfo response", stateData.ConnectionId);
                }
                else
                {
                    var userinfoEmail = ExtractEmailFromJson(userinfoClaims);
                    if (string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(userinfoEmail))
                    {
                        email = userinfoEmail;
                        emailVerified = userinfoClaims.TryGetValue("email_verified", out var uev)
                            && (uev is bool uevBool ? uevBool : bool.TryParse(uev?.ToString(), out var uevParsed) && uevParsed);
                        emailDenied |= FederatedDomainTrust.IsExplicitlyUnverified(uev);
                    }
                    name ??= userinfoClaims.GetValueOrDefault("name") as string;
                    givenName ??= userinfoClaims.GetValueOrDefault("given_name") as string;
                    familyName ??= userinfoClaims.GetValueOrDefault("family_name") as string;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to fetch userinfo for connection {ConnectionId}", stateData.ConnectionId);
            }
        }

        if (string.IsNullOrEmpty(email))
        {
            logger.LogWarning("No email found in OIDC claims for connection {ConnectionId}", stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "No email address found in identity token");
        }

        if (string.IsNullOrEmpty(sub))
        {
            logger.LogWarning("No sub claim found in OIDC id_token for connection {ConnectionId}", stateData.ConnectionId);
            return RedirectWithError(returnUrl, "oidc_error", "No subject identifier found in identity token");
        }

        email = email.ToLowerInvariant();

        // Whether the provider disowns the address: the token's word, and, where the token named the address and said
        // nothing of email_verified, userinfo's. An address the token did not carry has had userinfo read for it above.
        // Asked at most once, and only by a sign-in about to adopt an account or to record its address.
        var userinfoAsked = false;
        var userinfoHasAWord = tokenCarriedEmail && !validationResult.Claims.ContainsKey("email_verified")
            && !string.IsNullOrEmpty(accessToken) && !string.IsNullOrEmpty(discovery.UserinfoEndpoint);
        var disowned = httpContext.RequestServices.GetRequiredService<DisownedAddresses>();
        var thisSignIn = new DisownedAddresses.SignIn(
            tenantContext.TenantId, tenantContext.Env, stateData.ConnectionId, sub, email);
        async Task<bool> EmailDisownedAsync()
        {
            if (!emailDenied && !userinfoAsked && userinfoHasAWord)
            {
                userinfoAsked = true;
                emailDenied = await UserinfoDisownsEmailAsync(
                    httpClientFactory, discovery.UserinfoEndpoint!, accessToken!, sub, email,
                    stateData.ConnectionId, logger, ct);
                if (emailDenied)
                    disowned.Remember(thisSignIn);
            }

            return emailDenied;
        }

        // Derive first/last name from "name" if given_name/family_name are not present
        if (string.IsNullOrEmpty(givenName) && !string.IsNullOrEmpty(name))
        {
            var parts = name.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            givenName = parts.Length > 0 ? parts[0] : null;
            familyName ??= parts.Length > 1 ? parts[1] : null;
        }

        // Enforce the connection's allowed email domains (when configured): a connection may only
        // assert identities within its own domain(s). AllowedDomains is also the admin's explicit vouch
        // that this IdP owns the domain — required (F36) before attaching to a PRE-EXISTING local account.
        var emailDomain = email.Contains('@') ? email[(email.LastIndexOf('@') + 1)..] : "";
        var domainAllowed = config.AllowedDomains is { Count: > 0 } &&
            config.AllowedDomains.Any(d => string.Equals(d, emailDomain, StringComparison.OrdinalIgnoreCase));
        if (config.AllowedDomains is { Count: > 0 } && !domainAllowed)
        {
            logger.LogWarning("OIDC email domain '{Domain}' not permitted for connection {ConnectionId}", emailDomain, stateData.ConnectionId);
            return RedirectWithError(returnUrl, "access_denied", "Your email domain is not permitted for this connection.");
        }

        // Resolve a returning user by their STABLE federated identity (provider + subject) — never by
        // email alone, which an upstream could spoof.
        var provider = $"oidc:{stateData.ConnectionId}";
        var providerKey = sub;
        // Once more from here where another sign-in takes the address while this one is creating its account.
        var lookedAgain = false;
    LookUp:
        var existingLogin = await userStore.FindLoginAsync(provider, providerKey, ct);
        var user = existingLogin is not null ? await userStore.GetAsync(existingLogin.UserId, ct) : null;
        // Set only when this request creates the account, so a failed link can take it back.
        var createdUser = false;

        // The organisation sign-in rule (D-7): this connection, and the tenant and hosted domain its token names
        // for a connection the rule pins (D-3). Against the stored user's address when the federated identity is
        // already linked, else the upstream's — which is also the address an account adopted below is found
        // by. Here, before adoption rewrites any binding and before a just-in-time user is created, so a refused
        // sign-in leaves nothing behind; answered by redirect, as this callback's other refusals are.
        var signInRule = await signInRules.EvaluateConnectionAsync(
            user?.Email ?? email, stateData.ConnectionId, config.OrganizationId,
            tenantId: Claim(validationResult.Claims, "tid"),
            hostedDomain: Claim(validationResult.Claims, "hd"),
            ct: ct);
        if (!signInRule.IsAllowed)
        {
            logger.LogInformation(
                "OIDC sign-in through connection {ConnectionId} refused by the sign-in rule of organisation {OrganizationId} ({Error})",
                stateData.ConnectionId, signInRule.Rule?.OrganizationId, signInRule.Error);
            return RedirectWithError(returnUrl, signInRule.Error!, signInRule.ErrorDescription!);
        }

        var accountAdoption = new FederatedAccountAdoption(
            "OIDC", stateData.ConnectionId, config.OrganizationId, provider, config.AllowedDomains, domainAllowed,
            linksByAddress: config.EffectiveAutoLinkExistingByEmail, email, emailDomain, EmailDisownedAsync,
            userStore, organizationStore, memberships, ssoDomainStore, signInRules, grantStore,
            httpContext.RequestServices.GetService<IRevokedTokenStore>(), logger);

        // A directory changed this account's address and nobody has proven the new one: a login from before opens the
        // account only by proving it. A deactivated account is answered as one, below.
        if (user is { IsActive: true } && MovedAddress.IsMarked(user))
        {
            var (opened, error, description) = await accountAdoption.OpenMovedAsync(user, "oidc_error", ct);
            if (opened is null)
                return RedirectWithError(returnUrl, error!, description!);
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
                    ? RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined))
                    : RedirectWithError(returnUrl, "access_denied", refusal);
            }
            await accountAdoption.EvictAsync(decided, ct);

            user = existingByEmail;
            adoption = decided.Adoption;
            startsAfresh = FederatedAdoptionReset.StartsAfresh(existingByEmail);
        }

        if (user is null)
        {
            // Whitelisted authorize-request params (e.g. an org invite's acceptKind/acceptToken) that ride
            // the return URL, captured to carry the downstream provisioning context onto the JIT user.
            // User-supplied — the downstream provisioner is the gate on the VALUES; only whitelisted keys
            // are kept. Side-effect-free, so it's safe to compute before the gate decision below.
            var provisioningAttributes = config.ProvisioningAttributeParams.Count > 0
                ? CollectPassthroughs(config.ProvisioningAttributeParams, stateData.ReturnUrl, httpContext.Request.Query).ToList()
                : [];

            // Shared JIT gate (see FederationJitPolicy — same decision as the SAML path).
            switch (FederationJitPolicy.Evaluate(config.JitProvisioningEnabled, config.ProvisioningAttributeParams.Count, provisioningAttributes.Count, config.AllowUninvitedJit))
            {
                case FederationJitPolicy.Decision.RejectJitDisabled:
                    logger.LogInformation("JIT provisioning disabled for OIDC connection {ConnectionId}, rejecting unknown user {Email}", stateData.ConnectionId, email);
                    return RedirectWithError(returnUrl, "access_denied", "User not found. Contact your administrator to be provisioned.");
                case FederationJitPolicy.Decision.RejectInviteRequired:
                    logger.LogInformation("JIT rejected for OIDC connection {ConnectionId}: no provisioning context on the request for unknown user {Email}", stateData.ConnectionId, email);
                    return RedirectWithError(returnUrl, "access_denied", "This login requires an invitation. Contact your administrator.");
            }

            // An upstream that will not vouch for the address must not mint an account bearing it. This stops
            // a MISCONFIGURED upstream, and nothing more: `email_verified` is a claim chosen by whoever
            // operates the OP, so an attacker who configured the connection simply sets it true.
            //
            // It was previously described here as closing nOAuth-shaped takeover by squatting. It does not,
            // and neither does the domain-routing check below — at squat time the victim domain has not
            // onboarded, so it has no row and the check passes. What closes the takeover is that adoption no
            // longer inherits another connection's login binding; see FederationAdoptionPolicy.
            // The token's denial stands too where it named no address and userinfo, which supplied one, says it is verified.
            if (!emailVerified || emailDenied)
            {
                logger.LogWarning(
                    "JIT rejected for OIDC connection {ConnectionId}: upstream did not verify email {Email}",
                    stateData.ConnectionId, email);
                return RedirectWithError(returnUrl, "access_denied",
                    "Your identity provider did not verify this email address. Contact your administrator.");
            }

            // And the domain must not already belong to a DIFFERENT connection. Otherwise a permissive
            // connection can squat addresses in a domain another connection is the authority for.
            var jitEmailDomain = email.Split('@').Last().ToLowerInvariant();
            var domainOwner = await FederatedDomainTrust.RouteOfAsync(ssoDomainStore, jitEmailDomain, ct);
            if (domainOwner is not null && !string.Equals(domainOwner.ConnectionId, stateData.ConnectionId, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "JIT rejected: domain {Domain} is routed to connection {Owner}, not {ConnectionId}",
                    jitEmailDomain, domainOwner.ConnectionId, stateData.ConnectionId);
                return RedirectWithError(returnUrl, "access_denied",
                    "This email domain is managed by a different identity provider. Contact your administrator.");
            }

            var standing = await FederatedDomainTrust.EvaluateAsync(
                organizationStore, config.OrganizationId, config.AllowedDomains, jitEmailDomain, logger, ct);
            if (standing == FederatedDomainTrust.Standing.Refused)
            {
                logger.LogWarning("JIT rejected for OIDC connection {ConnectionId}: domain {Domain} is verified by another organization", stateData.ConnectionId, jitEmailDomain);
                return RedirectWithError(returnUrl, "access_denied", "Your email domain is not permitted for this connection.");
            }

            user = new AuthUser
            {
                // Trusted first-party connections (e.g. bullclip's guest-link provider) adopt the
                // upstream subject as the local user id so the downstream RP's own user id survives.
                Id = config.EffectiveUseUpstreamSubjectAsUserId ? providerKey : Guid.NewGuid().ToString("N"),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = emailVerified && standing == FederatedDomainTrust.Standing.Vouches,
                FirstName = givenName,
                LastName = familyName,
                CreatedAt = DateTimeOffset.UtcNow,
                LockoutEnabled = true,
                SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            };

            foreach (var kv in provisioningAttributes.Where(a => !OwnMarks.Is(a.Key)))
                user.CustomAttributes[kv.Key] = kv.Value;

            // Uninvited SSO auto-provision: tag the user with the connection they federated through so the
            // downstream provisioner can place them in that tenant rather than creating a new one. Only when
            // there was no invite context. Mirrors the SAML path.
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
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (await userStore.FindByEmailAsync(email, ct) is null)
                {
                    // Under the upstream subject, another first sign-in of this person writes the same id, and its
                    // account is there a moment before its address is. There is nothing yet to look at again.
                    if (!config.EffectiveUseUpstreamSubjectAsUserId || await userStore.GetAsync(user.Id, ct) is null)
                        throw;
                    // The create can also have failed of something else that leaves the id held, so the failure is
                    // logged with it.
                    logger.LogWarning(ex,
                        "OIDC sign-in for {Email} on connection {ConnectionId} found the id taken and the address not yet while creating the account",
                        email, stateData.ConnectionId);
                    return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
                }
                if (lookedAgain)
                    return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
                logger.LogInformation(
                    "OIDC sign-in for {Email} found the address taken while creating the account; looking again", email);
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
                logger.LogWarning(ex, "Provisioning rejected OIDC SSO user {Email}", email);
                return Results.BadRequest(new { error = "provisioning_rejected", message = ex.Message });
            }

            logger.LogInformation("Created new user {UserId} ({Email}) via OIDC SSO", user.Id, email);
            await authHooks.RunOnUserCreatedAsync(user.Id, email, "oidc", ct);
        }
        else
        {
            // Update name fields if they were empty and we now have them
            bool FillNames(AuthUser account)
            {
                var filled = false;
                if (string.IsNullOrEmpty(account.FirstName) && !string.IsNullOrEmpty(givenName))
                {
                    account.FirstName = givenName;
                    filled = true;
                }
                if (string.IsNullOrEmpty(account.LastName) && !string.IsNullOrEmpty(familyName))
                {
                    account.LastName = familyName;
                    filled = true;
                }
                if (filled)
                    account.UpdatedAt = DateTimeOffset.UtcNow;
                return filled;
            }

            if ((string.IsNullOrEmpty(user.FirstName) && !string.IsNullOrEmpty(givenName))
                || (string.IsNullOrEmpty(user.LastName) && !string.IsNullOrEmpty(familyName)))
            {
                var (outcome, current) = await FederatedSignInWrite.ApplyAsync(userStore, user, FillNames, ct);
                if (current is null)
                {
                    // This is a browser navigation, so it goes back with an error rather than on to the
                    // middleware's JSON.
                    logger.LogWarning("OIDC login for user {UserId} stopped while its name was being written: {Outcome}", user.Id, outcome);
                    return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(outcome));
                }
                user = current;
            }
        }

        // Check if account is active
        if (!user.IsActive)
        {
            logger.LogWarning("OIDC login denied for deactivated user {UserId} ({Email})", user.Id, email);
            return RedirectWithError(returnUrl, "account_disabled", "Account has been deactivated.");
        }

        // Before the link below, so a removal that fails leaves the account unadopted.
        if (startsAfresh)
        {
            // Confirmed since that was decided, as the name write found: whoever confirmed the address may have just
            // set the password, so nothing is removed or linked, and the next sign-in is judged on the account as it is.
            if (!FederatedAdoptionReset.StartsAfresh(user))
            {
                logger.LogWarning("OIDC login for user {UserId} stopped: its address was confirmed while signing in", user.Id);
                return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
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
                logger.LogWarning("OIDC login for user {UserId} stopped while the account was being adopted: {Outcome}", user.Id, outcome);
                return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(outcome));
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
                    logger.LogWarning("OIDC login for user {UserId} stopped while the account was being adopted: {Outcome}", user.Id, outcome);
                    return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(outcome));
                }
                user = current;
            }
            // Deactivated since the check above: adopting the account reads it again.
            if (!user.IsActive)
            {
                logger.LogWarning("OIDC login denied for deactivated user {UserId}", user.Id);
                return RedirectWithError(returnUrl, "account_disabled", "Account has been deactivated.");
            }
        }
        // A later sign-in through such a provider accepts too, where it asserts the address the account has and no
        // acceptance is on record for that address. It asks of the address what adoption asks.
        else if (!createdUser && !emailDenied && !UserInviteOperations.HasAccepted(user)
            && string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)
            && UserInviteOperations.HasRoomToNoteAccepted(user, logger)
            // Where this request has just adopted the account, that decision answers, without a second listing.
            && (adoption != FederatedDomainTrust.Adoption.Refused
                ? adoption == FederatedDomainTrust.Adoption.Trusted
                // Disowned within the hour: nothing to list the organizations for. Unless this request has
                // userinfo's answer.
                : !(userinfoHasAWord && !userinfoAsked && disowned.Holds(thisSignIn))
                    && await FederatedDomainTrust.MayRecordLaterSignInAsync(
                        signInRules, organizationStore, ssoDomainStore, stateData.ConnectionId,
                        config.OrganizationId, config.AllowedDomains, emailDomain, logger, ct))
            && !await EmailDisownedAsync())
        {
            var (outcome, current) = await FederatedSignInWrite.NoteAcceptedAsync(userStore, user, email, logger, ct);
            if (current is null)
            {
                logger.LogWarning("OIDC login for user {UserId} stopped while its acceptance was being written: {Outcome}", user.Id, outcome);
                return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(outcome));
            }
            user = current;
        }

        // What an account read again is refused with, where it was deleted, switched off or moved to another address
        // since this request found it.
        async Task<IResult?> RefusedAsync(AuthUser? stored)
        {
            if (stored is null)
            {
                logger.LogWarning("OIDC login for user {UserId} stopped: the account was deleted meanwhile", user.Id);
                return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.NotFound));
            }
            if (!stored.IsActive)
            {
                logger.LogWarning("OIDC login denied for deactivated user {UserId}", user.Id);
                return RedirectWithError(returnUrl, "account_disabled", "Account has been deactivated.");
            }
            // Moved to another address since it was read above: this sign-in proved nothing of that one.
            if (MovedAddress.IsMarked(stored))
            {
                logger.LogWarning("OIDC login for user {UserId} stopped: its address was changed meanwhile", user.Id);
                var (refusalCode, refusalMessage) = await MovedAddress.RefusalAsync(
                    stored, MovedAddress.CompanyLoginMessage, ssoDomainStore, signInRules, ct);
                return RedirectWithError(returnUrl, refusalCode, refusalMessage);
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
                    user, login, "oidc", userStore, provisioning, authHooks, httpContext.RequestServices, logger);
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
                logger.LogWarning("OIDC login for user {UserId} stopped: its address was changed meanwhile", user.Id);
                return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
            }
        }
        // Somebody new proving the address of an account a directory moved takes this login off it, and replaces the
        // security stamp once it is off. Found still there after the last read of the account above, the login is
        // taken off later, and the stamp replaced later than the one this session is given.
        else if ((await userStore.FindLoginAsync(provider, providerKey, ct))?.UserId != user.Id)
        {
            logger.LogWarning("OIDC login for user {UserId} stopped: the login was taken off the account meanwhile", user.Id);
            return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
        }

        // F42: federation proves the FIRST factor only. If the user's effective policy requires MFA (they
        // are enrolled, or the client mandates it), route through the local MFA challenge/setup instead of
        // signing a fully-authenticated session — otherwise a bare federated login silently satisfies a
        // tenant's MFA requirement. When MFA is neither enrolled nor required, federation stands alone.
        // Per-connection override: the tenant may trust the IdP's own MFA as the second factor,
        // in which case the local challenge is skipped and federation signs in mfa-authenticated.
        // The sid and every federation binding are settled HERE, above the MFA decision, because the MFA
        // branch returns a redirect and the session is then established by /api/auth/mfa/verify. They used to
        // be built below this point, so parking on a challenge discarded all of them — and the sid in
        // particular, which the upstream refresh token is stored under. See PendingFederatedSession.
        var sessionId = Guid.NewGuid().ToString("N");
        var federationClaims = new List<Claim>();

        // If the connection configures a session-cap claim, carry the upstream value through as
        // "session_max_exp" (Unix seconds). AuthorizeEndpoint reads this and persists it onto
        // the auth code so refresh tokens cannot outlive the federated session.
        DateTimeOffset? idpSessionBound = null;
        if (!string.IsNullOrWhiteSpace(config.SessionExpClaim))
        {
            var sessionExp = ReadUnixSecondsClaim(validationResult.Claims, config.SessionExpClaim);
            if (sessionExp is { } exp)
            {
                federationClaims.Add(new Claim("session_max_exp", exp.ToString()));
                idpSessionBound = DateTimeOffset.FromUnixTimeSeconds(exp);
            }
            else
            {
                logger.LogWarning(
                    "OIDC connection {ConnectionId} configured SessionExpClaim '{Claim}' but claim was missing or unparseable",
                    stateData.ConnectionId, config.SessionExpClaim);
            }
        }

        // Upstream-federated refresh (Option A): carry the upstream refresh token on the cookie so the
        // FIRST /connect/authorize can lift it onto the subject and persist it into the refresh grant
        // (same callback→authorize carrier the session_max_exp / federated:* claims use — no refresh
        // grant exists yet at this callback). NEVER emitted into a token: the resolver copies it to a
        // non-emitted OidcSubject field, and it's redeemed server-to-server on refresh. The cookie is
        // encrypted + httpOnly. Only when the connection opts in AND the upstream actually issued one.
        // Which connection authenticated this session, unconditionally — not only when the upstream
        // refresh token rides along. It is how the session says which IdP owns it, which an org-scoped
        // connection makes load-bearing, and it costs one short claim. Everything that consumes it is
        // additionally guarded on the refresh token actually being present.
        federationClaims.Add(new Claim("upstream_connection_id", stateData.ConnectionId));

        // How this session signed in (D-5): the connection. On the federation claims so the MFA verify or
        // enrolment that may finish this sign-in carries it too (CookieSignInHelper.PendingSignInMethod). Not
        // `federated:`-prefixed, so it never reaches a token.
        federationClaims.Add(new Claim(CookieSignInHelper.SignInMethodClaim, SignInRuleService.ConnectionMethod(stateData.ConnectionId)));

        // An ORG-SCOPED connection binds this session to its organisation and makes the user a member of
        // it. On the federation claims so it survives the MFA park/resume path, where the resumed sign-in
        // mints org_id from exactly this claim.
        if (!string.IsNullOrWhiteSpace(config.OrganizationId))
        {
            // The binding accepts the organisation's invitation and may activate the membership, so the account is
            // asked for once more: a sign-in refused for a deactivation or a change of address does neither.
            var stored = await userStore.GetAsync(user.Id, ct);
            if (await RefusedAsync(stored) is { } refused)
                return refused;

            var (organizationClaim, takeBackBinding) = await FederatedOrganizationBinding.BindUndoablyAsync(
                organizationStore, memberships, userStore, config.OrganizationId, stored!, stateData.ConnectionId, logger,
                httpContext.RequestServices.GetService<OrganizationGroupRoles>(), ct);

            // And once more after it, for what landed while it was writing: the membership goes back as it was.
            var bound = await userStore.GetAsync(user.Id, ct);
            var refusedSince = await RefusedAsync(bound);
            if (refusedSince is null && !string.Equals(bound!.NormalizedEmail, stored!.NormalizedEmail, StringComparison.Ordinal))
            {
                logger.LogWarning("OIDC login for user {UserId} stopped: its address was changed meanwhile", user.Id);
                refusedSince = RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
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
                    logger.LogWarning("OIDC login denied for deactivated user {UserId}", user.Id);
                    await takeBackBinding();
                    await FederatedOrganizationBinding.TakeBackRestoredTagAsync(
                        organizationStore, memberships, userStore, config.OrganizationId, bound!, logger);
                    return RedirectWithError(returnUrl, "account_disabled", "Account has been deactivated.");
                }
                // Replaced since the login was found on the account: the session would carry the stamp of whoever
                // the account is for now.
                if (!AuthEndpoints.SameStamp(user.SecurityStamp, stampThen))
                {
                    logger.LogWarning("OIDC login for user {UserId} stopped: the account's sessions were ended meanwhile", user.Id);
                    await takeBackBinding();
                    await FederatedOrganizationBinding.TakeBackRestoredTagAsync(
                        organizationStore, memberships, userStore, config.OrganizationId, bound!, logger);
                    return RedirectWithError(returnUrl, "oidc_error", FederatedSignInWrite.Stopped(AccountWriteOutcome.Declined));
                }
            }
        }

        if (config.RevalidateOnRefresh && !string.IsNullOrEmpty(upstreamRefreshToken))
        {
            federationClaims.Add(new Claim("upstream_refresh_token", upstreamRefreshToken));

            // Seed the durable per-(user, connection, sid) store — the authoritative rotating copy every RP
            // grant reads and rotates, instead of each grant pinning this login-time cookie copy (which dies
            // once the upstream one-time-rotates it). No store registered (host without an Azure/AWS provider)
            // → the cookie copy is the fallback. Bounded by the absolute 7-day session cap.
            //
            // Seeded under the sid settled above, which the MFA sign-in now reuses — it used to mint a fresh
            // one, leaving this record unreachable for every federated user who had MFA.
            var upstreamTokenStore = httpContext.RequestServices.GetService<IUpstreamRefreshTokenStore>();
            if (upstreamTokenStore is not null)
                await upstreamTokenStore.SetAsync(user.Id, stateData.ConnectionId, sessionId, upstreamRefreshToken,
                    DateTimeOffset.UtcNow.AddDays(7), ct);
        }

        // Federation claim flow-through: every non-protocol upstream id_token claim
        // rides through as `federated:<name>` on the cookie, so when this user later
        // hits /connect/authorize the resolver can promote them into OidcSubject.CustomAttributes
        // and ProtocolTokenService's scope-gated emission re-releases them on Authagonal-issued
        // tokens. Scope is the only switch — no per-connection allowlist.
        foreach (var (claimName, claimValue) in validationResult.Claims)
        {
            if (FederationProtocolReservedClaims.Contains(claimName))
                continue;
            var stringValue = ConvertClaimValueToString(claimValue);
            if (stringValue is null)
                continue;
            federationClaims.Add(new Claim($"federated:{claimName}", stringValue));
        }

        var loginAppBase = configuration["LoginAppUrl"] ?? "/login";
        // When the upstream authenticated the user (auth_time). In this list so it survives the MFA step too.
        federationClaims.AddRange(authenticationClaims);

        if (config.ChallengeMfaAfterLogin)
        {
            var mfaRedirect = await FederatedMfaFlow.MaybeChallengeAsync(
                user,
                httpContext, returnUrl, loginAppBase, clientStore, mfaStore, webAuthnService, authHooks, authOptions.Value, logger, ct,
                grantStore, federationClaims, idpSessionBound, sessionId);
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
            new("sid", sessionId),
            // Federation satisfies the local MFA requirement — the upstream IdP owns authentication.
            new(CookieSignInHelper.MfaAuthenticatedClaim, "true")
        };

        // The connection's organisation OVERRIDES the account's own tag — see the SAML twin.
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
        await authHooks.RunOnUserAuthenticatedAsync(user.Id, email, "oidc", ct: ct);

        // The cookie itself expires no later than the IdP's stated bound. `idpSessionBound` is computed
        // above, emitted onto the principal as `session_max_exp`, and carried into the MFA branch as
        // `cookieExpires` — and on this fall-through path it was used for NOTHING: SignInAsync was called with
        // no AuthenticationProperties at all, so no ExpiresUtc and no IsPersistent.
        //
        // The cookie then lived on its own 48-hour sliding schedule, bounded only by the 7-day absolute cap, so
        // a user who federated in at 10:00 under an upstream session ending at 11:00 was still authenticated at
        // /api/auth/session, /api/auth/profile and the authorize endpoint hours after that session ended. Both
        // siblings apply it — SamlEndpoints ("The cookie itself expires no later than the IdP's stated bound")
        // and CookieSignInHelper — so this was the one of three that did not.
        var signInProperties = new AuthenticationProperties();
        if (idpSessionBound is { } cookieBound && cookieBound < DateTimeOffset.UtcNow.AddDays(30))
        {
            signInProperties.ExpiresUtc = cookieBound;
            signInProperties.IsPersistent = true;
        }

        CookieSignInHelper.MarkCompletedLogin(signInProperties);
        await httpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme, principal, signInProperties);

        logger.LogInformation("User {UserId} ({Email}) signed in via OIDC connection {ConnectionId}",
            user.Id, email, stateData.ConnectionId);

        return Results.Redirect(returnUrl);
    }

    private static async Task<(string IdToken, string? AccessToken, string? RefreshToken)> ExchangeCodeForTokensAsync(
        IHttpClientFactory httpClientFactory,
        string tokenEndpoint,
        string code,
        string redirectUri,
        string clientId,
        string clientSecret,
        string codeVerifier,
        CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("OidcDiscovery");

        var requestBody = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["code_verifier"] = codeVerifier
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(requestBody)
        };

        using var response = await client.SendAsync(request, ct);

        var responseBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Token exchange failed with status {response.StatusCode}: {responseBody}");
        }

        using var tokenDoc = JsonDocument.Parse(responseBody);
        var root = tokenDoc.RootElement;

        var idToken = root.GetProperty("id_token").GetString()
            ?? throw new InvalidOperationException("Token response missing id_token");

        string? accessToken = null;
        if (root.TryGetProperty("access_token", out var accessTokenElement))
            accessToken = accessTokenElement.GetString();

        string? refreshToken = null;
        if (root.TryGetProperty("refresh_token", out var refreshTokenElement))
            refreshToken = refreshTokenElement.GetString();

        return (idToken, accessToken, refreshToken);
    }

    private static async Task<Dictionary<string, object?>> FetchUserinfoAsync(
        IHttpClientFactory httpClientFactory,
        string userinfoEndpoint,
        string accessToken,
        CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("OidcDiscovery");

        using var request = new HttpRequestMessage(HttpMethod.Get, userinfoEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);

        var claims = new Dictionary<string, object?>();
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            claims[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => prop.Value.GetDouble(),
                _ => prop.Value.GetRawText()
            };
        }

        return claims;
    }

    /// <summary>
    /// True when userinfo answers for this subject and says <c>email_verified: false</c> of
    /// <paramref name="email"/>. Anything else, a failed fetch included, is no claim.
    /// </summary>
    private static async Task<bool> UserinfoDisownsEmailAsync(
        IHttpClientFactory httpClientFactory,
        string userinfoEndpoint,
        string accessToken,
        string subject,
        string email,
        string connectionId,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            var claims = await FetchUserinfoAsync(httpClientFactory, userinfoEndpoint, accessToken, ct);

            // OIDC Core 5.3.2 (F48b), as where userinfo supplies the address.
            var userinfoSub = claims.GetValueOrDefault("sub") as string;
            if (string.IsNullOrEmpty(userinfoSub) || !string.Equals(userinfoSub, subject, StringComparison.Ordinal))
            {
                logger.LogWarning("OIDC userinfo sub mismatch for connection {ConnectionId}; ignoring userinfo response", connectionId);
                return false;
            }

            // What it says of a different address says nothing about this one.
            var userinfoEmail = ExtractEmailFromJson(claims);
            if (!string.IsNullOrEmpty(userinfoEmail) && !string.Equals(userinfoEmail, email, StringComparison.OrdinalIgnoreCase))
                return false;

            return FederatedDomainTrust.IsExplicitlyUnverified(claims.GetValueOrDefault("email_verified"));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch userinfo for connection {ConnectionId}", connectionId);
            return false;
        }
    }

    private static string? Claim(IDictionary<string, object> claims, string key)
        => claims.TryGetValue(key, out var v) ? v as string : null;

    private static object? ClaimObj(IDictionary<string, object> claims, string key)
        => claims.TryGetValue(key, out var v) ? v : null;

    /// <summary>
    /// Read a numeric (or numeric-string) claim as Unix seconds. Returns null when absent or
    /// unparseable — JsonWebTokenHandler may surface a numeric JSON claim as long/int/string
    /// depending on its parse path, so accept each shape.
    /// </summary>
    private static long? ReadUnixSecondsClaim(IDictionary<string, object> claims, string key)
    {
        if (!claims.TryGetValue(key, out var raw) || raw is null)
            return null;

        return raw switch
        {
            long l => l,
            int i => i,
            double d => Seconds(d),
            decimal m => Seconds((double)m),
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => Seconds(parsed),
            _ => null
        };

        // Whole seconds, rounded down, and kept to what DateTimeOffset can hold. "NaN" and "Infinity" parse
        // as doubles and are not times.
        static long? Seconds(double value) => double.IsFinite(value)
            ? (long)Math.Clamp(
                Math.Floor(value),
                DateTimeOffset.MinValue.ToUnixTimeSeconds(),
                DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            : null;
    }

    private static string? ExtractEmail(IDictionary<string, object> claims)
    {
        if (Claim(claims, "email") is { Length: > 0 } email)
            return email;

        if (ClaimObj(claims, "emails") is string emailsStr)
        {
            try
            {
                using var doc = JsonDocument.Parse(emailsStr);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    return doc.RootElement[0].GetString();
            }
            catch
            {
                return emailsStr;
            }
        }

        if (ClaimObj(claims, "emails") is JsonElement emailsElement)
        {
            if (emailsElement.ValueKind == JsonValueKind.Array && emailsElement.GetArrayLength() > 0)
                return emailsElement[0].GetString();
            if (emailsElement.ValueKind == JsonValueKind.String)
                return emailsElement.GetString();
        }

        return null;
    }

    private static string? ExtractEmailFromJson(Dictionary<string, object?> claims)
    {
        if (claims.TryGetValue("email", out var emailObj) && emailObj is string email && email.Length > 0)
            return email;

        if (claims.TryGetValue("emails", out var emailsObj) && emailsObj is string emailsStr)
        {
            try
            {
                using var doc = JsonDocument.Parse(emailsStr);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    return doc.RootElement[0].GetString();
            }
            catch
            {
                return emailsStr;
            }
        }

        return null;
    }

    /// <summary>True when <paramref name="state"/> is the one the browser's cookie holds, set as its sign-in left.</summary>
    private static bool IsBoundToThisBrowser(HttpContext httpContext, string state)
    {
        var boundState = httpContext.Request.Cookies[StateCookieName];
        return !string.IsNullOrEmpty(boundState)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(boundState), Encoding.UTF8.GetBytes(state));
    }

    /// <summary>
    /// The returnUrl of a sign-in its provider answered with an error, so a person who cancelled there is still
    /// signing in to the app they came from. Reads the state and leaves it and the cookie as they were: pressing
    /// Back to the provider and completing there finishes the same sign-in. Null when the state is not this
    /// browser's, when the sign-in began with no returnUrl, and on a host with no branding sets.
    /// </summary>
    private static async Task<string?> ReturnUrlOfRefusedSignInAsync(
        HttpContext httpContext, Authagonal.Core.Services.IOidcStateStore stateStore, string state, ILogger logger,
        CancellationToken ct)
    {
        var brandingSets = httpContext.RequestServices.GetService<Authagonal.Core.Stores.IBrandingSetStore>();
        if (brandingSets is null || string.IsNullOrEmpty(state) || !IsBoundToThisBrowser(httpContext, state))
            return null;

        try
        {
            if ((await brandingSets.ListAsync(ct)).Count == 0)
                return null;

            var returnUrl = (await stateStore.PeekAsync(state, ct))?.ReturnUrl;
            return returnUrl == NoReturnUrl ? null : returnUrl;
        }
        catch (Exception ex)
        {
            // The person is owed the provider's error whether or not the stores can be read.
            logger.LogWarning(ex, "A sign-in its OIDC provider refused could not be read back; landing without its returnUrl");
            return null;
        }
    }

    /// <summary>Where a sign-in that named nowhere to return to ends up.</summary>
    private const string NoReturnUrl = "/login";

    /// <summary>See <see cref="Authagonal.Core.Services.LocalRedirect"/> — one shared implementation, and it
    /// rejects the control characters that defeated every local copy of this check.</summary>
    private static string SanitizeReturnUrl(string? url)
        => Authagonal.Core.Services.LocalRedirect.Sanitize(url, NoReturnUrl);

    /// <summary>
    /// True when a discovery fetch failed because the upstream could not be reached or did not answer properly,
    /// rather than because of what the connection is configured with.
    /// </summary>
    private static bool IsUpstreamFailure(Exception ex) => ex switch
    {
        HttpRequestException http => http.StatusCode is null or >= System.Net.HttpStatusCode.InternalServerError
            or System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests,
        OperationCanceledException or IOException or JsonException => true,
        // A failure remembered from moments ago carries the original.
        InvalidOperationException { InnerException: { } inner } => IsUpstreamFailure(inner),
        _ => false,
    };

    private static IResult RedirectWithError(string returnUrl, string error, string description)
        => Results.Redirect(ReturnUrlError.Append(returnUrl, error, description));

    /// <summary>
    /// Claim names we never propagate as federation claims because they're protocol
    /// machinery (issuer/audience/timestamps), already extracted as identity (sub,
    /// email, name fields), or already handled separately (session_max_exp, sid).
    /// Anything else flows through scope-gated emission.
    /// </summary>
    private static readonly HashSet<string> FederationProtocolReservedClaims = new(StringComparer.Ordinal)
    {
        "iss", "sub", "aud", "exp", "nbf", "iat", "jti",
        "scope", "client_id", "nonce", "auth_time", "acr", "amr", "sid",
        "at_hash", "c_hash", "azp",
        "email", "email_verified", "name", "given_name", "family_name", "phone_number",

        // Claims this server derives itself and must not accept an upstream's word for.
        //
        // Federation claims are merged with overwriteExisting: true — deliberately, since they
        // describe the authoritative state of the upstream-issued session — so an upstream id_token
        // carrying one of these would have replaced the server's own value. org_id decides tenancy;
        // roles and groups are authorization inputs resolved from this server's stores; and
        // federated_connection is the marker recording WHICH upstream an account came from, so an
        // upstream asserting it could name a different, more-trusted connection than its own.
        "org_id", "roles", "groups", "federated_connection",
    };

    private static string? ConvertClaimValueToString(object? value)
    {
        return value switch
        {
            null => null,
            string s => s,
            bool b => b ? "true" : "false",
            int or long or double or float or decimal => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
            JsonElement el => el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => null,
                _ => el.GetRawText(),
            },
            _ => value.ToString(),
        };
    }

    /// <summary>
    /// Collects whitelisted passthrough query values to forward to the upstream IdP.
    /// Tries the returnUrl's query string first (canonical — that's the original
    /// /authorize request), then the LoginAsync request's own query as a fallback.
    /// Whitelist keys are matched ordinally; missing keys are silently skipped.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, string>> CollectPassthroughs(
        IReadOnlyList<string> whitelist,
        string? returnUrl,
        IQueryCollection currentQuery)
    {
        System.Collections.Specialized.NameValueCollection? returnUrlQuery = null;
        if (!string.IsNullOrWhiteSpace(returnUrl))
        {
            var queryStart = returnUrl.IndexOf('?');
            if (queryStart >= 0)
                returnUrlQuery = System.Web.HttpUtility.ParseQueryString(returnUrl[queryStart..]);
        }

        foreach (var key in whitelist)
        {
            var value = returnUrlQuery?[key];
            if (string.IsNullOrEmpty(value))
                value = currentQuery[key].FirstOrDefault();
            if (string.IsNullOrEmpty(value)) continue;
            yield return new KeyValuePair<string, string>(key, value);
        }
    }

    /// <summary>Standard OIDC scopes safe to forward to ANY upstream IdP. Anything else the downstream RP
    /// requested (custom API scopes, <c>offline_access</c>, …) is dropped — a strict IdP like Google 400s
    /// <c>invalid_scope</c> on unknown values (F40), and the upstream only needs to identify the user. The
    /// downstream's own scopes are re-released on Authagonal-issued tokens via the federation claim
    /// flow-through, not by the upstream.</summary>
    private static readonly HashSet<string> StandardUpstreamScopes = new(StringComparer.Ordinal)
    {
        "openid", "profile", "email", "address", "phone",
    };

    /// <summary>
    /// Pulls the <c>scope</c> query parameter off the original /authorize URL we were
    /// asked to bring the user back to after federation, filtered to the standard OIDC set
    /// (see <see cref="StandardUpstreamScopes"/>). Returns null if returnUrl doesn't carry one
    /// (e.g. login UI redirected here directly with returnUrl="/"). Always ensures <c>openid</c>.
    /// </summary>
    private static string? ExtractScopeFromReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl)) return null;

        var queryStart = returnUrl.IndexOf('?');
        if (queryStart < 0) return null;

        var query = System.Web.HttpUtility.ParseQueryString(returnUrl[queryStart..]);
        var scope = query["scope"];
        if (string.IsNullOrWhiteSpace(scope)) return null;

        var scopes = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(StandardUpstreamScopes.Contains)
            .ToList();
        if (!scopes.Contains("openid", StringComparer.Ordinal))
            scopes.Add("openid");

        return string.Join(' ', scopes);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
