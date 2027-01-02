using Authagonal.Core.Models;

namespace Authagonal.Protocol;

/// <summary>
/// Host extension point for the RFC 8693 token-exchange grant. Invoked after the subject has been
/// rebuilt from the validated subject token and the requested scopes/audiences have been narrowed,
/// but before the downscoped access token is minted.
/// <para>
/// An exchange is a projection of an existing session, not a fresh sign-in: of
/// <see cref="IOidcSubjectResolver"/> it asks only what still stands of a subject token that names an
/// organization (<see cref="IOidcSubjectResolver.ResolveExchangeStandingAsync"/>), which can only take
/// away from the subject. This seam exists for hosts that
/// mint <em>context-bound</em> tokens: validate a caller-supplied binding (e.g. a
/// <c>project_id</c> form parameter) against the host's own authority, then force the resulting
/// claims onto the subject via <see cref="OidcSubject.AdditionalClaims"/> (reserved protocol claim
/// names are still blocked at mint). Return
/// <see cref="OidcSubjectResult.Reject(OidcRejection, string?)"/> to refuse the exchange — surfaced
/// to the client as <c>invalid_target</c>.
/// </para>
/// <para>
/// The transformer may also BIND an organization: where the subject it returns has an
/// <see cref="OidcSubject.OrganizationId"/> that differs from the one on the subject it was handed, the
/// exchanged token carries <c>org_bound_by_host</c>, and this server's userinfo and introspection report
/// that organization as the token says, without asking whether the person's membership stands. The host then
/// answers for ending it: no change of membership or to the organization takes it off a token already issued.
/// Only this sets the claim, and a further exchange of the token does not carry it over. The host sets the slug
/// and the name of the organization it binds: a slug or a name left as it was handed over is dropped from the token.
/// Left is judged by the value: where the bound organization has the very same name as the one handed over, the token
/// carries no <c>org_name</c>. Roles and groups stay as handed over, those held in the organization bound away from
/// included, so a transformer that binds another organization sets them itself.
/// </para>
/// <para>
/// The transformer may SHORTEN the token lifetime by lowering
/// <see cref="OidcSubject.SessionMaxExpiresAt"/>; it can never lengthen it — the service re-clamps
/// to the subject token's expiry after the transformer runs.
/// </para>
/// </summary>
public interface ITokenExchangeSubjectTransformer
{
    /// <param name="subject">The subject rebuilt from the validated subject token (sub, roles,
    /// groups, non-protocol claims as CustomAttributes, SessionMaxExpiresAt = subject exp).</param>
    /// <param name="client">The exchanging client (already grant-checked).</param>
    /// <param name="grantedScopes">The narrowed scope set the exchanged token will carry.</param>
    /// <param name="extraParameters">Non-standard form parameters from the token request —
    /// everything except the RFC 8693 / OAuth protocol fields. Single-valued; first value wins.</param>
    /// <param name="context">Facts about the exchange itself, as opposed to the identity being
    /// exchanged. See <see cref="TokenExchangeContext"/>.</param>
    Task<OidcSubjectResult> TransformAsync(
        OidcSubject subject,
        OAuthClient client,
        IReadOnlyList<string> grantedScopes,
        IReadOnlyDictionary<string, string> extraParameters,
        TokenExchangeContext context,
        CancellationToken ct = default);
}

/// <summary>
/// Facts about the exchange itself, distinct from the <see cref="OidcSubject"/> being exchanged.
/// Mirrors <see cref="OidcSubjectResolutionContext"/> on the authorize path.
/// </summary>
/// <param name="SubjectClientId">
/// The <c>client_id</c> carried by the subject token — the client that obtained the token now being
/// exchanged. Distinct from the <c>client</c> argument, which is the client PERFORMING the exchange.
/// <para>
/// The two differ whenever a service exchanges a token it was given: the exchanging client is that
/// service, while this is the application the user originally authorized. That makes it the value a
/// host needs to attribute an action to the specific application acting for the user, rather than to
/// the service that brokered the call.
/// </para>
/// <para>
/// Authoritative: taken from the subject token's validated claims, and every Authagonal-issued token
/// carries <c>client_id</c>. Null only if the subject token was issued without one.
/// </para>
/// </param>
public sealed record TokenExchangeContext(string? SubjectClientId);

/// <summary>Default no-op transformer: every exchange passes through unchanged.</summary>
public sealed class NullTokenExchangeSubjectTransformer : ITokenExchangeSubjectTransformer
{
    public Task<OidcSubjectResult> TransformAsync(
        OidcSubject subject,
        OAuthClient client,
        IReadOnlyList<string> grantedScopes,
        IReadOnlyDictionary<string, string> extraParameters,
        TokenExchangeContext context,
        CancellationToken ct = default)
        => Task.FromResult(OidcSubjectResult.Allow(subject));
}
