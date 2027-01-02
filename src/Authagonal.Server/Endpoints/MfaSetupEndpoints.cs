using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using static Authagonal.Server.Services.SessionStamp;
using Fido2NetLib;
using Fido2NetLib.Objects;
using QRCoder;

namespace Authagonal.Server.Endpoints;

public static class MfaSetupEndpoints
{
    private const string SetupTokenHeader = "X-MFA-Setup-Token";

    /// <summary>How often a write of the account is tried again after the store refuses it as stale.</summary>
    private const int AccountWriteAttempts = 3;

    /// <summary>
    /// Cookie carrying the enrolment token for a federated login that must enrol before it gets a session.
    /// </summary>
    /// <remarks>
    /// The token used to travel as a query parameter: <c>Results.Redirect(".../mfa-setup?setupToken=…")</c>,
    /// so it appeared in a <c>Location</c> response header and then in a real <c>GET</c> request line — in
    /// the browser's history, in the <c>Referer</c> of anything the page loaded cross-origin, and in every
    /// access log and proxy log along the way. That is not a low-value handle: it is the sole identity gate
    /// in front of the enrolment endpoints (see <see cref="ResolveUserIdAsync"/>), and completing an
    /// enrolment it accepted signs a full session cookie for the user. Anyone who read it off a log could
    /// enrol their own authenticator on the account and sign in as them, needing nothing from the victim.
    /// <para>
    /// A cookie instead: <c>HttpOnly</c> so no script (or logging SDK) can read it, path-wide so it reaches
    /// both the login app and the API, and cleared the moment enrolment completes. The SPA never sees it —
    /// it simply calls the enrolment endpoints with no header and the server resolves identity from here.
    /// </para>
    /// </remarks>
    internal const string SetupCookieName = "mfa_setup";

    /// <summary>Options for <see cref="SetupCookieName"/>; also used to delete it.</summary>
    internal static CookieOptions SetupCookieOptions(HttpContext httpContext) => new()
    {
        HttpOnly = true,
        // Same policy as the session cookie, not Request.IsHttps. This cookie carries the MFA-enrolment
        // token, which is a full sign-in credential — see CookieSecurity.
        Secure = Services.CookieSecurity.Secure(httpContext),
        SameSite = SameSiteMode.Lax,
        Path = "/",
    };

    /// <summary>Name marking a TOTP row that has been created but not yet proved by the user.</summary>
    internal const string PendingTotpName = "TOTP (pending)";

    /// <summary>Name marking a WebAuthn row holding registration options, not yet a real credential.</summary>
    internal const string PendingWebAuthnName = "WebAuthn (pending)";

    /// <summary>
    /// True when a credential is a real, proved factor rather than an in-progress enrolment row. Pending
    /// rows carry a live TOTP seed or registration challenge and must never count as a second factor —
    /// they are created before the user demonstrates anything, so an abandoned enrolment attempt would
    /// otherwise leave a usable credential behind.
    /// </summary>
    internal static bool IsConfirmed(MfaCredential c)
        => c.Name is not PendingTotpName and not PendingWebAuthnName;

    /// <summary>
    /// Whether the account has an authenticator app or a passkey on file. Recovery codes stand in for one of these
    /// and are no factor without it.
    /// </summary>
    private static bool HasPrimaryFactor(IEnumerable<MfaCredential> credentials)
        => credentials.Any(c => c.Type is MfaCredentialType.Totp or MfaCredentialType.WebAuthn && IsConfirmed(c));

    /// <summary>
    /// How long an unconfirmed enrolment row stays usable. <see cref="MfaCredential"/> carries no expiry
    /// column — the provider reapers sweep challenges, not credentials — so the bound is applied here
    /// against <see cref="MfaCredential.CreatedAt"/>. Generous next to the 15-minute setup token, since an
    /// enrolment ceremony involves the user installing an authenticator app, but finite: without it an
    /// abandoned attempt leaves a live seed or registration challenge on the account permanently.
    /// </summary>
    private static readonly TimeSpan PendingCredentialMaxAge = TimeSpan.FromMinutes(30);

    private static bool IsPendingExpired(MfaCredential c)
        => !IsConfirmed(c) && DateTimeOffset.UtcNow - c.CreatedAt > PendingCredentialMaxAge;

    public static IEndpointRouteBuilder MapMfaSetupEndpoints(this IEndpointRouteBuilder app)
    {
        // No .RequireAuthorization() — endpoints accept either cookie auth or setup token.
        // Each endpoint validates identity via ResolveUserIdAsync.
        //
        // RequireOwnOrigin on the GROUP. Every route here disables antiforgery, and two of them bind NO
        // request body — so a body-less POST with credentials:'include' is a CORS-simple request that the
        // browser delivers without a preflight, whatever the CORS policy says. `POST /recovery/generate`
        // was therefore callable from any origin: it deletes the victim's recovery codes and returns ten
        // fresh ones, each of which satisfies /api/auth/mfa/verify and yields an mfa_authenticated cookie.
        // Destroying the real recovery path is damage on its own even when the response cannot be read.
        var group = app.MapGroup("/api/auth/mfa").RequireOwnOrigin();

        group.MapGet("/status", GetStatusAsync);
        group.MapPost("/totp/setup", TotpSetupAsync).DisableAntiforgery();
        group.MapPost("/totp/confirm", TotpConfirmAsync).DisableAntiforgery();
        group.MapPost("/webauthn/setup", WebAuthnSetupAsync).DisableAntiforgery();
        group.MapPost("/webauthn/confirm", WebAuthnConfirmAsync).DisableAntiforgery();
        group.MapPost("/recovery/generate", RecoveryGenerateAsync).DisableAntiforgery();
        group.MapDelete("/credentials/{credentialId}", DeleteCredentialAsync).DisableAntiforgery();

        return app;
    }

    /// <summary>
    /// Resolves user identity from cookie auth or X-MFA-Setup-Token header.
    /// Returns (userId, setupChallenge) where setupChallenge is non-null when authenticated via token.
    /// </summary>
    /// <remarks>
    /// This is the only identity gate in front of the enrolment endpoints, so it is where the purpose of
    /// a challenge is enforced. A challenge id is handed to a caller who has proved a password but holds
    /// no session, and login mints one for an already-enrolled user too — so accepting any live challenge
    /// here would let a password-only attacker drive factor enrolment against an enrolled victim
    /// (mint recovery codes, enrol their own passkey, brute-force TOTP at <c>/totp/confirm</c>). Only
    /// <see cref="MfaChallengePurpose.Enrol"/> is accepted, and a challenge that identifies nobody is
    /// refused outright.
    /// <para>
    /// Both kinds of identity must match the account's security stamp as it is now, and the account must be
    /// active. The cookie handler re-reads the account only every few minutes, and changing factors does not
    /// wait for that.
    /// </para>
    /// </remarks>
    private static async Task<(string? UserId, MfaChallenge? SetupChallenge)> ResolveUserIdAsync(
        HttpContext httpContext, IMfaStore mfaStore, IUserStore userStore, CancellationToken ct)
    {
        // Try cookie auth first
        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? httpContext.User.FindFirstValue("sub");
        if (userId is not null && await IsSessionCurrentAsync(httpContext, userStore, userId, ct))
            return (userId, null);

        // Fall back to the setup token: the header the SPA sends, or — for a federated login that was
        // redirected here by the server — the cookie set in its place, so the token never rides a URL.
        var token = httpContext.Request.Headers[SetupTokenHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
            token = httpContext.Request.Cookies[SetupCookieName];
        if (string.IsNullOrWhiteSpace(token))
            return (null, null);

        var challenge = await mfaStore.GetChallengeAsync(token, ct);
        if (challenge is null)
            return (null, null);

        // A verification challenge (the user already HAS a factor) or a passwordless-discovery challenge
        // (which identifies nobody) confers no enrolment authority. Only an enrolment token does.
        if (challenge.Purpose != MfaChallengePurpose.Enrol)
            return (null, null);

        // Defence in depth: a challenge with no subject cannot authenticate anybody. Callers guard on
        // `userId is null`, which an empty string would slip past — so reject it here.
        if (string.IsNullOrWhiteSpace(challenge.UserId))
            return (null, null);

        // Not every deactivation changes the stamp, so the active flag is read as well.
        if (await userStore.GetAsync(challenge.UserId, ct) is not { IsActive: true } user)
            return (null, null);

        // A token from before the stamp changed identifies nobody. Where the account has a factor by now (a second
        // set-up tab, usually), the challenge is still handed back, so that the answer says to sign in with it.
        if (!challenge.IssuedUnder(user))
            return (null, await HasActiveFactorAsync(mfaStore, userStore, user.Id, ct) ? challenge : null);

        return (challenge.UserId, challenge);
    }

    // The answer where ResolveUserIdAsync named nobody.
    private static IResult Unidentified(MfaChallenge? overtaken)
        => overtaken is null ? Results.Unauthorized() : SecondFactorRequired();

    /// <summary>
    /// Whether sign-in asks this account for a second factor it has: a confirmed TOTP or passkey credential or
    /// an unused recovery code is stored, and multi-factor is on. The stored credentials decide; the flag
    /// only excuses an account that sign-in never challenges, since none of its sessions could prove one.
    /// </summary>
    private static async Task<bool> HasActiveFactorAsync(
        IMfaStore mfaStore, IUserStore userStore, string userId, CancellationToken ct)
        => await HasActiveFactorAsync(await mfaStore.GetCredentialsAsync(userId, ct), userStore, userId, ct);

    private static async Task<bool> HasActiveFactorAsync(
        IReadOnlyList<MfaCredential> credentials, IUserStore userStore, string userId, CancellationToken ct)
    {
        if (!credentials.Any(c => IsConfirmed(c) && !(c.Type == MfaCredentialType.RecoveryCode && c.IsConsumed)))
            return false;

        return await userStore.GetAsync(userId, ct) is { MfaEnabled: true };
    }

    /// <summary>Whether this request comes from a session that completed multi-factor authentication.</summary>
    private static bool HasProvedFactor(HttpContext httpContext, MfaChallenge? setupChallenge)
        => setupChallenge is null
            && httpContext.User.FindFirstValue(CookieSignInHelper.MfaAuthenticatedClaim) == "true";

    private static IResult SecondFactorRequired() => Results.Json(
        new ErrorInfoResponse
        {
            Error = "mfa_required",
            Message = "Sign in again with your second factor to change your sign-in methods.",
        },
        AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 403);

    /// <summary>
    /// Changes the security stamp ahead of activating an account's first factor, so that the sessions and
    /// pending sign-ins from before the enrolment are already refused when the factor appears. Multi-factor
    /// stays off until <see cref="RequireSecondFactorFromNowOnAsync"/>, once the factor is active. Returns the
    /// account as written, or null, with nothing written, when there is none or the session or setup token
    /// that is enrolling is no longer good for it. The user store refuses a write made from a stale read, so
    /// of two enrolments that read the account on one stamp only one gets past here.
    /// </summary>
    private static async Task<AuthUser?> EndEarlierSessionsAsync(
        HttpContext httpContext, MfaChallenge? setupChallenge, IUserStore userStore, string userId,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var user = await userStore.GetAsync(userId, ct);
            if (user is null) return null;

            var current = setupChallenge is null
                ? IsSessionCurrent(httpContext.User, user)
                : user.IsActive && setupChallenge.IssuedUnder(user);
            if (!current) return null;

            RotateSecurityStamp(user);
            try
            {
                await userStore.UpdateAsync(user, ct);
                return user;
            }
            catch (InvalidOperationException) when (attempt < AccountWriteAttempts)
            {
                // Somebody else wrote the account since the read: judge it again as it is now.
            }
        }
    }

    /// <summary>
    /// Whether the authenticator just confirmed is the only confirmed one. Each of two confirmed at once sees the
    /// other: the one with the later id steps back at once, and the other waits a moment for it to have gone. At
    /// most one of them is kept, whatever the timing; neither is where the wait runs out. Not cancellable, since a
    /// request given up here would leave both.
    /// </summary>
    private static async Task<bool> IsTheOnlyAuthenticatorAsync(IMfaStore mfaStore, string userId, string credentialId)
    {
        for (var look = 1; ; look++)
        {
            var others = (await mfaStore.GetCredentialsAsync(userId, CancellationToken.None))
                .Where(c => c.Type == MfaCredentialType.Totp && IsConfirmed(c) && c.Id != credentialId)
                .ToList();
            if (others.Count == 0)
                return true;
            if (look == 10 || others.Any(c => string.CompareOrdinal(c.Id, credentialId) < 0))
                return false;

            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        }
    }

    /// <summary>
    /// Keeps the session that was enrolling when its first factor could not be activated after
    /// <see cref="EndEarlierSessionsAsync"/>: it moves to the new stamp, with no factor marked as proved.
    /// </summary>
    private static async Task KeepEnrollingSessionAsync(
        HttpContext httpContext, AuthUser? rotated, MfaChallenge? setupChallenge)
    {
        if (rotated is not null && setupChallenge is null)
            await CookieSignInHelper.ReissueOnNewStampAsync(httpContext, rotated);
    }

    /// <summary>
    /// Switches multi-factor on for an account that has just enrolled its first factor. The security stamp
    /// changes again, which ends a sign-in made while the factor was being activated. Returns the account as
    /// written, or null when there is none; whether the factor is still there: such a sign-in may have deleted it,
    /// and then multi-factor is switched off again, as the delete would have done a moment later, unless the delete
    /// has put the factor back by then; whether another factor stands in that one's place, in which case multi-factor
    /// stays on and what is stored is not this request's to remove; and whether
    /// somebody else ended the account's sessions since <paramref name="rotated"/> was written (a password set, a
    /// reset of the factors) or deactivated it, in which case the factor is not to be kept. Another
    /// sign-in turning on a factor of its own meanwhile changes the stamp too and does not count, as long as the
    /// password and the address are as they were: the caller removes what that sign-in added.
    /// <paramref name="finished"/> is told whether the enrolment is done: the factor on file, and multi-factor on by a
    /// write that has returned and replaced a stamp of this request's own. A fault after that leaves both.
    /// </summary>
    private static async Task<(AuthUser? User, bool Kept, bool Overtaken, bool AnotherStands)> RequireSecondFactorFromNowOnAsync(
        IUserStore userStore, IMfaStore mfaStore, string userId, string credentialId, AuthUser rotated,
        HashSet<string> heldBefore, HashSet<string> stampsWritten, Action<bool> finished, CancellationToken ct)
    {
        var (user, replaced) = await SetMultiFactorAsync(userStore, userId, true, stampsWritten, ct);
        if (user is null)
            return (null, true, false, false);
        var overtaken = !user.IsActive || !AuthEndpoints.SameStamp(replaced, rotated.SecurityStamp);
        finished(!overtaken);

        // Read after the write. A delete later than this read finds multi-factor on and switches it off itself.
        if (await mfaStore.GetCredentialAsync(userId, credentialId, ct) is not null)
        {
            if (overtaken && IsAsItWas(user, rotated))
            {
                overtaken = !(await mfaStore.GetCredentialsAsync(userId, ct))
                    .Any(c => IsFactorAddedSince(c, credentialId, heldBefore));
                finished(!overtaken);
            }

            return (user, true, overtaken, false);
        }

        // The factor is gone. Multi-factor goes off again only where that leaves no factor: one another sign-in has
        // enrolled, since a reset of the factors or beside this one, keeps it on.
        finished(false);
        var anotherStands = false;
        var (off, replacedThen) = await SetMultiFactorAsync(userStore, userId, false, stampsWritten, ct,
            unless: async () => anotherStands = HasPrimaryFactor(
                (await mfaStore.GetCredentialsAsync(userId, ct)).Where(c => c.Id != credentialId)));
        overtaken |= !AuthEndpoints.SameStamp(replacedThen, user.SecurityStamp);

        // A delete under way may have put the factor back since the read above, on seeing multi-factor still on.
        if (off is null || await mfaStore.GetCredentialAsync(userId, credentialId, ct) is null)
            return (off, false, overtaken, anotherStands);

        var (on, replacedLast) = await SetMultiFactorAsync(userStore, userId, true, stampsWritten, ct);
        overtaken |= on is { IsActive: false } || !AuthEndpoints.SameStamp(replacedLast, off.SecurityStamp);
        finished(!overtaken);
        // A delete that removes it after this leaves multi-factor on with nothing stored: sign-in asks to enrol.
        return (on, true, overtaken, false);
    }

    // Whether the account is still open, with the password and the address the enrolment began on.
    private static bool IsAsItWas(AuthUser user, AuthUser rotated)
        => user.IsActive
            && string.Equals(user.PasswordHash, rotated.PasswordHash, StringComparison.Ordinal)
            && string.Equals(user.NormalizedEmail, rotated.NormalizedEmail, StringComparison.Ordinal);

    // A confirmed authenticator app or passkey, other than the one being enrolled, that the enrolment did not begin with.
    private static bool IsFactorAddedSince(MfaCredential credential, string enrolledId, HashSet<string> heldBefore)
        => credential.Id != enrolledId && !heldBefore.Contains(credential.Id)
            && credential.Type != MfaCredentialType.RecoveryCode && IsConfirmed(credential);

    /// <summary>
    /// The account as written, and the security stamp the write replaced. The stamp a write is tried with goes into
    /// <paramref name="stampsWritten"/> where the one it replaces is already there and the account is active, before the
    /// write: one that fails may have reached the store all the same. A stamp written over somebody else's stays out.
    /// Where <paramref name="unless"/>, asked on each try once the account is read, says so, the account is returned
    /// as read and nothing is written.
    /// </summary>
    private static async Task<(AuthUser? User, string? Replaced)> SetMultiFactorAsync(
        IUserStore userStore, string userId, bool enabled, HashSet<string> stampsWritten, CancellationToken ct,
        Func<Task<bool>>? unless = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            var user = await userStore.GetAsync(userId, ct);
            if (user is null) return (null, null);

            var replaced = user.SecurityStamp;
            if (unless is not null && await unless()) return (user, replaced);
            user.MfaEnabled = enabled;
            RotateSecurityStamp(user);
            if (replaced is not null && stampsWritten.Contains(replaced) && user.IsActive) stampsWritten.Add(user.SecurityStamp!);
            try
            {
                await userStore.UpdateAsync(user, ct);
                return (user, replaced);
            }
            catch (InvalidOperationException) when (attempt < AccountWriteAttempts)
            {
                // Somebody else wrote the account since the read: write it again as it is now.
            }
        }
    }

    /// <summary>
    /// Removes what was added to the account while its first factor was being turned on: every credential that is
    /// neither one of <paramref name="heldBefore"/>, read before the first change of the security stamp, nor the
    /// factor just enrolled. A password sign-in made in that time is ended by the second change, but the recovery
    /// codes, passkey or pending setup it added would otherwise stay.
    /// </summary>
    private static async Task RemoveCredentialsAddedSinceAsync(
        IMfaStore mfaStore, string userId, HashSet<string> heldBefore, string enrolledId, CancellationToken ct)
    {
        var added = (await mfaStore.GetCredentialsAsync(userId, ct))
            .Where(c => c.Id != enrolledId && !heldBefore.Contains(c.Id))
            .ToList();
        foreach (var credential in added)
            await mfaStore.DeleteCredentialAsync(userId, credential.Id, ct);
    }

    /// <summary>
    /// Removes a first factor whose enrolment was overtaken, with its credential-id lookup, and switches multi-factor
    /// off where it was off before and no factor is left. The stamp is left as it is, so whoever has signed in since
    /// stays signed in. Not cancellable, as the factor is stored.
    /// </summary>
    private static async Task RemoveOvertakenFactorAsync(
        IUserStore userStore, IMfaStore mfaStore, string userId, string credentialId, AuthUser rotated)
    {
        await mfaStore.DeleteCredentialAsync(userId, credentialId, CancellationToken.None);
        await SwitchOffWhereNoFactorIsLeftAsync(userStore, mfaStore, userId, rotated);
    }

    // Where multi-factor was off before the enrolment. The stamp is left as it is.
    private static async Task SwitchOffWhereNoFactorIsLeftAsync(
        IUserStore userStore, IMfaStore mfaStore, string userId, AuthUser rotated)
    {
        if (rotated.MfaEnabled) return;
        await AccountWrite.ApplyAsync(userStore, userId, async user =>
        {
            if (!user.MfaEnabled
                || HasPrimaryFactor(await mfaStore.GetCredentialsAsync(userId, CancellationToken.None)))
                return false;
            user.MfaEnabled = false;
            user.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// Undoes a first enrolment that a fault stopped before it was finished: the write that turns multi-factor on was
    /// refused to the last try or did not return, or it replaced a stamp somebody else had written since. The factor
    /// is active and multi-factor may not be on, which no later request would finish, so the factor goes, with what
    /// was added while it was being turned on, multi-factor goes off again where no factor is left, and the answer
    /// says to try again. Where another sign-in has enrolled a factor of its own meanwhile, only this one goes.
    /// </summary>
    private static async Task<IResult> UndoFirstEnrolmentAsync(
        HttpContext httpContext, IUserStore userStore, IMfaStore mfaStore, string userId, string credentialId,
        HashSet<string> heldBefore, AuthUser rotated, HashSet<string> stampsWritten, MfaChallenge? setupChallenge,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger(typeof(MfaSetupEndpoints).FullName!);
        await mfaStore.DeleteCredentialAsync(userId, credentialId, CancellationToken.None);
        await TryRemoveCredentialsAddedSinceAsync(mfaStore, userId, heldBefore, credentialId, logger,
            // Somebody else has written the account and turned multi-factor on, the password and address being as
            // they were, and a factor added since is stored: that sign-in may have been told it is enrolled.
            unless: async () =>
                await userStore.GetAsync(userId, CancellationToken.None) is { MfaEnabled: true } now
                && now.SecurityStamp is { } theirs && !stampsWritten.Contains(theirs) && IsAsItWas(now, rotated)
                && (await mfaStore.GetCredentialsAsync(userId, CancellationToken.None))
                    .Any(c => IsFactorAddedSince(c, credentialId, heldBefore)));

        // A write that turned multi-factor on may have gone through and moved the stamp: work from the account as it
        // is now.
        var held = rotated;
        try
        {
            await SwitchOffWhereNoFactorIsLeftAsync(userStore, mfaStore, userId, rotated);
            // On a stamp written here only: one written elsewhere still refuses the session and the token.
            if (await userStore.GetAsync(userId, CancellationToken.None) is { SecurityStamp: { } stamp } now
                && stampsWritten.Contains(stamp))
                held = now;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the account of user {UserId} after undoing their enrolment", userId);
        }

        await KeepEnrollingSessionAsync(httpContext, held, setupChallenge);
        if (setupChallenge is not null)
        {
            try
            {
                await KeepSetupTokenAsync(mfaStore, setupChallenge, held);
            }
            catch (Exception ex)
            {
                // The enrolment is undone all the same; signing in again gives another token.
                logger.LogError(ex,
                    "Could not keep the set-up token of user {UserId} after undoing their enrolment", userId);
            }
        }
        return JsonResults.Error("concurrent_update", 409);
    }

    // A fault leaves a finished first enrolment as it is. What was added while it was being turned on still goes, and
    // multi-factor goes off where a delete took the factor before it could be looked for. What fails here is logged,
    // so that the request fails with the first fault.
    private static async Task TidyFinishedEnrolmentAsync(
        IUserStore userStore, IMfaStore mfaStore, string userId, string credentialId, HashSet<string> heldBefore,
        AuthUser rotated, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger(typeof(MfaSetupEndpoints).FullName!);
        await TryRemoveCredentialsAddedSinceAsync(mfaStore, userId, heldBefore, credentialId, logger);
        try
        {
            await SwitchOffWhereNoFactorIsLeftAsync(userStore, mfaStore, userId, rotated);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the account of user {UserId} after their enrolment", userId);
        }
    }

    // A finished enrolment that a later fault hits has happened all the same, so its hooks are told where the factor is
    // still stored, and not on the request's token, which may be cancelled. What fails here is logged, so that the
    // request fails with the first fault.
    private static async Task TellHooksOfFaultedEnrolmentAsync(
        IEnumerable<IAuthHook> authHooks, IMfaStore mfaStore, AuthUser rotated, string credentialId, string method,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger(typeof(MfaSetupEndpoints).FullName!);
        try
        {
            if (await mfaStore.GetCredentialAsync(rotated.Id, credentialId, CancellationToken.None) is null) return;
        }
        catch (Exception ex)
        {
            // It was stored when the enrolment finished.
            logger.LogError(ex, "Could not look for the factor of user {UserId} after their enrolment", rotated.Id);
        }

        try
        {
            await authHooks.RunOnMfaEnrolledAsync(rotated.Id, rotated.Email, method, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The enrolled-factor hook failed for user {UserId}", rotated.Id);
        }
    }

    // The write that activates a first factor may have gone through and still failed. Nothing would then turn
    // multi-factor on for it, so it goes. A set-up still pending stays, as does a factor that multi-factor is on for.
    // True where the factor was removed and then put back.
    private static async Task<bool> RemoveFailedActivationAsync(
        IUserStore userStore, IMfaStore mfaStore, string userId, string credentialId, AuthUser rotated,
        ILoggerFactory loggerFactory)
    {
        try
        {
            var credential = await mfaStore.GetCredentialAsync(userId, credentialId, CancellationToken.None);
            if (credential is not null && IsConfirmed(credential)
                && await userStore.GetAsync(userId, CancellationToken.None) is not { MfaEnabled: true })
            {
                await mfaStore.DeleteCredentialAsync(userId, credentialId, CancellationToken.None);

                // Another confirmation may have turned multi-factor on since the look above, and this is then the
                // factor it has to be asked for, unless another is stored.
                if (await userStore.GetAsync(userId, CancellationToken.None) is { MfaEnabled: true } now
                    && !HasPrimaryFactor(await mfaStore.GetCredentialsAsync(userId, CancellationToken.None)))
                {
                    // It goes back only on the account as the enrolment began. After a password set or reset, or a
                    // deactivation, it stays removed, and multi-factor goes off.
                    if (IsAsItWas(now, rotated))
                        return await RestoreWhileMultiFactorIsOnAsync(userStore, mfaStore, credential);
                    await SwitchOffWhereNoFactorIsLeftAsync(userStore, mfaStore, userId, rotated);
                }
            }
        }
        catch (Exception ex)
        {
            loggerFactory.CreateLogger(typeof(MfaSetupEndpoints).FullName!).LogError(ex,
                "Could not remove, or put back, the factor of user {UserId} whose activation failed", userId);
        }

        return false;
    }

    // Where a fault is already being handled: a removal that fails does not stop what is left to do.
    private static async Task TryRemoveCredentialsAddedSinceAsync(
        IMfaStore mfaStore, string userId, HashSet<string> heldBefore, string enrolledId, ILogger logger,
        Func<Task<bool>>? unless = null)
    {
        try
        {
            if (unless is not null && await unless()) return;
            await RemoveCredentialsAddedSinceAsync(mfaStore, userId, heldBefore, enrolledId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Could not remove what was added to the account of user {UserId} during their enrolment", userId);
        }
    }

    /// <summary>
    /// Moves the set-up token of an undone enrolment to the security stamp the enrolment wrote, as its session would
    /// be, so that the person can try again with it. A stamp somebody else has written since still refuses it. The
    /// challenge is taken before it is stored again, so one used up meanwhile is not brought back, and it expires
    /// when it did.
    /// </summary>
    private static async Task KeepSetupTokenAsync(IMfaStore mfaStore, MfaChallenge setupChallenge, AuthUser rotated)
    {
        if (await mfaStore.ConsumeChallengeAsync(setupChallenge.ChallengeId, CancellationToken.None) is not { } challenge)
            return;
        challenge.SecurityStamp = rotated.SecurityStamp ?? "";
        // A store may hand the challenge back marked as taken.
        challenge.IsConsumed = false;
        await mfaStore.StoreChallengeAsync(challenge, CancellationToken.None);
    }

    /// <summary>
    /// Removes the account's other unfinished authenticator set-ups once a factor has been confirmed. An account holds
    /// one authenticator app, and a passkey is only added to one that has it, so none of them is still wanted. The
    /// enrolment has happened by now, so a removal that fails does not fail it, and the row expires as before.
    /// </summary>
    private static async Task RemoveUnfinishedAuthenticatorsAsync(
        IMfaStore mfaStore, string userId, string enrolledId, ILoggerFactory loggerFactory)
    {
        try
        {
            var unfinished = (await mfaStore.GetCredentialsAsync(userId, CancellationToken.None))
                .Where(c => c.Type == MfaCredentialType.Totp && c.Name == PendingTotpName && c.Id != enrolledId)
                .ToList();
            foreach (var credential in unfinished)
                await mfaStore.DeleteCredentialAsync(userId, credential.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            loggerFactory.CreateLogger(typeof(MfaSetupEndpoints).FullName!).LogWarning(ex,
                "Could not remove the unfinished authenticator set-ups of user {UserId}", userId);
        }
    }

    private static void RotateSecurityStamp(AuthUser user)
    {
        user.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        user.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static async Task<IResult> GetStatusAsync(
        HttpContext httpContext,
        IMfaStore mfaStore,
        IClientStore clientStore,
        IUserStore userStore,
        CancellationToken ct)
    {
        var (userId, setupChallenge) = await ResolveUserIdAsync(httpContext, mfaStore, userStore, ct);
        if (userId is null) return Unidentified(setupChallenge);

        // Is MFA offered for this tenant at all? False when every client's policy is Disabled — lets the
        // self-service setup UI hide itself (a tenant that has turned MFA off shouldn't be prompted to
        // enrol). Any non-Disabled client (Enabled/Required) means MFA is in play.
        var clients = await clientStore.GetAllAsync(ct);
        var offered = clients.Any(c => c.MfaPolicy != MfaPolicy.Disabled);

        var credentials = await mfaStore.GetCredentialsAsync(userId, ct);

        // Exclude pending setup credentials from status
        var confirmed = credentials
            .Where(IsConfirmed)
            .ToList();

        var methods = confirmed.Select(c => new MfaMethodInfo
        {
            Id = c.Id,
            Type = c.Type.ToString().ToLowerInvariant(),
            Name = c.Name,
            CreatedAt = c.CreatedAt,
            LastUsedAt = c.LastUsedAt,
            IsConsumed = c.Type == MfaCredentialType.RecoveryCode ? c.IsConsumed : (bool?)null,
        }).ToList();

        var enabled = confirmed.Any(c => c.Type != MfaCredentialType.RecoveryCode);

        // Forced when identity came from an enrolment token rather than a session: this caller has no
        // session until it enrols. The page used to read that off a `setupToken` query parameter, which is
        // the reason the token was in the URL at all.
        return TypedResults.Json(
            new MfaStatusResponse
            {
                Enabled = enabled,
                Offered = offered,
                Methods = methods,
                Forced = setupChallenge is not null,
            },
            AuthagonalJsonContext.Default.MfaStatusResponse);
    }

    private static async Task<IResult> TotpSetupAsync(
        HttpContext httpContext,
        IMfaStore mfaStore,
        IUserStore userStore,
        TotpService totpService,
        ISecretProvider secretProvider,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IRateLimiter rateLimiter,
        CancellationToken ct)
    {
        var (userId, setupChallenge) = await ResolveUserIdAsync(httpContext, mfaStore, userStore, ct);
        if (userId is null) return Unidentified(setupChallenge);

        if (!HasProvedFactor(httpContext, setupChallenge)
            && await HasActiveFactorAsync(mfaStore, userStore, userId, ct))
            return SecondFactorRequired();

        // Get email — from cookie claims or user store. Not from the claims when a setup token named the
        // user: a cookie on such a request is not the one the identity came from.
        var named = setupChallenge is null ? null : await userStore.GetAsync(userId, ct);
        var email = setupChallenge is null ? httpContext.User.FindFirstValue(ClaimTypes.Email) : named?.Email ?? "";
        if (email is null)
        {
            var u = await userStore.GetAsync(userId, ct);
            email = u?.Email ?? "";
        }

        // Check if TOTP already enrolled (exclude pending setups)
        var credentials = await mfaStore.GetCredentialsAsync(userId, ct);
        var enrolled = credentials.Any(c => c.Type == MfaCredentialType.Totp && IsConfirmed(c));

        // An unfinished set-up stays until it expires, so this bounds how many an account can hold. Before anything
        // is removed: a refused set-up leaves the last QR code as usable as it was. Sessions and set-up tokens are
        // counted apart, so that a session from earlier cannot use up what the person now signing in has left.
        var limit = setupChallenge is null ? "mfa-totp-setup" : "mfa-totp-setup-token";
        if (!enrolled && await rateLimiter.IsRateLimitedAsync($"{limit}|{userId}", 10, TimeSpan.FromMinutes(30), ct))
            return JsonResults.Error("too_many_attempts", 429);

        // Clean up orphaned pending TOTP setup credentials, but only those too old to be confirmed, whether this
        // caller holds a setup token or a session: another enrolment of the account may have read a newer one and be
        // about to activate it, or just have done so. On an account already marked for multi-factor with nothing on
        // file, a setup token starting over replaces what was left.
        var markedWithoutFactor = named is { MfaEnabled: true } && !credentials.Any(IsConfirmed);
        var pendingTotp = credentials
            .Where(c => c.Type == MfaCredentialType.Totp && c.Name == PendingTotpName
                && (markedWithoutFactor || IsPendingExpired(c)))
            .ToList();
        foreach (var pending in pendingTotp)
            await mfaStore.DeleteCredentialAsync(userId, pending.Id, ct);

        if (enrolled)
            return JsonResults.Error("totp_already_enrolled", 409);

        // Generate secret
        var secret = totpService.GenerateSecret();
        var issuer = tenantContext.Issuer;
        var otpAuthUri = totpService.GetOtpAuthUri(email, secret, issuer);

        // Generate QR code as PNG data URI
        string qrCodeDataUri;
        using (var qrGenerator = new QRCodeGenerator())
        {
            var qrData = qrGenerator.CreateQrCode(otpAuthUri, QRCodeGenerator.ECCLevel.M);
            var pngQr = new PngByteQRCode(qrData);
            var pngBytes = pngQr.GetGraphic(8);
            qrCodeDataUri = $"data:image/png;base64,{Convert.ToBase64String(pngBytes)}";
        }

        // Base32 key for manual entry
        var manualKey = TotpService.Base32Encode(secret);

        // Protect secret for storage
        var secretBase64 = Convert.ToBase64String(secret);
        var protectedSecret = await secretProvider.ProtectAsync($"mfa-totp-{userId}", secretBase64, ct);

        // Store as a setup token (credential not yet confirmed)
        var setupToken = Guid.NewGuid().ToString("N");

        // Store temporarily using a setup credential that's not yet "live"
        var setupCred = new MfaCredential
        {
            Id = setupToken,
            UserId = userId,
            Type = MfaCredentialType.Totp,
            Name = PendingTotpName,
            SecretProtected = protectedSecret,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await mfaStore.CreateCredentialAsync(setupCred, ct);

        return TypedResults.Json(new TotpSetupResponse { SetupToken = setupToken, QrCodeDataUri = qrCodeDataUri, ManualKey = manualKey }, AuthagonalJsonContext.Default.TotpSetupResponse);
    }

    private static async Task<IResult> TotpConfirmAsync(
        TotpConfirmRequest request,
        HttpContext httpContext,
        IMfaStore mfaStore,
        IUserStore userStore,
        IGrantStore grantStore,
        TotpService totpService,
        ISecretProvider secretProvider,
        IRateLimiter rateLimiter,
        IEnumerable<IAuthHook> authHooks,
        Microsoft.Extensions.Options.IOptions<AuthOptions> authOptions,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var (userId, setupChallenge) = await ResolveUserIdAsync(httpContext, mfaStore, userStore, ct);
        if (userId is null) return Unidentified(setupChallenge);

        // Read before this credential is activated: it decides whether this is the account's first factor, and
        // says which credentials the account already held.
        var existing = await mfaStore.GetCredentialsAsync(userId, ct);
        var heldBefore = existing.Select(c => c.Id).ToHashSet();
        var firstFactor = !await HasActiveFactorAsync(existing, userStore, userId, ct);
        if (!firstFactor && !HasProvedFactor(httpContext, setupChallenge))
            return SecondFactorRequired();

        // With a setup token, confirming completes a sign-in, so a locked account is refused as at /verify.
        if (setupChallenge is not null && await userStore.GetAsync(userId, ct) is { LockoutEnabled: true } account
            && account.LockoutEnd > DateTimeOffset.UtcNow)
            return JsonResults.Error("locked_out", 423);

        if (string.IsNullOrWhiteSpace(request.SetupToken) || string.IsNullOrWhiteSpace(request.Code))
            return JsonResults.Error("invalid_request");

        // Find the pending credential. It MUST still be pending: this endpoint is a TOTP acceptance path
        // that issues a session, so allowing it against an already-confirmed credential would make it a
        // second, unthrottled /verify.
        var cred = await mfaStore.GetCredentialAsync(userId, request.SetupToken, ct);
        var enrolled = existing.Any(c => c.Type == MfaCredentialType.Totp && IsConfirmed(c));
        // A set-up that is gone from an enrolled account went when the other was confirmed.
        if (cred is null && enrolled)
            return JsonResults.Error("totp_already_enrolled", 409);
        if (cred is null || cred.Type != MfaCredentialType.Totp || cred.Name != PendingTotpName)
            return JsonResults.Error("invalid_setup_token");

        // A stale pending seed is not enrollable — drop it and make the user restart, so an abandoned
        // attempt cannot be confirmed weeks later by whoever still holds the setup token.
        if (IsPendingExpired(cred))
        {
            await mfaStore.DeleteCredentialAsync(userId, cred.Id, ct);
            return JsonResults.Error("setup_expired");
        }

        // One authenticator app to an account, answered as starting a set-up answers it.
        if (enrolled)
            return JsonResults.Error("totp_already_enrolled", 409);

        // Throttle. This endpoint accepts a 6-digit code and issues a cookie, so without a bound it is a
        // brute-force oracle against a 10^6 space. Keyed on the subject, matching the budget /verify
        // applies per challenge, and counted apart for sessions and set-up tokens as starting a set-up is:
        // either is only guessing at the code of a set-up it was shown.
        var limit = setupChallenge is null ? "mfa-totp-confirm" : "mfa-totp-confirm-token";
        if (await rateLimiter.IsRateLimitedAsync($"{limit}|{userId}", 10, TimeSpan.FromMinutes(1), ct))
            return JsonResults.Error("too_many_attempts", 429);

        // Verify code against the stored secret
        var secretBase64 = await secretProvider.ResolveAsync(cred.SecretProtected!, ct);
        var secret = Convert.FromBase64String(secretBase64);

        // Take the matched step (not the bool wrapper) so the code can be burned below — otherwise the
        // enrolment code stays replayable at /verify for the rest of its window.
        var matchedStep = totpService.GetMatchingStep(secret, request.Code, cred.LastTotpStep ?? long.MinValue);
        if (matchedStep is null)
        {
            // Count the failure against the challenge budget, exactly as /verify does, so a wrong code here
            // is not a free guess.
            if (setupChallenge is not null)
            {
                setupChallenge.Attempts++;
                if (setupChallenge.Attempts >= 5)
                {
                    await mfaStore.ConsumeChallengeAsync(setupChallenge.ChallengeId, ct);
                    return JsonResults.Error("too_many_attempts", 401);
                }
                await mfaStore.StoreChallengeAsync(setupChallenge, ct);
            }
            return JsonResults.Error("invalid_code");
        }

        // Burn the accepted step FIRST, and conditionally, so this code cannot be replayed at /verify —
        // and so two confirmations racing on the same code cannot both mint a session cookie below.
        if (!await mfaStore.TryClaimTotpStepAsync(userId, cred.Id, matchedStep.Value, ct))
            return JsonResults.Error("invalid_code");

        // Confirm: name it active, conditionally, writing NOTHING else.
        //
        // This was a full-row UpdateCredentialAsync of `cred` — a snapshot read before the claim above —
        // under a comment asserting that carrying the claimed step made it safe. It did not. The snapshot's
        // other fields are equally stale, and UpdateCredentialAsync is an unconditional upsert on every
        // provider, so it re-CREATED the credential if an administrator revoked it between the read and
        // here — and the code below then sets MfaEnabled and signs a cookie, i.e. the revoked second factor
        // came back by way of the request being revoked. Writing LastTotpStep back was its own hazard:
        // TryClaimTotpStepAsync has already advanced it, and re-persisting the pre-claim value could only
        // move it backwards, past a concurrent verification, putting a spent code back in play.
        //
        // A false return means the credential is gone. Abandon the enrolment rather than complete it.
        //
        // For a first factor the stamp changes BEFORE activation: a session from before the enrolment must
        // already be refused when there is a factor for it to manage.
        AuthUser? rotated = null;
        if (firstFactor)
        {
            rotated = await EndEarlierSessionsAsync(httpContext, setupChallenge, userStore, userId, ct);
            if (rotated is null) return Results.Unauthorized();
        }
        var activated = false;
        try
        {
            activated = await mfaStore.TryActivateCredentialAsync(userId, cred.Id, "Authenticator app", ct);
        }
        catch when (firstFactor)
        {
            await RemoveFailedActivationAsync(userStore, mfaStore, userId, cred.Id, rotated!, loggerFactory);
            throw;
        }
        finally
        {
            if (!activated)
                await KeepEnrollingSessionAsync(httpContext, rotated, setupChallenge);
        }
        if (!activated)
        {
            // Removed by another set-up's confirmation, where one has been confirmed meanwhile.
            return (await mfaStore.GetCredentialsAsync(userId, ct))
                    .Any(c => c.Type == MfaCredentialType.Totp && IsConfirmed(c))
                ? JsonResults.Error("totp_already_enrolled", 409)
                : JsonResults.Error("setup_expired");
        }

        // A further factor changes nothing on the account first, so the session is checked again once it is stored, as
        // recovery codes are. A first factor is checked by the write that turns multi-factor on.
        if (!firstFactor && !await IsSessionCurrentAsync(httpContext, userStore, userId, CancellationToken.None))
        {
            await mfaStore.DeleteCredentialAsync(userId, cred.Id, CancellationToken.None);
            return Results.Unauthorized();
        }

        // The factor is active from here. A first enrolment that a fault stops before it is finished is undone.
        AuthUser? user;
        bool turningOn, kept = true, overtaken = false, finished = false;
        var stampsWritten = new HashSet<string>(StringComparer.Ordinal);
        if (rotated?.SecurityStamp is { } first) stampsWritten.Add(first);
        try
        {
            // Another confirmation may have passed the look above too, so look again now that this one is written.
            if (!await IsTheOnlyAuthenticatorAsync(mfaStore, userId, cred.Id))
            {
                await mfaStore.DeleteCredentialAsync(userId, cred.Id, CancellationToken.None);
                await KeepEnrollingSessionAsync(httpContext, rotated, setupChallenge);
                return JsonResults.Error("totp_already_enrolled", 409);
            }

            user = await userStore.GetAsync(userId, ct);
            turningOn = user is not null && firstFactor;
            if (turningOn)
            {
                // A sign-in made while the factor was being activated may have deleted it.
                if (await mfaStore.GetCredentialAsync(userId, cred.Id, ct) is null)
                {
                    await KeepEnrollingSessionAsync(httpContext, rotated, setupChallenge);
                    return JsonResults.Error("setup_expired");
                }

                (user, kept, overtaken, var anotherStands) = await RequireSecondFactorFromNowOnAsync(
                    userStore, mfaStore, userId, cred.Id, rotated!, heldBefore, stampsWritten,
                    done => finished = done, ct);
                if (!anotherStands)
                    await RemoveCredentialsAddedSinceAsync(mfaStore, userId, heldBefore, cred.Id, ct);

                // Somebody else ended the account's sessions while the factor was being turned on, so it is not kept.
                if (kept && overtaken)
                    await RemoveOvertakenFactorAsync(userStore, mfaStore, userId, cred.Id, rotated!);
            }
        }
        catch (Exception ex) when (firstFactor)
        {
            // Nothing writes the account once the enrolment is finished, so a refused write never comes this way.
            if (finished)
            {
                await TidyFinishedEnrolmentAsync(
                    userStore, mfaStore, userId, cred.Id, heldBefore, rotated!, loggerFactory);
                await TellHooksOfFaultedEnrolmentAsync(
                    authHooks, mfaStore, rotated!, cred.Id, "totp", loggerFactory);
                throw;
            }

            var answer = await UndoFirstEnrolmentAsync(
                httpContext, userStore, mfaStore, userId, cred.Id, heldBefore, rotated!, stampsWritten,
                setupChallenge, loggerFactory);
            // A write refused to the last try is answered. Anything else still fails the request.
            if (ex is not InvalidOperationException)
                throw;
            return answer;
        }

        if (turningOn)
        {
            if (!kept)
            {
                await KeepEnrollingSessionAsync(httpContext, overtaken ? null : user, setupChallenge);
                return JsonResults.Error("setup_expired");
            }

            // An overtaken enrolment hands out no session and carries none over to the new security stamp.
            if (overtaken)
                return Results.Unauthorized();
        }

        await RemoveUnfinishedAuthenticatorsAsync(mfaStore, userId, cred.Id, loggerFactory);

        if (user is not null)
            await authHooks.RunOnMfaEnrolledAsync(user.Id, user.Email, "totp", ct);

        // If authenticated via setup token, sign the cookie now (user proved password + TOTP).
        // Run the onUserAuthenticated hook BEFORE signing in, so an enforced hook that rejects the
        // login prevents the cookie from being issued.
        if (setupChallenge is not null && user is not null)
        {
            // A user flagged to change their password gets no session from a PASSWORD sign-in until they have,
            // and this enrolment is the last step of that sign-in. Only a challenge the password sign-in made
            // is gated (a federated one is not). The enrolment itself stands; the setup token has done its job
            // and is spent here as it is on the session path, and the answer carries the reset token instead.
            if (user.PasswordChangeRequired && setupChallenge.IsFromPasswordSignIn)
            {
                await mfaStore.ConsumeChallengeAsync(setupChallenge.ChallengeId, ct);
                httpContext.Response.Cookies.Delete(SetupCookieName, SetupCookieOptions(httpContext));
                return await PasswordResetTokens.PasswordChangeRequiredAsync(grantStore, user, setupChallenge.ClientId, authOptions.Value, ct);
            }

            await authHooks.RunOnUserAuthenticatedAsync(user.Id, user.Email, "password", setupChallenge.ClientId, ct);

            // The sign-in is complete only now, so this is where its failure count is cleared. An account that was
            // already marked for multi-factor with nothing on file is stamped by its next sign-in, with the factor.
            if (rotated is not { MfaEnabled: true })
                await userStore.RecordSuccessfulLoginAsync(user.Id, ct: ct);

            // Two absences, both from calling this with every optional argument defaulted.
            //
            // FIRST, mfaAuthenticated. The user has just proved a TOTP code or a WebAuthn attestation and
            // user.MfaEnabled was set to true — so the cookie minted here is an MFA-verified session in every
            // sense except the marker. AuthorizeEndpoint sees MfaEnabled: true with no `mfa_authenticated`,
            // calls SignOutAsync and redirects to /login: the user types their password and a SECOND code to
            // get anywhere, which for a federated user is a whole second round trip through the IdP. The other
            // two verify paths pass it; these two enrolment-completion paths did not.
            //
            // SECOND, the parked federation state. FederatedMfaFlow parks the connection bindings against this
            // challenge for the ENROLMENT branch too, with a comment saying it "also ends in a session
            // established away from this callback, so the same bindings would otherwise be lost" — and nothing
            // read it back. So a federated user enrolling their first factor lost saml_name_id (single logout
            // can then no longer find the session), the IdP's session bound, the upstream refresh token's sid
            // and every federated:* claim. The verify path in MfaEndpoints consumes it; this is the same call.
            var parked = await PendingFederatedSession.ConsumeAsync(
                grantStore, setupChallenge.ChallengeId, user.Id, ct);

            // The method of the sign-in this enrolment finishes (D-5): the federated connection's when one
            // parked, else password.
            var parkedClaims = parked?.ToClaims().ToList();
            await CookieSignInHelper.SignInAsync(
                httpContext, user, mfaAuthenticated: true,
                extraClaims: parkedClaims, cookieExpiresUtc: parked?.CookieExpires,
                sessionId: parked?.SessionId,
                signInMethod: CookieSignInHelper.PendingSignInMethod(parkedClaims));
            await mfaStore.ConsumeChallengeAsync(setupChallenge.ChallengeId, ct);

            // The enrolment token has done its job and the session cookie has replaced it. Clearing this
            // matters because it is accepted as an identity by itself: a copy left in the browser stays a
            // usable enrolment credential for the rest of the challenge's lifetime.
            httpContext.Response.Cookies.Delete(SetupCookieName, SetupCookieOptions(httpContext));
        }
        else if (firstFactor && user is not null)
        {
            // Enrolled from a signed-in session: keep it, on the new stamp and marked as having proved it.
            await CookieSignInHelper.ReissueWithSecondFactorAsync(httpContext, user);
        }

        return TypedResults.Json(new SuccessResponse(), AuthagonalJsonContext.Default.SuccessResponse);
    }

    private static async Task<IResult> WebAuthnSetupAsync(
        HttpContext httpContext,
        IMfaStore mfaStore,
        IUserStore userStore,
        ISsoDomainStore ssoDomainStore,
        WebAuthnService webAuthnService,
        CancellationToken ct)
    {
        var (userId, setupChallenge) = await ResolveUserIdAsync(httpContext, mfaStore, userStore, ct);
        if (userId is null) return Unidentified(setupChallenge);

        if (!HasProvedFactor(httpContext, setupChallenge)
            && await HasActiveFactorAsync(mfaStore, userStore, userId, ct))
            return SecondFactorRequired();

        var user = await userStore.GetAsync(userId, ct);
        if (user is null) return Results.Unauthorized();

        // Don't let a user whose domain is SSO-routed (the tenant forces the IdP) enrol a local passkey —
        // it would become a bypass of the IdP and its deprovisioning. They authenticate via SSO instead.
        var ssoDomainName = Authagonal.Core.Services.EmailDomain.Of(user.Email);
        if (!string.IsNullOrWhiteSpace(ssoDomainName) && await ssoDomainStore.GetAsync(ssoDomainName, ct) is not null)
            return Results.Json(new ErrorInfoResponse { Error = "sso_managed" }, AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 400);

        var existingCredentials = await mfaStore.GetCredentialsAsync(userId, ct);

        // Clean up any orphaned pending WebAuthn setup credentials (from cancelled attempts)
        var pendingWebAuthn = existingCredentials
            .Where(c => c.Type == MfaCredentialType.WebAuthn && c.Name == PendingWebAuthnName)
            .ToList();
        foreach (var pending in pendingWebAuthn)
            await mfaStore.DeleteCredentialAsync(userId, pending.Id, ct);

        // Re-fetch if we cleaned up any
        if (pendingWebAuthn.Count > 0)
            existingCredentials = await mfaStore.GetCredentialsAsync(userId, ct);

        // Passkeys are a per-device convenience layered on top of the portable base factor (TOTP), not a
        // standalone factor. Require a confirmed TOTP credential before allowing passkey enrolment, so
        // every account keeps a device-independent factor and a "Required" MFA policy can't be satisfied
        // by a passkey alone (which would risk a lockout on a device the passkey isn't on). Enforced here
        // at the boundary, not just hidden in the client.
        var hasConfirmedTotp = existingCredentials.Any(c => c.Type == MfaCredentialType.Totp && IsConfirmed(c));
        if (!hasConfirmedTotp)
            return Results.Json(new ErrorInfoResponse { Error = "totp_required_first" }, AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 400);

        var (options, setupToken) = webAuthnService.CreateAttestationOptions(user, existingCredentials);

        // Store the options JSON temporarily in a credential so we can verify later
        var setupCred = new MfaCredential
        {
            Id = setupToken,
            UserId = userId,
            Type = MfaCredentialType.WebAuthn,
            Name = PendingWebAuthnName,
            PublicKeyJson = options.ToJson(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await mfaStore.CreateCredentialAsync(setupCred, ct);

        // Fido2's CredentialCreateOptions isn't in the source-gen JSON context, and it has its own
        // converters for the WebAuthn wire format — so emit it via Fido2's ToJson() embedded as raw JSON
        // rather than letting the typed serializer choke on the object-typed Options member.
        var setupBody = new JsonObject
        {
            ["setupToken"] = setupToken,
            ["options"] = JsonNode.Parse(options.ToJson()),
        };
        return Results.Content(setupBody.ToJsonString(), "application/json");
    }

    private static async Task<IResult> WebAuthnConfirmAsync(
        WebAuthnConfirmRequest request,
        HttpContext httpContext,
        IMfaStore mfaStore,
        IUserStore userStore,
        IGrantStore grantStore,
        WebAuthnService webAuthnService,
        IEnumerable<IAuthHook> authHooks,
        Microsoft.Extensions.Options.IOptions<AuthOptions> authOptions,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var (userId, setupChallenge) = await ResolveUserIdAsync(httpContext, mfaStore, userStore, ct);
        if (userId is null) return Unidentified(setupChallenge);

        // Read before this credential is activated: it decides whether this is the account's first factor, and
        // says which credentials the account already held.
        var existing = await mfaStore.GetCredentialsAsync(userId, ct);
        var heldBefore = existing.Select(c => c.Id).ToHashSet();
        var firstFactor = !await HasActiveFactorAsync(existing, userStore, userId, ct);
        if (!firstFactor && !HasProvedFactor(httpContext, setupChallenge))
            return SecondFactorRequired();

        // With a setup token, confirming completes a sign-in, so a locked account is refused as at /verify.
        if (setupChallenge is not null && await userStore.GetAsync(userId, ct) is { LockoutEnabled: true } account
            && account.LockoutEnd > DateTimeOffset.UtcNow)
            return JsonResults.Error("locked_out", 423);

        if (string.IsNullOrWhiteSpace(request.SetupToken) || string.IsNullOrWhiteSpace(request.AttestationResponse))
            return JsonResults.Error("invalid_request");

        // Find the pending setup credential. Must still be pending and still fresh — see TotpConfirmAsync.
        var setupCred = await mfaStore.GetCredentialAsync(userId, request.SetupToken, ct);
        if (setupCred is null || setupCred.Type != MfaCredentialType.WebAuthn || setupCred.PublicKeyJson is null
            || setupCred.Name != PendingWebAuthnName)
            return JsonResults.Error("invalid_setup_token");

        if (IsPendingExpired(setupCred))
        {
            await mfaStore.DeleteCredentialAsync(userId, setupCred.Id, ct);
            return JsonResults.Error("setup_expired");
        }

        var originalOptions = CredentialCreateOptions.FromJson(setupCred.PublicKeyJson);
        AuthenticatorAttestationRawResponse attestationResponse;
        try
        {
            attestationResponse = DeserializeFido2Attestation(request.AttestationResponse);
        }
        catch
        {
            return JsonResults.Error("invalid_attestation");
        }

        MfaCredential credential;
        try
        {
            credential = await webAuthnService.CompleteAttestationAsync(userId, originalOptions, attestationResponse, ct);
        }
        catch (Fido2VerificationException ex) when (ex.Code == Fido2NetLib.Exceptions.Fido2ErrorCode.NonUniqueCredentialId)
        {
            // §7.1 step 22, enforced inside verification now that the uniqueness callback consults the
            // store. Same 409 the endpoint already returned for the cross-user case — the caller should
            // see "this authenticator is already enrolled", not a generic attestation failure.
            return JsonResults.Error("credential_already_registered", 409);
        }
        catch (Fido2VerificationException)
        {
            return JsonResults.Error("attestation_failed");
        }

        var credData = JsonSerializer.Deserialize(credential.PublicKeyJson!, AuthagonalJsonContext.Default.WebAuthnCredentialData);
        var credentialIdBytes = credData is not null ? Convert.FromBase64String(credData.CredentialId) : null;

        // Claim the credential-id index BEFORE the credential row exists. The check used to be a read
        // (does another user own this?) followed by an unconditional write, which two registrations of
        // the same credential id could both pass — the second overwrote the index and redirected
        // passwordless login for that credential at whoever wrote last. A conditional claim has no such
        // window, and it also catches the same-user duplicate the read deliberately allowed. Claiming
        // first also means a failure creating the credential leaves no orphan row; the compensating
        // delete is on the index directly, never DeleteCredentialAsync, which would take the winner's
        // shared index row with it.
        if (credentialIdBytes is not null &&
            !await mfaStore.TryStoreWebAuthnCredentialIdMappingAsync(credentialIdBytes, userId, credential.Id, ct))
        {
            return JsonResults.Error("credential_already_registered", 409);
        }

        // Delete the pending setup credential and create the real one. For a first factor the stamp changes
        // first, as in TotpConfirmAsync.
        AuthUser? rotated = null;
        try
        {
            if (firstFactor)
            {
                rotated = await EndEarlierSessionsAsync(httpContext, setupChallenge, userStore, userId, ct);
                if (rotated is null)
                {
                    if (credentialIdBytes is not null)
                        await mfaStore.DeleteWebAuthnCredentialIdMappingAsync(credentialIdBytes, CancellationToken.None);
                    return Results.Unauthorized();
                }
            }
            await mfaStore.DeleteCredentialAsync(userId, request.SetupToken, ct);
            await mfaStore.CreateCredentialAsync(credential, ct);
        }
        catch
        {
            var putBack = rotated is not null
                && await RemoveFailedActivationAsync(
                    userStore, mfaStore, userId, credential.Id, rotated, loggerFactory);
            if (credentialIdBytes is not null && !putBack)
                await mfaStore.DeleteWebAuthnCredentialIdMappingAsync(credentialIdBytes, ct);
            await KeepEnrollingSessionAsync(httpContext, rotated, setupChallenge);
            throw;
        }

        // As in TotpConfirmAsync. The delete takes the credential-id lookup with it.
        if (!firstFactor && !await IsSessionCurrentAsync(httpContext, userStore, userId, CancellationToken.None))
        {
            await mfaStore.DeleteCredentialAsync(userId, credential.Id, CancellationToken.None);
            return Results.Unauthorized();
        }

        // As in TotpConfirmAsync.
        AuthUser? user;
        bool turningOn, kept = true, overtaken = false, finished = false;
        var stampsWritten = new HashSet<string>(StringComparer.Ordinal);
        if (rotated?.SecurityStamp is { } first) stampsWritten.Add(first);
        try
        {
            user = await userStore.GetAsync(userId, ct);
            turningOn = user is not null && firstFactor;
            if (turningOn)
            {
                if (await mfaStore.GetCredentialAsync(userId, credential.Id, ct) is null)
                {
                    await KeepEnrollingSessionAsync(httpContext, rotated, setupChallenge);
                    return JsonResults.Error("setup_expired");
                }

                (user, kept, overtaken, var anotherStands) = await RequireSecondFactorFromNowOnAsync(
                    userStore, mfaStore, userId, credential.Id, rotated!, heldBefore, stampsWritten,
                    done => finished = done, ct);
                if (!anotherStands)
                    await RemoveCredentialsAddedSinceAsync(mfaStore, userId, heldBefore, credential.Id, ct);

                // Somebody else ended the account's sessions while the factor was being turned on, so it is not kept.
                if (kept && overtaken)
                    await RemoveOvertakenFactorAsync(userStore, mfaStore, userId, credential.Id, rotated!);
            }
        }
        catch (Exception ex) when (firstFactor)
        {
            // Nothing writes the account once the enrolment is finished, so a refused write never comes this way.
            if (finished)
            {
                await TidyFinishedEnrolmentAsync(
                    userStore, mfaStore, userId, credential.Id, heldBefore, rotated!, loggerFactory);
                await TellHooksOfFaultedEnrolmentAsync(
                    authHooks, mfaStore, rotated!, credential.Id, "webauthn", loggerFactory);
                throw;
            }

            var answer = await UndoFirstEnrolmentAsync(
                httpContext, userStore, mfaStore, userId, credential.Id, heldBefore, rotated!, stampsWritten,
                setupChallenge, loggerFactory);
            // A write refused to the last try is answered. Anything else still fails the request.
            if (ex is not InvalidOperationException)
                throw;
            return answer;
        }

        if (turningOn)
        {
            if (!kept)
            {
                await KeepEnrollingSessionAsync(httpContext, overtaken ? null : user, setupChallenge);
                return JsonResults.Error("setup_expired");
            }

            // An overtaken enrolment hands out no session and carries none over to the new security stamp.
            if (overtaken)
                return Results.Unauthorized();
        }

        await RemoveUnfinishedAuthenticatorsAsync(mfaStore, userId, credential.Id, loggerFactory);

        if (user is not null)
            await authHooks.RunOnMfaEnrolledAsync(user.Id, user.Email, "webauthn", ct);

        // If authenticated via setup token, sign the cookie now. Run the onUserAuthenticated hook
        // BEFORE signing in, so an enforced hook that rejects the login prevents the cookie issue.
        if (setupChallenge is not null && user is not null)
        {
            // A user flagged to change their password gets no session from a PASSWORD sign-in until they have,
            // and this enrolment is the last step of that sign-in. Only a challenge the password sign-in made
            // is gated (a federated one is not). The enrolment itself stands; the setup token has done its job
            // and is spent here as it is on the session path, and the answer carries the reset token instead.
            if (user.PasswordChangeRequired && setupChallenge.IsFromPasswordSignIn)
            {
                await mfaStore.ConsumeChallengeAsync(setupChallenge.ChallengeId, ct);
                httpContext.Response.Cookies.Delete(SetupCookieName, SetupCookieOptions(httpContext));
                return await PasswordResetTokens.PasswordChangeRequiredAsync(grantStore, user, setupChallenge.ClientId, authOptions.Value, ct);
            }

            await authHooks.RunOnUserAuthenticatedAsync(user.Id, user.Email, "password", setupChallenge.ClientId, ct);

            // The sign-in is complete only now, so this is where its failure count is cleared. An account that was
            // already marked for multi-factor with nothing on file is stamped by its next sign-in, with the factor.
            if (rotated is not { MfaEnabled: true })
                await userStore.RecordSuccessfulLoginAsync(user.Id, ct: ct);

            // Two absences, both from calling this with every optional argument defaulted.
            //
            // FIRST, mfaAuthenticated. The user has just proved a TOTP code or a WebAuthn attestation and
            // user.MfaEnabled was set to true — so the cookie minted here is an MFA-verified session in every
            // sense except the marker. AuthorizeEndpoint sees MfaEnabled: true with no `mfa_authenticated`,
            // calls SignOutAsync and redirects to /login: the user types their password and a SECOND code to
            // get anywhere, which for a federated user is a whole second round trip through the IdP. The other
            // two verify paths pass it; these two enrolment-completion paths did not.
            //
            // SECOND, the parked federation state. FederatedMfaFlow parks the connection bindings against this
            // challenge for the ENROLMENT branch too, with a comment saying it "also ends in a session
            // established away from this callback, so the same bindings would otherwise be lost" — and nothing
            // read it back. So a federated user enrolling their first factor lost saml_name_id (single logout
            // can then no longer find the session), the IdP's session bound, the upstream refresh token's sid
            // and every federated:* claim. The verify path in MfaEndpoints consumes it; this is the same call.
            var parked = await PendingFederatedSession.ConsumeAsync(
                grantStore, setupChallenge.ChallengeId, user.Id, ct);

            // The method of the sign-in this enrolment finishes (D-5): the federated connection's when one
            // parked, else password.
            var parkedClaims = parked?.ToClaims().ToList();
            await CookieSignInHelper.SignInAsync(
                httpContext, user, mfaAuthenticated: true,
                extraClaims: parkedClaims, cookieExpiresUtc: parked?.CookieExpires,
                sessionId: parked?.SessionId,
                signInMethod: CookieSignInHelper.PendingSignInMethod(parkedClaims));
            await mfaStore.ConsumeChallengeAsync(setupChallenge.ChallengeId, ct);

            // The enrolment token has done its job and the session cookie has replaced it. Clearing this
            // matters because it is accepted as an identity by itself: a copy left in the browser stays a
            // usable enrolment credential for the rest of the challenge's lifetime.
            httpContext.Response.Cookies.Delete(SetupCookieName, SetupCookieOptions(httpContext));
        }
        else if (firstFactor && user is not null)
        {
            // Enrolled from a signed-in session: keep it, on the new stamp and marked as having proved it.
            await CookieSignInHelper.ReissueWithSecondFactorAsync(httpContext, user);
        }

        return TypedResults.Json(new WebAuthnConfirmResponse { CredentialId = credential.Id }, AuthagonalJsonContext.Default.WebAuthnConfirmResponse);
    }

    private static async Task<IResult> RecoveryGenerateAsync(
        HttpContext httpContext,
        IMfaStore mfaStore,
        IUserStore userStore,
        RecoveryCodeService recoveryCodeService,
        ISecretProvider secretProvider,
        IEnumerable<IAuthHook> authHooks,
        CancellationToken ct)
    {
        var (userId, setupChallenge) = await ResolveUserIdAsync(httpContext, mfaStore, userStore, ct);
        if (userId is null) return Unidentified(setupChallenge);

        // Regenerating look-up secrets is factor MANAGEMENT, not first-factor enrolment: it hands out ten
        // live bypass codes and destroys the user's existing ones. That needs a real session, same as
        // DeleteCredentialAsync below. The enrolment flow still reaches this — /totp/confirm and
        // /webauthn/confirm sign the cookie once the factor is proved, so the client calls this after.
        if (setupChallenge is not null)
            return JsonResults.Error("session_required", 403);

        if (!HasProvedFactor(httpContext, setupChallenge)
            && await HasActiveFactorAsync(mfaStore, userStore, userId, ct))
            return SecondFactorRequired();

        // Must have a CONFIRMED TOTP or WebAuthn factor first. A pending (unconfirmed) enrolment row is
        // not a factor — treating it as one would let an abandoned setup attempt mint recovery codes.
        var existing = await mfaStore.GetCredentialsAsync(userId, ct);
        if (!HasPrimaryFactor(existing))
            return JsonResults.Error("primary_method_required");

        // Delete existing recovery codes. The session is checked against the account again after they are listed:
        // an enrolment made since this request began changes the stamp first, so codes written under the newer
        // one are never among what a session from before it deletes.
        var oldRecoveryCodes = existing.Where(c => c.Type == MfaCredentialType.RecoveryCode).ToList();
        if (!await IsSessionCurrentAsync(httpContext, userStore, userId, ct))
            return Results.Unauthorized();
        foreach (var old in oldRecoveryCodes)
            await mfaStore.DeleteCredentialAsync(userId, old.Id, ct);

        // Generate new codes. F35: the code hash is additionally encrypted at rest via the per-tenant
        // secret provider — same treatment as TOTP seeds (line ~150) — so a storage dump yields
        // `vault:` ciphertext, not an offline-brute-forceable unsalted hash that is itself an MFA bypass.
        var (plaintextCodes, credentials) = recoveryCodeService.Generate(userId);
        foreach (var cred in credentials)
        {
            // Name must be unique PER CODE: ISecretProvider treats `name` as the storage key, so ten codes
            // sharing one name meant each ProtectAsync overwrote the last. Nine of the ten codes then
            // resolved to the tenth's hash — nine were dead and one was accepted ten times, quietly turning
            // a ten-use recovery set into a single code. cred.Id is a fresh GUID per code.
            cred.SecretProtected = await secretProvider.ProtectAsync(
                $"mfa-recovery-{userId}-{cred.Id}", cred.SecretProtected!, ct);
            await mfaStore.CreateCredentialAsync(cred, ct);
        }

        // And once more now that they are stored. The account may have moved on while this request ran, past the
        // clean-up that ends a first enrolment, and codes written for a session that is no longer the account's
        // must not sign anybody in. Nobody has them until this passes: they are only in the answer below.
        if (!await IsSessionCurrentAsync(httpContext, userStore, userId, CancellationToken.None))
        {
            foreach (var cred in credentials)
                await mfaStore.DeleteCredentialAsync(userId, cred.Id, CancellationToken.None);
            return Results.Unauthorized();
        }

        var user = await userStore.GetAsync(userId, ct);
        await authHooks.RunOnRecoveryCodesRegeneratedAsync(userId, user?.Email ?? "", ct);

        return TypedResults.Json(new RecoveryCodesResponse { Codes = plaintextCodes.ToList() }, AuthagonalJsonContext.Default.RecoveryCodesResponse);
    }

    private static async Task<IResult> DeleteCredentialAsync(
        string credentialId,
        HttpContext httpContext,
        IMfaStore mfaStore,
        IUserStore userStore,
        IEnumerable<IAuthHook> authHooks,
        CancellationToken ct)
    {
        var (userId, setupChallenge) = await ResolveUserIdAsync(httpContext, mfaStore, userStore, ct);
        if (userId is null) return Unidentified(setupChallenge);

        // Setup tokens exist only to add a FIRST factor. Removing/managing factors (which can
        // disable MFA) requires a real authenticated session — otherwise a leaked setup token could
        // downgrade a user's MFA.
        if (setupChallenge is not null)
            return JsonResults.Error("session_required", 403);

        if (!HasProvedFactor(httpContext, setupChallenge)
            && await HasActiveFactorAsync(mfaStore, userStore, userId, ct))
            return SecondFactorRequired();

        var cred = await mfaStore.GetCredentialAsync(userId, credentialId, ct);
        if (cred is null)
            return JsonResults.Error("credential_not_found", 404);

        // As in RecoveryGenerateAsync: read first, then check that the session is still the account's.
        var checkedAs = await userStore.GetAsync(userId, ct);
        if (!IsSessionCurrent(httpContext.User, checkedAs))
            return Results.Unauthorized();

        await mfaStore.DeleteCredentialAsync(userId, credentialId, ct);

        // And once more now that it is gone: an enrolment may have turned multi-factor on while the delete was on its
        // way, after its last look for the factor. The session is then no longer the account's, and the row goes back.
        // Not where multi-factor is off: an administrator's reset, or an enrolment that saw the factor gone, leaves it
        // so, and a factor put back there would be one nobody is asked for.
        var user = await userStore.GetAsync(userId, CancellationToken.None);
        if (!IsSessionCurrent(httpContext.User, user))
        {
            if (user is { MfaEnabled: true })
            {
                // Where it was on at the check, the factor is put back whatever has ended the session since. Where it
                // was off, the factor was still being enrolled: it goes back only on the account as it then was.
                if (checkedAs is { MfaEnabled: false } && !IsAsItWas(user, checkedAs))
                    await SwitchOffWhereNoFactorIsLeftAsync(userStore, mfaStore, userId, checkedAs);
                else
                    await RestoreWhileMultiFactorIsOnAsync(userStore, mfaStore, cred);
            }

            return Results.Unauthorized();
        }

        var mfaDisabled = false;

        // Check if user still has MFA credentials (excluding recovery codes)
        var remaining = await mfaStore.GetCredentialsAsync(userId, ct);
        if (!HasPrimaryFactor(remaining))
        {
            if (user is not null && user.MfaEnabled)
            {
                user.MfaEnabled = false;
                user.UpdatedAt = DateTimeOffset.UtcNow;
                await userStore.UpdateAsync(user, ct);
                mfaDisabled = true;
            }
        }

        await authHooks.RunOnMfaCredentialRemovedAsync(
            userId, user?.Email ?? "", cred.Type.ToString().ToLowerInvariant(), mfaDisabled, ct);

        return TypedResults.Json(new SuccessResponse(), AuthagonalJsonContext.Default.SuccessResponse);
    }

    /// <summary>
    /// Puts back a credential deleted from an account that turns out to have multi-factor on. False where it has gone
    /// off again meanwhile, and the credential with it.
    /// </summary>
    private static async Task<bool> RestoreWhileMultiFactorIsOnAsync(
        IUserStore userStore, IMfaStore mfaStore, MfaCredential credential)
    {
        // The delete took a passkey's credential-id index row with it.
        if (credential.TryGetWebAuthnCredentialId(out var webAuthnId))
            await mfaStore.TryStoreWebAuthnCredentialIdMappingAsync(
                webAuthnId, credential.UserId, credential.Id, CancellationToken.None);
        await mfaStore.CreateCredentialAsync(credential, CancellationToken.None);

        // An enrolment that looked before the row was back may have switched multi-factor off since.
        if (await userStore.GetAsync(credential.UserId, CancellationToken.None) is { MfaEnabled: true })
            return true;
        await mfaStore.DeleteCredentialAsync(credential.UserId, credential.Id, CancellationToken.None);
        return false;
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Fido2 external type")]
    private static AuthenticatorAttestationRawResponse DeserializeFido2Attestation(string json)
        => JsonSerializer.Deserialize<AuthenticatorAttestationRawResponse>(json)!;
}

public sealed class TotpConfirmRequest
{
    public string? SetupToken { get; set; }
    public string? Code { get; set; }
}

public sealed class WebAuthnConfirmRequest
{
    public string? SetupToken { get; set; }
    public string? AttestationResponse { get; set; }
}
