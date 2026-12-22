using System.Text.Json.Serialization;

namespace Authagonal.Core.Models;

public sealed class ScimGroup
{
    public required string Id { get; set; }
    public required string DisplayName { get; set; }
    public string? ExternalId { get; set; }
    public string? OrganizationId { get; set; }
    public List<string> MemberUserIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>
    /// The version of the stored row this instance was read at, in the store's own form. Set by the store on
    /// every read and by a successful <c>IScimGroupStore.TryUpdateAsync</c>, and null on an instance the caller
    /// built itself.
    /// </summary>
    /// <remarks>
    /// The members live inside the group's one document, so a write built from a stale read puts back the whole
    /// list as it was: of two directory requests each adding their own members, the second erases the first's.
    /// </remarks>
    [JsonIgnore]
    public string? ConcurrencyToken { get; set; }
}
