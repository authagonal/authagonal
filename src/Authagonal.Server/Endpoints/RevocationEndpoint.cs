using System.Text;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;
using Authagonal.Server.Middleware;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Server.Endpoints;

public static class RevocationEndpoint
{
    public static IEndpointRouteBuilder MapRevocationEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost("/connect/revocation", async (
            HttpContext httpContext,
            IProtocolTokenService tokenService,
            IClientStore clientStore,
            IRevokedTokenStore revokedTokenStore,
            IKeyManager keyManager,
            ITenantContext tenantContext,
            IClientSecretVerifier secretVerifier,
            CancellationToken ct) =>
        {
            // A request the host's own timeout ends is answered as the host configured it, not as a fault here.
            httpContext.Items[ExceptionHandlingMiddleware.LeftToTheHostTimeout] = true;

            var form = await httpContext.Request.ReadFormAsync(ct);

            // Through the shared client-authentication path rather than a private copy of it.
            // RFC 7009 §2.1 requires the client to authenticate "as described in Section 2.3 of
            // [RFC6749]", which is the same set of methods the token endpoint accepts — but this
            // endpoint only ever understood client_secret_basic/_post, so a client whose ONLY
            // registered credential is a key (private_key_jwt, which is what an FAPI or
            // mTLS-adjacent deployment registers) had no way to authenticate here at all. It was
            // locked out of revoking its own tokens: the endpoint that exists to shorten a
            // compromised token's life was the one it could not reach.
            var (client, authError) = await Authagonal.Protocol.Endpoints.ClientAuthentication.AuthenticateAsync(
                httpContext, form, clientStore, secretVerifier,
                (err, description) => JsonResults.ClientRefusal(err, description, realm: "revocation"), ct);
            if (authError is not null)
                return authError;

            var clientId = client!.ClientId;

            var token = form["token"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(token))
                return Results.Ok(); // Per RFC 7009, invalid tokens are not an error

            var tokenTypeHint = form["token_type_hint"].FirstOrDefault();

            // The cascade runs one way only, and that is a stated choice rather than an omission.
            //
            // RFC 7009 §2.1 makes revoking a refresh token's access tokens a SHOULD, and this server
            // does it: the refresh grant records the jti of every access token minted under it
            // (RefreshTokenData.AccessTokens) and RevokeRefreshTokenAsync writes them all to
            // IRevokedTokenStore. The converse — revoking an access token also killing the refresh
            // token that produced it — is a MAY, and it is not implemented, because an access token
            // carries no pointer back to its grant: the only index is jti → revoked, never
            // jti → refresh handle. Finding one would mean scanning the grant store, or minting the
            // refresh handle into the access token (which would put a long-lived credential inside a
            // short-lived one that gets handed to resource servers). So a client that wants the whole
            // family gone revokes the refresh token, which is the direction that works and the one
            // token_type_hint exists to disambiguate.
            //
            // Try access_token first when hinted, otherwise try refresh_token first (historical default).
            try
            {
                if (tokenTypeHint == "access_token")
                {
                    if (!await TryRevokeAccessTokenAsync(token, clientId, keyManager, tenantContext, revokedTokenStore, ct))
                        await tokenService.RevokeRefreshTokenAsync(token, clientId, ct);
                }
                else
                {
                    var refreshRevoked = await tokenService.RevokeRefreshTokenAsync(token, clientId, ct);
                    if (!refreshRevoked)
                        await TryRevokeAccessTokenAsync(token, clientId, keyManager, tenantContext, revokedTokenStore, ct);
                }
            }
            catch (GrantBusyException ex)
            {
                // RFC 7009 §2.2.1: on a 503 the client takes the token to be still there and may send it again.
                return Authagonal.Protocol.Endpoints.TokenGrantHandlers.GrantBusy(httpContext, ex);
            }
            catch (SigningKeyUnavailableException ex)
            {
                return Authagonal.Protocol.Endpoints.TokenGrantHandlers.SigningKeyUnavailable(httpContext, ex);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested
                && !ExceptionHandlingMiddleware.HostTimedOut(httpContext))
            {
                // The caller hung up: not a fault to log, and not a 200 either, since the revocation may not have
                // been made. The host's request timeout cancels the same token, with a caller still there, and
                // is left to the host.
                return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
            }

            // Per RFC 7009, 200 OK whether or not there was anything to revoke. A revocation that could not be
            // finished has not come this far.
            return Results.Ok();
        })
        .AllowAnonymous()
        .DisableAntiforgery()
        .WithTags("OAuth");

        return app;
    }

    private static async Task<bool> TryRevokeAccessTokenAsync(
        string token, string clientId, IKeyManager keyManager, ITenantContext tenantContext,
        IRevokedTokenStore revokedTokenStore, CancellationToken ct)
    {
        var handler = new JsonWebTokenHandler();
        // Anything else is not an access token, and may be a refresh token presented with the wrong hint.
        if (!handler.CanReadToken(token)) return false;

        // Outside the catch below, which would take a node with no key for a token that is not one of ours.
        var published = keyManager.GetSecurityKeys();
        if (published.Count == 0) throw SigningKeyUnavailableException.NoneRead();

        string? jti;
        DateTimeOffset expiresAt;
        try
        {
            var keys = published.Select(Authagonal.Protocol.Services.ProtocolSigningKeyOps.JwkToSecurityKey).ToList();

            var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidIssuer = tenantContext.Issuer,
                ValidateIssuer = true,
                ValidateAudience = false,
                ValidateLifetime = true,
                ValidAlgorithms = ["ES256"],
                IssuerSigningKeys = keys,
                ValidateIssuerSigningKey = true,
                ClockSkew = TimeSpan.FromSeconds(60),
            });

            if (!result.IsValid) return false;

            // Per RFC 7009, the client revoking must own the token. Ignore silently if not.
            var tokenClientId = result.Claims.TryGetValue("client_id", out var cidObj) ? cidObj?.ToString() : null;
            if (!string.Equals(tokenClientId, clientId, StringComparison.Ordinal)) return false;

            jti = result.Claims.TryGetValue("jti", out var jtiObj) ? jtiObj?.ToString() : null;
            if (string.IsNullOrWhiteSpace(jti)) return false;

            if (result.Claims.TryGetValue("exp", out var expObj) && expObj is not null &&
                long.TryParse(expObj.ToString(), out var expSeconds))
            {
                expiresAt = DateTimeOffset.FromUnixTimeSeconds(expSeconds);
            }
            else
            {
                expiresAt = DateTimeOffset.UtcNow.AddHours(24);
            }
        }
        catch
        {
            return false;
        }

        // Outside the catch: a store that will not take the entry has revoked nothing.
        await revokedTokenStore.AddAsync(jti, expiresAt, clientId, ct);
        return true;
    }

}
