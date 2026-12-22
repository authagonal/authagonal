using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;

namespace Authagonal.Server.Endpoints.Scim;

/// <summary>
/// Sends a SCIM route's organisation-scoped callers to a handler of their own, and leaves everybody else's
/// answer to the route's.
/// </summary>
/// <remarks>
/// Client scope and organisation scope answer from different places: one from the accounts a client made, the
/// other from an organisation's members. A branch inside each handler would leave the two one forgotten
/// condition apart, so the choice is made once, in front of the route: after authorization, which is what sets
/// the scope, and before binding, so a client-scoped request is bound and answered by exactly the code it was.
/// </remarks>
internal static class OrganizationScimBranch
{
    internal delegate Task<IResult> Handler(HttpContext http, Organization organization, CancellationToken ct);

    internal static TBuilder WithOrganizationScope<TBuilder>(this TBuilder builder, Handler handler)
        where TBuilder : IEndpointConventionBuilder
    {
        // Finally, not Add: the request delegate exists only once the route's own conventions have run.
        builder.Finally(endpoint =>
        {
            var clientScoped = endpoint.RequestDelegate
                ?? throw new InvalidOperationException($"{endpoint.DisplayName} has no handler for client scope.");
            endpoint.RequestDelegate = http =>
                ScimClaims.ScopedOrganizationId(http.User) is { } organizationId
                    ? AnswerAsync(http, organizationId, handler)
                    : clientScoped(http);
        });
        return builder;
    }

    private static async Task AnswerAsync(HttpContext http, string organizationId, Handler handler)
    {
        var ct = http.RequestAborted;
        var services = http.RequestServices;

        IResult result;
        if (await services.GetRequiredService<IRateLimiter>()
                .IsRateLimitedAsync($"scim|{ScimClaims.OwnerKey(http.User)}", 200, TimeSpan.FromMinutes(1), ct))
            result = ScimResults.Error(429, "tooMany", "Too many SCIM requests. Please try again later.");
        // Authentication read the organisation too; it can only be gone if it was deleted since.
        else if (await services.GetRequiredService<IOrganizationStore>().GetAsync(organizationId, ct) is not { } organization)
            result = ScimResults.NotFound("The organization this credential belongs to no longer exists.");
        else
            result = await handler(http, organization, ct);

        await result.ExecuteAsync(http);
    }
}
