using Authagonal.Core.Models;
using Authagonal.Server.Services;

namespace Authagonal.Server.Endpoints.Admin;

/// <summary>
/// <c>GET</c>, <c>PUT</c> and <c>DELETE /api/v1/organizations/{id}/sign-in-rules</c>: which sign-in methods an
/// organisation's people may use. Mapped on the organisation admin group, so it carries that group's
/// <c>IdentityAdmin</c> policy; thin HTTP over <see cref="OrganizationSignInRulesOperations"/>, which owns the
/// refusals and the audit rows.
/// </summary>
internal static class OrganizationSignInRulesEndpoints
{
    internal static RouteGroupBuilder MapOrganizationSignInRuleRoutes(this RouteGroupBuilder group)
    {
        group.MapGet("/{id}/sign-in-rules", GetSignInRules);
        group.MapPut("/{id}/sign-in-rules", PutSignInRules);
        group.MapDelete("/{id}/sign-in-rules", DeleteSignInRules);
        return group;
    }

    private static async Task<IResult> GetSignInRules(
        string id, OrganizationSignInRulesOperations operations, CancellationToken ct)
    {
        var result = await operations.GetSignInRulesAsync(id, ct);
        return result.Succeeded
            ? TypedResults.Json(result.Value!, AuthagonalJsonContext.Default.OrganizationSignInRules)
            : OperationResultHttp.Error(result);
    }

    private static async Task<IResult> PutSignInRules(
        string id,
        OrganizationSignInRules? rule,
        OrganizationSignInRulesOperations operations,
        HttpContext http,
        CancellationToken ct)
    {
        var result = await operations.SetSignInRulesAsync(id, rule, AdminActor.Of(http), ct);
        return result.Succeeded
            ? TypedResults.Json(result.Value!, AuthagonalJsonContext.Default.OrganizationSignInRules)
            : OperationResultHttp.Error(result);
    }

    private static async Task<IResult> DeleteSignInRules(
        string id, OrganizationSignInRulesOperations operations, HttpContext http, CancellationToken ct)
    {
        var result = await operations.ClearSignInRulesAsync(id, AdminActor.Of(http), ct);
        return result.Succeeded ? Results.NoContent() : OperationResultHttp.Error(result);
    }
}
