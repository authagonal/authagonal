using System.Diagnostics;
using System.Text.Json;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Endpoints;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Server.Endpoints;

public static class TokenEndpoint
{
    public static IEndpointRouteBuilder MapTokenEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost("/connect/token", async (
            HttpContext httpContext,
            IProtocolTokenService tokenService,
            IClientStore clientStore,
            IUserStore userStore,
            IGrantStore grantStore,
            UserStoreOidcSubjectResolver subjectResolver,
            IOidcSubjectResolver registeredResolver,
            IClientSecretVerifier secretVerifier,
            IEnumerable<IAuthHook> authHooks,
            Authagonal.Core.Services.IRateLimiter rateLimiter,
            Authagonal.Core.Services.IKeyManager keyManager,
            CancellationToken ct) =>
        {
            var form = await httpContext.Request.ReadFormAsync(ct);

            // Authenticate client
            var (client, authError) = await ClientAuthentication.AuthenticateAsync(
                httpContext, form, clientStore, secretVerifier, TokenGrantHandlers.ClientError, ct);
            if (authError is not null)
                return authError;

            var clientId = client!.ClientId;

            var grantType = form["grant_type"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(grantType))
                return TokenGrantHandlers.TokenError("invalid_request", "grant_type is required");

            if (!client.AllowedGrantTypes.Contains(grantType, StringComparer.OrdinalIgnoreCase))
                return TokenGrantHandlers.TokenError("unauthorized_client", "Grant type not allowed for this client");

            if (grantType is not (GrantTypes.AuthorizationCode or GrantTypes.RefreshToken or GrantTypes.ClientCredentials or GrantTypes.DeviceCode or GrantTypes.TokenExchange))
                return TokenGrantHandlers.TokenError("unsupported_grant_type", $"Grant type '{grantType}' is not supported");

            try
            {
                // Run the onTokenIssued hook BEFORE minting, so a rejection doesn't mint/persist
                // orphaned tokens (and never returns a token to the caller).
                try
                {
                    await authHooks.RunOnTokenIssuedAsync(null, clientId, grantType, ct);
                }
                catch (InvalidOperationException ex)
                {
                    // A hook refuses by throwing.
                    return TokenGrantHandlers.TokenError("invalid_grant", ex.Message);
                }

                // A refresh token's reuse window is judged on when the request arrived, so that is taken before the
                // moved-account check below reads the grant and the account.
                var arrived = (tokenService as ProtocolTokenService)?.Clock.GetUtcNow();

                var result = grantType switch
                {
                    GrantTypes.AuthorizationCode when await IsForAMovedAccountAsync(form["code"].FirstOrDefault(), grantStore, userStore, ct)
                        => TokenGrantHandlers.TokenError("invalid_grant", "The email address of this account has changed since this sign-in"),
                    GrantTypes.AuthorizationCode => await TokenGrantHandlers.HandleAuthorizationCode(form, tokenService, clientId, ct),
                    GrantTypes.RefreshToken when await IsRefreshForAMovedAccountAsync(
                            form["refresh_token"].FirstOrDefault(), clientId, registeredResolver, grantStore, userStore, ct)
                        => TokenGrantHandlers.TokenError("invalid_grant", "The email address of this account has changed since this sign-in"),
                    GrantTypes.RefreshToken => await TokenGrantHandlers.HandleRefreshToken(form, tokenService, clientId, ct, arrived),
                    GrantTypes.ClientCredentials => await TokenGrantHandlers.HandleClientCredentials(form, tokenService, clientId, ct),
                    GrantTypes.DeviceCode => await HandleDeviceCode(form, tokenService, grantStore, userStore, subjectResolver, rateLimiter, keyManager, client, ct),
                    GrantTypes.TokenExchange when await IsFromBeforeAMoveAsync(form["subject_token"].FirstOrDefault(), userStore, keyManager, ct)
                        => TokenGrantHandlers.TokenError("invalid_grant", "subject_token has been revoked"),
                    GrantTypes.TokenExchange => await TokenGrantHandlers.HandleTokenExchange(form, tokenService, clientId, ct),
                    _ => throw new UnreachableException()
                };

                return result;
            }
            catch (TokenRefusedException ex)
            {
                return TokenGrantHandlers.TokenError("invalid_grant", ex.Message);
            }
            catch (SigningKeyUnavailableException ex)
            {
                return TokenGrantHandlers.SigningKeyUnavailable(httpContext, ex);
            }
            catch (GrantBusyException ex)
            {
                return TokenGrantHandlers.GrantBusy(httpContext, ex);
            }
        })
        .AllowAnonymous()
        .DisableAntiforgery()
        .WithTags("OAuth");

        return app;
    }

    /// <summary>
    /// Whether an authorization code is for an account that a directory moved to an address nobody has proven since, or
    /// is from before the address was proven (see <see cref="MovedAddress"/>). The move removes such codes; this holds
    /// where that failed, and for one stored after it by a request already under way.
    /// </summary>
    private static async Task<bool> IsForAMovedAccountAsync(
        string? code, IGrantStore grantStore, IUserStore userStore, CancellationToken ct) =>
        !string.IsNullOrEmpty(code)
        && await grantStore.GetAsync(code, ct) is { Type: PersistedGrantTypes.AuthorizationCode, SubjectId: { Length: > 0 } userId } grant
        && await userStore.GetAsync(userId, ct) is { } user
        && (MovedAddress.IsMarked(user)
            || MovedAddress.ProvenSince(user, JsonSerializer.Deserialize(
                grant.Data, ProtocolJsonContext.Default.ProtocolAuthorizationCode)?.Subject.AddressProvenAt));

    /// <summary>
    /// The same for a refresh token where the host resolves refreshes with a resolver of its own: the server's refuses
    /// these itself. A consumed token of such a chain is refused here too rather than taken for a replay, since every
    /// token of the chain is refused, so a replay has nothing left to protect, and it must not end the sign-ins made
    /// after the proof.
    /// </summary>
    private static async Task<bool> IsRefreshForAMovedAccountAsync(
        string? refreshToken, string clientId, IOidcSubjectResolver resolver, IGrantStore grantStore,
        IUserStore userStore, CancellationToken ct)
    {
        if (resolver is UserStoreOidcSubjectResolver || string.IsNullOrWhiteSpace(refreshToken))
            return false;
        if (await grantStore.GetAsync(refreshToken, ct) is not
                { Type: PersistedGrantTypes.RefreshToken, SubjectId: { Length: > 0 } userId } grant
            || !string.Equals(grant.ClientId, clientId, StringComparison.Ordinal))
            return false;

        OidcSubject? prior;
        try
        {
            prior = JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.RefreshTokenData)?.Subject;
        }
        catch (JsonException)
        {
            // Not a token of ours: the redemption answers it.
            return false;
        }

        return prior is not null
            && await userStore.GetAsync(userId, ct) is { } user
            && UserStoreOidcSubjectResolver.MovedAddressRefusal(user, prior) is not null;
    }

    /// <summary>
    /// Whether a subject token is from before a directory moved its account, or before the new address was proven (see
    /// <see cref="MovedAddress.Ends"/>). The move revokes such tokens; this holds where that failed, and for one no
    /// refresh token recorded. Only the signature is judged here, so that nothing is looked up for a token this server
    /// did not issue; the exchange does the rest.
    /// </summary>
    private static async Task<bool> IsFromBeforeAMoveAsync(
        string? subjectToken, IUserStore userStore, Authagonal.Core.Services.IKeyManager keyManager, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(subjectToken))
            return false;

        var token = await new JsonWebTokenHandler().ValidateTokenAsync(subjectToken, new TokenValidationParameters
        {
            IssuerSigningKeys = keyManager.GetSecurityKeys().Select(ProtocolSigningKeyOps.JwkToSecurityKey).ToList(),
            ValidateIssuerSigningKey = true,
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = false,
        });
        return token.IsValid
            && token.Claims.TryGetValue("sub", out var subject) && subject is string { Length: > 0 } userId
            && await userStore.GetAsync(userId, ct) is { } user
            && MovedAddress.Ends(user, token.Claims);
    }

    private static async Task<IResult> HandleDeviceCode(
        IFormCollection form,
        IProtocolTokenService tokenService,
        IGrantStore grantStore,
        IUserStore userStore,
        UserStoreOidcSubjectResolver subjectResolver,
        Authagonal.Core.Services.IRateLimiter rateLimiter,
        Authagonal.Core.Services.IKeyManager keyManager,
        OAuthClient client,
        CancellationToken ct)
    {
        var deviceCode = form["device_code"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(deviceCode))
            return TokenGrantHandlers.TokenError("invalid_request", "device_code is required");

        var grant = await grantStore.GetAsync($"device:{deviceCode}", ct);
        if (grant is null)
            return TokenGrantHandlers.TokenError("invalid_grant", "Unknown device code");

        if (grant.ExpiresAt < DateTimeOffset.UtcNow)
        {
            await grantStore.RemoveAsync($"device:{deviceCode}", ct);
            return TokenGrantHandlers.TokenError("expired_token", "Device code has expired");
        }

        if (grant.ClientId != client.ClientId)
            return TokenGrantHandlers.TokenError("invalid_grant", "Device code was issued to a different client");

        if (grant.ConsumedAt is not null)
            return TokenGrantHandlers.TokenError("invalid_grant", "Device code has already been used");

        var data = JsonSerializer.Deserialize(grant.Data, AuthagonalJsonContext.Default.DeviceCodeData);
        if (data is null)
            return TokenGrantHandlers.TokenError("server_error", "Invalid device code data");

        // RFC 8628 §3.5 — throttle (F45): if the client polls faster than the advertised interval, tell
        // it to slow down instead of doing the work (the client must then add 5s to its interval).
        //
        // Through the rate limiter, keyed on the device code, rather than a LastPolledAt field written
        // back with StoreAsync. That write was an unconditional full-row upsert in every provider, and
        // the row it rewrote carries ConsumedAt = null — so a pending poll landing just after a
        // concurrent approved poll's TryMarkConsumedAsync erased the consumed marker that the atomic
        // consume depends on, and the device code became redeemable a second time. A poll counter is
        // not worth reopening the double-redemption the conditional consume exists to close, and the
        // limiter is the same mechanism user_code entry already throttles with.
        if (await rateLimiter.IsRateLimitedAsync(
                $"device-poll|{deviceCode}", 1, TimeSpan.FromSeconds(DeviceCodeData.PollIntervalSeconds), ct))
        {
            return JsonResults.OAuthError("slow_down", "Polling too frequently. Increase your interval and try again.");
        }

        // RFC 8628 §3.5 — access_denied. A refusal is an ANSWER, and the device has to be able to tell
        // it from silence: without this the only outcome of declining was authorization_pending until
        // expiry, so the device kept polling and the user's "no" changed nothing they could observe.
        // The code is consumed here rather than left to expire — the decision is final, and leaving a
        // denied code alive is a window in which the user could be talked into approving it after all.
        if (data.IsDenied)
        {
            await grantStore.RemoveAsync($"device:{deviceCode}", ct);
            return JsonResults.OAuthError("access_denied", "The user denied the request");
        }

        if (!data.IsApproved || string.IsNullOrEmpty(data.SubjectId))
        {
            // RFC 8628 §3.5 — authorization_pending. Nothing is written: the poll left no trace to
            // roll anything back with.
            return JsonResults.OAuthError("authorization_pending", "The user has not yet approved the request");
        }

        var user = await userStore.GetAsync(data.SubjectId, ct);
        if (user is null || !user.IsActive)
            return TokenGrantHandlers.TokenError("invalid_grant", "User not found or inactive");
        // Approved from a session that a change of the account's address has ended (see MovedAddress).
        if (MovedAddress.IsMarked(user))
            return TokenGrantHandlers.TokenError("invalid_grant", "The email address of this account has changed and has not been proven since");
        // The same for one whose address has been proven again since, approved before that.
        if (MovedAddress.ProvenSince(user, data.AddressProvenAt))
            return TokenGrantHandlers.TokenError("invalid_grant", "The email address of this account has changed since this sign-in");

        // Before the consume: a node that cannot sign must leave the device code redeemable.
        SigningKeyUnavailableException.Require(keyManager);

        // Consume the device code atomically (F39): after approval, two polls could both pass the
        // ConsumedAt==null check above and both mint token sets. The ETag-conditional mark lets only
        // one win; the loser gets invalid_grant instead of a duplicate token set.
        grant.Key = $"device:{deviceCode}";
        grant.ConsumedAt = DateTimeOffset.UtcNow;
        if (!await grantStore.TryMarkConsumedAsync(grant, ct))
            return TokenGrantHandlers.TokenError("invalid_grant", "Device code has already been used");

        // Build the subject through the shared resolver so group inflation and claim
        // shape match what the authorize flow produces.
        //
        // Every optional argument used to be defaulted, because DeviceCodeData had nowhere to carry them —
        // so the device grant silently lost the federated session clamp (which bounds both the access token's
        // exp and the refresh grant's ExpiresAt), RevalidateOnRefresh (which needs the connection id to
        // re-ask the upstream on every rotation), and sid (so the id_token carried none and back-channel
        // logout could not correlate this client). A device approved through a federated session therefore
        // outlived that session by up to the client's absolute refresh lifetime, while an identical grant
        // obtained through /connect/authorize died within one access-token lifetime.
        //
        // The upstream refresh token is not among these: IUpstreamRefreshTokenStore holds it keyed on
        // (subject, connection, sid), and ResolveRefreshAsync prefers the store over the subject's copy — so
        // the connection id and the sid are enough, without a second copy of a live upstream credential.
        //
        // No organization is named here and none can be: the device grant has no authorize request to
        // carry the parameter. It falls through to the client's own restriction (a per-customer device
        // client names its organization once, in registration) and then to the account's default —
        // and is refused outright if neither answers for a client that serves several organizations.
        OidcSubject subject;
        try
        {
            subject = await subjectResolver.BuildSubjectAsync(
                user, client,
                sessionMaxExpiresAt: data.SessionMaxExpiresAt,
                sessionId: data.SessionId,
                upstreamConnectionId: data.UpstreamConnectionId,
                authTime: data.AuthTime,
                ct: ct);
            // How the approving session signed in, for the re-check on refresh (D-5, D-6). Never emitted.
            subject = subject with
            {
                SignInMethod = data.SignInMethod,
                SignInTenantId = data.SignInTenantId,
                SignInHostedDomain = data.SignInHostedDomain,
            };
        }
        catch (OrganizationAccessDeniedException ex)
        {
            return TokenGrantHandlers.TokenError("access_denied", ex.Message);
        }

        TokenResponse response;
        try
        {
            response = await tokenService.HandleDeviceCodeAsync(subject, client, data.Scopes, ct);
        }
        // This grant is handled outside TokenGrantHandlers, so it does not inherit the mapping the
        // other four have — and the issuance gate now throws one of these from the mint. Without this
        // a host hook refusing a device token surfaced as a 500 rather than the access_denied the two
        // other interactive grants return for the identical refusal.
        catch (ProtocolTokenException ex)
        {
            return TokenGrantHandlers.TokenError(ex.Error, ex.Description);
        }

        // Through TokenSuccess, not Results.Ok: this is the one grant handled outside
        // TokenGrantHandlers, so it was the one token set leaving /connect/token with no
        // Cache-Control: no-store — RFC 6749 §5.1 makes that a MUST, and the body carries an access
        // token, a refresh token and an id_token.
        return TokenGrantHandlers.TokenSuccess(response);
    }
}
