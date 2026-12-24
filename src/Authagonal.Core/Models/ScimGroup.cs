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
    /// An id of the write that left the row as it is, new with every write. The store sets it.
    /// </summary>
    public string? WriteId { get; set; }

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
    /// Whether this row holds the very write <paramref name="written"/> made (<see cref="WriteId"/>). For a
    /// conditional write that was refused, which it also is when it landed, its answer was lost and the request
    /// was made again.
    /// </summary>
    public bool IsSameWriteAs(ScimGroup written) => written.WriteId is not null && WriteId == written.WriteId;
}

/// <summary>The part of a group's changes that the provisioning apps have not had a confirm for.</summary>
/// <remarks>
/// One entry for each transaction that wrote the group, oldest first, so that it can be told whose each part is,
/// what stood before it, and whether the one who wrote it has given up. What is read off the whole
/// (<see cref="AddedUserIds"/> and the rest) is what there is left to tell the apps.
/// </remarks>
public sealed class ScimGroupUnconfirmed
{
    public List<ScimGroupUnconfirmedChange> Changes { get; set; } = [];

    /// <summary>Those put in the group.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> AddedUserIds => Net(adds: true);

    /// <summary>Those taken out of it.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> RemovedUserIds => Net(adds: false);

    /// <summary>Whether the group was made, or its name or external id changed.</summary>
    [JsonIgnore]
    public bool Renamed => Changes.Any(change => change.Renamed);

    /// <summary>Whether the group is being deleted (<see cref="ScimGroup.IsBeingDeleted"/>).</summary>
    [JsonIgnore]
    public bool Deleted => Changes.Any(change => change.Deleted);

    /// <summary>
    /// The external id of a group being deleted. It is off the group meanwhile, so that another may be made under it.
    /// </summary>
    [JsonIgnore]
    public string? ExternalId => Changes.FirstOrDefault(change => change.Deleted)?.ExternalIdBefore;

    // A later change to somebody replaces what an earlier one did with them.
    private List<string> Net(bool adds)
    {
        var (added, removed) = (new List<string>(), new List<string>());
        foreach (var change in Changes)
        {
            var touched = change.AddedUserIds.Concat(change.RemovedUserIds).ToHashSet(StringComparer.Ordinal);
            added.RemoveAll(touched.Contains);
            removed.RemoveAll(touched.Contains);
            added.AddRange(change.AddedUserIds);
            removed.AddRange(change.RemovedUserIds);
        }

        return adds ? added : removed;
    }
}

/// <summary>What one transaction wrote of a group and has not had confirmed.</summary>
public sealed class ScimGroupUnconfirmedChange
{
    /// <summary>The transaction that wrote it.</summary>
    public string? Transaction { get; set; }

    /// <summary>When it was written. One that is old enough has no confirm still on its way.</summary>
    public DateTimeOffset At { get; set; }

    /// <summary>
    /// Whether the one who wrote it has failed, and so will not have it confirmed. Its change may be taken back.
    /// </summary>
    public bool GaveUp { get; set; }

    /// <summary>Those it put in the group.</summary>
    public List<string> AddedUserIds { get; set; } = [];

    /// <summary>Those it took out of it.</summary>
    public List<string> RemovedUserIds { get; set; } = [];

    /// <summary>Whether it made the group, or changed its name or external id.</summary>
    public bool Renamed { get; set; }

    /// <summary>Whether it made the group.</summary>
    public bool Created { get; set; }

    /// <summary>Whether it deleted the group.</summary>
    public bool Deleted { get; set; }

    /// <summary>The name and external id it found, and those it wrote, where <see cref="Renamed"/> or <see cref="Deleted"/>.</summary>
    public string? NameBefore { get; set; }

    public string? ExternalIdBefore { get; set; }

    public string? NameAfter { get; set; }

    public string? ExternalIdAfter { get; set; }
}
