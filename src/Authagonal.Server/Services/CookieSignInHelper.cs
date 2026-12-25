using System.Security.Claims;
using Authagonal.Core.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Authagonal.Server.Services;

public static class CookieSignInHelper
{
    /// <summary>Cookie claim asserting the session completed multi-factor authentication (or was
    /// established via an external IdP that owns authentication). Required at /connect/authorize for
    /// MFA-enrolled users.</summary>
    public const string MfaAuthenticatedClaim = "mfa_authenticated";

    /// <summary>Cookie claim (Unix seconds) recording when this session was established by an actual
    /// authentication. Set on every real sign-in and never bumped by sliding-cookie renewal, so
    /// /connect/authorize can honor prompt=login by requiring a session newer than the request.</summary>
    public const string AuthTimeClaim = "auth_time";

    /// <summary>
    /// Cookie claim naming the organisation an ORG-SCOPED SSO connection authenticated this session
    /// for. Absent on every other sign-in.
    /// </summary>
    /// <remarks>
    /// Distinct from the <c>org_id</c> claim, which this helper also mints and which may equally come
    /// from the account's own <see cref="AuthUser.OrganizationId"/>. The two are not interchangeable:
    /// this one is an ASSERTION — the user proved their identity at an IdP that belongs to exactly one
    /// organisation — and <c>OrganizationSelector</c> lets it outrank the <c>organization</c> parameter
    /// and the client's restriction because of it. A claim that could also be a legacy account tag could
    /// not be given that authority.
    /// <para>
    /// It rides through the MFA park/resume path in <see cref="PendingFederatedSession"/> like every
    /// other federation binding, and it is what <c>org_id</c> is minted from below when present — so a
    /// user with a legacy account tag who signs in through an org-scoped connection gets the
    /// connection's organisation, not the tag's.
    /// </para>
    /// </remarks>
    public const string ConnectionOrganizationClaim = "connection_org_id";

    /// <summary>
    /// Cookie claim recording how this session signed in: <c>password</c>, <c>passkey</c>, or the id of the
    /// OIDC or SAML connection it came through. Set at every sign-in, so the organisation sign-in rules can be
    /// asked again of a session after it began.
    /// </summary>
    /// <remarks>
    /// A cookie claim only. It is not <c>federated:</c>-prefixed, so the subject resolver does not carry it into
    /// <c>FederationClaims</c>, and nothing emits it on a token. The MFA verify and enrolment completions set the
    /// method of the sign-in they finish, read from the claims that sign-in parked
    /// (<see cref="PendingSignInMethod"/>), so a password sign-in finished by a TOTP code stays <c>password</c>.
    /// </remarks>
    public const string SignInMethodClaim = "sign_in_method";

    /// <summary>
    /// The sign-in method of a sign-in an MFA challenge is finishing, from the claims it parked
    /// (<see cref="PendingFederatedSession"/>): its <see cref="SignInMethodClaim"/>; for a federated sign-in
    /// parked before that claim existed, its connection (<c>upstream_connection_id</c> for OIDC,
    /// <c>saml_connection</c> for SAML); and <c>password</c> when nothing was parked, because a password sign-in
    /// is the only other issuer of an MFA verify or enrolment challenge.
    /// </summary>
    /// <remarks>
    /// Parking is best-effort (<see cref="FederatedMfaFlow"/>): a federated sign-in whose park failed finishes
    /// as <c>password</c>, which is also how a session with no claim at all is read, and the rules then judge
    /// it as a password session.
    /// </remarks>
    public static string PendingSignInMethod(IEnumerable<Claim>? parkedClaims)
    {
        if (parkedClaims is null)
            return OrganizationSignInRules.Password;

        var parked = parkedClaims as IReadOnlyCollection<Claim> ?? parkedClaims.ToList();
        foreach (var type in new[] { SignInMethodClaim, "upstream_connection_id", "saml_connection" })
        {
            var value = parked.FirstOrDefault(c => c.Type == type)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
                return type == SignInMethodClaim ? value : SignInRuleService.ConnectionMethod(value);
        }

        return OrganizationSignInRules.Password;
    }

    /// <summary>
    /// Authentication-property key recording when this session began, in Unix seconds.
    /// </summary>
    /// <remarks>
    /// Distinct from <c>Properties.IssuedUtc</c>, which sliding renewal rewrites on every refresh —
    /// making it useless as an absolute-lifetime reference. This value is written once at sign-in and
    /// never touched again, so the 7-day cap can actually fire.
    /// </remarks>
    public const string SessionStartedProperty = "session_started";

    /// <summary>Reads <see cref="SessionStartedProperty"/>, or null when the session predates it.</summary>
    public static DateTimeOffset? SessionStartedAt(AuthenticationProperties? properties)
    {
        var raw = properties?.GetString(SessionStartedProperty);
        return long.TryParse(raw, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
    }

    /// <summary>
    /// Stamps <see cref="SessionStartedProperty"/> with now, unless it is already set.
    /// </summary>
    /// <remarks>
    /// Idempotent because the absolute cap is only a cap while this value is written ONCE. Re-stamping on
    /// a renewal, or on a second sign-in that reuses an existing property bag, would slide the 7-day
    /// deadline forward on every request — which is exactly the defect that made the cap dead code when
    /// it read <c>Properties.IssuedUtc</c>.
    /// </remarks>
    public static void MarkSessionStart(AuthenticationProperties properties)
    {
        if (SessionStartedAt(properties) is null)
            properties.SetString(SessionStartedProperty, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
    }

    private const string CompletedLoginProperty = "completed_login";

    /// <summary>
    /// Marks the properties of a sign-in that completes a login. The built-in Azure Table session store writes such
    /// a ticket as a new session under a new id, and removes the one the request's cookie names, if any. The login
    /// ends with a session even where that one was revoked while the login was running. A renewal keeps its id and
    /// only updates a session that still exists, so that a revoked one stays revoked.
    /// </summary>
    /// <remarks>
    /// Set it on the properties passed to <c>SignInAsync</c> once the user has authenticated, never when
    /// re-issuing the ticket of a session already established. <see cref="SignInAsync"/> sets it itself. Only the
    /// built-in Azure Table session store acts on the mark, and it removes it before writing the ticket. With
    /// another <c>ITicketStore</c>, or none, it stays in the stored ticket or the cookie as the
    /// <c>completed_login</c> item: such a store has to remove it itself.
    /// </remarks>
    public static void MarkCompletedLogin(AuthenticationProperties properties) =>
        properties.Items[CompletedLoginProperty] = "true";

    /// <summary>Whether <see cref="MarkCompletedLogin"/> marked these properties.</summary>
    internal static bool IsCompletedLogin(AuthenticationProperties properties) =>
        properties.Items.ContainsKey(CompletedLoginProperty);

    /// <summary>Removes the mark set by <see cref="MarkCompletedLogin"/> and reports whether it was there.</summary>
    internal static bool TakeCompletedLogin(AuthenticationProperties properties) =>
        properties.Items.Remove(CompletedLoginProperty);

    /// <param name="extraClaims">
    /// Claims to merge onto the session — the federation bindings of a login that was parked on an MFA
    /// challenge. See <see cref="PendingFederatedSession"/> for what was lost without them.
    /// </param>
    /// <param name="cookieExpiresUtc">
    /// An upstream IdP's stated session bound, so the local cookie cannot outlive the authentication behind it.
    /// </param>
    /// <param name="signInMethod">
    /// The <see cref="SignInMethodClaim"/> to set. When null, the method of the parked sign-in in
    /// <paramref name="extraClaims"/> (<see cref="PendingSignInMethod"/>), which is <c>password</c> when nothing
    /// was parked.
    /// </param>
    public static async Task SignInAsync(
        HttpContext httpContext,
        AuthUser user,
        bool mfaAuthenticated = false,
        IEnumerable<Claim>? extraClaims = null,
        DateTimeOffset? cookieExpiresUtc = null,
        string? sessionId = null,
        string? signInMethod = null)
    {
        // Materialised once: it is read for the organisation, the sign-in method and the merge below.
        var extras = extraClaims?.ToList();

        var name = $"{user.FirstName} {user.LastName}".Trim();

        // An org-scoped connection's organisation OVERRIDES the account's own tag: the session was
        // authenticated at that organisation's IdP, and the tag is a downstream provisioning artefact
        // that may name a different one. Read from the parked claims because this method is also the
        // resume path for a federated login that was held on an MFA challenge.
        var connectionOrganizationId = extras?
            .FirstOrDefault(c => c.Type == ConnectionOrganizationClaim)?.Value;
        var organizationId = string.IsNullOrWhiteSpace(connectionOrganizationId)
            ? user.OrganizationId
            : connectionOrganizationId;

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new("sub", user.Id),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, string.IsNullOrWhiteSpace(name) ? user.Email : name),
            new("security_stamp", user.SecurityStamp ?? ""),
            // The callback's sid when a federated login parked one: the upstream refresh token is stored under
            // a per-(user, connection, sid) key at callback time, so minting a fresh one here orphaned it.
            new("sid", sessionId ?? Guid.NewGuid().ToString("N")),
            // A parked federated login says when its identity provider authenticated the user; completing a
            // second factor here does not move that.
            new(AuthTimeClaim, extras?.FirstOrDefault(c => c.Type == AuthTimeClaim)?.Value
                ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()),
            // Minted here, so a parked copy is not merged in beside it below.
            new(SignInMethodClaim, string.IsNullOrWhiteSpace(signInMethod) ? PendingSignInMethod(extras) : signInMethod)
        };

        if (mfaAuthenticated)
            claims.Add(new Claim(MfaAuthenticatedClaim, "true"));

        if (!string.IsNullOrWhiteSpace(organizationId))
            claims.Add(new Claim("org_id", organizationId));

        // Merged, not overwritten, and only for types this helper did not already mint — so a parked
        // `sid`/`sub` cannot displace the ones above, while `saml_name_id`, `session_max_exp`,
        // `upstream_refresh_token` and the `federated:*` passthrough all land.
        if (extras is not null)
        {
            var minted = new HashSet<string>(claims.Select(c => c.Type), StringComparer.Ordinal);
            foreach (var extra in extras)
                if (!minted.Contains(extra.Type))
                    claims.Add(extra);
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        var properties = new AuthenticationProperties();
        MarkSessionStart(properties);

        // The IdP's bound, when it stated one. Without this a federated user with MFA got a session that
        // outlived the authentication behind it.
        if (cookieExpiresUtc is { } bound && bound < DateTimeOffset.UtcNow.AddDays(30))
        {
            properties.ExpiresUtc = bound;
            properties.IsPersistent = true;
        }

        MarkCompletedLogin(properties);
        await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, properties);
    }

    /// <summary>
    /// Re-issues the current session after it has enrolled the account's first factor: the same claims and
    /// lifetime, with the account's new security stamp and the multi-factor marker.
    /// </summary>
    public static Task ReissueWithSecondFactorAsync(HttpContext httpContext, AuthUser user)
        => ReissueAsync(httpContext, user, provedSecondFactor: true);

    /// <summary>
    /// Re-issues the current session with the same claims and lifetime on the account's new security stamp,
    /// marking no factor as proved.
    /// </summary>
    public static Task ReissueOnNewStampAsync(HttpContext httpContext, AuthUser user)
        => ReissueAsync(httpContext, user, provedSecondFactor: false);

    private static async Task ReissueAsync(HttpContext httpContext, AuthUser user, bool provedSecondFactor)
    {
        var current = await httpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (!current.Succeeded)
            return;

        var claims = current.Principal.Claims
            .Where(c => c.Type != "security_stamp" && !(provedSecondFactor && c.Type == MfaAuthenticatedClaim))
            .Append(new Claim("security_stamp", user.SecurityStamp ?? ""));
        if (provedSecondFactor)
            claims = claims.Append(new Claim(MfaAuthenticatedClaim, "true"));
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);

        await httpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), current.Properties);
    }

    public static string GetDisplayName(AuthUser user)
    {
        return $"{user.FirstName} {user.LastName}".Trim();
    }
}
