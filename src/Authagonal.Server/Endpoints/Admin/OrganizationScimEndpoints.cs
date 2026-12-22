using Authagonal.Core.Models;
using Authagonal.Server.Services;

namespace Authagonal.Server.Endpoints.Admin;

/// <summary>
/// <c>GET</c>, <c>PUT</c> and <c>DELETE /api/v1/organizations/{id}/scim</c>: an organisation's SCIM settings.
/// Mapped on the organisation admin group, so it carries that group's <c>IdentityAdmin</c> policy; thin HTTP
/// over <see cref="OrganizationScimOperations"/>, which owns the refusals and the audit rows.
/// </summary>
internal static class OrganizationScimEndpoints
{
    internal static RouteGroupBuilder MapOrganizationScimRoutes(this RouteGroupBuilder group)
    {
        group.MapGet("/{id}/scim", GetSettings);
        group.MapPut("/{id}/scim", PutSettings);
        group.MapDelete("/{id}/scim", DeleteSettings);
        return group;
    }

    private static async Task<IResult> GetSettings(
        string id, OrganizationScimOperations operations, CancellationToken ct)
    {
        var result = await operations.GetSettingsAsync(id, ct);
        return result.Succeeded
            ? TypedResults.Json(result.Value!, AuthagonalJsonContext.Default.OrganizationScimSettings)
            : OperationResultHttp.Error(result);
    }

    private static async Task<IResult> PutSettings(
        string id,
        OrganizationScimSettings? settings,
        OrganizationScimOperations operations,
        HttpContext http,
        CancellationToken ct)
    {
        var result = await operations.SetSettingsAsync(id, settings, AdminActor.Of(http), ct);
        return result.Succeeded
            ? TypedResults.Json(result.Value!, AuthagonalJsonContext.Default.OrganizationScimSettings)
            : OperationResultHttp.Error(result);
    }

    private static async Task<IResult> DeleteSettings(
        string id, OrganizationScimOperations operations, HttpContext http, CancellationToken ct)
    {
        var result = await operations.ClearSettingsAsync(id, AdminActor.Of(http), ct);
        return result.Succeeded ? Results.NoContent() : OperationResultHttp.Error(result);
    }
}
