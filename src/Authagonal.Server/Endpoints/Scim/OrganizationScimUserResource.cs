using System.Text.Json.Serialization;
using Authagonal.Core.Models;

namespace Authagonal.Server.Endpoints.Scim;

/// <summary>
/// A person as their organisation's directory sees them: the account, with what this organisation calls them,
/// whether they may use it, and the roles they hold in it.
/// </summary>
/// <remarks>
/// Its own type so that the resource a client-scoped credential is answered with, and the schema advertised to
/// everyone, do not gain an attribute only an organisation's members have.
/// </remarks>
internal sealed class OrganizationScimUserResource : ScimUserResource
{
    /// <summary>The roles the directory manages, by its own names for them. Absent when it has none to show.</summary>
    [JsonPropertyName("roles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScimRole[]? Roles { get; set; }

    internal static OrganizationScimUserResource From(
        OrganizationMembership membership, AuthUser account, IReadOnlyList<string> roles, string baseUrl)
    {
        var shared = FromUser(account, baseUrl);
        var lastModified = membership.UpdatedAt ?? membership.CreatedAt;
        return new OrganizationScimUserResource
        {
            Id = shared.Id,
            ExternalId = membership.Scim?.ExternalId,
            UserName = membership.Scim?.UserName ?? account.Email,
            Name = shared.Name,
            DisplayName = shared.DisplayName,
            Emails = shared.Emails,
            // Both halves: a person whose account is closed cannot sign in however active the membership is, and
            // a directory shown anything else would not send the change that opens it.
            Active = membership.Status == MembershipStatus.Active && account.IsActive,
            PreferredLanguage = shared.PreferredLanguage,
            Roles = roles.Count == 0 ? null : [.. roles.Select((role, i) => new ScimRole { Value = role, Primary = i == 0 })],
            Meta = new ScimMeta
            {
                ResourceType = shared.Meta.ResourceType,
                Created = membership.CreatedAt,
                LastModified = shared.Meta.LastModified > lastModified ? shared.Meta.LastModified : lastModified,
                Location = shared.Meta.Location,
            },
        };
    }
}

/// <summary>One of <see cref="OrganizationScimUserResource.Roles"/>.</summary>
internal sealed class ScimRole
{
    [JsonPropertyName("value")]
    public required string Value { get; set; }

    [JsonPropertyName("primary")]
    public bool Primary { get; set; }
}
