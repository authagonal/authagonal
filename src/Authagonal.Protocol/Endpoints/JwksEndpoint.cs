using Authagonal.Core.Services;
using Authagonal.Protocol.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Authagonal.Protocol.Endpoints;

internal static class JwksEndpoint
{
    public static IEndpointRouteBuilder MapProtocolJwksEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet("/.well-known/openid-configuration/jwks", (IKeyManager keyManager, HttpResponse response) =>
        {
            // An empty set would be cached as the server's keys.
            if (keyManager.GetSecurityKeys().Count == 0)
                return TokenGrantHandlers.SigningKeyUnavailable(response.HttpContext, SigningKeyUnavailableException.NoneRead());

            // Edge/CDN-cacheable: all non-expired keys are advertised and the next key is published days
            // ahead of use, so a short shared cache is always safe.
            response.Headers.CacheControl = "public, max-age=3600";
            return Results.Json(DiscoveryHelpers.BuildJwksDocument(keyManager), ProtocolJsonContext.Default.JwksDocument);
        })
        .AllowAnonymous()
        .WithTags("OIDC");

        return app;
    }
}
