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
    /// What of a change the provisioning apps agreed to has been written here and not yet confirmed with them;
    /// null when there is nothing. A request that finds the group already as it asks still has these to tell.
    /// </summary>
    public ScimGroupUnconfirmed? Unconfirmed { get; set; }

    /// <summary>
    /// Whether the organisation's directory has deleted the group and not every provisioning app has confirmed it
    /// yet. The row is kept so that the deletion sent again finishes it, and is otherwise as good as gone.
    /// </summary>
    [JsonIgnore]
    public bool IsBeingDeleted => Unconfirmed is { Deleted: true };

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

    /// <summary>
    /// Whether this row holds the very write <paramref name="written"/> made: the same group, stamped with the
    /// same <see cref="UpdatedAt"/>. For a conditional write that was refused, which it also is when it landed,
    /// its answer was lost and the request was made again.
    /// </summary>
    public bool IsSameWriteAs(ScimGroup written) =>
        written.UpdatedAt is not null && UpdatedAt == written.UpdatedAt
        && DisplayName == written.DisplayName && ExternalId == written.ExternalId
        && OrganizationId == written.OrganizationId && MemberUserIds.SequenceEqual(written.MemberUserIds);
}

/// <summary>The part of a group's changes that the provisioning apps have not had a confirm for.</summary>
public sealed class ScimGroupUnconfirmed
{
    /// <summary>Those put in the group.</summary>
    public List<string> AddedUserIds { get; set; } = [];

    /// <summary>Those taken out of it.</summary>
    public List<string> RemovedUserIds { get; set; } = [];

    /// <summary>Whether the group was made, or its name or external id changed.</summary>
    public bool Renamed { get; set; }

    /// <summary>
    /// The transaction that last wrote the group with this mark, and so has all of it to tell. Only it may take
    /// its change back: a later one has taken the whole up.
    /// </summary>
    public string? Owner { get; set; }

    /// <summary>Whether the group is being deleted (<see cref="ScimGroup.IsBeingDeleted"/>).</summary>
    public bool Deleted { get; set; }

    /// <summary>
    /// The external id of a group being deleted. It is off the group meanwhile, so that another may be made under it.
    /// </summary>
    public string? ExternalId { get; set; }
}
