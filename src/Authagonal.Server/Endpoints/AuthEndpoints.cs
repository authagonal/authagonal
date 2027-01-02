using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Fido2NetLib;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Endpoints;

public static class AuthEndpoints
{

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapPost("/login", LoginAsync).AllowAnonymous().DisableAntiforgery();
        group.MapPost("/register", RegisterAsync).AllowAnonymous().DisableAntiforgery();
        // GET: the clickable email-verification link (token in the query string). POST: the
        // custom-login-UI / programmatic path (token in a JSON body). The handler accepts either.
        // GET renders a one-click page; it MUST NOT confirm. Mail security products (Defender for
        // Office Safe Links, Proofpoint, Mimecast), link prefetchers and chat unfurlers all issue GETs
        // on emailed URLs, and a GET that consumed the token burned the link before the human clicked.
        group.MapGet("/confirm-email", ConfirmEmailPageAsync).AllowAnonymous();
        group.MapPost("/confirm-email", ConfirmEmailAsync).AllowAnonymous().DisableAntiforgery();
        // Every cookie-authenticated, state-changing route below carries RequireOwnOrigin. SameSite=Lax does
        // not withhold the session cookie from a same-site CROSS-ORIGIN request, and these all disable
        // antiforgery; two of them bind no body, which makes them CORS-simple and therefore delivered
        // without a preflight whatever the CORS policy says. Anonymous routes (login, register,
        // forgot-password, reset-password, confirm-email) are deliberately NOT guarded: they carry no
        // ambient credential to abuse, and an Origin check on them would break a legitimate cross-origin
        // sign-in from a first-party SPA.
        group.MapPost("/logout", LogoutAsync).RequireAuthorization().DisableAntiforgery().RequireOwnOrigin()
            .WithMetadata(new SessionReadState.SignOutRoute());
        group.MapPost("/forgot-password", ForgotPasswordAsync).AllowAnonymous().DisableAntiforgery();
        group.MapPost("/reset-password", ResetPasswordAsync).AllowAnonymous().DisableAntiforgery();
        group.MapGet("/session", GetSessionAsync).RequireAuthorization();
        group.MapGet("/apps", GetAppsAsync).RequireAuthorization();
        group.MapGet("/profile", GetProfileAsync).RequireAuthorization();
        group.MapPatch("/profile", UpdateProfileAsync).RequireAuthorization().DisableAntiforgery().RequireOwnOrigin();
        group.MapGet("/sessions", GetSessionsAsync).RequireAuthorization();
        group.MapDelete("/sessions/{sessionId}", RevokeSessionAsync).RequireAuthorization().DisableAntiforgery().RequireOwnOrigin();
        group.MapPost("/sessions/revoke-others", RevokeOtherSessionsAsync).RequireAuthorization().DisableAntiforgery().RequireOwnOrigin();
        group.MapGet("/sso-check", SsoCheckAsync).AllowAnonymous();
        // Which methods an organisation's sign-in rule allows an address; anonymous like sso-check, and like it
        // read from the address's domain alone.
        group.MapGet("/sign-in-methods", SignInMethodsEndpoint.GetAsync).AllowAnonymous();
        group.MapGet("/providers", GetProvidersAsync).AllowAnonymous();
        group.MapGet("/password-policy", GetPasswordPolicy).AllowAnonymous();

        return app;
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext httpContext,
        IUserStore userStore,
        ISsoDomainStore ssoDomainStore,
        IClientStore clientStore,
        IMfaStore mfaStore,
        IGrantStore grantStore,
        PasswordHasher passwordHasher,
        WebAuthnService webAuthnService,
        TurnstileVerifier turnstile,
        IEnumerable<IAuthHook> authHooks,
        IOptions<AuthOptions> authOptions,
        ITenantContext tenantContext,
        IRateLimiter rateLimiter,
        SignInRuleService signInRules,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // Everything on the invalid_credentials path is padded to a fixed wall-clock floor measured
        // from here — see PadFailedLoginAsync. Taken before the first store touch so the pad covers
        // the email lookup and the lockout write, not just the hash.
        var startedAt = Stopwatch.GetTimestamp();

        if (string.IsNullOrWhiteSpace(request.Email))
            return JsonResults.Error("email_required");

        if (string.IsNullOrWhiteSpace(request.Password))
            return JsonResults.Error("password_required");

        // Two bounds, both absent before. Per-account lockout (further down) does nothing against SPRAYING —
        // one attempt each against ten thousand accounts trips no counter — and because an unknown email is
        // deliberately verified against a dummy hash to keep response timing uniform, every unauthenticated
        // request costs a full PBKDF2, making this endpoint a CPU amplifier as well as an unthrottled
        // credential oracle.
        //
        // Keyed through SourceQuotaKey, the one place that decides what "source" means, so a spoofed
        // X-Forwarded-For cannot mint a fresh budget per request.
        //
        // This read RawPeerAddress directly, which is the TCP peer ALWAYS — so behind any reverse proxy,
        // declared or not, every client in the deployment shared one bucket. Thirty failed logins from
        // anyone bought a 429 for every user of the server, repeatable forever, on a correctly configured
        // deployment. The sibling call sites of the forged-address fix each got this wrong differently;
        // there is now one function and no alternatives.
        var lo = authOptions.Value;
        var peer = Services.Cluster.InternalEndpointGuard.SourceQuotaKey(httpContext);
        if (await rateLimiter.IsRateLimitedAsync(
                $"login|ip|{peer}", lo.MaxLoginAttemptsPerIp, TimeSpan.FromMinutes(lo.LoginWindowMinutes), ct))
        {
            logger.LogWarning("Login rate limit hit for source {Peer}", peer);
            return JsonResults.Error("too_many_attempts", 429);
        }

        // And per identifier, so a distributed spray cannot concentrate on one account either. Uses the
        // submitted email rather than a resolved user, so it costs nothing for an unknown address and stays
        // enumeration-neutral. Folded as the user lookup folds it, so every spelling that reaches one account
        // counts against one budget.
        if (await rateLimiter.IsRateLimitedAsync(
                $"login|id|{request.Email.ToUpperInvariant()}",
                lo.MaxLoginAttemptsPerIp, TimeSpan.FromMinutes(lo.LoginWindowMinutes), ct))
            return JsonResults.Error("too_many_attempts", 429);

        // Check SSO domain first
        var domain = Authagonal.Core.Services.EmailDomain.Of(request.Email);
        if (!string.IsNullOrWhiteSpace(domain))
        {
            var ssoDomain = await ssoDomainStore.GetAsync(domain, ct);
            if (ssoDomain is not null)
            {
                var ssoRedirectUrl = ssoDomain.ProviderType.Equals("oidc", StringComparison.OrdinalIgnoreCase)
                    ? $"/oidc/{ssoDomain.ConnectionId}/login"
                    : $"/saml/{ssoDomain.ConnectionId}/login";

                return TypedResults.Json(new SsoRedirectError { Error = "sso_required", RedirectUrl = ssoRedirectUrl }, AuthagonalJsonContext.Default.SsoRedirectError, statusCode: 409);
            }
        }

        // The organisation sign-in rule of the typed address (D-7): after the SSO-domain answer, which a
        // routed domain still gets first, and before the password is checked, so a right and a wrong password
        // get the same refusal. Found by the address's domain alone, so it says nothing of whether an account
        // exists — the anonymous /api/auth/sign-in-methods lookup answers the same question.
        var signInRule = await signInRules.EvaluateAsync(request.Email, OrganizationSignInRules.Password, ct: ct);
        if (!signInRule.IsAllowed)
        {
            logger.LogInformation(
                "Password login refused by the sign-in rule of organisation {OrganizationId} ({Error})",
                signInRule.Rule?.OrganizationId, signInRule.Error);
            return SignInRuleResults.Refused(signInRule);
        }

        // Cloudflare Turnstile (opt-in): gate the password path before the user lookup so a
        // failed challenge can't be used to probe whether an account exists.
        if (turnstile.Enabled && !await turnstile.VerifyAsync(request.TurnstileToken, httpContext.Connection.RemoteIpAddress?.ToString(), ct))
            return JsonResults.Error("captcha_failed", 400);

        var user = await userStore.FindByEmailAsync(request.Email, ct);

        // Lockout is the ONLY account state checked before the password hash — it's the brute-force
        // backstop and must short-circuit the expensive verify. Every other branch (no such user,
        // disabled, unconfirmed, wrong password) is deferred until AFTER password verification and
        // returns an identical invalid_credentials, so a wrong-password attempt can't enumerate which
        // emails exist or what state they're in.
        //
        // The 423 itself used to void that guarantee on this very endpoint: six wrong guesses against
        // a real address eventually produced `locked_out` with a retryAfter, while the same guesses
        // against an address with no account produced `invalid_credentials` forever. Since every
        // account-creation path sets LockoutEnabled, that was a definitive existence oracle over the
        // whole directory — undoing the dummy hash, the deferred state checks, the neutral duplicate
        // registration and the randomised forgot-password delay.
        //
        // So: the verify is still short-circuited (the CPU saving is the point), but WHICH answer the
        // caller gets is decided after the presented password has been judged. A caller who knows the
        // password is told why they are blocked; a caller who does not learns nothing.
        var lockedOut = user is not null && user.LockoutEnabled
            && user.LockoutEnd.HasValue && user.LockoutEnd > DateTimeOffset.UtcNow;

        if (lockedOut)
        {
            // Compared against the stored hash directly rather than through the normal path below,
            // which has side effects (rehash-on-login) a locked account must not trigger.
            var passwordCorrect = user is { PasswordHash: not null and not "" }
                && passwordHasher.VerifyPassword(request.Password, user.PasswordHash) != PasswordVerifyResult.Failed;

            if (!passwordCorrect)
            {
                // Padded like every other invalid_credentials, and this branch needs it MORE than the
                // rest, not less. It returns after one lookup and one verify with no lockout write and
                // no audit hook, so it was the fastest 401 the endpoint could produce while every
                // other one paid the floor — a 100-250ms gap at the shipped PBKDF2 cost.
                //
                // What made that the whole oracle back is that the attacker chooses who is in it: only
                // an EXISTING account can be locked out. Six wrong guesses to trip the lockout, then a
                // seventh timed guess — fast means the address exists, slow means it does not. That is
                // precisely the enumeration the deferred state checks above are written to prevent.
                await PadFailedLoginAsync(startedAt, authOptions.Value.FailedLoginMinimumMilliseconds, logger, ct);
                return JsonResults.Error("invalid_credentials", 401);
            }

            var remaining = user!.LockoutEnd!.Value - DateTimeOffset.UtcNow;
            return TypedResults.Json(new LockedOutError { Error = "locked_out", RetryAfter = (int)remaining.TotalSeconds }, AuthagonalJsonContext.Default.LockedOutError, statusCode: 423);
        }

        // Verify the password. For a non-existent user, verify against a fixed dummy hash so the
        // no-such-user path still spends hashing work rather than returning instantly.
        // Passwordless accounts (federated/JIT-provisioned — no local credential) verify against
        // the dummy hash too: uniform invalid_credentials instead of a 500, and no enumeration of
        // which accounts are federated.
        //
        // The dummy alone is NOT enough to close the enumeration oracle, which is why the failure
        // path below also pads to a fixed deadline. The dummy is always the native PBKDF2v1$ format
        // at the configured iteration count, but real accounts hold whatever format they arrived in:
        // a Duende-migrated deployment stores ASP.NET Identity V3 blobs verified at the iteration
        // count embedded in the blob (10,000 for old ASP.NET Identity, 210,000 for .NET 8), and a
        // bcrypt import costs whatever its cost factor was. Those are not the dummy's cost, and the
        // upgrade to the native format only happens after a SUCCESSFUL login, so an unrehashed
        // account keeps its foreign cost indefinitely. Matching the cost by construction is
        // unachievable; matching the wall clock is.
        var verifyResult = user is { PasswordHash: not null and not "" }
            ? passwordHasher.VerifyPassword(request.Password, user.PasswordHash)
            : passwordHasher.VerifyPassword(request.Password, DummyPasswordHash(passwordHasher));

        if (user is not null && string.IsNullOrEmpty(user.PasswordHash))
            verifyResult = PasswordVerifyResult.Failed;

        if (user is null || verifyResult == PasswordVerifyResult.Failed)
        {
            if (user is not null)
            {
                // Atomic increment so parallel wrong-password attempts can't
                // race the counter and slip past the lockout threshold.
                var opts = authOptions.Value;
                var locked = false;
                try
                {
                    // Not the request's token: the count must be written even if the caller has gone.
                    locked = await userStore.RecordFailedLoginAsync(user.Id, opts.MaxFailedAttempts, TimeSpan.FromMinutes(opts.LockoutDurationMinutes), CancellationToken.None);
                }
                catch (FailedLoginNotRecordedException ex)
                {
                    // The answer stays the one every failed login gets.
                    logger.LogError(ex, "A failed login for user {UserId} was not counted towards lockout", user.Id);
                }
                // The user id, never the address. The login, registration, confirmation and reset paths are
                // anonymous, so an address here is caller-supplied text, and the log is the wrong place to
                // keep the directory's login identifiers. Where a line has no id to name and the domain is
                // the only thing diagnostic, the domain goes through LogSafe.Text — EmailDomain.Of returns
                // everything after the last '@' with no stripping and no length cap of its own.
                if (locked)
                    logger.LogWarning("Account locked out for user {UserId}", user.Id);
            }

            // The audit-hook reason stays granular (internal only — never reaches the caller); the
            // HTTP response is a uniform invalid_credentials so the client can't distinguish them.
            await authHooks.RunOnLoginFailedAsync(request.Email!, user is null ? "user_not_found" : "invalid_password", ct);

            // Uniform body, uniform clock. Everything that distinguishes the two cases — the hash
            // format and cost, the lockout write that only happens when the user exists, the audit
            // hook — has run by now, and all of it is inside the padded window.
            await PadFailedLoginAsync(startedAt, authOptions.Value.FailedLoginMinimumMilliseconds, logger, ct);

            return JsonResults.Error("invalid_credentials", 401);
        }

        // Password verified — the caller has proven ownership, so surfacing specific account state
        // here is not enumeration (a wrong password never reaches this point).
        if (!user.IsActive)
            return JsonResults.Error("account_disabled", 403);

        // A directory moved the account to this address and nobody has proven it since: whose password this is cannot
        // be told, so it opens nothing, and a link mailed to the address does: a password can sign in at it, or the
        // request was answered above. Before the check below, whose answer sends the person for a link that confirms
        // the address and would leave them here.
        if (MovedAddress.IsMarked(user))
            return JsonResults.Error(MovedAddress.ErrorCode, MovedAddress.ResetMessage, 403);

        // Control-plane (admin) tenants relax this so a freshly provisioned owner can sign in and
        // verify from inside the portal; every other tenant still blocks unconfirmed logins.
        if (tenantContext.RequireConfirmedEmailForLogin && !user.EmailConfirmed)
            return JsonResults.Error("email_not_confirmed", 403);

        // Successful login - reset lockout counters, record login time. Mutate the in-memory user for the
        // rest of the request (MFA etc.), but PERSIST via RecordSuccessfulLoginAsync, not UpdateAsync: the
        // latter re-encrypts every PII field just to stamp a timestamp (an encrypting store makes that ~14
        // Vault round-trips). RecordSuccessfulLoginAsync writes only the plaintext auth columns.
        // With a second factor still to be checked the sign-in is not complete. The failure count is shared
        // with that step, so it is left as it is until the factor is accepted.
        var secondFactorPending = user.MfaEnabled;
        if (!secondFactorPending)
        {
            user.AccessFailedCount = 0;
            user.LockoutEnd = null;
            user.LastLoginAt = DateTimeOffset.UtcNow;
            user.UpdatedAt = DateTimeOffset.UtcNow;
        }

        // Half-finished enrolments are not factors: a setup abandoned or errored before confirm leaves a pending
        // row, which must never be offered as a method (a passkey challenge built for one locks the account
        // out). Read before the success stamp, so a failed read changes nothing.
        var confirmedCreds = user.MfaEnabled
            ? (await mfaStore.GetCredentialsAsync(user.Id, ct)).Where(MfaSetupEndpoints.IsConfirmed).ToList()
            : [];
        // MfaEnabled with nothing on file (an account imported without its factor) cannot be challenged, so it
        // enrols. Any factor on file, usable or not, has to be presented: otherwise a password could replace it.
        var needsEnrolment = user.MfaEnabled && confirmedCreds.Count == 0;

        // Rehash if needed (BCrypt -> PBKDF2 migration). Stored only over the hash just verified, so a password
        // changed or an account deleted while this request ran is not undone by it. A sign-in that still has to
        // enrol stores nothing.
        if (verifyResult == PasswordVerifyResult.SuccessRehashNeeded && !needsEnrolment)
        {
            var verifiedHash = user.PasswordHash!;
            user.PasswordHash = passwordHasher.HashPassword(request.Password);
            await userStore.RecordPasswordRehashAsync(user.Id, verifiedHash, user.PasswordHash, ct);
            logger.LogInformation("Password rehashed for user {UserId}", user.Id);
        }

        if (!secondFactorPending)
            await userStore.RecordSuccessfulLoginAsync(user.Id, ct: ct);

        // --- MFA check ---
        // Resolve client from returnUrl (OAuth authorize context carries client_id)
        var returnUrl = httpContext.Request.Query["returnUrl"].FirstOrDefault() ?? "";
        var clientId = ExtractClientIdFromReturnUrl(returnUrl);
        OAuthClient? client = null;
        if (!string.IsNullOrEmpty(clientId))
            client = await clientStore.GetAsync(clientId, ct);

        var clientPolicy = client?.MfaPolicy ?? MfaPolicy.Disabled;
        var effectivePolicy = await authHooks.RunResolveMfaPolicyAsync(user.Id, user.Email, clientPolicy, clientId ?? "", ct);

        // An MFA-enrolled user is ALWAYS challenged, regardless of the client resolved from the
        // (attacker-controllable) returnUrl or the client's MfaPolicy. MFA is a property of the
        // user/session, not of the requesting client — this closes the returnUrl-driven MFA bypass.
        if (user.MfaEnabled && !needsEnrolment)
        {
            // Create MFA challenge
            var methods = confirmedCreds
                .Where(c => !c.IsConsumed)
                .Select(c => c.Type)
                .Distinct()
                .Select(t => t.ToString().ToLowerInvariant())
                .ToList();

            var challenge = new MfaChallenge
            {
                ChallengeId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
                UserId = user.Id,
                SecurityStamp = user.SecurityStamp ?? "",
                ClientId = clientId,
                ReturnUrl = returnUrl,
                Purpose = MfaChallengePurpose.Verify,
                SignInMethod = MfaChallenge.PasswordSignInMethod,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(authOptions.Value.MfaChallengeExpiryMinutes),
            };

            // Generate WebAuthn assertion options if the user has (confirmed) passkeys. Wrapped in a
            // fallback: a passkey-options failure must NEVER block login — the user can still use another
            // factor (e.g. TOTP). On any error we log it and continue without the passkey option.
            string? webAuthnJson = null;
            var webAuthnCreds = confirmedCreds.Where(c => c.Type == MfaCredentialType.WebAuthn).ToList();
            if (webAuthnCreds.Count > 0)
            {
                try
                {
                    var assertionOptions = webAuthnService.CreateAssertionOptions(webAuthnCreds);
                    challenge.WebAuthnChallenge = assertionOptions.ToJson();
                    webAuthnJson = challenge.WebAuthnChallenge;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to build WebAuthn assertion options for user {UserId}; continuing without the passkey option", user.Id);
                    webAuthnJson = null;
                }
            }

            await mfaStore.StoreChallengeAsync(challenge, ct);

            logger.LogInformation("MFA challenge created for user {UserId}", user.Id);

            // AssertionOptions isn't in the source-gen JSON context (and Fido2 owns the WebAuthn wire
            // format), so build the response as raw JSON with the options embedded via ToJson() rather
            // than letting the typed serializer choke on the object-typed WebAuthn member.
            var mfaBody = new JsonObject
            {
                ["mfaRequired"] = true,
                ["challengeId"] = challenge.ChallengeId,
                ["methods"] = new JsonArray(methods.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray()),
                ["webAuthn"] = webAuthnJson is null ? null : JsonNode.Parse(webAuthnJson),
            };
            return Results.Content(mfaBody.ToJsonString(), "application/json");
        }

        // Not enrolled, but the account or the policy requires MFA → force enrollment before any session is issued.
        if (needsEnrolment || effectivePolicy == MfaPolicy.Required)
        {
            // Issue a setup token (reuses MfaChallenge with longer TTL)
            var setupChallenge = new MfaChallenge
            {
                ChallengeId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
                UserId = user.Id,
                SecurityStamp = user.SecurityStamp ?? "",
                ClientId = clientId,
                ReturnUrl = returnUrl,
                Purpose = MfaChallengePurpose.Enrol,
                SignInMethod = MfaChallenge.PasswordSignInMethod,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(authOptions.Value.MfaSetupTokenExpiryMinutes),
            };
            await mfaStore.StoreChallengeAsync(setupChallenge, ct);

            return TypedResults.Json(new MfaSetupRequiredResponse { SetupToken = setupChallenge.ChallengeId }, AuthagonalJsonContext.Default.MfaSetupRequiredResponse);
        }

        // A user flagged to change their password (a Duende ChangePassword carried across by the migrator) is
        // issued no session by a password sign-in: the answer is password_change_required with a single-use
        // reset token, and the reset page sets a new password. This is the one place the password sign-in
        // would issue its session, so it comes after the password and after any MFA the user has or must
        // enrol (both returned above, and both gate again when their own step completes). Before the
        // onUserAuthenticated hook, because no one has been authenticated into a session: the hook is not told
        // of a sign-in that did not happen.
        if (user.PasswordChangeRequired)
            return await PasswordResetTokens.PasswordChangeRequiredAsync(grantStore, user, clientId, authOptions.Value, ct);

        // Run the onUserAuthenticated hook BEFORE establishing the session. An enforced hook that
        // rejects the login (throws) must prevent the cookie from ever being issued — previously the
        // cookie was set first, so a rejection 500'd but still left a usable session for any client
        // that ignored the error.
        await authHooks.RunOnUserAuthenticatedAsync(user.Id, user.Email, "password", ct: ct);

        // Not rejected — sign cookie (session carries no MFA marker).
        await CookieSignInHelper.SignInAsync(httpContext, user, signInMethod: OrganizationSignInRules.Password);

        var name = CookieSignInHelper.GetDisplayName(user);
        // The user id, not the address. Every one of these lines carried a full email address, so the
        // application log became a store of user PII — replicated into whatever aggregator, retention
        // policy and access grant the log sink has, none of which is the user store's. The id resolves
        // to the account for anyone who is allowed to look it up; the domain is kept where the line has
        // no id and would otherwise say nothing, and goes through LogSafe there because it is still
        // caller-controlled text.
        logger.LogInformation("User {UserId} signed in", user.Id);

        // If Enabled but user hasn't enrolled, hint that MFA is available (user is not enrolled here)
        var mfaAvailable = effectivePolicy == MfaPolicy.Enabled;

        return TypedResults.Json(new LoginSuccessResponse { UserId = user.Id, Email = user.Email, Name = name, MfaAvailable = mfaAvailable, ClientId = mfaAvailable ? clientId : null }, AuthagonalJsonContext.Default.LoginSuccessResponse);
    }

    // A process-wide dummy password hash, used to spend hashing work on the no-such-user path
    // rather than returning instantly. Computed once (lazily) in the configured hash format; no
    // real password ever matches it. It is the first half of the enumeration guard — the second
    // half is PadFailedLoginAsync, which is what actually makes the two cases indistinguishable.
    private static string? _dummyPasswordHash;
    private static string DummyPasswordHash(PasswordHasher hasher) =>
        _dummyPasswordHash ??= hasher.HashPassword("\0unmatchable-enumeration-guard-dummy\0");

    // Set once, the first time a failed login overruns the floor, so the operator hears about a
    // mis-set floor without every wrong password writing a log line.
    private static int _failedLoginFloorOverrunLogged;

    /// <summary>
    /// Holds a failed login open until a fixed wall-clock deadline measured from the start of the
    /// handler, so the response time carries no information about which failure occurred.
    /// </summary>
    /// <remarks>
    /// Padding to a deadline rather than adding a delay is the point. A random or additive delay
    /// still leaves the underlying cost difference in the mean, and matching costs by construction
    /// cannot work here: the verifier dispatches on the stored hash, so the population's cost is
    /// whatever mix of formats the deployment happens to hold and it changes as accounts rehash.
    /// A deadline is indifferent to all of that as long as the floor sits above the slowest hash
    /// in the deployment — which is what the overrun warning is watching for.
    /// </remarks>
    private static async Task PadFailedLoginAsync(long startedAt, int floorMilliseconds, ILogger logger, CancellationToken ct)
    {
        if (floorMilliseconds <= 0)
            return;

        var elapsed = Stopwatch.GetElapsedTime(startedAt);
        var remaining = TimeSpan.FromMilliseconds(floorMilliseconds) - elapsed;

        if (remaining <= TimeSpan.Zero)
        {
            // Overrunning the floor means the pad did nothing and the timing oracle is back: this
            // request's real cost is now observable. Almost always a deployment holding hashes more
            // expensive than the floor allows for (a high-cost bcrypt import, or PBKDF2 iterations
            // raised without raising the floor).
            if (Interlocked.Exchange(ref _failedLoginFloorOverrunLogged, 1) == 0)
                logger.LogWarning(
                    "Failed login took {ElapsedMs}ms, over the {FloorMs}ms Auth:FailedLoginMinimumMilliseconds floor. " +
                    "Response timing can distinguish account existence until the floor is raised above the slowest password hash in use.",
                    (int)elapsed.TotalMilliseconds, floorMilliseconds);
            return;
        }

        await Task.Delay(remaining, ct);
    }

    internal static string? ExtractClientIdFromReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
            return null;

        try
        {
            // returnUrl is typically a relative path like /connect/authorize?client_id=foo&...
            var uri = new Uri(returnUrl, UriKind.RelativeOrAbsolute);
            string? query;

            if (uri.IsAbsoluteUri)
            {
                query = uri.Query;
            }
            else
            {
                // Parse as relative URI
                var qIndex = returnUrl.IndexOf('?');
                query = qIndex >= 0 ? returnUrl[qIndex..] : null;
            }

            if (query is null)
                return null;

            var parsed = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query);
            if (parsed.TryGetValue("client_id", out var clientIdValues))
                return clientIdValues.FirstOrDefault();

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The longest returnUrl an emailed link carries.</summary>
    private const int MaxEmailedReturnUrlLength = 2048;

    /// <summary>
    /// What a password-reset link adds so the sign-in the person left is there when they come back from
    /// their mail: the returnUrl, else the client it names, else nothing.
    /// </summary>
    /// <remarks>
    /// Anyone may ask for a reset of any address with a returnUrl of their choosing, and this one goes out in
    /// a mail this server sends. So it is carried only when it leads back to this server; the login page's own
    /// check, which also lets in a registered app's origin, still runs where the value is used. A returnUrl
    /// naming a pushed request is not carried either: that request expires in minutes, long before the link.
    /// </remarks>
    private static string SignInForResetLink(string? returnUrl, string issuer)
    {
        if (returnUrl is { Length: <= MaxEmailedReturnUrlLength } && LeadsToThisServer(returnUrl, issuer)
            && !NamesAPushedRequest(returnUrl))
            return $"&returnUrl={Uri.EscapeDataString(returnUrl)}";

        var clientId = ExtractClientIdFromReturnUrl(returnUrl);
        return string.IsNullOrWhiteSpace(clientId) ? "" : $"&continue_client={Uri.EscapeDataString(clientId)}";
    }

    private static bool NamesAPushedRequest(string returnUrl)
    {
        var start = returnUrl.IndexOf('?');
        return start >= 0 && Microsoft.AspNetCore.WebUtilities.QueryHelpers
            .ParseQuery(returnUrl[start..].Split('#')[0])
            .ContainsKey("request_uri");
    }

    /// <summary>True for a path on this server, and for an absolute URL of the issuer's own origin.</summary>
    private static bool LeadsToThisServer(string url, string issuer)
    {
        if (LocalRedirect.IsSafeLocalPath(url)) return true;

        // Refused before parsing, as IsSafeLocalPath does: a browser drops the one and turns the other into
        // a slash, so it could read a different host from the one compared here.
        if (url.Any(char.IsControl) || url.Contains('\\')) return false;

        return Uri.TryCreate(url, UriKind.Absolute, out var target)
            && Uri.TryCreate(issuer, UriKind.Absolute, out var own)
            && target.Scheme == own.Scheme
            && string.Equals(target.IdnHost, own.IdnHost, StringComparison.OrdinalIgnoreCase)
            && target.Port == own.Port;
    }

    /// <summary>
    /// The sign-in a confirm-email link was sent in the middle of, as its token names it: the client and the
    /// returnUrl, either or both absent.
    /// </summary>
    /// <remarks>
    /// Every login page the link leads to carries both on, a failed one included, so a person coming back from
    /// their mail is still signing in to the app they came from; the set-password page a claim leads to carries
    /// only what <see cref="SetPasswordPath"/> keeps. Neither is trusted for having come in a token,
    /// which carries no MAC: the login page checks the returnUrl where it uses it, as it does one in its own
    /// address.
    /// </remarks>
    private readonly record struct EmailedSignIn(string? ClientId, string? ReturnUrl)
    {
        /// <summary>Reads the segments <see cref="RegisterAsync"/> adds after the expiry.</summary>
        public static EmailedSignIn FromToken(string[] parts)
        {
            // The credential binding of a claim's link comes first and names itself; the two after it are
            // positional.
            var client = parts.Length > 3 && parts[3].StartsWith("pc=", StringComparison.Ordinal) ? 4 : 3;
            var clientId = parts.ElementAtOrDefault(client);
            var returnUrl = parts.ElementAtOrDefault(client + 1);

            return new EmailedSignIn(
                string.IsNullOrWhiteSpace(clientId) ? null : clientId,
                string.IsNullOrWhiteSpace(returnUrl) ? null : Uri.UnescapeDataString(returnUrl));
        }

        /// <summary>
        /// The login page carrying the sign-in on, after <paramref name="outcome"/> when there is one. It is under
        /// <paramref name="pathBase"/>, so a host behind a path keeps the person under it.
        /// </summary>
        public string LoginUrl(PathString pathBase, string? outcome = null)
        {
            string?[] query =
            [
                outcome,
                ClientId is null ? null : $"continue_client={Uri.EscapeDataString(ClientId)}",
                ReturnUrl is null ? null : $"returnUrl={Uri.EscapeDataString(ReturnUrl)}",
            ];
            var present = string.Join('&', query.Where(q => q is not null));
            return present.Length == 0 ? $"{pathBase}/login" : $"{pathBase}/login?{present}";
        }

        /// <summary>
        /// The set-password page for <paramref name="resetToken"/>, carrying the sign-in on as a mailed reset link does.
        /// </summary>
        public string SetPasswordPath(string resetToken, string issuer)
        {
            var onward = SignInForResetLink(ReturnUrl, issuer);
            if (onward.Length == 0 && ClientId is not null)
                onward = $"&continue_client={Uri.EscapeDataString(ClientId)}";
            return $"/login/reset-password?p={Uri.EscapeDataString(resetToken)}{onward}";
        }
    }

    private static async Task<IResult> RegisterAsync(
        RegisterRequest request,
        HttpContext httpContext,
        IUserStore userStore,
        IEmailService emailService,
        PasswordHasher passwordHasher,
        PasswordValidator passwordValidator,
        PasswordPolicy passwordPolicy,
        ITenantContext tenantContext,
        IRateLimiter rateLimiter,
        IProvisioningOrchestrator provisioning,
        TurnstileVerifier turnstile,
        IOptions<AuthOptions> authOptions,
        SignInRuleService signInRules,
        ISsoDomainStore ssoDomainStore,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // Rate limit by source (distributed via gossip-based CRDT). Keyed on the address the caller
        // cannot choose: Connection.RemoteIpAddress carries whatever X-Forwarded-For said whenever the
        // immediate peer falls in the default-trusted private ranges, so keying on it let one host mint
        // a fresh bucket per request and the cap never bound anything.
        var ip = Services.Cluster.InternalEndpointGuard.SourceQuotaKey(httpContext);
        var ao = authOptions.Value;
        var rateLimited = await rateLimiter.IsRateLimitedAsync($"register|{ip}", ao.MaxRegistrationsPerIp, TimeSpan.FromMinutes(ao.RegistrationWindowMinutes), ct);
        if (rateLimited)
            return JsonResults.Error("rate_limited", "Too many registration attempts. Please try again later.", 429);

        // Cloudflare Turnstile (opt-in) — gate registration when configured. This one deliberately stays
        // on the effective client IP: Turnstile matches remoteip against the address that solved the
        // challenge, so a proxy address fails every verification, and a forged one fails the forger's own.
        if (turnstile.Enabled && !await turnstile.VerifyAsync(
                request.TurnstileToken, httpContext.Connection.RemoteIpAddress?.ToString(), ct))
            return JsonResults.Error("captcha_failed", 400);

        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
            return JsonResults.Error("email_and_password_required");

        // Per-RECIPIENT cap as well as per-IP.
        //
        // Registration sends mail to a caller-chosen address, and the only bound was per source IP —
        // so a distributed caller (or one with a pool of addresses) could have this server deliver
        // unbounded mail to a single victim, from the tenant's own verified sending domain. That is
        // both a harassment vector aimed at the recipient and a deliverability risk for the sender.
        // Forgot-password already carries exactly this cap; registration did not, though it is the
        // same primitive and needs no existing account.
        // Folded as the lookup below folds it: trimmed and lower-cased here, upper-cased by the store.
        var recipient = request.Email.Trim().ToLowerInvariant().ToUpperInvariant();
        if (await rateLimiter.IsRateLimitedAsync(
                $"register|to|{recipient}", ao.MaxPasswordResetsPerEmail,
                TimeSpan.FromMinutes(ao.PasswordResetWindowMinutes), ct))
        {
            // Neutral: the same 429 an IP-throttled caller gets, so the cap does not become an
            // account-existence oracle of its own.
            return JsonResults.Error("rate_limited", "Too many registration attempts. Please try again later.", 429);
        }

        // Basic email format validation. The single-'@' requirement is load-bearing rather than
        // cosmetic: an address with two of them has a domain that is ambiguous by construction, and
        // the forced-SSO gates and the storage layer resolved that ambiguity differently — so
        // `bob@x@corp.com` registered as a corp.com account that forced SSO never fired for.
        var emailTrimmed = request.Email.Trim();
        if (!EmailDomain.HasUnambiguousDomain(emailTrimmed) || emailTrimmed.Length is < 5 or > 320 ||
            emailTrimmed.EndsWith('.'))
            return JsonResults.Error("invalid_email", "Please enter a valid email address.");

        // No control characters or interior whitespace either. This endpoint is anonymous, and the
        // address it accepts is written verbatim to a log line, then stored as a key and an index
        // entry. A CR/LF in it forges whole log entries in any line-oriented sink — the standard way
        // an attacker hides what else they did — and the value survives to every later line that names
        // the account. SCIM refuses the same characters on the same grounds
        // (ScimUserEndpoints.IsPlausibleEmail); self-registration, the path that needs no credential at
        // all, did not.
        foreach (var c in emailTrimmed)
            if (char.IsWhiteSpace(c) || char.IsControl(c))
                return JsonResults.Error("invalid_email", "Please enter a valid email address.");

        // The organisation sign-in rule, then the tenant-level connections' registration domains (D-7, D-9):
        // an address that must not have a password is sent to its one external connection as login's own
        // sso_required, with the address as the connection's loginHint, or refused as login refuses it. Before
        // the password's strength is judged, which would not matter, and before the account lookup, so the
        // answer depends on the address's domain alone and says nothing of whether the account exists.
        var registration = await signInRules.EvaluateRegistrationAsync(emailTrimmed, ct);
        if (registration.Connection is { } registrationConnection)
        {
            logger.LogInformation(
                "Registration in domain {Domain} sent to connection {ConnectionId}",
                LogSafe.Text(EmailDomain.Of(emailTrimmed)), registrationConnection.Id);
            return SignInRuleResults.SsoRequired(registrationConnection, emailTrimmed.ToLowerInvariant());
        }
        if (registration.Refusal is { } registrationRefusal)
        {
            logger.LogInformation(
                "Registration refused by the sign-in rule of organisation {OrganizationId} ({Error})",
                registrationRefusal.Rule?.OrganizationId, registrationRefusal.Error);
            return SignInRuleResults.Refused(registrationRefusal);
        }

        var (isValid, validationError) = passwordValidator.Validate(request.Password, passwordPolicy);
        if (!isValid)
            return JsonResults.Error("weak_password", validationError!);

        var email = emailTrimmed.ToLowerInvariant();

        var existing = await userStore.FindByEmailAsync(email, ct);

        // Opt-in (AllowPasswordlessAccountClaim, off by default): an existing account WITH NO LOCAL
        // CREDENTIAL (a federated / JIT account) can claim a password through registration — the
        // password is set and provisioning runs, letting a downstream app act on it (e.g. bullclip's
        // guest → standard-user conversion). An account that ALREADY has a password is untouched — a
        // re-register can never overwrite a real credential. A fresh account and a claim share the
        // provisioning + verification tail.
        var isUpgrade = existing is not null
            && await PasswordlessClaim.IsOpenAsync(existing, ao, ssoDomainStore, signInRules, ct);
        if (existing is not null && !isUpgrade)
        {
            // Don't reveal that the email is already taken (account enumeration). Notify the real
            // owner so they can sign in / reset, and return the SAME neutral 201 a brand-new
            // registration returns. Spend the password-hash cost too, so timing can't distinguish a
            // taken email from a new one. (UserId is a throwaway here; the client doesn't use it.)
            _ = passwordHasher.HashPassword(request.Password);
            try
            {
                await emailService.SendAccountExistsEmailAsync(existing.Email, $"{tenantContext.Issuer}/login", ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to send account-exists email to user {UserId} (domain {Domain})",
                    existing.Id, LogSafe.Text(EmailDomain.Of(existing.Email)));
            }
            logger.LogInformation("Registration attempt for an existing credentialed email — neutral response returned");
            return TypedResults.Json(new RegistrationSuccess { Success = true, UserId = Guid.NewGuid().ToString("D") }, AuthagonalJsonContext.Default.RegistrationSuccess, statusCode: 201);
        }

        AuthUser user;
        // ---- Side-effect boundary: from here on the registration MUST run to completion. ----
        // A browser abort (tab closed, navigation, client timeout) must not cancel half-way
        // through persistence/provisioning: honoring it here left accounts provisioned downstream
        // but unpersisted (or vice versa). Validation above still honors the caller's token.
        ct = CancellationToken.None;

        if (isUpgrade)
        {
            // Re-prove inbox ownership at CLAIM time: the account was born from an emailed link,
            // and the claim must not inherit that proof — anyone who merely KNOWS the email could
            // otherwise take the account over instantly. The claim is STAGED and provisioning DEFERRED
            // until the fresh verification email below is clicked (ConfirmEmailAsync converts). The
            // password typed here is never installed, as whoever typed it need not be whoever gets the
            // mail: its hash marks the claim as waiting and binds the link to it, and the click discards it.
            user = existing!;
            user.PendingPasswordHash = passwordHasher.HashPassword(request.Password);
            // Rotate the stamp as the credential is staged, so any verification link already in an inbox
            // stops being valid. Without this, an unconsumed link minted before the claim — by an admin
            // resend, or by the account's own earlier signup — still validates and promotes whatever is
            // staged when it is eventually clicked, which is the same fail-open by a slower route.
            user.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            // STAGE the claim's attributes rather than applying them to the victim account now —
            // they activate only when the fresh verification email is clicked (ConfirmEmailAsync). This
            // stops anyone who merely KNOWS the email from mutating the account's custom-attributes
            // (which ride the real owner's tokens) pre-verification. Custom-attribute keys are whitelisted
            // (ClaimAllowedAttributeKeys; empty = allow all) so a claim can't inject arbitrary attributes.
            user.PendingClaimJson = BuildPendingClaimJson(request, ao.ClaimAllowedAttributeKeys);
            user.UpdatedAt = DateTimeOffset.UtcNow;
            await userStore.UpdateAsync(user, ct);
        }
        else
        {
            user = new AuthUser
            {
                Id = Guid.NewGuid().ToString("D"),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                PasswordHash = passwordHasher.HashPassword(request.Password),
                FirstName = request.FirstName?.Trim(),
                LastName = request.LastName?.Trim(),
                Locale = NormalizeLocale(request.Locale),
                EmailConfirmed = IsAutoConfirmedDomain(email, ao.AutoConfirmEmailDomains),
                LockoutEnabled = true,
                SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                CreatedAt = DateTimeOffset.UtcNow,
                // Filtered exactly as the claim path is. These two branches of RegisterAsync feed the
                // identical sinks — downstream TCC provisioning, OidcSubject.CustomAttributes, and
                // any token claim a scope's UserClaims releases — but only the claim path was
                // whitelisted, and 0.11.0 added that whitelist precisely because these values "reach
                // downstream provisioning and can ride the real owner's tokens". The asymmetry was
                // the bug: an anonymous registrant's dictionary was copied on verbatim, with no key
                // filter and no bound on count or length.
                CustomAttributes = FilterSelfServiceAttributes(request.CustomAttributes, ao.ClaimAllowedAttributeKeys),
            };

            await userStore.CreateAsync(user, ct);
        }

        // Provision to downstream apps (TCC). Try handlers may return an
        // OrganizationId and/or CustomAttributes that the orchestrator merges
        // onto the user — persist that merge so those values land on tokens.
        // An UPGRADE forces reprovisioning: the account was already provisioned (e.g. a guest adopted
        // via a share-link federation), so a plain ProvisionAsync would skip it — the downstream would
        // never see the claim's signup context (org name) and couldn't convert the guest to a real user.
        if (!isUpgrade)
        {
            try
            {
                await provisioning.ProvisionAsync(user, ct);
            }
            catch (ProvisioningException ex)
            {
                // Roll back the brand-new account.
                await ProvisioningRollback.RollBackAsync(user, userStore, httpContext.RequestServices.GetService<IUserProvisionStore>());
                logger.LogWarning(ex, "Provisioning rejected registration for user {UserId}", user.Id);
                return TypedResults.Json(new ErrorInfoResponse { Error = "provisioning_rejected", Message = ex.Message }, AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 422);
            }
        }

        // Rebase before writing, for the same reason ConfirmEmailAsync does: provisioning above is a
        // network round-trip to a downstream app, and PersistMergeAsync has already re-read this row and
        // written the merge to it. The instance in hand is therefore stale in every field it did not
        // merge, and writing it whole would put those back.
        //
        // This caller is the one the orchestrator's own comment names — "Exactly ONE caller saved
        // afterwards — self-service registration" — and it is why PersistMergeAsync used to copy the
        // fresh revision onto the caller. That copy defeated the concurrency guard rather than
        // satisfying it (#115), so it is gone, and the callers it was covering for have to re-read.
        // Missing this one broke registration outright: the write below is refused whenever provisioning
        // merged anything.
        var registered = await userStore.GetAsync(user.Id, ct) ?? user;
        registered.UpdatedAt = DateTimeOffset.UtcNow;
        await userStore.UpdateAsync(registered, ct);
        user = registered;

        // Already confirmed — provisioning vouched for the address (invite redemption) or the
        // domain is auto-confirmed. No verification email: the user can sign straight in.
        // NEVER for a claim: its stored confirmation belongs to a different flow's proof — the
        // claim requires its own click, so it falls through to the verification email.
        if (user.EmailConfirmed && !isUpgrade)
        {
            logger.LogInformation("User registered (email pre-verified): {UserId} in domain {Domain}",
                user.Id, LogSafe.Text(EmailDomain.Of(user.Email)));
            return TypedResults.Json(new RegistrationSuccess { Success = true, UserId = user.Id, EmailVerified = true }, AuthagonalJsonContext.Default.RegistrationSuccess, statusCode: 201);
        }

        // Send verification email. The optional 4th payload segment carries the OAuth client the
        // registration flow originated from (parsed from the login page's authorize returnUrl), so
        // the confirmation landing can offer "continue to {app}". The optional 5th segment carries
        // the flow's returnUrl VERBATIM (escaped), so a registration that began mid-journey
        // (e.g. an invite-accept continuation) resumes THAT journey after the click instead of
        // stranding on the account page — the drop that ate org-bound invite acceptances: the
        // email hop lost the returnUrl, so the post-confirm sign-in (and its MFA "Not now" skip)
        // had nothing to honor. Integrity rides the security-stamp check like every other segment;
        // the login page still sanitizes at USE via resolveRedirect (same-origin or registered-app
        // origins only). A claim's click leads to choosing a password instead, which carries only what
        // a mailed reset link does (SignInForResetLink): a returnUrl on a registered app's own origin
        // does not survive it. Older 3/4-segment tokens stay valid.
        var flowReturnUrl = httpContext.Request.Query["returnUrl"].FirstOrDefault();
        var flowClientId = ExtractClientIdFromReturnUrl(flowReturnUrl);
        var expiresAt = DateTimeOffset.UtcNow.AddHours(ao.EmailVerificationExpiryHours).ToUnixTimeSeconds();
        var payload = $"{user.SecurityStamp}||{user.Email}||{expiresAt}";
        // Bind the link to the credential that was staged when it was issued. Without this the link says
        // only "this address is verified", so it promotes WHATEVER is staged at click time: a second
        // claimant who staged after the first link was sent had their credential promoted by the first
        // claimant's click — including the genuine owner's click on their own link. The digest is
        // self-describing ("pc=") rather than positional, so it composes with the optional clientId and
        // returnUrl fields and older links simply carry no binding.
        if (!string.IsNullOrWhiteSpace(user.PendingPasswordHash))
            payload += $"||pc={StagedCredentialDigest(user.PendingPasswordHash)}";
        if (flowClientId is not null || !string.IsNullOrWhiteSpace(flowReturnUrl))
            payload += $"||{flowClientId}";
        if (!string.IsNullOrWhiteSpace(flowReturnUrl) && flowReturnUrl.Length <= MaxEmailedReturnUrlLength)
            payload += $"||{Uri.EscapeDataString(flowReturnUrl)}";
        var encodedPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var issuer = tenantContext.Issuer;
        var callbackUrl = $"{issuer}/api/auth/confirm-email?token={Uri.EscapeDataString(encodedPayload)}";

        try
        {
            await emailService.SendVerificationEmailAsync(user.Email, callbackUrl, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send verification email to user {UserId} (domain {Domain})",
                user.Id, LogSafe.Text(EmailDomain.Of(user.Email)));
        }

        logger.LogInformation("User registered: {UserId} in domain {Domain}",
            user.Id, LogSafe.Text(EmailDomain.Of(user.Email)));

        // A throwaway id on the CLAIM path, matching the neutral duplicate-registration response.
        //
        // The claim path returned the existing account's real id (its OIDC `sub`) while the duplicate
        // path returns a fresh Guid — so an anonymous caller could tell the two apart by whether the
        // id they got back later resolved, and when AllowPasswordlessAccountClaim is on that is a
        // deterministic "does a passwordless account exist for this address" oracle that also hands
        // over the subject identifier. The client does not use this value; only the neutrality of the
        // two responses matters.
        return TypedResults.Json(
            new RegistrationSuccess
            {
                Success = true,
                UserId = isUpgrade ? Guid.NewGuid().ToString("D") : user.Id,
            },
            AuthagonalJsonContext.Default.RegistrationSuccess,
            statusCode: 201);
    }

    /// <summary>
    /// GET /api/auth/confirm-email — renders a one-click confirmation page. Read-only by design.
    /// </summary>
    /// <remarks>
    /// Confirmation is a state change, so it belongs on a POST. Every mail security product in the
    /// enterprise market (Defender for Office Safe Links, Proofpoint, Mimecast) fetches the URLs in
    /// inbound mail, as do link prefetchers and chat unfurlers. When the GET performed the confirmation,
    /// those fetches consumed the single-use token and the real user arrived to "this link has already
    /// been used" — most reliably for exactly the enterprise customers who matter most. Scanners do not
    /// submit forms, so the button is what makes this survive them.
    ///
    /// No script: the auth host's CSP allows inline styles but not inline script, and an auto-submitting
    /// page would hand the token straight back to any scanner that executes JavaScript.
    /// </remarks>
    private static async Task<IResult> ConfirmEmailPageAsync(
        HttpContext httpContext,
        IUserStore userStore,
        IStringLocalizer<SharedMessages> localizer,
        CancellationToken ct)
    {
        var token = httpContext.Request.Query["token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
            return ConfirmPage(httpContext.Request.PathBase, localizer, "ConfirmEmail_MissingHeading", "ConfirmEmail_MissingBody", null);

        // Read-only inspection, so the page can say something useful before the user clicks. Nothing
        // here writes, so a scanner reaching it changes nothing.
        var (email, expired, stamp, signIn) = InspectConfirmToken(token);
        if (email is null)
            return ConfirmPage(httpContext.Request.PathBase, localizer, "ConfirmEmail_InvalidHeading", "ConfirmEmail_InvalidBody", null);
        if (expired)
            return ConfirmPage(httpContext.Request.PathBase, localizer, "ConfirmEmail_ExpiredHeading", "ConfirmEmail_ExpiredBody", null, signIn);

        // The security stamp in the token is checked BEFORE anything account-specific is rendered.
        //
        // It was not checked at all on this path: InspectConfirmToken verifies no integrity, only that
        // the value is base64 splitting into three "||" segments with a parseable expiry — so anyone
        // could forge a token for any address. The page then read the store with that attacker-chosen
        // email and branched the heading on real account state, reporting "this address has a confirmed
        // account" versus "it does not", and distinguishing an account mid-passwordless-claim as a
        // bonus. One anonymous, unthrottled GET undid the dummy PBKDF2 hash on login, the neutral 201
        // on duplicate registration and the randomised forgot-password delay.
        //
        // A forged token now renders exactly what a valid-but-unconfirmed one does, so the response
        // carries no information about whether the address exists.
        // Fixed-time for the same reason as the POST below: `stamp` is the attacker-supplied half of a
        // MAC-less token, and this route is anonymous, unthrottled and cheaper to grind than the POST,
        // so an ordinal compare that short-circuits on the first differing byte is the better oracle of
        // the two. (This site post-dated the sweep that fixed the other two.)
        var user = await userStore.FindByEmailAsync(email, ct);
        var stampMatches = user is not null
            && !string.IsNullOrEmpty(user.SecurityStamp)
            && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(user.SecurityStamp), Encoding.UTF8.GetBytes(stamp ?? ""));

        if (stampMatches && user!.EmailConfirmed && string.IsNullOrWhiteSpace(user.PendingPasswordHash)
            // Following the link accepts an invitation still open, which takes the button: a GET writes nothing.
            && !(httpContext.RequestServices.GetService<IOrganizationMembershipStore>() is { } memberships
                 && await OpenInvitations.AnyAsync(
                     memberships, httpContext.RequestServices.GetService<IOrganizationStore>(), userStore, user, null, ct)))
            return ConfirmPage(httpContext.Request.PathBase, localizer, "ConfirmEmail_AlreadyHeading", "ConfirmEmail_AlreadyBody", null, signIn);

        // The address is not echoed back: it came from the caller, so repeating it confirms nothing
        // and turns the page into a reflector.
        return ConfirmPage(httpContext.Request.PathBase, localizer, "ConfirmEmail_PromptHeading", "ConfirmEmail_PromptBody", token);
    }

    /// <summary>
    /// Decodes a confirmation token without touching the store. Returns (email, expired, stamp, sign-in).
    /// </summary>
    /// <remarks>
    /// This performs no integrity check — it cannot, since it reads no store — so <c>stamp</c> is an
    /// unverified claim about which account the token is for. Callers MUST compare it against the
    /// resolved user's <c>SecurityStamp</c> before rendering or returning anything that depends on
    /// that account existing.
    /// </remarks>
    private static (string? Email, bool Expired, string? Stamp, EmailedSignIn SignIn) InspectConfirmToken(string token)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(token)).Split("||");
            if (parts.Length < 3) return (null, false, null, default);
            if (!long.TryParse(parts[2], out var expiresAtUnix)) return (null, false, null, default);
            return (parts[1], DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expiresAtUnix, parts[0],
                EmailedSignIn.FromToken(parts));
        }
        catch
        {
            return (null, false, null, default);
        }
    }

    /// <summary>
    /// The confirmation page. Deliberately tiny and dependency-free so it renders identically for every
    /// tenant without pulling the SPA in. A form post, never a redirect or a script.
    /// </summary>
    /// <remarks>
    /// Text comes from <c>SharedMessages</c> in the culture <c>UseRequestLocalization</c> resolved for the
    /// request (query string, cookie, then Accept-Language: a link opened from an email is a plain browser
    /// navigation, so Accept-Language is what normally decides). <c>lang</c>/<c>dir</c> follow that culture.
    /// The layout is centred and uses no physical left/right properties, so it needs no mirroring beyond
    /// <c>dir</c>.
    /// </remarks>
    private static IResult ConfirmPage(
        PathString pathBase, IStringLocalizer<SharedMessages> localizer, string headingKey, string bodyKey,
        string? token, EmailedSignIn signIn = default)
    {
        var heading = localizer[headingKey].Value;
        var body = localizer[bodyKey].Value;
        var action = token is null
            ? $"<a class=\"btn\" href=\"{HtmlEncoder.Default.Encode(signIn.LoginUrl(pathBase))}\">{HtmlEncoder.Default.Encode(localizer["ConfirmEmail_SignInButton"].Value)}</a>"
            : $"""
               <form method="post" action="{HtmlEncoder.Default.Encode($"{pathBase}/api/auth/confirm-email")}">
                 <input type="hidden" name="token" value="{HtmlEncoder.Default.Encode(token)}" />
                 <button class="btn" type="submit">{HtmlEncoder.Default.Encode(localizer["ConfirmEmail_ConfirmButton"].Value)}</button>
               </form>
               """;

        var html = $$"""
            <!doctype html><html {{HtmlDocumentLocale.HtmlAttributes()}}><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta name="robots" content="noindex,nofollow">
            <title>{{HtmlEncoder.Default.Encode(heading)}}</title>
            <style>
              body { font:16px/1.55 -apple-system,Segoe UI,Roboto,sans-serif; color:#1c1e22;
                     display:flex; min-height:100vh; margin:0; align-items:center; justify-content:center; }
              main { max-width:26rem; padding:2rem; text-align:center; }
              h1 { font-size:1.35rem; margin:0 0 .5rem; }
              p { color:#5b6270; margin:0 0 1.75rem; }
              .btn { display:inline-block; background:#1c1e22; color:#fff; border:0; border-radius:6px;
                     padding:.7rem 1.4rem; font:inherit; cursor:pointer; text-decoration:none; }
            </style></head><body><main>
            <h1>{{HtmlEncoder.Default.Encode(heading)}}</h1>
            <p>{{HtmlEncoder.Default.Encode(body)}}</p>
            {{action}}
            </main></body></html>
            """;

        // The page embeds the confirmation token in a form field, so it must not be stored by a shared
        // cache or a proxy. Results.Content sets no cache headers, which leaves an HTML response
        // heuristically cacheable.
        return Results.Text(html, "text/html; charset=utf-8").WithNoStore();
    }

    /// <summary>Marks a response no-store, for bodies that carry a single-use token.</summary>
    private static IResult WithNoStore(this IResult inner) => new NoStoreResult(inner);

    private sealed class NoStoreResult(IResult inner) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers.Pragma = "no-cache";
            return inner.ExecuteAsync(httpContext);
        }
    }

    private static async Task<IResult> ConfirmEmailAsync(
        HttpContext httpContext,
        IUserStore userStore,
        IClientStore clientStore,
        IMfaStore? mfaStore,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        IEnumerable<IAuthHook> authHooks,
        IProvisioningOrchestrator provisioning,
        IRateLimiter rateLimiter,
        SignInRuleService signInRules,
        ISsoDomainStore ssoDomainStore,
        IOptions<AuthOptions> authOptions,
        ITenantContext tenantContext,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // Accept token from query string (email link click) or JSON body
        var token = httpContext.Request.Query["token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token) && httpContext.Request.HasJsonContentType())
        {
            var body = await httpContext.Request.ReadFromJsonAsync<ConfirmEmailRequest>(ct);
            token = body?.Token;
        }
        if (string.IsNullOrWhiteSpace(token) && httpContext.Request.HasFormContentType)
        {
            var form = await httpContext.Request.ReadFormAsync(ct);
            token = form["token"].FirstOrDefault();
        }

        // The confirm page posts a form and expects to land somewhere human-readable; programmatic
        // callers post JSON and keep the JSON contract they already have.
        var wantsHtml = httpContext.Request.HasFormContentType;

        if (string.IsNullOrWhiteSpace(token))
            return JsonResults.Error("invalid_request", "Token is required.");

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(token));
        }
        catch
        {
            return JsonResults.Error("invalid_token", "Invalid token format.");
        }

        var parts = decoded.Split("||");
        if (parts.Length < 3)
            return JsonResults.Error("invalid_token", "Invalid token format.");

        var securityStamp = parts[0];
        var email = parts[1];
        var signIn = EmailedSignIn.FromToken(parts);

        if (!long.TryParse(parts[2], out var expiresAtUnix) ||
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expiresAtUnix)
        {
            return JsonResults.Error("token_expired", "This verification link has expired.");
        }

        // One response for every way this can fail, and a per-source budget on attempts.
        //
        // The token is base64(stamp || email || exp) with NO MAC, so the email half is entirely
        // attacker-chosen and the stamp can be garbage — and this handler resolved the account from that
        // address and then branched three ways on real account state: "no such account", "exists and is
        // confirmed" (a 200, reporting success for a stamp that did not match), and "exists and is not
        // confirmed". Two of those differed only in wording, and the third was a different status code
        // entirely. Anonymous, unthrottled, and replayable: an account-existence and
        // confirmation-state oracle over the whole directory.
        //
        // Two of the three are now byte-identical: "no such account" and "exists, stamp did not match, not
        // confirmed" both answer UniformFailure, which removes the wording difference that distinguished them.
        // The third — "exists and IS confirmed" — still answers 200, because that is the double-click case and
        // the useful answer; see the comment at that branch for why closing it needs the token to carry a MAC
        // rather than a different message, and why that is not bundled here.
        IResult UniformFailure() => wantsHtml
            ? Results.Redirect(signIn.LoginUrl(httpContext.Request.PathBase, "error=verification_invalid"))
            : JsonResults.Error("invalid_token",
                "This verification link is not valid. If you have already confirmed this address, sign in.");

        if (await rateLimiter.IsRateLimitedAsync(
                $"confirm-email|{Services.Cluster.InternalEndpointGuard.SourceQuotaKey(httpContext)}",
                20, TimeSpan.FromMinutes(1), ct))
        {
            return JsonResults.Error("too_many_requests", "Too many attempts. Please try again later.");
        }

        var user = await userStore.FindByEmailAsync(email, ct);
        if (user is null)
            return UniformFailure();

        // Fixed-time: the stamp is the ONLY thing authorising this state change. The confirmation
        // token is base64(stamp || email || exp) and carries no MAC, so an ordinal compare that
        // short-circuits on the first differing byte leaks the stamp prefix to anyone who can time
        // the endpoint — and the email half of the token is attacker-chosen, so the request can be
        // replayed freely while the guess is refined.
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(user.SecurityStamp ?? ""), Encoding.UTF8.GetBytes(securityStamp)))
        {
            // Already confirmed by an earlier click (or by a scanner that beat the user to it). The
            // link's assertion — this address is verified — is TRUE, so saying "invalid" is both wrong
            // and unactionable. Only report failure when there is genuinely nothing confirmed.
            // A pending claim is excluded: completing it needs the live stamp, so that
            // case really has failed and must not be reported as success.
            // Already confirmed by an earlier click (or by a scanner that beat the user to it). The link's
            // assertion — this address is verified — is TRUE, so saying "invalid" is both wrong and
            // unactionable: this is the double-click, back-button and second-device case.
            //
            // This branch IS still an existence oracle, and a narrower one than before rather than none: it
            // distinguishes "exists and is confirmed" from every other outcome, to an anonymous caller who
            // supplied the address. It cannot be closed by rewording, because the 200 is the useful answer.
            // The root enabler is that the token is base64(stamp || email || exp) with NO MAC, so anyone can
            // mint one for any address — MAC it and only a recipient of the email can ask the question at all,
            // at which point answering honestly is safe. That is a token-format migration with in-flight links
            // to carry, so it is deliberately NOT bundled into this change; the throttle above bounds the
            // oracle in the meantime and the other two outcomes are now indistinguishable from each other.
            if (user.EmailConfirmed && string.IsNullOrWhiteSpace(user.PendingPasswordHash))
            {
                logger.LogInformation("Email confirmation replayed for {UserId} — already confirmed", user.Id);
                return wantsHtml
                    ? Results.Redirect(signIn.LoginUrl(httpContext.Request.PathBase, "email_confirmed=1"))
                    : TypedResults.Json(
                        new ConfirmEmailResponse { Message = "Email confirmed successfully.", AppLink = null },
                        AuthagonalJsonContext.Default.ConfirmEmailResponse);
            }

            return UniformFailure();
        }

        // Passwordless-account claim completion: this click IS the fresh ownership proof the claim
        // was waiting for. Run the downstream conversion FIRST (it may reject — e.g. seat policy),
        // then discard the staged credential; the answer leads the clicker to choose a password. Side
        // effects run to completion regardless of the caller's abort token (same shielding as registration).
        var claimed = false;
        // The claim removed what a moved account had before (see MovedAddress).
        var startedAfresh = false;
        // The staged claim JSON, kept across the provisioning round-trip so the rebase below can re-apply
        // the claimed attributes onto the row it re-reads.
        string? stagedClaimJson = null;
        if (!string.IsNullOrWhiteSpace(user.PendingPasswordHash))
        {
            // The link must be the one issued FOR this staged claim. If someone else staged one
            // after this link was sent, the digests differ and we refuse rather than applying what
            // they staged on this click.
            //
            // This used to accept a link carrying no "pc=" field at all, to avoid breaking claims that
            // were in flight across the deploy that introduced the binding. That grace period is the
            // hole: an unbound link is not a historical artefact, it is something the tree still mints
            // today. POST /api/v1/profile/{id}/send-verification-email (Admin/UserEndpoints.cs) and the
            // admin-create link both issue bare tokens with no pc= segment, and either one can be
            // requested while a claim is pending. The genuine owner clicks the ordinary-looking
            // verification mail they were expecting and installs an attacker's password, with nothing in
            // the message saying a credential was set.
            //
            // So it fails closed: while a credential is staged, only a link bound to that exact
            // credential may promote it.
            var boundDigest = parts.FirstOrDefault(p => p.StartsWith("pc=", StringComparison.Ordinal))?[3..];
            if (boundDigest is null ||
                !string.Equals(boundDigest, StagedCredentialDigest(user.PendingPasswordHash), StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "Passwordless-claim link for user {UserId} does not match the currently staged credential; refusing to promote",
                    user.Id);
                return wantsHtml
                    ? Results.Redirect(signIn.LoginUrl(httpContext.Request.PathBase, "error=claim_superseded"))
                    : JsonResults.Error("claim_superseded",
                        "Another claim was submitted for this account. Request a new verification link.");
            }

            // Moved to this address by a directory, and no password can sign in at it since the claim was made: its
            // company login would go for a password that opens nothing. Nothing is removed, and the link stays good.
            if (MovedAddress.IsMarked(user)
                && !await MovedAddress.PasswordCanSignInAsync(user.Email, ssoDomainStore, signInRules, ct))
            {
                logger.LogInformation(
                    "Passwordless claim of user {UserId} refused: no password can sign in at its new address", user.Id);
                return wantsHtml
                    ? Results.Redirect(signIn.LoginUrl(httpContext.Request.PathBase, $"error={MovedAddress.ContactAdminErrorCode}"))
                    : JsonResults.Error(MovedAddress.ContactAdminErrorCode, MovedAddress.ContactAdminMessage, 403);
            }

            // This click IS the fresh ownership proof. Apply the staged attributes (in memory)
            // so the downstream conversion sees the claim's signup context (org name, etc.), then run it.
            ApplyPendingClaim(user);
            try
            {
                await provisioning.ReprovisionAsync(user, CancellationToken.None);
            }
            catch (ProvisioningException ex)
            {
                // Claim fails cleanly: reload a CLEAN copy so none of the staged attributes
                // applied above persist, then drop the staged credential + claim. The account stays
                // passwordless (federation login intact) and remains claimable — victim data untouched.
                //
                // Re-read by ID, not by email. This resolved through FindByEmailAsync(email) — the
                // attacker-supplied half of the token, through the MUTABLE email index — while the success
                // path below had already been moved onto the stable key. If the account's address changed
                // during the round-trip (an admin PATCH, a SCIM replace) and another account came to own the
                // original one, this read returned THE OTHER USER: it then dropped their staged credential
                // and rotated their security stamp, signing out every session they had and invalidating any
                // claim link outstanding for them, while the account actually being operated on kept its
                // staged credential. A null read means the row is gone, and there is nothing to clean up.
                var clean = await userStore.GetAsync(user.Id, CancellationToken.None);
                if (clean is not null)
                {
                    clean.PendingPasswordHash = null;
                    clean.PendingClaimJson = null;
                    clean.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                    clean.UpdatedAt = DateTimeOffset.UtcNow;
                    try
                    {
                        await userStore.UpdateAsync(clean, CancellationToken.None);
                    }
                    catch (UserNotFoundException)
                    {
                        // Deleted since the read: nothing to clean up.
                    }
                }
                logger.LogWarning(ex, "Passwordless-claim conversion rejected for user {UserId}", user.Id);
                return wantsHtml
                    ? Results.Redirect(signIn.LoginUrl(httpContext.Request.PathBase, $"error=provisioning_rejected&error_description={Uri.EscapeDataString(ex.Message)}"))
                    : JsonResults.Error("provisioning_rejected", ex.Message);
            }

            // A directory moved the account to this address, and this click is somebody new proving it: what the
            // account had before goes, as at a reset. The mark stands until the write below.
            if (MovedAddress.IsMarked(user))
            {
                var unproven = true;
                try
                {
                    await FederatedAdoptionReset.RemoveEarlierSignInMethodsAsync(
                        user.Id, userStore, mfaStore, grantStore, revokedTokenStore, logger, keepMailedPasswordLinks: false,
                        stillCalledFor: account => unproven = MovedAddress.IsMarked(account)
                            && string.Equals(account.NormalizedEmail, user.NormalizedEmail, StringComparison.Ordinal),
                        CancellationToken.None);
                }
                catch (InvalidOperationException) when (!unproven)
                {
                    return ChangedMidConfirmation();
                }
                startedAfresh = true;
            }

            user.PendingPasswordHash = null;
            // Kept for the rebase below, which re-applies the staged attributes onto the re-read row. Nulling
            // this here and nowhere retaining it is how the claimed attributes came to be destroyed rather
            // than deferred.
            stagedClaimJson = user.PendingClaimJson;
            user.PendingClaimJson = null;
            claimed = true;
            logger.LogInformation("Passwordless account claimed by {UserId} after fresh verification", user.Id);
        }

        // The answer when the account is deleted under this request, whether the re-read or the write finds out.
        IResult DeletedMidConfirmation()
        {
            logger.LogWarning(
                "Email confirmation for user {UserId} found no stored row — the account was deleted while "
                + "the confirmation was in flight. Nothing written.", user.Id);
            return ChangedMidConfirmation();
        }

        // The answer when the account is no longer the one the link was followed for.
        IResult ChangedMidConfirmation() => wantsHtml
            ? Results.Redirect(signIn.LoginUrl(httpContext.Request.PathBase, "error=invalid_token"))
            : JsonResults.Error("invalid_token", "This verification link is no longer valid.");

        // Rebase onto the stored row before writing, rather than writing the instance held across the
        // provisioning round-trip.
        //
        // That round-trip is a network call to a downstream app and can take seconds. This instance was read
        // before it, so every field on it is a pre-round-trip copy. PersistMergeAsync used to copy the
        // post-merge revision onto it so this write would pass the store's concurrency guard — which
        // defeated the guard rather than satisfying it: the revision handed over was genuinely current, so
        // the guard had nothing to object to, while the PasswordHash, lockout state, roles and profile being
        // written were all stale. An admin password reset or a lockout landing during the round-trip was
        // silently reverted here. That is finding #115 again, through a door the store cannot see.
        //
        // Re-reading and re-applying only what THIS handler decides is the fix: a concurrent write that
        // moved the row survives, and a genuine conflict now surfaces from UpdateAsync instead of being
        // laundered past it.
        var confirmed = await userStore.GetAsync(user.Id, CancellationToken.None);
        if (confirmed is null)
        {
            // The row is GONE — deleted during the provisioning round-trip by a SCIM deprovision, an admin
            // delete, or a GDPR erasure. There is nothing to rebase onto and nothing to confirm.
            //
            // This used to be `?? user`, which fell back to writing the pre-round-trip instance: exactly the
            // stale full-row write the rebase exists to eliminate, and worse than the original defect,
            // because UpdateAsync CREATES the row when it is absent on all three persistent providers. A
            // deleted account came back with EmailConfirmed = true and, on the claim path, the claimant's
            // promoted password — no concurrency guard consulted, nothing logged. Erasing an account while
            // its owner had a verification link open silently un-erased it.
            return DeletedMidConfirmation();
        }

        if (claimed && !ReferenceEquals(confirmed, user))
        {
            // Only on the claim path, and only what this handler decides.
            confirmed.PendingPasswordHash = null;

            // The staged attributes have to come across too. ApplyPendingClaim put them on `user` before the
            // round-trip so the downstream conversion could see the claim's signup context, and the rebase
            // then dropped them while nulling PendingClaimJson in the same breath — so the claimed
            // attributes were not deferred, they were destroyed, unrecoverably. The failure path above
            // reloads a clean copy specifically "so none of the staged attributes applied above
            // persist", which is only a meaningful precaution if the success path persists them.
            //
            // Re-applied from the staged JSON rather than copied off `user`, so only what the claim
            // actually staged moves, and nothing a concurrent write changed is overwritten by whatever
            // `user` happened to be holding.
            confirmed.PendingClaimJson = stagedClaimJson;
            ApplyPendingClaim(confirmed);
            confirmed.PendingClaimJson = null;
        }

        // The token proved control of ONE address — parts[1], the value `email` holds — and the stamp check
        // that authorised this request was made against the snapshot read before the provisioning round-trip.
        // Neither is re-evaluated by the re-read, so if the account's address changed while the round-trip
        // was in flight (an admin PATCH or a SCIM replace; nothing in the tree sets EmailConfirmed=false on
        // an address change), EmailConfirmed=true was being stamped onto an address nobody had proved, and
        // RunOnEmailConfirmedAsync fired with it. /connect/userinfo then asserts email_verified=true for it.
        if (!string.Equals(confirmed.NormalizedEmail, email.ToUpperInvariant(), StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Email confirmation for user {UserId} was issued for a different address than the account now "
                + "holds; refusing to mark the current address verified.", user.Id);
            return ChangedMidConfirmation();
        }

        // A claim completes only on an account whose earlier sign-in methods went first, where it was moved here.
        if (claimed && !startedAfresh && MovedAddress.IsMarked(confirmed))
            return ChangedMidConfirmation();
        // With a claim, somebody new has proven the address. Without one the click does not say who clicked: the address
        // is confirmed, and what the account had before still does not open it.
        if (startedAfresh)
            MovedAddress.Clear(confirmed);

        // The stamp moves, ending every session, when the click changes what signs in or what is vouched for. On a
        // confirmed account with nothing staged it only accepts an invitation.
        var rotates = !confirmed.EmailConfirmed || claimed;
        confirmed.EmailConfirmed = true;
        // Left off an account with no room for it, so that the link still does what it was mailed for.
        UserInviteOperations.NoteAccepted(confirmed, confirmed.Email, logger);
        // The click leaves a claimed account with no password. Should the page where one is chosen be closed, this is
        // how forgot-password knows the address was proven.
        if (claimed)
            PasswordlessClaim.NoteConfirmed(confirmed, logger);
        if (rotates)
            confirmed.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        confirmed.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await userStore.UpdateAsync(confirmed, CancellationToken.None);
        }
        catch (UserNotFoundException)
        {
            // Deleted between the re-read and the write. Nothing was confirmed, so no hook hears of it.
            return DeletedMidConfirmation();
        }
        user = confirmed;

        logger.LogInformation("Email confirmed for user {UserId}", user.Id);

        // Notify hooks (e.g. the Cloud lifts the unverified-tenant user cap when the owner confirms).
        await authHooks.RunOnEmailConfirmedAsync(user.Id, user.Email, ct);

        // The confirm page's form post lands the user on the login page, not raw JSON; the
        // programmatic POST path keeps the JSON contract (with the resolved continue-to-app link).
        // On the login page the returnUrl takes precedence over the client's own app, so a person who was
        // mid-journey (an invite accept, say) resumes THAT journey.
        // A claim leaves the account with no password: whoever clicked chooses one now, on the page a reset link
        // opens, with a token of the same kind. That page carries the sign-in on as a mailed reset link does, so a
        // returnUrl that does not lead back to this server ends here, and only the client it names goes on.
        var setPassword = claimed
            ? signIn.SetPasswordPath(
                await PasswordResetTokens.MintAsync(grantStore, user, signIn.ClientId, authOptions.Value, ct),
                tenantContext.Issuer)
            : null;

        if (wantsHtml)
            return Results.Redirect(setPassword is null
                ? signIn.LoginUrl(httpContext.Request.PathBase, "email_confirmed=1")
                : $"{httpContext.Request.PathBase}{setPassword}");

        var appLink = await ResolveAppLinkAsync(clientStore, signIn.ClientId, ct);
        return TypedResults.Json(
            new ConfirmEmailResponse
            {
                Message = "Email confirmed successfully.",
                AppLink = appLink,
                SetPasswordUrl = setPassword is null ? null : $"{tenantContext.Issuer}{setPassword}",
            },
            AuthagonalJsonContext.Default.ConfirmEmailResponse);
    }

    /// <summary>
    /// The sign-out the OP's own login app calls.
    /// </summary>
    /// <remarks>
    /// This used to drop the cookie and nothing else — no Logout Tokens, no front-channel URIs, and no
    /// revocation of session-bound grants — while <c>/connect/endsession</c> did all three. Two sign-out paths
    /// in one product disagreeing about what "logged out" means, and this is the path most users traverse,
    /// because it is the one the login app's own Sign out button invokes.
    /// <para>
    /// So every relying party went on believing the user was present, and the refresh tokens and authorization
    /// codes minted for that session stayed in the store and stayed usable — after the user had, as far as they
    /// could tell, logged out. Discovery advertises <c>backchannel_logout_supported</c> and
    /// <c>frontchannel_logout_supported</c> unconditionally, and the configuration docs promise a signed logout
    /// token to each client's registered URI, so the documented behaviour was the one this endpoint did not
    /// implement.
    /// </para>
    /// </remarks>
    private static async Task<IResult> LogoutAsync(
        HttpContext httpContext,
        IClientStore clientStore,
        IGrantStore grantStore,
        IKeyManager keyManager,
        ITenantContext tenantContext,
        IHttpClientFactory httpClientFactory,
        CancellationToken ct)
    {
        // Read off the live principal, before anything is dropped.
        var subjectId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? httpContext.User.FindFirstValue("sub");
        var sessionId = httpContext.User.FindFirstValue("sid");

        // Same termination as /connect/endsession, by construction rather than by duplication.
        var termination = await SessionTermination.NotifyAndRevokeAsync(
            httpContext, subjectId, sessionId, clientStore, grantStore, keyManager,
            tenantContext, httpClientFactory, ct);

        // Before the cookie goes: the principal is where the (user, connection, sid) key lives.
        await UpstreamSessionCleanup.RemoveForPrincipalAsync(httpContext, ct);
        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        return TypedResults.Json(
            new LogoutResponse { FrontChannelLogoutUris = termination.FrontChannelUris },
            AuthagonalJsonContext.Default.LogoutResponse);
    }

    private static async Task<IResult> ForgotPasswordAsync(
        ForgotPasswordRequest request,
        HttpContext httpContext,
        IUserStore userStore,
        IGrantStore grantStore,
        IEmailService emailService,
        ITenantContext tenantContext,
        TurnstileVerifier turnstile,
        IRateLimiter rateLimiter,
        IOptions<AuthOptions> authOptions,
        SignInRuleService signInRules,
        ISsoDomainStore ssoDomainStore,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // Per-SOURCE cap, first thing and before any store read.
        //
        // The per-email cap further down bounds how much mail one victim receives, and that was the only
        // bound here: a single caller could walk an address list and have this server deliver one mail per
        // address — from the tenant's own verified sending domain — plus one anonymous user-store lookup
        // per attempt, whether or not the account exists. Turnstile is opt-in and off by default, so it is
        // not the missing bound either; it is also an outbound HTTP call per request, which is itself
        // worth throttling in front of. Register has always had this cap; forgot-password is the same
        // primitive without even needing an account.
        // Through SourceQuotaKey, not Connection.RemoteIpAddress. That value is whatever X-Forwarded-For
        // said whenever the immediate peer falls in the default-trusted private ranges, so this cap — the
        // only bound on walking an address list — was mintable per request by varying one header. The
        // registration and DCR limiters were fixed for exactly that; this site was missed.
        var sourceIp = Services.Cluster.InternalEndpointGuard.SourceQuotaKey(httpContext);
        var resetOpts = authOptions.Value;
        if (await rateLimiter.IsRateLimitedAsync(
                $"pwreset|from|{sourceIp}", resetOpts.MaxPasswordResetsPerIp,
                TimeSpan.FromMinutes(resetOpts.PasswordResetWindowMinutes), ct))
        {
            // A source-keyed cap says nothing about any account, so a real 429 here leaks nothing the
            // enumeration-neutral success response is protecting.
            return JsonResults.Error("rate_limited", "Too many password reset requests. Please try again later.", 429);
        }

        // Cloudflare Turnstile (opt-in): reject bots before issuing reset tokens / sending mail.
        // A captcha result is independent of account existence, so this leaks no enumeration signal.
        if (turnstile.Enabled && !await turnstile.VerifyAsync(request.TurnstileToken, httpContext.Connection.RemoteIpAddress?.ToString(), ct))
            return JsonResults.Error("captcha_failed", 400);

        // Always return success to prevent email enumeration
        if (string.IsNullOrWhiteSpace(request.Email))
            return TypedResults.Json(new SuccessResponse(), AuthagonalJsonContext.Default.SuccessResponse);

        // The typed address's organisation sign-in rule (D-7): a password it does not allow is not reset
        // either, and no mail is sent. Before the account lookup, so the refusal is the domain's and says
        // nothing of whether the account exists.
        var signInRule = await signInRules.EvaluateAsync(request.Email, OrganizationSignInRules.Password, ct: ct);
        if (!signInRule.IsAllowed)
        {
            logger.LogInformation(
                "Password reset request refused by the sign-in rule of organisation {OrganizationId} ({Error})",
                signInRule.Rule?.OrganizationId, signInRule.Error);
            return SignInRuleResults.Refused(signInRule);
        }

        var user = await userStore.FindByEmailAsync(request.Email, ct);
        if (user is null)
        {
            // The address is neither logged nor validated before logging, and this endpoint is
            // anonymous — so the log took arbitrary caller-controlled text (CR/LF for forged entries
            // in a line-oriented sink, control characters, unbounded length) and, for a real address,
            // recorded PII about someone who never used the service. Only the domain is kept, which
            // is what the line is actually diagnostic for — and the domain is still caller-controlled
            // text (everything after the last '@'), so it goes through LogSafe rather than raw.
            logger.LogInformation(
                "Password reset requested for a non-existent account in domain {Domain}",
                Authagonal.Core.Services.LogSafe.Text(Authagonal.Core.Services.EmailDomain.Of(request.Email)));
            // Artificial delay to prevent timing-based email enumeration
            await Task.Delay(TimeSpan.FromMilliseconds(100 + RandomNumberGenerator.GetInt32(200)), ct);
            return TypedResults.Json(new SuccessResponse(), AuthagonalJsonContext.Default.SuccessResponse);
        }

        // An SSO-only account has no password to reset. Sending a reset link for one turns "control of the
        // mailbox" into "a local password login", which is the step that converts an email repointing (via
        // SCIM PATCH, or a squatted federated account) into full takeover of the federated identity — the
        // local password then satisfies sign-in for the same `sub` at every relying party, bypassing the
        // upstream IdP and whatever conditional access it enforces. Enumeration-neutral: same success
        // response, no email sent.
        // An account a directory moved to this address, which nobody has proven since, is sent one all the same: its
        // company login may never assert the new address, and the reset leaves none of the account's earlier sign-in
        // methods beside the password it sets. Not where that password could not sign in, as at a domain routed to a
        // connection: the reset would only take the company login away. An administrator opens the account there.
        // An account with no password is sent one only to finish a claim of it that the address's reader confirmed.
        if (MovedAddress.IsMarked(user)
            ? !await MovedAddress.PasswordCanSignInAsync(user.Email, ssoDomainStore, signInRules, ct)
            : string.IsNullOrEmpty(user.PasswordHash)
                && !await PasswordlessClaim.AwaitsPasswordAsync(user, resetOpts, ssoDomainStore, signInRules, ct))
        {
            logger.LogInformation(
                "Password reset requested for user {UserId}, who has no password to reset or could not sign in with a new one",
                user.Id);
            await Task.Delay(TimeSpan.FromMilliseconds(100 + RandomNumberGenerator.GetInt32(200)), ct);
            return TypedResults.Json(new SuccessResponse(), AuthagonalJsonContext.Default.SuccessResponse);
        }

        // Per-email rate limit so a single address can't be flooded with reset emails regardless of
        // source IP (the per-IP strict limiter alone doesn't bound emails to one victim). Stay
        // enumeration-neutral: when over the cap, skip sending but return the same success response.
        var rlOpts = authOptions.Value;
        if (await rateLimiter.IsRateLimitedAsync($"pwreset|{user.Email}", rlOpts.MaxPasswordResetsPerEmail, TimeSpan.FromMinutes(rlOpts.PasswordResetWindowMinutes), ct))
        {
            logger.LogInformation("Password reset rate-limited for user {UserId}", user.Id);
            return TypedResults.Json(new SuccessResponse(), AuthagonalJsonContext.Default.SuccessResponse);
        }

        // Generate a separate single-use reset token (not the security stamp). The data carries the
        // originating client when the forgot form was reached from an authorize flow, so the reset-complete
        // page can offer "continue to {app}".
        var flowReturnUrl = httpContext.Request.Query["returnUrl"].FirstOrDefault();
        var flowClientId = ExtractClientIdFromReturnUrl(flowReturnUrl);
        var resetToken = await PasswordResetTokens.MintAsync(grantStore, user, flowClientId, authOptions.Value, ct);

        var issuer = tenantContext.Issuer;
        // The login SPA is mounted under /login (App basename), so the reset page lives at
        // /login/reset-password — the link must include that prefix or it renders a blank page.
        var callbackUrl = $"{issuer}/login/reset-password?p={Uri.EscapeDataString(resetToken)}"
            + SignInForResetLink(flowReturnUrl, issuer);

        try
        {
            await emailService.SendPasswordResetEmailAsync(user.Email, callbackUrl, ct);
            logger.LogInformation("Password reset email sent to user {UserId}", user.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send password reset email to user {UserId} (domain {Domain})",
                user.Id, LogSafe.Text(EmailDomain.Of(user.Email)));
        }

        return TypedResults.Json(new SuccessResponse(), AuthagonalJsonContext.Default.SuccessResponse);
    }

    private static async Task<IResult> ResetPasswordAsync(
        ResetPasswordRequest request,
        HttpContext httpContext,
        IUserStore userStore,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        IClientStore clientStore,
        IMfaStore? mfaStore,
        PasswordHasher passwordHasher,
        PasswordValidator passwordValidator,
        PasswordPolicy passwordPolicy,
        TurnstileVerifier turnstile,
        IStringLocalizer<SharedMessages> localizer,
        IEnumerable<IAuthHook> authHooks,
        SignInRuleService signInRules,
        ISsoDomainStore ssoDomainStore,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // Cloudflare Turnstile (opt-in): gate the token-redemption path against automated abuse.
        if (turnstile.Enabled && !await turnstile.VerifyAsync(request.TurnstileToken, httpContext.Connection.RemoteIpAddress?.ToString(), ct))
            return JsonResults.Error("captcha_failed", 400);

        if (string.IsNullOrWhiteSpace(request.Token))
            return JsonResults.Error("invalid_token", localizer["Auth_ResetTokenRequired"].Value);

        if (string.IsNullOrWhiteSpace(request.NewPassword))
            return JsonResults.Error("password_required", localizer["Auth_PasswordRequired"].Value);

        // Validate password strength
        var (isValid, validationError) = passwordValidator.Validate(request.NewPassword, passwordPolicy);
        if (!isValid)
            return JsonResults.Error("weak_password", validationError!);

        // Look up the reset token grant by its hash
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Token))).ToLowerInvariant();
        var grant = await grantStore.GetAsync(tokenHash, ct);

        if (grant is null || grant.Type != PasswordResetTokens.GrantType)
            return JsonResults.Error("invalid_token", localizer["Auth_InvalidToken"].Value);

        // Check expiration
        if (DateTimeOffset.UtcNow > grant.ExpiresAt)
        {
            await grantStore.RemoveAsync(tokenHash, ct);
            return JsonResults.Error("token_expired", localizer["Auth_TokenExpired"].Value);
        }

        // Check if already consumed (single-use)
        if (grant.ConsumedAt is not null)
        {
            await grantStore.RemoveAsync(tokenHash, ct);
            return JsonResults.Error("token_expired", localizer["Auth_TokenUsedOrExpired"].Value);
        }

        // Data is the user id and, where the flow had one, its originating client, stamped by ForgotPasswordAsync.
        // A token the sign-in gate minted was never mailed, so redeeming it proves the password, not the mailbox.
        var (userId, flowClientId, mailed) = PasswordResetTokens.Read(grant.Data);
        var user = await userStore.GetAsync(userId, ct);
        if (user is null)
        {
            await grantStore.RemoveAsync(tokenHash, ct);
            return JsonResults.Error("invalid_token", localizer["Auth_InvalidToken"].Value);
        }

        // A link proves the mailbox it was sent to, and the account may have moved to another address since: it would
        // set the password and confirm an address whose reader never saw the link.
        if (!PasswordResetTokens.SentTo(grant, user.Email))
            return JsonResults.Error("invalid_token", localizer["Auth_InvalidToken"].Value);

        // Moved to this address by a directory, and nobody has proven it since. Only a link known to have been mailed
        // there does: neither the sign-in gate's token nor one that does not say where it went.
        var movedHere = MovedAddress.IsMarked(user);
        if (movedHere && (!mailed || grant.SentToHash is null))
            return JsonResults.Error("invalid_token", localizer["Auth_InvalidToken"].Value);

        // The stored address's organisation sign-in rule (D-7; the request carries no address): a password
        // it does not allow is not set, by a reset link or by an invitation, which redeems this route. Asked
        // at redemption, so a link sent before the rule existed is held by it too. The token is left
        // unspent: the refusal is the rule's, and the link works again within its lifetime if the rule lets
        // password back in.
        var signInRule = await signInRules.EvaluateAsync(user.Email, OrganizationSignInRules.Password, ct: ct);
        if (!signInRule.IsAllowed)
        {
            logger.LogInformation(
                "Password reset for user {UserId} refused by the sign-in rule of organisation {OrganizationId} ({Error})",
                user.Id, signInRule.Rule?.OrganizationId, signInRule.Error);
            return SignInRuleResults.Refused(signInRule);
        }

        // Nothing is written for a deactivated account, so its link is not claimed: it is still there if the account
        // is made active again within the link's lifetime. A deactivation by an administrator or a directory removes
        // the account's links itself.
        if (!user.IsActive)
            return JsonResults.Error("invalid_token", localizer["Auth_InvalidToken"].Value);

        // The domain has been routed to a connection since the link was sent, so the password it sets could not sign
        // in: the company login or the second factors it would take off an account moved here are left, and the link
        // unspent, as above. An invitation sent again has taken them off already, and its link has nothing to take: it
        // goes on, as it proves the address and leaves the account to be opened by the connection's sign-in.
        if (movedHere
            && !await MovedAddress.PasswordCanSignInAsync(user.Email, ssoDomainStore, signInRules, ct)
            && ((await userStore.GetLoginsAsync(userId, ct)).Count > 0
                || (mfaStore is not null && (await mfaStore.GetCredentialsAsync(userId, ct)).Count > 0)))
        {
            logger.LogInformation(
                "Password reset for user {UserId} refused: no password can sign in at its new address", user.Id);
            return JsonResults.Error(MovedAddress.ContactAdminErrorCode, MovedAddress.ContactAdminMessage, 403);
        }

        // The link is claimed before the password is written, so one redemption at a time changes it, and is put
        // back where the password was not changed.
        if (!await grantStore.TryConsumeAsync(tokenHash, ct))
            return JsonResults.Error("token_expired", localizer["Auth_TokenUsedOrExpired"].Value);

        // The account as the link is being redeemed for it. Read before the link was claimed, and an administrator's
        // password change ends the account's links before it writes, so a claim that succeeded read it from before.
        var (email, stampThen, hashThen, organizationThen, multiFactorThen) =
            (user.Email, user.SecurityStamp, user.PasswordHash, user.OrganizationId, user.MfaEnabled);
        // Deactivation is asked for by itself: a directory's does not change the security stamp.
        bool SameAddressAndActive(AuthUser account) =>
            account.IsActive && string.Equals(account.Email, email, StringComparison.OrdinalIgnoreCase);
        // On an account moved here the stamp says nothing, as the reset itself replaces it before the password is
        // written. It is still to be proven, or, where somebody proved it since the earlier password went, has none.
        bool AsTheLinkWasMadeFor(AuthUser account) =>
            SameAddressAndActive(account)
            && (movedHere
                ? MovedAddress.IsMarked(account) || string.IsNullOrEmpty(account.PasswordHash)
                : SameStamp(account.SecurityStamp, stampThen));

        // A first enrolment changes the security stamp too, and takes nothing from a reset: multi-factor was off and is
        // now on with a factor that was confirmed, and the password, address and organisation are as they were. A
        // password set, a deactivation or a move shows in one of those, and an administrator's reset of the second
        // factors turns multi-factor off. A set-up that was never finished is no enrolment. Half way through one, before
        // multi-factor is on, it cannot be told from another change of the stamp, so the reset writes nothing.
        async Task<bool> OnlyEnrolledSinceAsync(AuthUser account) =>
            !movedHere && mfaStore is not null && !multiFactorThen && account.MfaEnabled && SameAddressAndActive(account)
            && string.Equals(account.PasswordHash, hashThen, StringComparison.Ordinal)
            && string.Equals(account.OrganizationId, organizationThen, StringComparison.Ordinal)
            && (await mfaStore.GetCredentialsAsync(account.Id, ct))
                .Any(c => c.Type is MfaCredentialType.Totp or MfaCredentialType.WebAuthn
                    && MfaSetupEndpoints.IsConfirmed(c));

        var passwordHash = passwordHasher.HashPassword(request.NewPassword);
        var securityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var resetLocale = NormalizeLocale(request.Locale);
        var newlyConfirmed = false;
        var provenMeanwhile = false;
        async Task<bool> Reset(AuthUser account)
        {
            // Changed by somebody else since: their change stands. That covers a move to another address too: the
            // sign-in rule above and the proof the link gives are both about the address it had.
            if (!AsTheLinkWasMadeFor(account) && !await OnlyEnrolledSinceAsync(account))
                return false;

            // The mark of a moved address goes in the write that sets the password, after everything the account had
            // before. It goes ahead of the record below, for which it makes room. Where it has gone already, somebody
            // proved the address while this ran.
            if (movedHere)
                provenMeanwhile = !MovedAddress.Clear(account);

            // Reset password and rotate security stamp (invalidates all existing sessions)
            account.PasswordHash = passwordHash;
            PasswordlessClaim.Forget(account);
            account.SecurityStamp = securityStamp;
            account.AccessFailedCount = 0;
            account.LockoutEnd = null;
            // A reset IS the password change a flagged user (PasswordChangeRequired) was told to make.
            account.PasswordChangeRequired = false;
            // Completing a reset proves control of the email, so it also confirms an unverified account:
            // the reset link IS a proof-of-control challenge, and we shouldn't dead-end a user who never
            // verified and then forgot their password.
            // Only a token that was mailed is that proof: the gate's own token (see PasswordResetTokens.GateMarker)
            // leaves the address as it was.
            newlyConfirmed = mailed && !account.EmailConfirmed;
            if (mailed)
            {
                account.EmailConfirmed = true;
                UserInviteOperations.NoteAccepted(account, account.Email, logger);
            }
            // Refresh the stored locale from the reset page's UI language (optional, no extra write).
            if (resetLocale is not null) account.Locale = resetLocale;
            account.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        }

        AccountWriteOutcome outcome;
        AuthUser? written;
        try
        {
            // Whoever has the new address may be somebody else than who had the account: what it had goes first, and
            // the mark stands until it has, so a reset that fails part way leaves the account closed to all of it.
            // Where somebody has proven the address since the account was read, nothing is removed or set.
            if (movedHere)
            {
                var unproven = true;
                try
                {
                    await FederatedAdoptionReset.RemoveEarlierSignInMethodsAsync(
                        userId, userStore, mfaStore, grantStore, revokedTokenStore, logger, keepMailedPasswordLinks: true,
                        stillCalledFor: account => unproven = SameAddressAndActive(account) && MovedAddress.IsMarked(account), ct);
                }
                catch (InvalidOperationException) when (!unproven)
                {
                    return JsonResults.Error("invalid_token", localizer["Auth_InvalidToken"].Value);
                }
            }

            (outcome, written) = await AccountWrite.ApplyAsync(userStore, userId, Reset, ct);
        }
        catch
        {
            await RestoreResetLinkAsync(userStore, userId, AsTheLinkWasMadeFor, grantStore, grant, tokenHash, logger);
            throw;
        }

        // Kept changing under the write, and the link still good: it is put back to be followed again. Anything else
        // that left the password unwritten ends the link.
        if (outcome == AccountWriteOutcome.KeptChanging
            && await RestoreResetLinkAsync(userStore, userId, AsTheLinkWasMadeFor, grantStore, grant, tokenHash, logger))
            return JsonResults.Error("concurrent_update", 409);
        if (written is null)
            return JsonResults.Error("invalid_token", localizer["Auth_InvalidToken"].Value);
        user = written;

        // That proof may have opened a session, which could enrol after the earlier factors had gone. The write above
        // has replaced the stamp, so no earlier session begins an enrolment from here. The link is spent, so not on the
        // request's token.
        if (provenMeanwhile && mfaStore is not null)
            await FederatedAdoptionReset.RemoveSecondFactorsAsync(userId, userStore, mfaStore);

        // Invalidate all refresh tokens for this user — and the access tokens they minted. Removing only
        // the rows left tokens issued under the OLD password valid for up to AccessTokenLifetimeSeconds,
        // which is the window a password reset exists to close.
        await GrantRevocation.RevokeAllSubjectGrantsAsync(grantStore, revokedTokenStore, user.Id, null, ct);

        await authHooks.RunOnPasswordChangedAsync(user.Id, user.Email, "reset", ct);

        // Lift the unverified-tenant cap etc. if this reset is what first confirmed the email.
        if (newlyConfirmed)
            await authHooks.RunOnEmailConfirmedAsync(user.Id, user.Email, ct);
        // A mailed link accepts the person's invitations whether or not their address was confirmed before it. The
        // link is spent, so not on the request's token.
        else if (mailed)
            foreach (var invitations in authHooks.OfType<OrganizationInviteActivationHook>())
                await invitations.OnEmailConfirmedAsync(user.Id, user.Email, CancellationToken.None);

        logger.LogInformation("Password reset completed for user {UserId}", user.Id);

        // Offer the reset-complete page a "continue to {app}" target: the flow's client, else the
        // tenant default. Null keeps the plain "sign in" UX.
        var appLink = await ResolveAppLinkAsync(clientStore, flowClientId, ct);
        return TypedResults.Json(
            new ResetPasswordResponse { Success = true, AppLink = appLink },
            AuthagonalJsonContext.Default.ResetPasswordResponse);
    }

    /// <summary>
    /// Puts a claimed link back while the account is still the one it was made for, and says whether it stands. The
    /// account is read again afterwards: a change made between the first read and the write of the link may have
    /// ended the account's links before this one was back, and then it is removed again. A change made after the
    /// second read ends its links after this one is back. Not cancellable: a request given up after its write failed
    /// must still leave the link to be used.
    /// </summary>
    private static async Task<bool> RestoreResetLinkAsync(
        IUserStore userStore, string userId, Func<AuthUser, bool> asTheLinkWasMadeFor,
        IGrantStore grantStore, PersistedGrant grant, string tokenHash, ILogger logger)
    {
        async Task<bool> StillGoodAsync() =>
            await userStore.GetAsync(userId, CancellationToken.None) is { } account && asTheLinkWasMadeFor(account);

        try
        {
            if (!await StillGoodAsync()) return false;

            grant.Key = tokenHash;
            await grantStore.StoreAsync(grant, CancellationToken.None);

            var good = false;
            try
            {
                good = await StillGoodAsync();
            }
            finally
            {
                // Also where the account cannot be read: a link nothing vouches for is not left behind.
                if (!good) await grantStore.RemoveAsync(tokenHash, CancellationToken.None);
            }

            return good;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not put back the reset link of user {UserId}; a new one is needed", userId);
            return false;
        }
    }

    private static IResult GetSessionAsync(HttpContext httpContext, CancellationToken ct)
    {
        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? httpContext.User.FindFirstValue("sub");
        var email = httpContext.User.FindFirstValue(ClaimTypes.Email);
        var name = httpContext.User.FindFirstValue(ClaimTypes.Name);

        return TypedResults.Json(new SessionResponse { UserId = userId, Email = email, Name = name }, AuthagonalJsonContext.Default.SessionResponse);
    }

    // Application links for the account pages' "back to app" button / launcher: enabled clients
    // with a home URI (initiate-login preferred over client URI — the RP then originates a real
    // authorize flow). Default resolution: the explicitly flagged client wins; when none is
    // flagged and exactly one client has a home URI, it is the implicit default. Home URIs are
    // operator-entered config validated at write time (see Admin.ClientEndpoints), never derived
    // from request input, so they are safe to hand to the SPA as navigation targets.
    private static async Task<IResult> GetAppsAsync(IClientStore clientStore, CancellationToken ct)
    {
        var clients = await clientStore.GetAllAsync(ct);
        var apps = clients
            .Where(c => c.Enabled && (!string.IsNullOrWhiteSpace(c.InitiateLoginUri) || !string.IsNullOrWhiteSpace(c.ClientUri)))
            .Select(c => new AppLinkResponse
            {
                ClientId = c.ClientId,
                ClientName = string.IsNullOrWhiteSpace(c.ClientName) ? c.ClientId : c.ClientName,
                HomeUri = !string.IsNullOrWhiteSpace(c.InitiateLoginUri) ? c.InitiateLoginUri! : c.ClientUri!,
                LogoUri = c.LogoUri,
                IsDefault = c.IsDefaultApplication,
            })
            .OrderBy(a => a.ClientName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // The API presents exactly one default: single-app tenants get it implicitly, and a
        // store-level race that left two flags set is tie-broken rather than surfaced.
        var defaults = apps.Where(a => a.IsDefault).ToList();
        if (defaults.Count == 0 && apps.Count == 1)
            apps[0].IsDefault = true;
        else if (defaults.Count > 1)
            foreach (var a in defaults.Skip(1)) a.IsDefault = false;

        return TypedResults.Json(apps, AuthagonalJsonContext.Default.ListAppLinkResponse);
    }

    /// <summary>
    /// The single "continue to app" target for an email-flow completion page: the flow's
    /// originating client when it has a home URI, else the tenant's default application
    /// (explicit flag, else the only client with a home URI), else null (caller keeps the
    /// plain "sign in" UX). Anonymous-safe: exposes only operator-entered client name and
    /// home URI — the same information the sign-in page's branding already shows.
    /// </summary>
    internal static async Task<AppLinkResponse?> ResolveAppLinkAsync(
        IClientStore clientStore, string? preferredClientId, CancellationToken ct)
    {
        static string? HomeUri(OAuthClient c) =>
            !string.IsNullOrWhiteSpace(c.InitiateLoginUri) ? c.InitiateLoginUri
            : !string.IsNullOrWhiteSpace(c.ClientUri) ? c.ClientUri
            : null;

        var withHome = (await clientStore.GetAllAsync(ct))
            .Where(c => c.Enabled && HomeUri(c) is not null)
            .ToList();

        var pick =
            (preferredClientId is not null ? withHome.FirstOrDefault(c => c.ClientId == preferredClientId) : null)
            ?? withHome.FirstOrDefault(c => c.IsDefaultApplication)
            ?? (withHome.Count == 1 ? withHome[0] : null);

        return pick is null ? null : new AppLinkResponse
        {
            ClientId = pick.ClientId,
            ClientName = string.IsNullOrWhiteSpace(pick.ClientName) ? pick.ClientId : pick.ClientName,
            HomeUri = HomeUri(pick)!,
            LogoUri = pick.LogoUri,
            IsDefault = pick.IsDefaultApplication,
        };
    }

    // The account page calls these. This library maps neither; a host that serves them maps them itself.
    private const string AccountExportRoute = "api/v1/account/export";
    private const string AccountErasureRoute = "api/v1/account/erasure";

    // Self-service profile: the authenticated user reads and updates their own non-sensitive profile
    // fields (incl. locale). Email, password, roles, active state and org are NOT editable here.
    private static async Task<IResult> GetProfileAsync(
        HttpContext httpContext, IUserStore userStore, IOptions<AuthOptions> authOptions, EndpointDataSource endpoints,
        CancellationToken ct)
    {
        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? httpContext.User.FindFirstValue("sub");
        var user = userId is null ? null : await userStore.GetAsync(userId, ct);
        if (user is null)
            return JsonResults.Error("user_not_found", 404);

        var profile = ProfileOf(user);
        // Read per request, so that routes the host maps after Authagonal's own are counted.
        profile.AccountExport = authOptions.Value.ShowAccountExport ?? IsMapped(endpoints, HttpMethods.Get, AccountExportRoute);
        profile.AccountErasure = authOptions.Value.ShowAccountErasure ?? IsMapped(endpoints, HttpMethods.Post, AccountErasureRoute);
        return TypedResults.Json(profile, AuthagonalJsonContext.Default.ProfileResponse);
    }

    private static bool IsMapped(EndpointDataSource source, string method, string route) =>
        source.Endpoints.OfType<RouteEndpoint>().Any(endpoint =>
            string.Equals(endpoint.RoutePattern.RawText?.Trim('/'), route, StringComparison.OrdinalIgnoreCase)
            && (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is not { Count: > 0 } methods
                || methods.Contains(method, StringComparer.OrdinalIgnoreCase)));

    private static async Task<IResult> UpdateProfileAsync(ProfileUpdateRequest request, HttpContext httpContext, IUserStore userStore, IEnumerable<IAuthHook> authHooks, CancellationToken ct)
    {
        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? httpContext.User.FindFirstValue("sub");

        // The account as the request first read it: the account page sends every field it shows, changed or not.
        (string? FirstName, string? LastName, string? CompanyName, string? Phone, string? Locale)? firstRead = null;
        var (outcome, user) = userId is null
            ? (AccountWriteOutcome.NotFound, null)
            : await AccountWrite.ApplyAsync(userStore, userId, account =>
            {
                firstRead ??= (account.FirstName, account.LastName, account.CompanyName, account.Phone, account.Locale);
                Apply(request, account, firstRead.Value);
                return Task.FromResult(true);
            }, ct);
        if (user is null)
        {
            return outcome == AccountWriteOutcome.NotFound
                ? JsonResults.Error("user_not_found", 404)
                : JsonResults.Error("concurrent_update", 409);
        }

        await authHooks.RunOnUserUpdatedAsync(user.Id, user.Email, "self", ct);

        return TypedResults.Json(ProfileOf(user), AuthagonalJsonContext.Default.ProfileResponse);

        static void Apply(ProfileUpdateRequest request, AuthUser user,
            (string? FirstName, string? LastName, string? CompanyName, string? Phone, string? Locale) then)
        {
            if (request.FirstName?.Trim() is { } firstName && AccountWrite.Writes(firstName, then.FirstName, user.FirstName))
                user.FirstName = firstName;
            if (request.LastName?.Trim() is { } lastName && AccountWrite.Writes(lastName, then.LastName, user.LastName))
                user.LastName = lastName;
            if (request.CompanyName?.Trim() is { } company && AccountWrite.Writes(company, then.CompanyName, user.CompanyName))
                user.CompanyName = company;
            if (request.Phone?.Trim() is { } phone && AccountWrite.Writes(phone, then.Phone, user.Phone))
            {
                // A confirmation belongs to the number that was confirmed: a different number is unconfirmed.
                if (!string.Equals(user.Phone, phone, StringComparison.Ordinal)) user.PhoneNumberConfirmed = false;
                user.Phone = phone;
            }
            if (request.Locale is not null && NormalizeLocale(request.Locale) is { } locale
                && AccountWrite.Writes(locale, then.Locale, user.Locale))
                user.Locale = locale;
            user.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private static async Task<IResult> GetSessionsAsync(HttpContext httpContext, IUserSessionRegistry? registry, CancellationToken ct)
    {
        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? httpContext.User.FindFirstValue("sub");
        if (userId is null) return JsonResults.Error("user_not_found", 404);
        if (registry is null) return TypedResults.Json(new ActiveSessionsResponse(), AuthagonalJsonContext.Default.ActiveSessionsResponse);
        var sessions = await registry.ListAsync(userId, CurrentSessionId(httpContext), ct);
        var view = new ActiveSessionsResponse { Sessions = sessions.Select(SessionViewOf).ToList() };
        return TypedResults.Json(view, AuthagonalJsonContext.Default.ActiveSessionsResponse);
    }

    /// <remarks>
    /// Deleting the <c>Sessions</c> row ends the OP cookie for that device and NOTHING else. The refresh token
    /// the relying party on it already holds is a <c>refresh_token</c> grant that nothing here touched, so
    /// <c>POST /connect/token</c> from that device kept succeeding and rotating indefinitely — bounded only by
    /// the client's absolute refresh lifetime. A user whose laptop was stolen, told from their phone that the
    /// device was signed out, still had a thief with live RP access. Every relying party also went on believing
    /// the user was present, because no Logout Token was sent for the revoked sid.
    /// <para>
    /// So the grants for that session go too, and the RPs are notified. This is what
    /// <see cref="PersistedGrant.SessionId"/> exists for: revoking one session's grants was previously
    /// inexpressible, and the alternatives were to leave the tokens alive or to kill every session's.
    /// </para>
    /// </remarks>
    private static async Task<IResult> RevokeSessionAsync(
        string sessionId,
        HttpContext httpContext,
        IUserSessionRegistry? registry,
        IClientStore clientStore,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        Authagonal.Core.Services.IKeyManager keyManager,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IHttpClientFactory httpClientFactory,
        CancellationToken ct)
    {
        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? httpContext.User.FindFirstValue("sub");
        if (userId is null) return JsonResults.Error("user_not_found", 404);
        if (registry is null) return JsonResults.Error("not_supported", 404);

        var current = CurrentSessionId(httpContext);
        var currentSid = httpContext.User.FindFirstValue("sid");

        // Read before the session goes: the registry's id for it is not the one its grants carry.
        var listed = (await registry.ListAsync(userId, current, ct)).FirstOrDefault(s => s.SessionId == sessionId);

        var ok = await registry.RevokeAsync(userId, sessionId, ct);
        if (!ok) return JsonResults.Error("session_not_found", 404);

        var isCurrent = sessionId == current;
        var sid = (isCurrent ? currentSid : listed?.GrantSessionId) ?? sessionId;

        // Two registry entries can carry one sid. Ending the other one leaves the caller's own grants.
        if (isCurrent || sid != currentSid)
        {
            // Notify FIRST: the client set is derived from the session's grants, which the next call removes.
            await NotifyRelyingPartiesOfEndedSessionAsync(
                httpContext, userId, sid, clientStore, grantStore, keyManager, tenantContext,
                httpClientFactory, ct);

            await GrantRevocation.RevokeSessionGrantsAsync(
                grantStore, revokedTokenStore, userId, sid, invert: false, ct: ct);
        }

        return TypedResults.Json(new RevokeSessionsResponse { Revoked = 1 }, AuthagonalJsonContext.Default.RevokeSessionsResponse);
    }

    /// <remarks>
    /// "Log out other devices" — same defect as <see cref="RevokeSessionAsync"/>, inverted: every session
    /// except this one loses its grants, and this one keeps them. Killing the whole subject's grants instead
    /// would sign the user out of the relying parties on the device they deliberately kept.
    /// </remarks>
    private static async Task<IResult> RevokeOtherSessionsAsync(
        HttpContext httpContext,
        IUserSessionRegistry? registry,
        IClientStore clientStore,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        Authagonal.Core.Services.IKeyManager keyManager,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IHttpClientFactory httpClientFactory,
        CancellationToken ct)
    {
        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? httpContext.User.FindFirstValue("sub");
        if (userId is null) return JsonResults.Error("user_not_found", 404);
        if (registry is null) return TypedResults.Json(new RevokeSessionsResponse(), AuthagonalJsonContext.Default.RevokeSessionsResponse);

        var current = CurrentSessionId(httpContext);
        // What the grants to keep carry. A sign-in with no sid has none under any id, so any value keeps them.
        var currentSid = httpContext.User.FindFirstValue("sid") ?? current;

        // Sessions to notify, read BEFORE they are removed from the registry.
        var ended = current is null
            ? []
            : (await registry.ListAsync(userId, current, ct))
                .Where(s => !s.Current)
                .Select(s => s.GrantSessionId ?? s.SessionId)
                .Where(sid => sid != currentSid)
                .Distinct(StringComparer.Ordinal)
                .ToList();

        var revoked = await registry.RevokeOthersAsync(userId, current, ct);

        // Without a current session id there is nothing to preserve, so a session-scoped removal cannot be
        // expressed and the safe answer is to leave the grants alone rather than take the current device's
        // with them. The registry rows are gone either way, which is the previous behaviour.
        if (current is not null && currentSid is not null)
        {
            // Notify FIRST, for the same reason as above: each session's client set comes off its grants.
            foreach (var sid in ended)
            {
                await NotifyRelyingPartiesOfEndedSessionAsync(
                    httpContext, userId, sid, clientStore, grantStore, keyManager, tenantContext,
                    httpClientFactory, ct);
            }

            await GrantRevocation.RevokeSessionGrantsAsync(
                grantStore, revokedTokenStore, userId, currentSid, invert: true, ct: ct);
        }

        return TypedResults.Json(new RevokeSessionsResponse { Revoked = revoked }, AuthagonalJsonContext.Default.RevokeSessionsResponse);
    }

    /// <summary>
    /// Sends the back-channel / front-channel logout notifications for a session that has just been ended
    /// remotely, without touching the caller's own cookie.
    /// </summary>
    /// <remarks>
    /// <c>SessionTermination.NotifyAndRevokeAsync</c> cannot be reused directly here: it revokes the subject's
    /// session-bound grants wholesale, which is exactly what these two endpoints must not do — the caller is
    /// ending someone ELSE'S session and keeping their own. So the grant half is done by
    /// <c>GrantRevocation.RevokeSessionGrantsAsync</c> and this does the notification half for the sid that
    /// ended.
    /// </remarks>
    private static Task NotifyRelyingPartiesOfEndedSessionAsync(
        HttpContext httpContext,
        string subjectId,
        string sessionId,
        IClientStore clientStore,
        IGrantStore grantStore,
        Authagonal.Core.Services.IKeyManager keyManager,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IHttpClientFactory httpClientFactory,
        CancellationToken ct)
        => SessionTermination.NotifyOnlyAsync(
            httpContext, subjectId, sessionId, clientStore, grantStore, keyManager, tenantContext,
            httpClientFactory, ct);

    private static string? CurrentSessionId(HttpContext httpContext) =>
        httpContext.Items.TryGetValue(IUserSessionRegistry.CurrentSessionItem, out var v) ? v as string : null;

    private static ActiveSessionView SessionViewOf(SessionDescriptor s) => new()
    {
        SessionId = s.SessionId,
        Current = s.Current,
        CreatedAt = s.CreatedAt,
        LastSeenAt = s.LastSeenAt,
        ExpiresAt = s.ExpiresAt,
        Ip = s.Ip,
        UserAgent = s.UserAgent,
    };

    private static ProfileResponse ProfileOf(AuthUser user) => new()
    {
        Email = user.Email,
        EmailConfirmed = user.EmailConfirmed,
        FirstName = user.FirstName,
        LastName = user.LastName,
        CompanyName = user.CompanyName,
        Phone = user.Phone,
        Locale = user.Locale,
    };

    /// <summary>Trim a client-supplied locale tag; reject empty or implausibly long values (returns null).
    /// Delegates to the shared <see cref="Services.Locales"/> so registration/reset/profile and SCIM
    /// provisioning normalize identically.</summary>
    private static string? NormalizeLocale(string? locale) => Locales.Normalize(locale);

    private static IResult GetPasswordPolicy(
        PasswordPolicy policy,
        IStringLocalizer<SharedMessages> localizer)
    {
        var rules = new List<PasswordPolicyRule>();

        rules.Add(new PasswordPolicyRule { Rule = "minLength", Value = policy.MinLength, Label = string.Format(localizer["PasswordPolicy_MinLength"].Value, policy.MinLength) });

        if (policy.RequireUppercase)
            rules.Add(new PasswordPolicyRule { Rule = "uppercase", Label = localizer["PasswordPolicy_Uppercase"].Value });

        if (policy.RequireLowercase)
            rules.Add(new PasswordPolicyRule { Rule = "lowercase", Label = localizer["PasswordPolicy_Lowercase"].Value });

        if (policy.RequireDigit)
            rules.Add(new PasswordPolicyRule { Rule = "digit", Label = localizer["PasswordPolicy_Digit"].Value });

        if (policy.RequireSpecialChar)
            rules.Add(new PasswordPolicyRule { Rule = "specialChar", Label = localizer["PasswordPolicy_SpecialChar"].Value });

        return TypedResults.Json(new PasswordPolicyResponse { Rules = rules }, AuthagonalJsonContext.Default.PasswordPolicyResponse);
    }

    private static async Task<IResult> GetProvidersAsync(
        IOidcProviderStore oidcStore,
        ISamlProviderStore samlStore,
        ITurnstileKeyProvider turnstileKeys,
        PreAuthOrganizationResolver preAuthOrganizations,
        string? organization,
        CancellationToken ct)
    {
        // Which organisation this login screen is for. The query parameter is what the login app carries
        // over from the authorize URL it is returning to; with none, a host that pins an organisation per
        // request (ITenantContext.OrganizationId) still gets one. There is no client here, so the
        // client-restriction rule simply does not apply.
        var resolved = await preAuthOrganizations.ResolveAsync(organization, client: null, ct);

        // The sitekey the browser renders must be the one paired with the secret this request will verify
        // against — on a multi-tenant host that is per-hostname, so both come from the same provider.
        var response = await BuildProvidersResponseAsync(
            oidcStore, samlStore, turnstileKeys.SiteKey, ct, resolved?.Id);
        return TypedResults.Json(response, AuthagonalJsonContext.Default.SsoProviderListResponse);
    }

    /// <summary>
    /// Builds the login page's provider-list payload (the <c>/api/auth/providers</c> response body).
    /// Public so a host can inline the exact same payload into the login document it serves, sparing
    /// far-from-origin visitors the extra round trip that otherwise serializes first paint.
    /// </summary>
    /// <remarks>
    /// Inline it as the <c>providers</c> member of a
    /// <c>&lt;script type="application/json" id="authagonal-boot"&gt;</c> element, which is what the SPA
    /// reads (<c>login-app/src/branding.ts</c>, <c>getBoot</c>). Not an executable
    /// <c>window.__AUTHAGONAL_BOOT__</c> assignment, which this host's own CSP —
    /// <c>default-src 'self'</c>, no <c>unsafe-inline</c>, no nonce — blocks.
    /// </remarks>
    /// <param name="organizationId">
    /// The organisation this request resolved to before authentication, when it resolved to one. Its own
    /// connections are listed FIRST and its single connection (if it has exactly one) is named in
    /// <see cref="SsoProviderListResponse.AutoChallenge"/>. Null — the default, and every request in a
    /// deployment with no organisations — produces byte-for-byte the payload this method always produced.
    /// A host inlining this payload should pass what <c>PreAuthOrganizationResolver</c> resolved rather
    /// than a value off the request, so the boot payload and <c>/connect/authorize</c> agree.
    /// </param>
    public static async Task<SsoProviderListResponse> BuildProvidersResponseAsync(
        IOidcProviderStore oidcStore,
        ISamlProviderStore samlStore,
        string? turnstileSiteKey,
        CancellationToken ct,
        string? organizationId = null)
    {
        // Render a "Continue with {name}" button only for connections that are NOT domain-routed and
        // not marked hidden (ShowOnLogin). A connection with AllowedDomains is reached email-first via
        // /sso-check; a ShowOnLogin=false connection is reached only via an explicit idp_hint (e.g. the
        // bullclip guest-link provider). Covers both OIDC and SAML uniformly.
        // The two reads hit independent tables — run them concurrently; this payload sits on the
        // login page's first-paint path.
        var oidcTask = oidcStore.GetAllAsync(ct);
        var samlTask = samlStore.GetAllAsync(ct);
        var oidc = await oidcTask;
        var saml = await samlTask;

        // An ORG-SCOPED connection is never a tenant-level button: it belongs to one organisation and is
        // offered only when that organisation is selected. Excluded here unconditionally and added back
        // below for the organisation that owns it.
        var result = oidc
            .Where(p => p.OrganizationId is null && p.AllowedDomains.Count == 0 && p.ShowOnLogin)
            .Select(p => new SsoProviderInfo
            {
                ConnectionId = p.ConnectionId,
                Name = p.ConnectionName,
                Type = "oidc",
                IconUrl = p.IconUrl,
                LoginUrl = $"/oidc/{p.ConnectionId}/login"
            })
            .Concat(saml
                .Where(p => p.OrganizationId is null && p.AllowedDomains.Count == 0)
                .Select(p => new SsoProviderInfo
                {
                    ConnectionId = p.ConnectionId,
                    Name = p.ConnectionName,
                    Type = "saml",
                    IconUrl = p.IconUrl,
                    LoginUrl = $"/saml/{p.ConnectionId}/login"
                }))
            .ToList();

        SsoProviderInfo? autoChallenge = null;
        if (organizationId is not null)
        {
            // Already read above — filtered here rather than re-listed, so resolving an organisation
            // costs this payload no extra store round trip.
            var organizationConnections = oidc
                .Where(p => string.Equals(p.OrganizationId, organizationId, StringComparison.Ordinal))
                .Select(p => (Info: new SsoProviderInfo
                {
                    ConnectionId = p.ConnectionId,
                    Name = p.ConnectionName,
                    Type = "oidc",
                    IconUrl = p.IconUrl,
                    LoginUrl = $"/oidc/{p.ConnectionId}/login"
                }, Button: p.AllowedDomains.Count == 0 && p.ShowOnLogin))
                .Concat(saml
                    .Where(p => string.Equals(p.OrganizationId, organizationId, StringComparison.Ordinal))
                    .Select(p => (Info: new SsoProviderInfo
                    {
                        ConnectionId = p.ConnectionId,
                        Name = p.ConnectionName,
                        Type = "saml",
                        IconUrl = p.IconUrl,
                        LoginUrl = $"/saml/{p.ConnectionId}/login"
                    }, Button: p.AllowedDomains.Count == 0)))
                .ToList();

            // The organisation's own buttons FIRST: a user who arrived through an organisation is there
            // to sign in to it, and the tenant's own connections are the fallback below them.
            result.InsertRange(0, organizationConnections.Where(c => c.Button).Select(c => c.Info));

            // Exactly one connection means there is no choice to present — including a domain-routed or
            // hidden one, which is why this is not read back out of the list above.
            if (organizationConnections.Count == 1)
                autoChallenge = organizationConnections[0].Info;
        }

        return new SsoProviderListResponse
        {
            Providers = result,
            AutoChallenge = autoChallenge,
            TurnstileSiteKey = turnstileSiteKey,
        };
    }

    private static async Task<IResult> SsoCheckAsync(
        string? email,
        string? organization,
        ISsoDomainStore ssoDomainStore,
        ISamlProviderStore samlStore,
        IOidcProviderStore oidcStore,
        PreAuthOrganizationResolver preAuthOrganizations,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email))
            return JsonResults.Error("email_required");

        var domain = Authagonal.Core.Services.EmailDomain.Of(email);
        if (string.IsNullOrWhiteSpace(domain))
            return TypedResults.Json(new SsoCheckResponse { SsoRequired = false }, AuthagonalJsonContext.Default.SsoCheckResponse);

        // An organisation's own connections are consulted BEFORE the tenant-wide index, and are absent
        // from it by construction. Same order and same rule as /connect/authorize, so the card and the
        // authorize endpoint cannot send one address to two different IdPs.
        var resolved = await preAuthOrganizations.ResolveAsync(organization, client: null, ct);
        if (resolved is not null)
        {
            var orgConnections = await PreAuthOrganizationResolver.ListConnectionsAsync(
                samlStore, oidcStore, resolved.Id, ct);
            var match = orgConnections.FirstOrDefault(c => c.ClaimsDomain(domain))
                // One connection claiming no domain at all claims the whole organisation, which is the
                // same rule that makes it the authorize endpoint's auto-challenge.
                ?? (orgConnections.Count == 1 && orgConnections[0].AllowedDomains.Count == 0 ? orgConnections[0] : null);

            if (match is not null)
            {
                return TypedResults.Json(new SsoCheckResponse
                {
                    SsoRequired = true,
                    ProviderType = match.Type,
                    ConnectionId = match.ConnectionId,
                    RedirectUrl = match.LoginUrl,
                }, AuthagonalJsonContext.Default.SsoCheckResponse);
            }
        }

        var ssoDomain = await ssoDomainStore.GetAsync(domain, ct);
        if (ssoDomain is null)
            return TypedResults.Json(new SsoCheckResponse { SsoRequired = false }, AuthagonalJsonContext.Default.SsoCheckResponse);

        var redirectUrl = ssoDomain.ProviderType.Equals("oidc", StringComparison.OrdinalIgnoreCase)
            ? $"/oidc/{ssoDomain.ConnectionId}/login"
            : $"/saml/{ssoDomain.ConnectionId}/login";

        return TypedResults.Json(new SsoCheckResponse
        {
            SsoRequired = true,
            ProviderType = ssoDomain.ProviderType,
            ConnectionId = ssoDomain.ConnectionId,
            RedirectUrl = redirectUrl
        }, AuthagonalJsonContext.Default.SsoCheckResponse);
    }

    /// <summary>
    /// A short digest of a staged password hash, used to bind a verification link to the specific claim it
    /// was issued for. Truncated because it only needs to distinguish concurrent claims, and it travels in a
    /// URL; it is not a secret (the hash it covers is already only reachable server-side) and it is compared
    /// for equality, never used to authenticate.
    /// </summary>
    private static string StagedCredentialDigest(string pendingPasswordHash) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pendingPasswordHash)))
            .ToLowerInvariant()[..16];

    // Auto-confirm a registration's email only when its domain is explicitly allow-listed
    // (Auth:AutoConfirmEmailDomains). Empty list (the default) means every registration must verify.
    private static bool IsAutoConfirmedDomain(string email, List<string> autoConfirmDomains)
    {
        if (autoConfirmDomains.Count == 0)
            return false;
        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1)
            return false;
        var domain = email[(at + 1)..];
        return autoConfirmDomains.Any(d => string.Equals(d, domain, StringComparison.OrdinalIgnoreCase));
    }

    // Build the staged claim payload (JSON) from a register request, whitelisting custom-attribute keys
    // (empty allowlist = allow all). Returns null when there is nothing to stage. The names a claim was
    // typed with are not staged: the page its link opens does not show them to whoever clicks.
    /// <summary>Bounds on attributes accepted from an anonymous self-service caller.</summary>
    /// <remarks>
    /// The allow-list is opt-in (an empty <c>ClaimAllowedAttributeKeys</c> means "allow any key"), so
    /// on a default deployment these bounds are the only thing standing between an anonymous
    /// registration and unbounded attacker-chosen storage that rides the account's tokens and its
    /// downstream provisioning payloads.
    /// </remarks>
    private const int MaxSelfServiceAttributes = 32;
    internal const int MaxSelfServiceAttributeKeyLength = 64;
    private const int MaxSelfServiceAttributeValueLength = 1024;

    // For all of them together, as the JSON a store holds, escapes and all: half of what the shipped store with the
    // least room takes (OwnMarks.RoomBeforeItIsRead), so that as much again is left for the server's own records.
    private const int MaxSelfServiceAttributesLength = OwnMarks.RoomBeforeItIsRead / 2;

    /// <summary>
    /// Attribute keys an anonymous self-service caller may never write, whatever the allow-list says.
    /// </summary>
    /// <remarks>
    /// The allow-list is opt-in and empty by default, which means "allow any key" — so on a default
    /// deployment the doc comment below ("never a claim name the protocol layer treats as its own") was
    /// aspiration, not code. These names are TRUST MARKERS written by the federation callbacks and read
    /// as authorization inputs downstream, so an anonymous POST /api/auth/register could assert them
    /// about itself:
    /// <list type="bullet">
    /// <item><c>federated_connection</c> records WHICH upstream vouched for an account. The documented
    /// self-service-SSO provisioner branches on it to place the user in that connection's org — with
    /// none of the AllowedDomains / JIT-policy gates the real federation callback applies, and no inbox
    /// proof. An attacker naming a tenant's connection joins that tenant.</item>
    /// <item><c>org_id</c> decides tenancy, and is emitted as a first-class claim only when the subject
    /// actually has an organization — leaving a slot a stored attribute could fill.</item>
    /// <item><c>roles</c> / <c>groups</c> are authorization inputs this server resolves from its own
    /// stores.</item>
    /// </list>
    /// The protocol layer refuses to EMIT these from custom attributes (ProtocolTokenService's reserved
    /// claim names), but storage is a sink of its own: provisioning payloads, SCIM reads and the admin
    /// UI all read the stored dictionary directly.
    /// </remarks>
    private static readonly HashSet<string> SelfServiceReservedAttributeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "federated_connection", "org_id", "roles", "groups",
        "sub", "iss", "aud", "scope", "client_id", "sid", "acr", "amr",
        "email", "email_verified",
        UserInviteOperations.ConfirmedByLinkAttribute,
    };

    /// <summary>Whether two security stamps are one and the same, compared in fixed time.</summary>
    internal static bool SameStamp(string? left, string? right) =>
        left is null || right is null
            ? ReferenceEquals(left, right)
            : CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    /// <summary>
    /// The custom attributes a self-service caller may set: allow-listed by key, bounded in count, in
    /// length and in total, and never a claim name the protocol layer treats as its own.
    /// </summary>
    private static Dictionary<string, string> FilterSelfServiceAttributes(
        Dictionary<string, string>? supplied, List<string> allowedAttributeKeys)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (supplied is not { Count: > 0 }) return result;

        // The braces, less the comma the first attribute goes without.
        var length = 1;
        foreach (var kv in supplied)
        {
            if (result.Count >= MaxSelfServiceAttributes) break;
            if (string.IsNullOrWhiteSpace(kv.Key)) continue;
            if (kv.Key.Length > MaxSelfServiceAttributeKeyLength) continue;
            if ((kv.Value?.Length ?? 0) > MaxSelfServiceAttributeValueLength) continue;
            // Denylist first: a reserved key is refused even when an operator has explicitly
            // allow-listed it, because no configuration makes an anonymous caller's word for
            // "which connection vouched for me" true.
            if (SelfServiceReservedAttributeKeys.Contains(kv.Key) || OwnMarks.Is(kv.Key)) continue;
            if (allowedAttributeKeys.Count > 0 && !allowedAttributeKeys.Contains(kv.Key)) continue;

            // One attribute written alone, its braces off and the comma before it on.
            var value = kv.Value ?? string.Empty;
            var adds = JsonSerializer.Serialize(
                new Dictionary<string, string> { [kv.Key] = value },
                AuthagonalJsonContext.Default.DictionaryStringString).Length - 1;
            if (length + adds > MaxSelfServiceAttributesLength) continue;

            length += adds;
            result[kv.Key] = value;
        }

        return result;
    }

    private static string? BuildPendingClaimJson(RegisterRequest request, List<string> allowedAttributeKeys)
    {
        var data = new PendingClaimData
        {
            CustomAttributes = FilterSelfServiceAttributes(request.CustomAttributes, allowedAttributeKeys),
        };
        if (data.CustomAttributes.Count == 0)
            return null;
        return JsonSerializer.Serialize(data, AuthagonalJsonContext.Default.PendingClaimData);
    }

    // Apply a claim's staged attributes to the user in memory. No-op if nothing is staged or the
    // blob is malformed — a corrupt stage must never block the claim's confirmation.
    private static void ApplyPendingClaim(AuthUser user)
    {
        if (string.IsNullOrWhiteSpace(user.PendingClaimJson))
            return;
        PendingClaimData? data;
        try
        {
            data = JsonSerializer.Deserialize(user.PendingClaimJson, AuthagonalJsonContext.Default.PendingClaimData);
        }
        catch (JsonException)
        {
            return;
        }
        if (data is null)
            return;
        // Staged by an earlier release, which did not set the server's own names aside.
        foreach (var kv in data.CustomAttributes.Where(a => !OwnMarks.Is(a.Key)))
            user.CustomAttributes[kv.Key] = kv.Value;
    }

}

/// <summary>Attributes STAGED by a passwordless-account claim, serialized into
/// <see cref="AuthUser.PendingClaimJson"/> and applied only when the claim's verification email is
/// clicked. Custom-attribute keys are whitelisted at stage time (see AuthOptions.ClaimAllowedAttributeKeys).</summary>
internal sealed class PendingClaimData
{
    public Dictionary<string, string> CustomAttributes { get; set; } = [];
}

public sealed class LoginRequest
{
    public string? Email { get; set; }
    public string? Password { get; set; }
    /// <summary>Cloudflare Turnstile token; verified only when Turnstile is configured.</summary>
    public string? TurnstileToken { get; set; }
}

public sealed class RegisterRequest
{
    public string? Email { get; set; }
    public string? Password { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    /// <summary>Preferred UI language (BCP-47 tag) captured from the registration page; persisted on the user.</summary>
    public string? Locale { get; set; }
    public Dictionary<string, string>? CustomAttributes { get; set; }
    /// <summary>Cloudflare Turnstile token; verified only when Turnstile is configured.</summary>
    public string? TurnstileToken { get; set; }
}

public sealed class ConfirmEmailRequest
{
    public string? Token { get; set; }
}

public sealed class ForgotPasswordRequest
{
    public string? Email { get; set; }
    /// <summary>Cloudflare Turnstile token; verified only when Turnstile is configured.</summary>
    public string? TurnstileToken { get; set; }
}

public sealed class ResetPasswordRequest
{
    public string? Token { get; set; }
    public string? NewPassword { get; set; }
    /// <summary>Preferred UI language (BCP-47 tag) from the reset page; refreshes the user's stored locale.</summary>
    public string? Locale { get; set; }
    /// <summary>Cloudflare Turnstile token; verified only when Turnstile is configured.</summary>
    public string? TurnstileToken { get; set; }
}

/// <summary>Self-service profile update — only the user's own non-sensitive fields. Null fields are unchanged.</summary>
public sealed class ProfileUpdateRequest
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? CompanyName { get; set; }
    public string? Phone { get; set; }
    /// <summary>Preferred UI/communication language as a BCP-47 tag.</summary>
    public string? Locale { get; set; }
}
