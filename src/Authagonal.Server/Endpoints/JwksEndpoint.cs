using Authagonal.Core.Services;
using Authagonal.Protocol;
using Authagonal.Protocol.Endpoints;
using Authagonal.Protocol.Services;

namespace Authagonal.Server.Endpoints;

public static class JwksEndpoint
{
    public static IEndpointRouteBuilder MapJwksEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet("/.well-known/openid-configuration/jwks", (IKeyManager keyManager, Microsoft.AspNetCore.Http.HttpResponse response) =>
        {
            // An empty set would be cached as the server's keys.
            if (keyManager.GetSecurityKeys().Count == 0)
                return TokenGrantHandlers.SigningKeyUnavailable(response.HttpContext, SigningKeyUnavailableException.NoneRead());

            // Edge/CDN-cacheable: JWKS advertises every non-expired key and rotation publishes the next
            // key days ahead, so a short shared cache never lacks a token's signing key.
            response.Headers.CacheControl = "public, max-age=3600";
            return Results.Json(DiscoveryHelpers.BuildJwksDocument(keyManager), ProtocolJsonContext.Default.JwksDocument);
        })
        .AllowAnonymous()
        .WithTags("Discovery");

        return app;
    }
}
