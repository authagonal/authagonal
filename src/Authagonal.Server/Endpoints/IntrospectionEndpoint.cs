using System.Text.Json;
using Authagonal.Core.Constants;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Server.Endpoints;

/// <summary>
/// OAuth 2.0 Token Introspection (RFC 7662).
/// Resource servers POST a token to check if it's active and get its claims.
/// Requires client authentication (client_secret_basic or client_secret_post).
/// </summary>
public static class IntrospectionEndpoint
{
    public static IEndpointRouteBuilder MapIntrospectionEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost("/connect/introspect", HandleAsync)
            .AllowAnonymous()
            .DisableAntiforgery()
            .WithTags("OAuth");
        return app;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IClientStore clientStore,
        IGrantStore grantStore,
        IRevokedTokenStore revokedTokenStore,
        IUserStore userStore,
        IOidcSubjectResolver subjectResolver,
        Authagonal.Core.Services.IKeyManager keyManager,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IClientSecretVerifier secretVerifier,
        CancellationToken ct)
    {
        var form = await httpContext.Request.ReadFormAsync(ct);

        // Authenticate the calling resource server through the shared path.
        //
        // RFC 7662 §2.1: "To prevent token scanning attacks, the endpoint MUST also require some form
        // of authorization to access this endpoint", repeated as a MUST in §4 — so a public client is
        // still refused (requireAuthenticatedClient), and a wrong secret is still §2.3's
        // authentication failure rather than a 200 {"active": false} that a resource server would read
        // as "that token is dead".
        //
        // What the private copy of this logic could not do was accept a client assertion, so a client
        // registered with a JWKS and no secret could not introspect at all. It is now the same set of
        // methods the token endpoint accepts.
        var (client, authError) = await Authagonal.Protocol.Endpoints.ClientAuthentication.AuthenticateAsync(
            httpContext, form, clientStore, secretVerifier,
            (err, description) => JsonResults.ClientRefusal(err, description, realm: "introspect"), ct,
            requireAuthenticatedClient: true);
        if (authError is not null)
            return authError;

        var clientId = client!.ClientId;

        var token = form["token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
            return InactiveResponse();

        // Try to validate as a JWT (access token / id token)
        var handler = new JsonWebTokenHandler();
        // With no key read, a JWT of ours cannot be told from any other: not "inactive", which says it is dead.
        if (handler.CanReadToken(token) && keyManager.GetSecurityKeys().Count == 0)
            return Authagonal.Protocol.Endpoints.TokenGrantHandlers.SigningKeyUnavailable(
                httpContext, SigningKeyUnavailableException.NoneRead());

        var keys = keyManager.GetSecurityKeys().Select(Authagonal.Protocol.Services.ProtocolSigningKeyOps.JwkToSecurityKey).ToList();
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = tenantContext.Issuer,
            ValidateIssuer = true,
            ValidateAudience = false, // introspection checks any token
            ValidateLifetime = true,
            ValidAlgorithms = ["ES256"],
            IssuerSigningKeys = keys,
            ValidateIssuerSigningKey = true,
            ClockSkew = TimeSpan.FromSeconds(60)
        };

        // Only reading and validating the token is inside this try, whose catch means it is not a JWT. A store that
        // cannot be read after it fails the request: "active: false" would tell the resource server the token is dead.
        TokenValidationResult result;
        try
        {
            handler.ReadJsonWebToken(token);
            result = await handler.ValidateTokenAsync(token, parameters);
        }
        catch
        {
            // Not a valid JWT — check if it's a refresh token (opaque)
            return await IntrospectRefreshTokenAsync(token, clientId, grantStore, userStore, ct);
        }

        if (!result.IsValid)
            return InactiveResponse();

        // RFC 7662 introspects access and refresh tokens. An id_token or a logout token is neither,
        // and both are signed by the same key — reporting one as `active` would let a caller launder a
        // non-credential into something a resource server treats as live.
        if (!TokenTypes.IsAccessToken(
                (result.SecurityToken as Microsoft.IdentityModel.JsonWebTokens.JsonWebToken)?.Typ,
                result.Claims.ContainsKey))
            return InactiveResponse();

        // RFC 7662 §4: the AS determines whether the token can be used at the resource server
        // making the call, and answers `active: false` when it cannot.
        //
        // Disclosure was never the issue — a JWT is self-describing to whoever holds it — but the
        // ANSWER was wrong: a resource server introspecting a token minted for a different
        // audience was told `active: true`, which is the AS confirming a token it should have
        // rejected. A resource server that (correctly) trusts introspection over its own audience
        // check therefore accepted it.
        //
        // A token with no audience at all is left alone: it is addressed to nobody in particular,
        // which the AS has no basis to narrow.
        var tokenAudiences = ReadAudiences(result.Claims);
        if (tokenAudiences.Count > 0
            && !tokenAudiences.Contains(client.ClientId, StringComparer.Ordinal)
            && !tokenAudiences.Any(a => client.Audiences.Contains(a, StringComparer.Ordinal)))
        {
            return InactiveResponse();
        }
        var jti = result.Claims.TryGetValue("jti", out var jtiObj) ? jtiObj?.ToString() : null;
        if (!string.IsNullOrWhiteSpace(jti) && await revokedTokenStore.IsRevokedAsync(jti, ct))
            return InactiveResponse();

        // A directory gave the account another address: nothing is good while that waits to be proven, and
        // nothing from before the proof is good after it (see MovedAddress).
        // A client's own token has no sub, which is how the token exchange tells it from a person's.
        var userId = result.Claims.TryGetValue("sub", out var subject) && subject is string { Length: > 0 } named
            ? named
            : null;
        var user = userId is null ? null : await userStore.GetAsync(userId, ct);
        if (user is not null && (MovedAddress.IsMarked(user) || MovedAddress.Ends(user, result.Claims)))
            return InactiveResponse();

        var response = new Dictionary<string, object> { ["active"] = true };

        if (result.Claims.TryGetValue("sub", out var sub) && sub is not null)
            response["sub"] = sub;
        if (result.Claims.TryGetValue("client_id", out var cid) && cid is not null)
            response["client_id"] = cid;
        if (result.Claims.TryGetValue("scope", out var scope) && scope is not null)
            response["scope"] = scope;
        if (result.Claims.TryGetValue("iss", out var iss) && iss is not null)
            response["iss"] = iss;
        if (result.Claims.TryGetValue("exp", out var exp) && exp is not null)
            response["exp"] = exp;
        if (result.Claims.TryGetValue("iat", out var iat) && iat is not null)
            response["iat"] = iat;
        if (result.Claims.TryGetValue("aud", out var aud) && aud is not null)
            response["aud"] = aud;

        // Organization context. A resource server that validates the JWT itself reads these off the
        // token, but one that introspects instead — which is the reason this endpoint exists — had
        // no way to learn which customer the token was issued for, and "which organization is this
        // for" is exactly the question a relying party serving many of them asks before it touches
        // any data. Emitted only when present, so a token with no organization is described exactly
        // as it was before.
        // Not once the person has been removed from or suspended in that organization, or their account is gone. A
        // client's own token is described as it was issued.
        if (userId is null || await TokenOrganization.StandsAsync(subjectResolver, userId, result.Claims, ct))
        {
            if (result.Claims.TryGetValue("org_id", out var orgId) && orgId is not null)
                response["org_id"] = orgId;
            if (result.Claims.TryGetValue("org_slug", out var orgSlug) && orgSlug is not null)
                response["org_slug"] = orgSlug;
        }

        // Agentic claims — resource servers gate on these: act names the delegation chain
        // (RFC 8693 §4.1), authorization_details the fine-grained authority (RFC 9396).
        if (result.Claims.TryGetValue("act", out var act) && act is not null)
            response["act"] = act;
        if (result.Claims.TryGetValue("authorization_details", out var authorizationDetails) && authorizationDetails is not null)
            response["authorization_details"] = authorizationDetails;

        response["token_type"] = "Bearer";

        return JsonResults.NoStore(Results.Ok(response));
    }

    private static async Task<IResult> IntrospectRefreshTokenAsync(
        string token, string clientId, IGrantStore grantStore, IUserStore userStore, CancellationToken ct)
    {
        var grant = await grantStore.GetAsync(token, ct);
        if (grant is not null && grant.Type == "refresh_token" && grant.ConsumedAt is null &&
            grant.ExpiresAt > DateTimeOffset.UtcNow &&
            string.Equals(grant.ClientId, clientId, StringComparison.Ordinal)
            && !await IsClosedByAMoveAsync(grant, userStore, ct))
        {
            return JsonResults.NoStore(Results.Ok(new Dictionary<string, object>
            {
                ["active"] = true,
                ["sub"] = grant.SubjectId ?? "",
                ["client_id"] = grant.ClientId,
                ["token_type"] = "refresh_token",
                ["exp"] = grant.ExpiresAt.ToUnixTimeSeconds(),
                ["iat"] = grant.CreatedAt.ToUnixTimeSeconds(),
            }));
        }

        return InactiveResponse();
    }

    /// <summary>
    /// Whether a refresh token is closed as an access token would be: its account's new address waits to be proven, or
    /// its chain is from before the proof. The grant's data is read only for an account with a proof on record: a row
    /// that holds something else is otherwise answered from its columns. With a proof on record, data with no subject
    /// to date closes the token: it is not known to be from after the proof, and the token endpoint issues nothing for it.
    /// </summary>
    private static async Task<bool> IsClosedByAMoveAsync(
        Authagonal.Core.Models.PersistedGrant grant, IUserStore userStore, CancellationToken ct)
    {
        if (grant.SubjectId is not { Length: > 0 } userId || await userStore.GetAsync(userId, ct) is not { } user)
            return false;
        if (MovedAddress.IsMarked(user))
            return true;
        if (MovedAddress.ProvenAt(user) is null)
            return false;

        OidcSubject? subject;
        try
        {
            subject = JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.RefreshTokenData)?.Subject;
        }
        catch (JsonException)
        {
            subject = null;
        }

        return subject is null || MovedAddress.ProvenSince(user, subject.AddressProvenAt);
    }

    // no-store on the inactive answer too: it is still the authorization server's statement about a
    // specific token, and a cached "active: false" replayed to a later caller is a denial the AS
    // never made.
    private static IResult InactiveResponse() =>
        JsonResults.NoStore(TypedResults.Json(
            new IntrospectionInactiveResponse(), AuthagonalJsonContext.Default.IntrospectionInactiveResponse));

    /// <summary>The token's <c>aud</c>, which may be a single value or an array.</summary>
    private static List<string> ReadAudiences(IDictionary<string, object> claims)
    {
        if (!claims.TryGetValue("aud", out var aud) || aud is null) return [];

        return aud switch
        {
            string single => [single],
            IEnumerable<object> many => many.Select(a => a?.ToString()).Where(a => a is not null).Cast<string>().ToList(),
            _ => [aud.ToString()!],
        };
    }

    private static (string? ClientId, string? ClientSecret) ExtractClientCredentials(
        HttpContext httpContext, IFormCollection form)
    {
        var authHeader = httpContext.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var encoded = authHeader["Basic ".Length..];
                var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                var colonIndex = decoded.IndexOf(':');
                if (colonIndex > 0)
                    return (Uri.UnescapeDataString(decoded[..colonIndex]), Uri.UnescapeDataString(decoded[(colonIndex + 1)..]));
            }
            catch (FormatException) { }
        }

        return (form["client_id"].FirstOrDefault(), form["client_secret"].FirstOrDefault());
    }
}
