using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Scim;
using Microsoft.Extensions.Options;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Authagonal.Server.Endpoints.Scim;

/// <summary>
/// The writes of <c>/scim/Groups</c> for an organisation-scoped credential. Its reads are the route's own, which
/// answer every caller with the groups under its own key.
/// </summary>
/// <remarks>
/// Who may be in a group, and what the host's apps say to it, is <see cref="OrganizationScimGroupWriter"/>'s.
/// </remarks>
internal static class OrganizationScimGroupEndpoints
{
    internal static Task<IResult> CreateAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        OrganizationScimUserEndpoints.AnswerAsync(async () =>
        {
            var request = await ReadAsync<ScimCreateGroupRequest>(http, ct);
            var group = await Writer(http).CreateAsync(organization, new ScimGroup
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = request.DisplayName ?? "",
                ExternalId = request.ExternalId,
                MemberUserIds = Members(request),
                CreatedAt = DateTimeOffset.UtcNow,
            }, ScimActor.Of(http), ct);

            var resource = Resource(http, group);
            return ScimResults.Created(resource, resource.Meta.Location);
        });

    internal static Task<IResult> ReplaceAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        OrganizationScimUserEndpoints.AnswerAsync(async () =>
        {
            var request = await ReadAsync<ScimCreateGroupRequest>(http, ct);
            var group = await Writer(http).ChangeAsync(organization, OrganizationScimUserEndpoints.Id(http), group =>
            {
                group.DisplayName = request.DisplayName ?? "";
                group.ExternalId = request.ExternalId;
                group.MemberUserIds = Members(request);
            }, partial: false, "scim.group_replaced", ScimActor.Of(http), ct);
            return ScimResults.Success(Resource(http, group));
        });

    internal static Task<IResult> PatchAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        OrganizationScimUserEndpoints.AnswerAsync(async () =>
        {
            var request = await ReadAsync<ScimPatchRequest>(http, ct);
            var operations = Operations(request, http.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value);
            var group = await Writer(http).ChangeAsync(
                organization, OrganizationScimUserEndpoints.Id(http), group => Apply(operations, group),
                partial: true, "scim.group_patched", ScimActor.Of(http), ct);
            return ScimResults.Success(Resource(http, group));
        });

    internal static Task<IResult> DeleteAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        OrganizationScimUserEndpoints.AnswerAsync(async () =>
        {
            await Writer(http).DeleteAsync(organization, OrganizationScimUserEndpoints.Id(http), ScimActor.Of(http), ct);
            return ScimResults.NoContent();
        });

    private static OrganizationScimGroupWriter Writer(HttpContext http) =>
        http.RequestServices.GetRequiredService<OrganizationScimGroupWriter>();

    private static ScimGroupResource Resource(HttpContext http, ScimGroup group) =>
        ScimGroupResource.FromGroup(group, http.RequestServices.GetRequiredService<ITenantContext>().Issuer);

    // Read as the client-scoped route binds it, with the host's own options.
    private static Task<T> ReadAsync<T>(HttpContext http, CancellationToken ct) where T : class
    {
        var json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        return OrganizationScimUserEndpoints.ReadAsync(
            http, body => (T?)body.Deserialize(json.GetTypeInfo(typeof(T))) ?? throw new JsonException(), ct);
    }

    private static List<string> Members(ScimCreateGroupRequest request) =>
        [.. (request.Members ?? []).Select(member => member?.Value).OfType<string>().Where(id => id.Length > 0)];

    // Bounded before it is applied: the applier's cost grows with the square of the members named.
    private static List<ScimPatchApplier.PatchOperation> Operations(ScimPatchRequest request, AuthOptions options)
    {
        var operations = (request.Operations ?? []).OfType<ScimPatchOperation>()
            .Select(operation => new ScimPatchApplier.PatchOperation(operation.Op ?? "", operation.Path, operation.Value))
            .ToList();
        if (operations.Count > ScimGroupEndpoints.MaxPatchOperations)
            throw new ScimRefusal(400, "tooLarge",
                $"At most {ScimGroupEndpoints.MaxPatchOperations} PATCH operations are accepted per request.");
        if (operations.Sum(ScimGroupEndpoints.CountSuppliedMembers) > options.MaxScimGroupMembers)
            throw new ScimRefusal(400, "tooLarge",
                $"A PATCH may not name more than {options.MaxScimGroupMembers} members (Auth:MaxScimGroupMembers).");
        return operations;
    }

    private static void Apply(IReadOnlyList<ScimPatchApplier.PatchOperation> operations, ScimGroup group)
    {
        IReadOnlyList<string> unsupported;
        try
        {
            unsupported = ScimPatchApplier.ApplyToGroup(group, operations);
        }
        catch (ScimPatchException ex)
        {
            throw new ScimRefusal(400, ex.ScimType, ex.Message);
        }
        // A member that is no object, or a name that is no text.
        catch (InvalidOperationException)
        {
            throw ScimRefusal.Invalid("A PATCH operation carries a value of the wrong type.");
        }

        if (unsupported.Count > 0)
            throw new ScimRefusal(400, "invalidPath", "Unsupported PATCH operation(s): " + string.Join("; ", unsupported));
    }
}
